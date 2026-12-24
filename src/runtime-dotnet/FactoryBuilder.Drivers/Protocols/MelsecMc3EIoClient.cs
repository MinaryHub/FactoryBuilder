using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using FactoryBuilder.Core.Hal;

namespace FactoryBuilder.Drivers.Protocols;

public enum MelsecDeviceKind
{
    X,  // 0x9C Input Bit (Read-only)
    Y,  // 0x9D Output Bit (Read/Write)
    M,  // 0x90 Internal Relay Bit (Read/Write)
    L,  // 0x92 Latch Relay Bit (Read/Write)
    B,  // 0xA0 Link Relay Bit (Read/Write)
    D,  // 0xA8 Data Register Word (Read/Write)
    W,  // 0xB4 Link Register Word (Read/Write)
    ZR  // 0xB0 File Register Word (Read/Write)
}

public readonly record struct MelsecAddress(MelsecDeviceKind Kind, int Offset)
{
    public bool IsBitDevice => Kind is MelsecDeviceKind.X or MelsecDeviceKind.Y or MelsecDeviceKind.M or MelsecDeviceKind.L or MelsecDeviceKind.B;
    public bool IsWordDevice => Kind is MelsecDeviceKind.D or MelsecDeviceKind.W or MelsecDeviceKind.ZR;
    public bool IsWritable => Kind != MelsecDeviceKind.X;

    public byte DeviceCode => Kind switch
    {
        MelsecDeviceKind.X => 0x9C,
        MelsecDeviceKind.Y => 0x9D,
        MelsecDeviceKind.M => 0x90,
        MelsecDeviceKind.L => 0x92,
        MelsecDeviceKind.B => 0xA0,
        MelsecDeviceKind.D => 0xA8,
        MelsecDeviceKind.W => 0xB4,
        MelsecDeviceKind.ZR => 0xB0,
        _ => 0xA8
    };

    /// <summary>
    /// "X:0", "X:0x10", "Y:12", "M:100", "B:32", "D:200", "W:10", "ZR:1000" 형식을 파싱한다.
    /// 0x 접두사가 있으면 16진수, 없으면 10진수로 해석한다.
    /// </summary>
    public static bool TryParse(string? text, out MelsecAddress address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':', 2);
        if (parts.Length != 2) return false;
        var kind = parts[0].Trim().ToUpperInvariant() switch
        {
            "X" => (MelsecDeviceKind?)MelsecDeviceKind.X,
            "Y" => MelsecDeviceKind.Y,
            "M" => MelsecDeviceKind.M,
            "L" => MelsecDeviceKind.L,
            "B" => MelsecDeviceKind.B,
            "D" => MelsecDeviceKind.D,
            "W" => MelsecDeviceKind.W,
            "ZR" => MelsecDeviceKind.ZR,
            _ => null
        };
        if (kind is null) return false;

        var rawNum = parts[1].Trim();
        int offset;
        if (rawNum.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(rawNum[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out offset)) return false;
        }
        else if (!int.TryParse(rawNum, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset))
        {
            return false;
        }
        if (offset < 0 || offset > 0xFFFFFF) return false;
        address = new MelsecAddress(kind.Value, offset);
        return true;
    }

    public override string ToString() => $"{Kind}:{Offset}";
}

public readonly record struct MelsecBitBinding(int Channel, bool IsInput, MelsecAddress Address);
public readonly record struct MelsecAnalogBinding(int Channel, bool IsInput, MelsecAddress Address, double Scale, double Offset);
public sealed record MelsecRegisterBinding(string Key, MelsecAddress Address, bool IsWrite, bool LowWordFirst = true);

/// <summary>
/// 실장비용 Mitsubishi MELSEC QnA-Compatible 3E Binary TCP 입출력 클라이언트.
/// - 전용 백그라운드 스레드에서 연결을 유지하며 배치 비트/워드 읽기(0x0401)와 쓰기(0x1401)를 수행한다.
/// - 제어 스캔 루프는 네트워크를 기다리지 않고 스냅샷만 교환한다.
/// - 레지스터(목표 위치/속도·아날로그 AO)와 출력 비트(DO·MoveStart)를 한 번의 락으로 원자적으로 스냅샷하고,
///   항상 워드 쓰기 후 비트 쓰기 순으로 전송해 레이스 컨디션을 원천 차단한다.
/// </summary>
public sealed class MelsecMc3EIoClient : IDisposable
{
    private const int MaxBitsPerBatch = 1024;
    private const int MaxWordsPerBatch = 256;

    private readonly string _host;
    private readonly int _port;
    private readonly int _pollMs;
    private readonly int _ioTimeoutMs;
    private readonly MelsecBitBinding[] _bitInputs;
    private readonly MelsecBitBinding[] _bitOutputs;
    private readonly MelsecAnalogBinding[] _analogInputs;
    private readonly MelsecAnalogBinding[] _analogOutputs;
    private readonly MelsecRegisterBinding[] _regReads;
    private readonly MelsecRegisterBinding[] _regWrites;

    private readonly Dictionary<string, int> _regValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _desiredRegs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _lastWrittenRegs = new(StringComparer.Ordinal);
    private readonly Dictionary<int, double> _aiValues = [];
    private readonly Dictionary<int, double> _desiredAo = [];
    private readonly Dictionary<int, short> _lastWrittenAo = [];

    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _sync = new();

    private DigitalBankSnapshot _inputBanks = DigitalBankSnapshot.Empty;
    private DigitalBankSnapshot _desiredOutputBanks = DigitalBankSnapshot.Empty;
    private long _lastGoodTimestamp;
    private long _desiredVersion, _sentVersion;
    private TcpClient? _client;
    private NetworkStream? _stream;

    public long TxFrames { get; private set; }
    public long RxFrames { get; private set; }
    public long Errors { get; private set; }
    public string Status { get; private set; } = "Connecting";
    public string LastError { get; private set; } = "";
    public string LastFrameHex { get; private set; } = "";

    public IReadOnlyList<MelsecBitBinding> InputBindings => _bitInputs;
    public IReadOnlyList<MelsecAnalogBinding> AnalogInputBindings => _analogInputs;

    public MelsecMc3EIoClient(
        string endpoint,
        IEnumerable<MelsecBitBinding> bitBindings,
        int pollMs = 20,
        int ioTimeoutMs = 300,
        IEnumerable<MelsecRegisterBinding>? registers = null,
        IEnumerable<MelsecAnalogBinding>? analogBindings = null)
    {
        (_host, _port) = ParseEndpoint(endpoint);
        _pollMs = Math.Clamp(pollMs, 5, 1000);
        _ioTimeoutMs = Math.Clamp(ioTimeoutMs, 50, 5000);

        var bits = bitBindings.ToList();
        _bitInputs = bits.Where(b => b.IsInput).ToArray();
        _bitOutputs = bits.Where(b => !b.IsInput).ToArray();
        if (_bitOutputs.Any(o => !o.Address.IsBitDevice || !o.Address.IsWritable))
        {
            throw new ArgumentException("MELSEC 출력(DO)은 쓰기 가능한 비트 디바이스(Y/M/L/B)여야 합니다.");
        }

        var analogs = (analogBindings ?? []).ToList();
        _analogInputs = analogs.Where(a => a.IsInput).ToArray();
        _analogOutputs = analogs.Where(a => !a.IsInput).ToArray();
        if (analogs.Any(a => !a.Address.IsWordDevice))
        {
            throw new ArgumentException("MELSEC 아날로그(AI/AO)는 워드 디바이스(D/W/ZR)여야 합니다.");
        }

        var regs = (registers ?? []).ToList();
        if (regs.Any(r => !r.Address.IsWordDevice))
        {
            throw new ArgumentException("MELSEC 축 레지스터는 워드 디바이스(D/W/ZR)여야 합니다.");
        }
        _regReads = regs.Where(r => !r.IsWrite).ToArray();
        _regWrites = regs.Where(r => r.IsWrite).ToArray();

        _thread = new Thread(Run) { IsBackground = true, Name = $"Melsec3E {_host}:{_port}" };
        _thread.Start();
    }

    public static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var text = (endpoint ?? "").Trim();
        var colon = text.LastIndexOf(':');
        var host = colon > 0 ? text[..colon] : text;
        var port = colon > 0 && int.TryParse(text[(colon + 1)..], out var p) ? p : 5002;
        return (host, port);
    }

    public void SetDesiredOutputs(DigitalBankSnapshot doBanks, IReadOnlyDictionary<int, double>? analogOutputs = null)
    {
        lock (_sync)
        {
            _desiredOutputBanks = doBanks;
            _desiredVersion++;
            if (analogOutputs is not null)
            {
                foreach (var (ch, val) in analogOutputs) _desiredAo[ch] = val;
            }
        }
    }

    public bool TryGetInputs(out DigitalBankSnapshot banks, out Dictionary<int, double> aiValues, out TimeSpan age)
    {
        lock (_sync)
        {
            banks = _inputBanks;
            aiValues = new Dictionary<int, double>(_aiValues);
            if (_lastGoodTimestamp == 0)
            {
                age = TimeSpan.MaxValue;
                return false;
            }
            age = Stopwatch.GetElapsedTime(_lastGoodTimestamp);
            return true;
        }
    }

    public bool TryGetRegister(string key, out int value)
    {
        lock (_sync) return _regValues.TryGetValue(key, out value);
    }

    public void SetRegister(string key, int value)
    {
        lock (_sync) _desiredRegs[key] = value;
    }

    /// <summary>마지막으로 넘겨받은 출력이 PLC에 써졌는가.</summary>
    public bool OutputsSent
    {
        get
        {
            if (_bitOutputs.Length == 0 && _analogOutputs.Length == 0) return true;
            lock (_sync) return _sentVersion == _desiredVersion;
        }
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
                var inBanks = ReadBitInputs();
                var (aiVals, regVals) = ReadWordsAndAnalogs();

                DigitalBankSnapshot desiredDo;
                Dictionary<string, int> desiredRegs;
                Dictionary<int, double> desiredAo;
                long version;
                lock (_sync)
                {
                    desiredDo = _desiredOutputBanks;
                    version = _desiredVersion;
                    desiredRegs = new Dictionary<string, int>(_desiredRegs, StringComparer.Ordinal);
                    desiredAo = new Dictionary<int, double>(_desiredAo);
                }

                WriteWordRegisters(desiredRegs, desiredAo); // 목표 위치·속도·AO 먼저 쓰기
                WriteBitOutputs(desiredDo);                 // 그다음 DO·MoveStart 코일 쓰기

                lock (_sync)
                {
                    _inputBanks = inBanks;
                    _aiValues.Clear();
                    foreach (var (ch, v) in aiVals) _aiValues[ch] = v;
                    foreach (var (k, v) in regVals) _regValues[k] = v;
                    _lastGoodTimestamp = Stopwatch.GetTimestamp();
                    _sentVersion = version;
                }
                Status = "Connected";
            }
            catch (Exception ex)
            {
                var root = ex is AggregateException agg ? agg.Flatten().InnerException ?? ex : ex;
                Errors++;
                LastError = root.Message;
                Status = "Disconnected";
                CloseConnection();
                if (token.WaitHandle.WaitOne(Math.Max(_pollMs, 200))) break;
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
            throw new TimeoutException($"{_host}:{_port} MELSEC 3E 연결 시간 초과");
        }
        _client = client;
        _stream = client.GetStream();
    }

    private void CloseConnection()
    {
        try { _stream?.Dispose(); } catch { /* ignore */ }
        try { _client?.Dispose(); } catch { /* ignore */ }
        _stream = null;
        _client = null;
        _lastWrittenRegs.Clear();
        _lastWrittenAo.Clear();
    }

    private DigitalBankSnapshot ReadBitInputs()
    {
        var banks = DigitalBankSnapshot.Empty;
        foreach (var group in _bitInputs.GroupBy(b => b.Address.Kind))
        {
            var items = group.ToArray();
            var devCode = items[0].Address.DeviceCode;
            foreach (var (start, count) in ModbusTcpIoClient.ContiguousRanges(items.Select(b => b.Address.Offset), MaxBitsPerBatch))
            {
                var bits = BatchReadBits(devCode, (uint)start, (ushort)count);
                foreach (var b in items)
                {
                    var idx = b.Address.Offset - start;
                    if (idx >= 0 && idx < bits.Length && bits[idx])
                    {
                        banks = banks.WithBit(b.Channel, true);
                    }
                }
            }
        }
        return banks;
    }

    private (Dictionary<int, double> Ai, Dictionary<string, int> Regs) ReadWordsAndAnalogs()
    {
        var ai = new Dictionary<int, double>();
        var regs = new Dictionary<string, int>(StringComparer.Ordinal);
        if (_analogInputs.Length == 0 && _regReads.Length == 0) return (ai, regs);

        var kinds = _analogInputs.Select(a => a.Address.Kind).Concat(_regReads.Select(r => r.Address.Kind)).Distinct();
        foreach (var kind in kinds)
        {
            var aiGrp = _analogInputs.Where(a => a.Address.Kind == kind).ToArray();
            var regGrp = _regReads.Where(r => r.Address.Kind == kind).ToArray();
            var devCode = new MelsecAddress(kind, 0).DeviceCode;
            var offsets = aiGrp.Select(a => a.Address.Offset)
                .Concat(regGrp.SelectMany(r => new[] { r.Address.Offset, r.Address.Offset + 1 }));

            foreach (var (start, count) in ModbusTcpIoClient.ContiguousRanges(offsets, MaxWordsPerBatch))
            {
                var words = BatchReadWords(devCode, (uint)start, (ushort)count);
                foreach (var a in aiGrp)
                {
                    var i = a.Address.Offset - start;
                    if (i < 0 || i >= words.Length) continue;
                    var raw = (short)words[i];
                    var scale = Math.Abs(a.Scale) > 1e-12 ? a.Scale : 1.0;
                    ai[a.Channel] = raw / scale + a.Offset;
                }
                foreach (var r in regGrp)
                {
                    var i = r.Address.Offset - start;
                    if (i < 0 || i + 1 >= words.Length) continue;
                    regs[r.Key] = ModbusTcpIoClient.Combine(words[i], words[i + 1], r.LowWordFirst);
                }
            }
        }
        return (ai, regs);
    }

    private void WriteWordRegisters(Dictionary<string, int> desiredRegs, Dictionary<int, double> desiredAo)
    {
        foreach (var r in _regWrites)
        {
            if (!desiredRegs.TryGetValue(r.Key, out var v)) continue;
            if (_lastWrittenRegs.TryGetValue(r.Key, out var prev) && prev == v) continue;
            var (w0, w1) = ModbusTcpIoClient.Split(v, r.LowWordFirst);
            ReadOnlySpan<ushort> words = [w0, w1];
            var frame = MelsecMc3ECodec.BuildBatchWriteWordsFrame(r.Address.DeviceCode, (uint)r.Address.Offset, words);
            Transact(frame);
            _lastWrittenRegs[r.Key] = v;
        }

        foreach (var ao in _analogOutputs)
        {
            if (!desiredAo.TryGetValue(ao.Channel, out var engVal)) continue;
            var scale = Math.Abs(ao.Scale) > 1e-12 ? ao.Scale : 1.0;
            var raw = (short)Math.Clamp(Math.Round((engVal - ao.Offset) * scale), short.MinValue, short.MaxValue);
            if (_lastWrittenAo.TryGetValue(ao.Channel, out var prevRaw) && prevRaw == raw) continue;
            ReadOnlySpan<ushort> words = [(ushort)raw];
            var frame = MelsecMc3ECodec.BuildBatchWriteWordsFrame(ao.Address.DeviceCode, (uint)ao.Address.Offset, words);
            Transact(frame);
            _lastWrittenAo[ao.Channel] = raw;
        }
    }

    private void WriteBitOutputs(DigitalBankSnapshot desiredDo)
    {
        if (_bitOutputs.Length == 0) return;
        foreach (var group in _bitOutputs.GroupBy(b => b.Address.Kind))
        {
            var items = group.ToArray();
            var devCode = items[0].Address.DeviceCode;
            foreach (var (start, count) in ModbusTcpIoClient.ContiguousRanges(items.Select(b => b.Address.Offset), MaxBitsPerBatch))
            {
                var bits = new bool[count];
                foreach (var o in items)
                {
                    var idx = o.Address.Offset - start;
                    if (idx >= 0 && idx < count) bits[idx] = desiredDo.GetBit(o.Channel);
                }
                var frame = MelsecMc3ECodec.BuildBatchWriteBitsFrame(devCode, (uint)start, bits);
                Transact(frame);
            }
        }
    }

    private bool[] BatchReadBits(byte devCode, uint headAddress, ushort bitCount)
    {
        var req = MelsecMc3ECodec.BuildBatchReadBitsFrame(devCode, headAddress, bitCount);
        var payload = Transact(req);
        var expectedBytes = (bitCount + 1) / 2;
        if (payload.Length < expectedBytes)
        {
            throw new InvalidDataException($"MELSEC 3E 비트 읽기 응답 길이가 부족합니다 ({payload.Length} < {expectedBytes}).");
        }
        var bits = new bool[bitCount];
        for (var i = 0; i < bitCount; i++)
        {
            var b = payload[i / 2];
            bits[i] = (i % 2 == 0) ? ((b & 0x10) != 0) : ((b & 0x01) != 0);
        }
        return bits;
    }

    private ushort[] BatchReadWords(byte devCode, uint headAddress, ushort wordCount)
    {
        var req = MelsecMc3ECodec.BuildBatchReadWordsFrame(devCode, headAddress, wordCount);
        var payload = Transact(req);
        if (payload.Length < wordCount * 2)
        {
            throw new InvalidDataException($"MELSEC 3E 워드 읽기 응답 길이가 부족합니다 ({payload.Length} < {wordCount * 2}).");
        }
        var words = new ushort[wordCount];
        for (var i = 0; i < wordCount; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(i * 2, 2));
        }
        return words;
    }

    /// <summary>3E 바이너리 요청을 전송하고 EndCode 검증 후 데이터 페이로드를 반환한다.</summary>
    private byte[] Transact(byte[] frame)
    {
        var stream = _stream ?? throw new IOException("연결되지 않았습니다.");
        stream.Write(frame);
        TxFrames++;
        LastFrameHex = Convert.ToHexString(frame);

        var header = ReadExactly(stream, 9);
        if (header[0] != 0xD0 || header[1] != 0x00)
        {
            throw new InvalidDataException($"MELSEC 3E 응답 서브헤더 불일치: 0x{header[0]:X2}{header[1]:X2}");
        }
        var dataLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7, 2));
        if (dataLen < 2 || dataLen > 8192)
        {
            throw new InvalidDataException($"MELSEC 3E 응답 길이가 올바르지 않습니다: {dataLen}");
        }
        var body = ReadExactly(stream, dataLen);
        RxFrames++;
        var endCode = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(0, 2));
        if (endCode != 0x0000)
        {
            throw new InvalidDataException($"MELSEC 3E PLC 오류 응답 EndCode=0x{endCode:X4}");
        }
        return body.Length > 2 ? body[2..] : [];
    }

    private static byte[] ReadExactly(NetworkStream stream, int count)
    {
        var buf = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buf, read, count - read);
            if (n <= 0) throw new IOException("PLC가 연결을 닫았습니다.");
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
