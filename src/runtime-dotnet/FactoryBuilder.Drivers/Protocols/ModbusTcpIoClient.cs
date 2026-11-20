using System.Diagnostics;
using System.Net.Sockets;

namespace FactoryBuilder.Drivers.Protocols;

public enum ModbusArea
{
    DiscreteInput, // FC02 읽기 전용
    Coil           // FC01 읽기 / FC0F 쓰기
}

public readonly record struct ModbusAddress(ModbusArea Area, int Offset)
{
    /// <summary>"DI:12" → 이산 입력 12, "COIL:3" → 코일 3. 대소문자 무시. 0부터 시작하는 프로토콜 주소.</summary>
    public static bool TryParse(string? text, out ModbusAddress address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':', 2);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var offset) || offset < 0 || offset > 65535) return false;
        var area = parts[0].Trim().ToUpperInvariant() switch
        {
            "DI" or "ISTS" or "INPUT" => ModbusArea.DiscreteInput,
            "COIL" or "CO" or "DO" => ModbusArea.Coil,
            _ => (ModbusArea?)null
        };
        if (area is null) return false;
        address = new ModbusAddress(area.Value, offset);
        return true;
    }

    public override string ToString() => $"{(Area == ModbusArea.Coil ? "COIL" : "DI")}:{Offset}";
}

public enum ModbusRegisterArea
{
    Holding, // FC03 읽기 / FC10 쓰기
    Input    // FC04 읽기 전용
}

public readonly record struct ModbusRegisterAddress(ModbusRegisterArea Area, int Offset)
{
    /// <summary>"HR:200" → 보유 레지스터 200, "IR:300" → 입력 레지스터 300.</summary>
    public static bool TryParse(string? text, out ModbusRegisterAddress address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':', 2);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var offset) || offset < 0 || offset > 65534) return false;
        var area = parts[0].Trim().ToUpperInvariant() switch
        {
            "HR" or "HOLDING" => ModbusRegisterArea.Holding,
            "IR" or "INPUTREG" => ModbusRegisterArea.Input,
            _ => (ModbusRegisterArea?)null
        };
        if (area is null) return false;
        address = new ModbusRegisterAddress(area.Value, offset);
        return true;
    }
}

/// <summary>32비트 레지스터 값 하나 (두 워드). Key로 주고받는다. 쓰기는 보유 레지스터만 가능.</summary>
public sealed record ModbusRegisterBinding(string Key, ModbusRegisterAddress Address, bool IsWrite, bool LowWordFirst = true);

/// <summary>프로세스 이미지 채널 ↔ Modbus 주소 연결 하나.</summary>
public readonly record struct ModbusIoBinding(int Channel, bool IsInput, ModbusAddress Address);

/// <summary>
/// 실장비용 Modbus TCP 입출력 클라이언트.
/// - 연결을 유지하는 전용 스레드에서 주기적으로 입력을 읽고(FC01/FC02) 출력을 쓴다(FC0F).
/// - 제어 스캔 루프는 네트워크를 기다리지 않는다: 최신 입력 스냅샷을 가져가고, 원하는 출력을 넘겨 줄 뿐이다.
/// - 한 번이라도 통신에 실패하면 연결을 닫고 다시 연결한다. 마지막 성공 시각으로 통신 끊김을 판단한다.
/// </summary>
public sealed class ModbusTcpIoClient : IDisposable
{
    private const int MaxBitsPerRequest = 1968; // FC0F 최대 1968, FC01/02 최대 2000

    private readonly string _host;
    private readonly int _port;
    private readonly byte _unitId;
    private readonly int _pollMs;
    private readonly int _ioTimeoutMs;
    private readonly ModbusIoBinding[] _inputs;
    private readonly ModbusIoBinding[] _outputs;
    private readonly ModbusRegisterBinding[] _registerReads;
    private readonly ModbusRegisterBinding[] _registerWrites;
    private readonly Dictionary<string, int> _registerValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _desiredRegisters = new(StringComparer.Ordinal);
    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _sync = new();

    private ulong _inputMask;
    private long _lastGoodTimestamp;
    private ulong _desiredOutputMask;
    private ushort _transactionId;
    private TcpClient? _client;
    private NetworkStream? _stream;

    public long TxFrames { get; private set; }
    public long RxFrames { get; private set; }
    public long Errors { get; private set; }
    public string Status { get; private set; } = "Connecting";
    public string LastError { get; private set; } = "";

    /// <param name="endpoint">"host:port" 또는 "host:port/unitId" (unitId 기본 1)</param>
    public ModbusTcpIoClient(string endpoint, IEnumerable<ModbusIoBinding> bindings, int pollMs = 20, int ioTimeoutMs = 300,
        IEnumerable<ModbusRegisterBinding>? registers = null)
    {
        var regs = (registers ?? []).ToList();
        if (regs.Any(r => r.IsWrite && r.Address.Area != ModbusRegisterArea.Holding))
        {
            throw new ArgumentException("쓰기 레지스터는 보유 레지스터(HR)만 쓸 수 있습니다.");
        }
        _registerReads = regs.Where(r => !r.IsWrite).ToArray();
        _registerWrites = regs.Where(r => r.IsWrite).ToArray();
        (_host, _port, _unitId) = ParseEndpoint(endpoint);
        _pollMs = Math.Clamp(pollMs, 5, 1000);
        _ioTimeoutMs = Math.Clamp(ioTimeoutMs, 50, 5000);
        var list = bindings.ToList();
        _inputs = list.Where(b => b.IsInput).ToArray();
        _outputs = list.Where(b => !b.IsInput).ToArray();
        if (_outputs.Any(o => o.Address.Area != ModbusArea.Coil))
        {
            throw new ArgumentException("Modbus 출력(DO)은 COIL 주소만 쓸 수 있습니다.");
        }

        _thread = new Thread(Run) { IsBackground = true, Name = $"ModbusIo {_host}:{_port}" };
        _thread.Start();
    }

    public static (string Host, int Port, byte UnitId) ParseEndpoint(string endpoint)
    {
        var text = (endpoint ?? "").Trim();
        byte unit = 1;
        var slash = text.LastIndexOf('/');
        if (slash > 0)
        {
            if (!byte.TryParse(text[(slash + 1)..], out unit)) unit = 1;
            text = text[..slash];
        }
        var colon = text.LastIndexOf(':');
        var host = colon > 0 ? text[..colon] : text;
        var port = colon > 0 && int.TryParse(text[(colon + 1)..], out var p) ? p : 502;
        return (host, port, unit);
    }

    /// <summary>제어 스캔이 원하는 출력 상태를 넘긴다 (채널 비트마스크). 다음 통신 주기에 쓰인다.</summary>
    public void SetDesiredOutputs(ulong doMask) => Interlocked.Exchange(ref _desiredOutputMask, doMask);

    /// <summary>최신 입력 스냅샷과 마지막 성공 이후 경과 시간. 한 번도 성공하지 못했으면 false.</summary>
    public bool TryGetInputs(out ulong inputMask, out TimeSpan age)
    {
        lock (_sync)
        {
            inputMask = _inputMask;
            if (_lastGoodTimestamp == 0)
            {
                age = TimeSpan.MaxValue;
                return false;
            }
            age = Stopwatch.GetElapsedTime(_lastGoodTimestamp);
            return true;
        }
    }

    public IReadOnlyList<ModbusIoBinding> InputBindings => _inputs;

    /// <summary>마지막으로 읽은 32비트 레지스터 값.</summary>
    public bool TryGetRegister(string key, out int value)
    {
        lock (_sync) return _registerValues.TryGetValue(key, out value);
    }

    /// <summary>다음 통신 주기에 쓸 32비트 레지스터 값.</summary>
    public void SetRegister(string key, int value)
    {
        lock (_sync) _desiredRegisters[key] = value;
    }

    private void Run()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                EnsureConnected();
                var mask = ReadInputs();
                var regs = ReadRegisters();
                WriteRegisters(); // 목표 위치를 먼저 쓰고
                WriteOutputs();   // 그다음 시작 코일을 쓴다 (PLC가 새 목표로 움직이도록)
                lock (_sync)
                {
                    _inputMask = mask;
                    foreach (var (k, v) in regs) _registerValues[k] = v;
                    _lastGoodTimestamp = Stopwatch.GetTimestamp();
                }
                Status = "Connected";
            }
            catch (Exception ex)
            {
                // 통신 스레드는 어떤 예외로도 죽으면 안 된다 (처리되지 않은 예외는 서버 프로세스 전체를 내린다).
                // 연결 거부는 Task.Wait 에서 AggregateException 으로 감싸져 온다.
                var root = ex is AggregateException agg ? agg.Flatten().InnerException ?? ex : ex;
                Errors++;
                LastError = root.Message;
                Status = "Disconnected";
                CloseConnection();
                if (token.WaitHandle.WaitOne(Math.Max(_pollMs, 200))) break; // 재연결 간격
                continue;
            }

            var spent = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (token.WaitHandle.WaitOne(Math.Max(1, _pollMs - spent))) break;
        }
        CloseConnection();
    }

    private void EnsureConnected()
    {
        if (_client is { Connected: true } && _stream is not null) return;
        CloseConnection();
        var client = new TcpClient { NoDelay = true, ReceiveTimeout = _ioTimeoutMs, SendTimeout = _ioTimeoutMs };
        if (!client.ConnectAsync(_host, _port).Wait(_ioTimeoutMs * 3))
        {
            client.Dispose();
            throw new TimeoutException($"{_host}:{_port} 연결 시간 초과");
        }
        _client = client;
        _stream = client.GetStream();
    }

    private void CloseConnection()
    {
        try { _stream?.Dispose(); } catch { /* 이미 닫힘 */ }
        try { _client?.Dispose(); } catch { /* 이미 닫힘 */ }
        _stream = null;
        _client = null;
    }

    private ulong ReadInputs()
    {
        ulong mask = 0;
        foreach (var area in new[] { ModbusArea.DiscreteInput, ModbusArea.Coil })
        {
            var group = _inputs.Where(b => b.Address.Area == area).ToArray();
            foreach (var (start, count) in ContiguousRanges(group.Select(b => b.Address.Offset)))
            {
                var bits = ReadBits(area == ModbusArea.Coil ? (byte)0x01 : (byte)0x02, start, count);
                foreach (var b in group)
                {
                    var idx = b.Address.Offset - start;
                    if (idx >= 0 && idx < count && bits[idx]) mask |= 1UL << b.Channel;
                }
            }
        }
        return mask;
    }

    private Dictionary<string, int> ReadRegisters()
    {
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var area in new[] { ModbusRegisterArea.Holding, ModbusRegisterArea.Input })
        {
            var group = _registerReads.Where(r => r.Address.Area == area).ToArray();
            var offsets = group.SelectMany(r => new[] { r.Address.Offset, r.Address.Offset + 1 });
            foreach (var (start, count) in ContiguousRanges(offsets).Select(r => (r.Start, Math.Min(r.Count, 120))))
            {
                var words = ReadWords(area == ModbusRegisterArea.Holding ? (byte)0x03 : (byte)0x04, start, count);
                foreach (var r in group)
                {
                    var i = r.Address.Offset - start;
                    if (i < 0 || i + 1 >= count) continue;
                    values[r.Key] = Combine(words[i], words[i + 1], r.LowWordFirst);
                }
            }
        }
        return values;
    }

    private void WriteRegisters()
    {
        if (_registerWrites.Length == 0) return;
        Dictionary<string, int> desired;
        lock (_sync) desired = new Dictionary<string, int>(_desiredRegisters);
        foreach (var r in _registerWrites)
        {
            if (!desired.TryGetValue(r.Key, out var v)) continue; // 아직 정하지 않은 값은 쓰지 않는다
            var (w0, w1) = Split(v, r.LowWordFirst);
            var pdu = new byte[] { 0x10, (byte)(r.Address.Offset >> 8), (byte)r.Address.Offset, 0, 2, 4,
                (byte)(w0 >> 8), (byte)w0, (byte)(w1 >> 8), (byte)w1 };
            Transact(pdu);
        }
    }

    private ushort[] ReadWords(byte function, int start, int count)
    {
        var pdu = new byte[] { function, (byte)(start >> 8), (byte)start, (byte)(count >> 8), (byte)count };
        var resp = Transact(pdu);
        if (resp.Length < 2 + count * 2 || resp[1] < count * 2) throw new InvalidDataException($"FC{function:X2} 응답 길이가 맞지 않습니다.");
        var words = new ushort[count];
        for (var i = 0; i < count; i++) words[i] = (ushort)((resp[2 + i * 2] << 8) | resp[3 + i * 2]);
        return words;
    }

    /// <summary>두 16비트 워드 → 부호 있는 32비트.</summary>
    public static int Combine(ushort first, ushort second, bool lowWordFirst) =>
        lowWordFirst ? (int)((uint)second << 16 | first) : (int)((uint)first << 16 | second);

    public static (ushort First, ushort Second) Split(int value, bool lowWordFirst)
    {
        var lo = (ushort)(value & 0xFFFF);
        var hi = (ushort)((uint)value >> 16);
        return lowWordFirst ? (lo, hi) : (hi, lo);
    }

    private void WriteOutputs()
    {
        if (_outputs.Length == 0) return;
        var desired = Interlocked.Read(ref _desiredOutputMask);
        // 매핑된 코일이 연속된 구간만 쓴다 (사이의 매핑되지 않은 코일을 0으로 덮어쓰지 않도록)
        foreach (var (start, count) in ContiguousRanges(_outputs.Select(b => b.Address.Offset)))
        {
            var bits = new bool[count];
            foreach (var o in _outputs)
            {
                var idx = o.Address.Offset - start;
                if (idx >= 0 && idx < count) bits[idx] = ((desired >> o.Channel) & 1UL) != 0;
            }
            WriteCoils(start, bits);
        }
    }

    /// <summary>오프셋 목록을 연속 구간(start, count)으로 묶는다.</summary>
    public static IEnumerable<(int Start, int Count)> ContiguousRanges(IEnumerable<int> offsets)
    {
        var sorted = offsets.Distinct().OrderBy(x => x).ToList();
        var i = 0;
        while (i < sorted.Count)
        {
            var start = sorted[i];
            var end = start;
            while (i + 1 < sorted.Count && sorted[i + 1] == end + 1 && end + 1 - start < MaxBitsPerRequest)
            {
                end = sorted[++i];
            }
            yield return (start, end - start + 1);
            i++;
        }
    }

    private bool[] ReadBits(byte function, int start, int count)
    {
        var pdu = new byte[] { function, (byte)(start >> 8), (byte)start, (byte)(count >> 8), (byte)count };
        var resp = Transact(pdu);
        var byteCount = resp[1];
        if (resp.Length < 2 + byteCount || byteCount < (count + 7) / 8)
        {
            throw new InvalidDataException($"FC{function:X2} 응답 길이가 맞지 않습니다.");
        }
        var bits = new bool[count];
        for (var i = 0; i < count; i++) bits[i] = (resp[2 + i / 8] & (1 << (i % 8))) != 0;
        return bits;
    }

    private void WriteCoils(int start, bool[] bits)
    {
        var byteCount = (bits.Length + 7) / 8;
        var pdu = new byte[6 + byteCount];
        pdu[0] = 0x0F;
        pdu[1] = (byte)(start >> 8); pdu[2] = (byte)start;
        pdu[3] = (byte)(bits.Length >> 8); pdu[4] = (byte)bits.Length;
        pdu[5] = (byte)byteCount;
        for (var i = 0; i < bits.Length; i++)
        {
            if (bits[i]) pdu[6 + i / 8] |= (byte)(1 << (i % 8));
        }
        Transact(pdu);
    }

    /// <summary>MBAP 헤더를 붙여 보내고, 같은 트랜잭션의 응답 PDU를 돌려준다. 예외 응답은 InvalidDataException.</summary>
    private byte[] Transact(byte[] pdu)
    {
        var stream = _stream ?? throw new IOException("연결되지 않았습니다.");
        var tid = ++_transactionId;
        var frame = new byte[7 + pdu.Length];
        frame[0] = (byte)(tid >> 8); frame[1] = (byte)tid;
        frame[4] = (byte)((pdu.Length + 1) >> 8); frame[5] = (byte)(pdu.Length + 1);
        frame[6] = _unitId;
        pdu.CopyTo(frame, 7);
        stream.Write(frame);
        TxFrames++;

        var header = ReadExactly(stream, 7);
        var respTid = (ushort)((header[0] << 8) | header[1]);
        var length = (header[4] << 8) | header[5];
        if (length < 2 || length > 260) throw new InvalidDataException($"MBAP 길이 {length}가 올바르지 않습니다.");
        var body = ReadExactly(stream, length - 1);
        if (respTid != tid) throw new InvalidDataException($"트랜잭션 번호 불일치 ({respTid} != {tid})");
        RxFrames++;
        if ((body[0] & 0x80) != 0)
        {
            throw new InvalidDataException($"Modbus 예외 응답 FC{body[0] & 0x7F:X2} 코드 {body[1]} (주소 범위를 확인하세요)");
        }
        return body;
    }

    private static byte[] ReadExactly(NetworkStream stream, int count)
    {
        var buf = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buf, read, count - read);
            if (n <= 0) throw new IOException("상대가 연결을 닫았습니다.");
            read += n;
        }
        return buf;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thread.Join(2000);
        CloseConnection();
        _cts.Dispose();
    }
}
