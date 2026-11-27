using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

/// <summary>
/// 테스트용 Mitsubishi MELSEC QnA-Compatible 3E Binary TCP 서버.
/// 배치 비트 읽기/쓰기(0x0401/0x1401 Sub=0x0001) 및 워드 읽기/쓰기(Sub=0x0000)를 실제 TCP 소켓으로 검증한다.
/// </summary>
public sealed class FakeMelsec3EServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpClient> _clients = [];

    public bool[] X { get; } = new bool[1024];
    public bool[] Y { get; } = new bool[1024];
    public bool[] M { get; } = new bool[2048];
    public ushort[] D { get; } = new ushort[2048];
    public ushort[] W { get; } = new ushort[1024];

    private readonly List<AxisEmu> _axes = [];

    public sealed class AxisEmu
    {
        public int HomeStartM, HomeDoneM, MoveStartM, BusyM, TargetD, ActualD;
        public int? StopM;
        public int DelayMs = 60;
        public bool StopSeen;
        internal bool LastMove;
        internal DateTime? HomeAt, MoveAt;
    }

    public int Port { get; }

    public FakeMelsec3EServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    public void EmulateAxis(AxisEmu axis)
    {
        lock (_axes) _axes.Add(axis);
        if (_axes.Count == 1) _ = Task.Run(AxisLoop);
    }

    private async Task AxisLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            lock (_axes)
            {
                foreach (var a in _axes)
                {
                    var now = DateTime.UtcNow;
                    if (a.StopM is { } sm && M[sm])
                    {
                        a.StopSeen = true;
                        a.MoveAt = null;
                        M[a.BusyM] = false;
                    }
                    if (M[a.HomeStartM] && !M[a.HomeDoneM])
                    {
                        a.HomeAt ??= now.AddMilliseconds(a.DelayMs);
                        if (now >= a.HomeAt)
                        {
                            M[a.HomeDoneM] = true;
                            D[a.ActualD] = 0;
                            D[a.ActualD + 1] = 0;
                            a.HomeAt = null;
                        }
                    }
                    var move = M[a.MoveStartM];
                    if (move && !a.LastMove)
                    {
                        M[a.BusyM] = true;
                        a.MoveAt = now.AddMilliseconds(a.DelayMs);
                    }
                    a.LastMove = move;
                    if (a.MoveAt is { } t && now >= t)
                    {
                        D[a.ActualD] = D[a.TargetD];
                        D[a.ActualD + 1] = D[a.TargetD + 1];
                        M[a.BusyM] = false;
                        a.MoveAt = null;
                    }
                }
            }
            try { await Task.Delay(5, _cts.Token); } catch { return; }
        }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            lock (_clients) _clients.Add(client);
            _ = Task.Run(() => Serve(client));
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            var s = client.GetStream();
            while (!_cts.IsCancellationRequested)
            {
                var header = ReadExactly(s, 9);
                if (header[0] != 0x50 || header[1] != 0x00) throw new IOException("Invalid 3E subheader");
                var dataLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7, 2));
                var body = ReadExactly(s, dataLen);

                var cmd = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2, 2));
                var sub = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4, 2));
                var headAddr = body[6] | (body[7] << 8) | (body[8] << 16);
                var devCode = body[9];
                var count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(10, 2));

                byte[] payload = [];
                ushort endCode = 0x0000;

                if (cmd == 0x0401 && sub == 0x0001) // Batch Read Bits
                {
                    var arr = ResolveBitArray(devCode);
                    if (arr is null) { endCode = 0xC059; }
                    else
                    {
                        payload = new byte[(count + 1) / 2];
                        for (var i = 0; i < count; i++)
                        {
                            if (headAddr + i < arr.Length && arr[headAddr + i])
                                payload[i / 2] |= (i % 2 == 0) ? (byte)0x10 : (byte)0x01;
                        }
                    }
                }
                else if (cmd == 0x1401 && sub == 0x0001) // Batch Write Bits
                {
                    var arr = ResolveBitArray(devCode);
                    if (arr is null) { endCode = 0xC059; }
                    else
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var b = body[12 + i / 2];
                            var bit = (i % 2 == 0) ? ((b & 0x10) != 0) : ((b & 0x01) != 0);
                            if (headAddr + i < arr.Length) arr[headAddr + i] = bit;
                        }
                    }
                }
                else if (cmd == 0x0401 && sub == 0x0000) // Batch Read Words
                {
                    var arr = ResolveWordArray(devCode);
                    if (arr is null) { endCode = 0xC059; }
                    else
                    {
                        payload = new byte[count * 2];
                        for (var i = 0; i < count; i++)
                        {
                            var w = headAddr + i < arr.Length ? arr[headAddr + i] : (ushort)0;
                            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(i * 2, 2), w);
                        }
                    }
                }
                else if (cmd == 0x1401 && sub == 0x0000) // Batch Write Words
                {
                    var arr = ResolveWordArray(devCode);
                    if (arr is null) { endCode = 0xC059; }
                    else
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var w = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(12 + i * 2, 2));
                            if (headAddr + i < arr.Length) arr[headAddr + i] = w;
                        }
                    }
                }
                else
                {
                    endCode = 0xC059;
                }

                var respDataLen = (ushort)(2 + payload.Length);
                var resp = new byte[9 + respDataLen];
                resp[0] = 0xD0; resp[1] = 0x00; resp[2] = 0x00; resp[3] = 0xFF;
                BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), 0x03FF);
                resp[6] = 0x00;
                BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(7, 2), respDataLen);
                BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(9, 2), endCode);
                payload.CopyTo(resp, 11);
                s.Write(resp);
            }
        }
        catch { /* client closed */ }
        finally { client.Dispose(); }
    }

    private bool[]? ResolveBitArray(byte devCode) => devCode switch
    {
        0x9C => X,
        0x9D => Y,
        0x90 => M,
        _ => null
    };

    private ushort[]? ResolveWordArray(byte devCode) => devCode switch
    {
        0xA8 => D,
        0xB4 => W,
        _ => null
    };

    private static byte[] ReadExactly(NetworkStream s, int n)
    {
        var buf = new byte[n];
        var read = 0;
        while (read < n)
        {
            var k = s.Read(buf, read, n - read);
            if (k <= 0) throw new IOException("closed");
            read += k;
        }
        return buf;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        lock (_clients) foreach (var c in _clients) c.Dispose();
    }
}
