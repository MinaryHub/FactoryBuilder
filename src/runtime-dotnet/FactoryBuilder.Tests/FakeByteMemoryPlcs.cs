using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// 테스트용 PLC: 영역별 바이트 메모리와, 그 위에서 도는 작은 PLC 프로그램(위치결정 축 흉내)을 가진다.
/// 통신 해석은 드라이버 코드를 부르지 않고 프레임을 바이트로 직접 풀어, 드라이버와 같은 실수를 공유하지 않게 한다.
/// (실제 PLC로 확인한 것은 아니다.)
/// </summary>
public abstract class FakeByteMemoryPlc : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    protected readonly CancellationTokenSource Cts = new();
    private readonly List<TcpClient> _clients = [];
    private readonly Dictionary<string, byte[]> _memory = [];
    private readonly List<AxisEmu> _axes = [];

    public int Port { get; }
    public int Connections { get; private set; }
    public List<string> Protocol { get; } = [];

    /// <summary>비트 주소는 (영역, 바이트, 비트), 위치는 (영역, 바이트).</summary>
    public sealed class AxisEmu
    {
        public (string Area, int Byte, int Bit) HomeStart, HomeDone, MoveStart, Busy;
        public (string Area, int Byte) Target, Actual;
        public int DelayMs = 40;
        internal bool LastMove;
        internal DateTime? HomeAt, MoveAt;
    }

    protected FakeByteMemoryPlc()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
        _ = Task.Run(ProgramLoop);
    }

    protected abstract bool BigEndian { get; }
    protected abstract Task Serve(NetworkStream stream);

    public byte[] Area(string name)
    {
        lock (_memory) return _memory.TryGetValue(name, out var m) ? m : _memory[name] = new byte[8192];
    }

    public bool Bit(string area, int b, int bit) => (Area(area)[b] & (1 << bit)) != 0;

    public void SetBit(string area, int b, int bit, bool on)
    {
        lock (_memory)
        {
            var m = Area(area);
            m[b] = (byte)(on ? m[b] | (1 << bit) : m[b] & ~(1 << bit));
        }
    }

    public short Int16(string area, int b) => BigEndian ? BinaryPrimitives.ReadInt16BigEndian(Area(area).AsSpan(b)) : BinaryPrimitives.ReadInt16LittleEndian(Area(area).AsSpan(b));
    public int Int32(string area, int b) => BigEndian ? BinaryPrimitives.ReadInt32BigEndian(Area(area).AsSpan(b)) : BinaryPrimitives.ReadInt32LittleEndian(Area(area).AsSpan(b));

    public void SetInt16(string area, int b, short v)
    {
        if (BigEndian) BinaryPrimitives.WriteInt16BigEndian(Area(area).AsSpan(b), v);
        else BinaryPrimitives.WriteInt16LittleEndian(Area(area).AsSpan(b), v);
    }

    public void SetInt32(string area, int b, int v)
    {
        if (BigEndian) BinaryPrimitives.WriteInt32BigEndian(Area(area).AsSpan(b), v);
        else BinaryPrimitives.WriteInt32LittleEndian(Area(area).AsSpan(b), v);
    }

    protected void Store(string area, int start, ReadOnlySpan<byte> data)
    {
        lock (_memory) data.CopyTo(Area(area).AsSpan(start));
    }

    public void EmulateAxis(AxisEmu axis)
    {
        lock (_axes) _axes.Add(axis);
    }

    public void DropConnections()
    {
        lock (_clients)
        {
            foreach (var c in _clients) c.Close();
            _clients.Clear();
        }
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!Cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(Cts.Token);
                client.NoDelay = true;
                Connections++;
                lock (_clients) _clients.Add(client);
                _ = Task.Run(async () =>
                {
                    try { await Serve(client.GetStream()); }
                    catch (Exception) { /* 연결 종료 */ }
                    finally { client.Dispose(); }
                });
            }
        }
        catch (Exception) { /* 서버 종료 */ }
    }

    private async Task ProgramLoop()
    {
        while (!Cts.IsCancellationRequested)
        {
            lock (_axes)
            {
                foreach (var a in _axes)
                {
                    var now = DateTime.UtcNow;
                    bool On((string Area, int Byte, int Bit) x) => Bit(x.Area, x.Byte, x.Bit);
                    void Set((string Area, int Byte, int Bit) x, bool on) => SetBit(x.Area, x.Byte, x.Bit, on);
                    if (On(a.HomeStart) && !On(a.HomeDone))
                    {
                        a.HomeAt ??= now.AddMilliseconds(a.DelayMs);
                        if (now >= a.HomeAt)
                        {
                            SetInt32(a.Actual.Area, a.Actual.Byte, 0);
                            Set(a.HomeDone, true);
                            a.HomeAt = null;
                        }
                    }
                    var move = On(a.MoveStart);
                    if (move && !a.LastMove)
                    {
                        Set(a.Busy, true);
                        a.MoveAt = now.AddMilliseconds(a.DelayMs);
                    }
                    a.LastMove = move;
                    if (a.MoveAt is { } at && now >= at)
                    {
                        SetInt32(a.Actual.Area, a.Actual.Byte, Int32(a.Target.Area, a.Target.Byte));
                        Set(a.Busy, false);
                        a.MoveAt = null;
                    }
                }
            }
            await Task.Delay(5);
        }
    }

    protected static async Task<byte[]> ReadExactly(NetworkStream s, int n)
    {
        var buf = new byte[n];
        await s.ReadExactlyAsync(buf);
        return buf;
    }

    public void Dispose()
    {
        Cts.Cancel();
        _listener.Stop();
        DropConnections();
    }
}

/// <summary>S7 서버: COTP 접속, PDU 협상, Read Var(04), Write Var(05) — 여러 항목과 비트 쓰기 포함.</summary>
public sealed class FakeS7Server : FakeByteMemoryPlc
{
    protected override bool BigEndian => true;
    public byte LastTsapSlot { get; private set; }

    /// <summary>협상에서 돌려줄 PDU 크기 (S7-1200은 240).</summary>
    public int PduSize { get; init; } = 240;

    protected override async Task Serve(NetworkStream s)
    {
        while (true)
        {
            var head = await ReadExactly(s, 4);
            var body = await ReadExactly(s, ((head[2] << 8) | head[3]) - 4);
            if (body[1] == 0xE0) // COTP Connection Request
            {
                LastTsapSlot = body[^1];
                await Reply(s, [0x11, 0xD0, 0x00, 0x01, 0x00, 0x07, 0x00, 0xC0, 0x01, 0x0A, 0xC1, 0x02, 0x01, 0x00, 0xC2, 0x02, 0x01, body[^1]]);
                continue;
            }
            var r = body[3..]; // S7 머리부터
            var paramLen = (r[6] << 8) | r[7];
            var param = r[10..(10 + paramLen)];
            var data = r[(10 + paramLen)..];
            if (r.Length + 3 > PduSize + 3) throw new InvalidDataException("요청이 협상한 PDU보다 큽니다.");
            switch (param[0])
            {
                case 0xF0:
                    await Answer(s, r, [0xF0, 0, 0, 1, 0, 1, (byte)(PduSize >> 8), (byte)PduSize], []);
                    break;
                case 0x04:
                {
                    var item = param.AsSpan(2, 12).ToArray();
                    var count = (item[4] << 8) | item[5];
                    var (area, at) = Locate(item);
                    if (count + 18 > PduSize) throw new InvalidDataException("읽기 응답이 PDU보다 큽니다.");
                    var bytes = Area(area).AsSpan(at / 8, count).ToArray();
                    byte[] reply = [0xFF, 0x04, (byte)(count * 8 >> 8), (byte)(count * 8), .. bytes];
                    await Answer(s, r, [0x04, 1], reply);
                    break;
                }
                case 0x05:
                {
                    var n = param[1];
                    var codes = new byte[n];
                    var d = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var item = param.AsSpan(2 + i * 12, 12).ToArray();
                        var (area, at) = Locate(item);
                        var transport = data[d + 1];
                        var length = (data[d + 2] << 8) | data[d + 3];
                        var size = transport == 0x03 ? 1 : length / 8;
                        if (transport == 0x03) SetBit(area, at / 8, at % 8, data[d + 4] != 0);
                        else Store(area, at / 8, data.AsSpan(d + 4, size));
                        codes[i] = 0xFF;
                        d += 4 + size;
                        if (d % 2 == 1) d++;
                    }
                    await Answer(s, r, [0x05, n], codes);
                    break;
                }
                default:
                    throw new InvalidDataException($"모르는 기능 0x{param[0]:X2}");
            }
        }
    }

    private static (string Area, int BitAddress) Locate(byte[] item)
    {
        var address = (item[9] << 16) | (item[10] << 8) | item[11];
        return (item[8] switch { 0x81 => "I", 0x82 => "Q", 0x83 => "M", 0x84 => $"DB{(item[6] << 8) | item[7]}", _ => "?" }, address);
    }

    private static Task Answer(NetworkStream s, byte[] request, byte[] param, byte[] data) => Reply(s,
    [
        0x02, 0xF0, 0x80, 0x32, 0x03, 0, 0, request[4], request[5],
        (byte)(param.Length >> 8), (byte)param.Length, (byte)(data.Length >> 8), (byte)data.Length, 0, 0,
        .. param, .. data
    ]);

    private static async Task Reply(NetworkStream s, byte[] body)
    {
        var n = body.Length + 4;
        await s.WriteAsync(new byte[] { 3, 0, (byte)(n >> 8), (byte)n }.Concat(body).ToArray());
    }
}

/// <summary>LS XGT FEnet 서버: 바이트 연속 읽기(0x54)·쓰기(0x58)만 받는다. 머리의 체크섬과 길이를 확인한다.</summary>
public sealed class FakeXgtServer : FakeByteMemoryPlc
{
    protected override bool BigEndian => false;

    protected override async Task Serve(NetworkStream s)
    {
        while (true)
        {
            var h = await ReadExactly(s, 20);
            if (Encoding.ASCII.GetString(h, 0, 8) != "LSIS-XGT" || h[13] != 0x33) throw new InvalidDataException("머리가 틀렸습니다.");
            if ((byte)h.Take(19).Sum(x => x) != h[19]) throw new InvalidDataException("체크섬이 틀렸습니다.");
            var b = await ReadExactly(s, h[16] | (h[17] << 8));
            var command = b[0] | (b[1] << 8);
            if ((b[2] | (b[3] << 8)) != 0x14 || b[6] != 1) throw new InvalidDataException("바이트 연속 명령만 지원합니다.");
            var nameLen = b[8] | (b[9] << 8);
            var name = Encoding.ASCII.GetString(b, 10, nameLen); // "%MB20"
            var area = name[1..2];
            if (name[2] != 'B') throw new InvalidDataException($"바이트 변수가 아닙니다: {name}");
            var start = int.Parse(name[3..], System.Globalization.CultureInfo.InvariantCulture);
            var count = b[10 + nameLen] | (b[11 + nameLen] << 8);

            byte[] body;
            if (start + count > 8192)
            {
                body = [(byte)(command + 1), 0, 0x14, 0, 0, 0, 0xFF, 0xFF, 0x04, 0x00]; // 영역 초과
            }
            else if (command == 0x54)
            {
                var bytes = Area(area).AsSpan(start, count).ToArray();
                body = [0x55, 0, 0x14, 0, 0, 0, 0, 0, 1, 0, (byte)count, (byte)(count >> 8), .. bytes];
            }
            else
            {
                Store(area, start, b.AsSpan(12 + nameLen, count));
                body = [0x59, 0, 0x14, 0, 0, 0, 0, 0, 1, 0];
            }
            var head = new byte[20];
            Encoding.ASCII.GetBytes("LSIS-XGT", head);
            head[12] = 0xA0;
            head[13] = 0x11;
            head[14] = h[14];
            head[15] = h[15];
            head[16] = (byte)body.Length;
            head[17] = (byte)(body.Length >> 8);
            head[19] = (byte)head.Take(19).Sum(x => x);
            await s.WriteAsync(head.Concat(body).ToArray());
        }
    }
}
