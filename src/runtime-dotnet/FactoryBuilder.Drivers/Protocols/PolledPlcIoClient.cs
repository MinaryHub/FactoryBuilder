using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Drivers.Protocols;

public readonly record struct PlcBitBinding(int Channel, bool IsInput, PlcAddress Address);
public readonly record struct PlcAnalogBinding(int Channel, bool IsInput, PlcAddress Address, double Scale, double Offset);
public sealed record PlcRegisterBinding(string Key, PlcAddress Address, bool IsWrite, bool LowWordFirst);

/// <summary>한 드라이버가 PLC와 주고받을 모든 점.</summary>
public sealed record PlcIoMap(
    IReadOnlyList<PlcBitBinding> Bits,
    IReadOnlyList<PlcAnalogBinding> Analogs,
    IReadOnlyList<PlcRegisterBinding> Registers)
{
    public bool IsEmpty => Bits.Count == 0 && Analogs.Count == 0 && Registers.Count == 0;
}

/// <summary>
/// 바이트 단위 메모리를 가진 PLC와의 주기 통신 뼈대 (지멘스 S7, LS XGT가 같이 쓴다).
/// - 전용 스레드가 연결을 유지하며 입력을 읽고 출력을 쓴다. 제어 스캔은 스냅샷만 주고받고 네트워크를 기다리지 않는다.
/// - 목표 위치·속도·아날로그를 먼저, 이동 시작 같은 비트를 나중에 쓴다. 둘은 한 번의 락으로 함께 떠서 서로 어긋나지 않는다.
/// - 한 번이라도 실패하면 연결을 닫고 다시 연결하며, 다시 연결되면 모든 출력을 새로 쓴다.
/// </summary>
public abstract class PolledPlcIoClient : IDisposable
{
    /// <summary>값이 그대로여도 이 간격으로 출력 전체를 다시 쓴다 (PLC 쪽에서 값이 지워진 경우 복구).</summary>
    private static readonly TimeSpan FullRefresh = TimeSpan.FromSeconds(1);

    /// <summary>이 바이트 수 이하로 떨어진 읽기 구간은 한 번에 읽는다.</summary>
    private const int ReadGapBytes = 16;

    private readonly string _host;
    private readonly int _port;
    private readonly int _pollMs;
    private readonly int _ioTimeoutMs;
    private readonly PlcBitBinding[] _bitInputs;
    private readonly PlcAnalogBinding[] _analogInputs, _analogOutputs;
    private readonly PlcRegisterBinding[] _regReads, _regWrites;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _regValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _desiredRegs = new(StringComparer.Ordinal);
    private readonly Dictionary<int, double> _aiValues = [];
    private readonly Dictionary<int, double> _desiredAo = [];
    private DigitalBankSnapshot _inputBanks = DigitalBankSnapshot.Empty;
    private DigitalBankSnapshot _desiredDo = DigitalBankSnapshot.Empty;
    private long _lastGoodTimestamp;
    private long _desiredVersion, _sentVersion;

    // 통신 스레드만 쓴다
    private readonly Dictionary<PlcAddress, int> _lastWrittenWords = [];
    private readonly Dictionary<PlcAddress, bool> _lastWrittenBits = [];
    private long _lastFullWriteTs;
    private Thread? _thread;
    private readonly CancellationTokenSource _cts = new();
    private TcpClient? _client;
    private NetworkStream? _stream;

    protected PlcBitBinding[] BitOutputs { get; }

    public long TxFrames { get; private set; }
    public long RxFrames { get; private set; }
    public long Errors { get; private set; }
    public string Status { get; private set; } = "Connecting";
    public string LastError { get; private set; } = "";
    public string LastFrameHex { get; private set; } = "";
    public DigitalBankSnapshot BoundInputs { get; }
    public IReadOnlyList<int> BoundAnalogInputs { get; }

    protected PolledPlcIoClient(string host, int port, PlcIoMap map, int pollMs, int ioTimeoutMs)
    {
        _host = host;
        _port = port;
        _pollMs = Math.Clamp(pollMs, 5, 1000);
        _ioTimeoutMs = Math.Clamp(ioTimeoutMs, 50, 5000);
        _bitInputs = map.Bits.Where(b => b.IsInput).ToArray();
        BitOutputs = map.Bits.Where(b => !b.IsInput).ToArray();
        _analogInputs = map.Analogs.Where(a => a.IsInput).ToArray();
        _analogOutputs = map.Analogs.Where(a => !a.IsInput).ToArray();
        _regReads = map.Registers.Where(r => !r.IsWrite).ToArray();
        _regWrites = map.Registers.Where(r => r.IsWrite).ToArray();
        var bound = DigitalBankSnapshot.Empty;
        foreach (var b in _bitInputs) bound = bound.WithBit(b.Channel, true);
        BoundInputs = bound;
        BoundAnalogInputs = _analogInputs.Select(a => a.Channel).ToList();
    }

    /// <summary>파생 클래스의 필드가 모두 준비된 뒤 통신 스레드를 시작한다.</summary>
    protected void StartPolling()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = $"{GetType().Name} {_host}:{_port}" };
        _thread.Start();
    }

    // ---- 기종마다 다른 부분 ------------------------------------------------------------

    /// <summary>연결 직후의 세션 협상. 필요 없으면 비워 둔다.</summary>
    protected virtual void Handshake() { }
    protected abstract int MaxReadBytes { get; }
    protected abstract byte[] ReadBytes(string area, int start, int count);
    protected abstract void WriteBytes(string area, int start, ReadOnlySpan<byte> data);
    /// <summary>바뀐 출력 비트만(<paramref name="changed"/>) 또는 필요하면 묶음 전체를 쓴다.</summary>
    protected abstract void WriteBits(IReadOnlyList<PlcBitBinding> changed, DigitalBankSnapshot desired);
    protected abstract bool BigEndian { get; }

    // ---- 제어 스캔 쪽 (네트워크를 기다리지 않는다) ------------------------------------------

    public void SetDesiredOutputs(DigitalBankSnapshot doBanks, IReadOnlyDictionary<int, double>? analogOutputs)
    {
        lock (_sync)
        {
            _desiredDo = doBanks;
            if (analogOutputs is not null)
            {
                foreach (var (ch, v) in analogOutputs) _desiredAo[ch] = v;
            }
            _desiredVersion++;
        }
    }

    public bool OutputsSent
    {
        get
        {
            if (BitOutputs.Length == 0 && _analogOutputs.Length == 0) return true;
            lock (_sync) return _sentVersion == _desiredVersion;
        }
    }

    public bool TryGetInputs(out DigitalBankSnapshot banks, out Dictionary<int, double> aiValues, out TimeSpan age)
    {
        lock (_sync)
        {
            banks = _inputBanks;
            aiValues = new Dictionary<int, double>(_aiValues);
            age = _lastGoodTimestamp == 0 ? TimeSpan.MaxValue : Stopwatch.GetElapsedTime(_lastGoodTimestamp);
            return _lastGoodTimestamp != 0;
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

    // ---- 통신 스레드 ------------------------------------------------------------------

    private void Run()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                EnsureConnected();
                ReadAll(out var banks, out var ai, out var regs);

                DigitalBankSnapshot desiredDo;
                Dictionary<string, int> desiredRegs;
                Dictionary<int, double> desiredAo;
                long version;
                lock (_sync)
                {
                    desiredDo = _desiredDo;
                    desiredRegs = new Dictionary<string, int>(_desiredRegs, StringComparer.Ordinal);
                    desiredAo = new Dictionary<int, double>(_desiredAo);
                    version = _desiredVersion;
                }
                WriteAll(desiredDo, desiredRegs, desiredAo);

                lock (_sync)
                {
                    _inputBanks = banks;
                    _aiValues.Clear();
                    foreach (var (ch, v) in ai) _aiValues[ch] = v;
                    foreach (var (k, v) in regs) _regValues[k] = v;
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
            throw new TimeoutException($"{_host}:{_port} 연결 시간 초과");
        }
        _client = client;
        _stream = client.GetStream();
        Handshake();
    }

    private void CloseConnection()
    {
        try { _stream?.Dispose(); } catch { /* 이미 닫힘 */ }
        try { _client?.Dispose(); } catch { /* 이미 닫힘 */ }
        _stream = null;
        _client = null;
        _lastWrittenWords.Clear();
        _lastWrittenBits.Clear();
        _lastFullWriteTs = 0;
    }

    private void ReadAll(out DigitalBankSnapshot banks, out Dictionary<int, double> ai, out Dictionary<string, int> regs)
    {
        banks = DigitalBankSnapshot.Empty;
        ai = [];
        regs = new Dictionary<string, int>(StringComparer.Ordinal);

        var wanted = _bitInputs.Select(b => (b.Address.Area, b.Address.Byte, Length: 1))
            .Concat(_analogInputs.Select(a => (a.Address.Area, a.Address.Byte, Length: 2)))
            .Concat(_regReads.Select(r => (r.Address.Area, r.Address.Byte, Length: 4)));
        var memory = new List<(string Area, int Start, byte[] Data)>();
        foreach (var (area, start, count) in MergeRanges(wanted, MaxReadBytes, ReadGapBytes))
        {
            memory.Add((area, start, ReadBytes(area, start, count)));
        }

        ReadOnlySpan<byte> At(PlcAddress a, int length)
        {
            foreach (var (area, start, data) in memory)
            {
                if (area == a.Area && a.Byte >= start && a.Byte + length <= start + data.Length) return data.AsSpan(a.Byte - start, length);
            }
            throw new InvalidDataException($"{a} 값을 읽지 못했습니다.");
        }

        foreach (var b in _bitInputs)
        {
            if ((At(b.Address, 1)[0] & (1 << b.Address.Bit)) != 0) banks = banks.WithBit(b.Channel, true);
        }
        foreach (var a in _analogInputs)
        {
            var raw = (short)ToWord(At(a.Address, 2));
            ai[a.Channel] = raw / ScaleOf(a.Scale) + a.Offset;
        }
        foreach (var r in _regReads)
        {
            var span = At(r.Address, 4);
            regs[r.Key] = ModbusTcpIoClient.Combine(ToWord(span), ToWord(span[2..]), r.LowWordFirst);
        }
    }

    private void WriteAll(DigitalBankSnapshot desiredDo, Dictionary<string, int> desiredRegs, Dictionary<int, double> desiredAo)
    {
        if (_lastFullWriteTs == 0 || Stopwatch.GetElapsedTime(_lastFullWriteTs) >= FullRefresh)
        {
            _lastWrittenWords.Clear();
            _lastWrittenBits.Clear();
            _lastFullWriteTs = Stopwatch.GetTimestamp();
        }

        Span<byte> buffer = stackalloc byte[4];
        foreach (var r in _regWrites)
        {
            if (!desiredRegs.TryGetValue(r.Key, out var v)) continue;
            if (_lastWrittenWords.TryGetValue(r.Address, out var prev) && prev == v) continue;
            var (w0, w1) = ModbusTcpIoClient.Split(v, r.LowWordFirst);
            FromWord(buffer, w0);
            FromWord(buffer[2..], w1);
            WriteBytes(r.Address.Area, r.Address.Byte, buffer);
            _lastWrittenWords[r.Address] = v;
        }
        foreach (var ao in _analogOutputs)
        {
            if (!desiredAo.TryGetValue(ao.Channel, out var value)) continue;
            var raw = (short)Math.Clamp(Math.Round((value - ao.Offset) * ScaleOf(ao.Scale)), short.MinValue, short.MaxValue);
            if (_lastWrittenWords.TryGetValue(ao.Address, out var prev) && prev == raw) continue;
            FromWord(buffer, (ushort)raw);
            WriteBytes(ao.Address.Area, ao.Address.Byte, buffer[..2]);
            _lastWrittenWords[ao.Address] = raw;
        }

        var changed = BitOutputs.Where(b => !_lastWrittenBits.TryGetValue(b.Address, out var last) || last != desiredDo.GetBit(b.Channel)).ToList();
        if (changed.Count == 0) return;
        WriteBits(changed, desiredDo);
        foreach (var b in changed) _lastWrittenBits[b.Address] = desiredDo.GetBit(b.Channel);
    }

    private static double ScaleOf(double scale) => Math.Abs(scale) > 1e-12 ? scale : 1.0;
    private ushort ToWord(ReadOnlySpan<byte> b) => BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(b) : BinaryPrimitives.ReadUInt16LittleEndian(b);
    private void FromWord(Span<byte> b, ushort w)
    {
        if (BigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, w);
        else BinaryPrimitives.WriteUInt16LittleEndian(b, w);
    }

    /// <summary>필요한 구간들을 영역별로 정렬해 가까운 것끼리 합친다. 한 구간은 maxBytes를 넘지 않고, 한 값이 두 구간으로 쪼개지지도 않는다.</summary>
    public static IReadOnlyList<(string Area, int Start, int Count)> MergeRanges(
        IEnumerable<(string Area, int Byte, int Length)> wanted, int maxBytes, int gapBytes)
    {
        var result = new List<(string, int, int)>();
        foreach (var group in wanted.GroupBy(w => w.Area))
        {
            var start = -1;
            var end = -1;
            foreach (var (_, at, length) in group.OrderBy(w => w.Byte).ThenBy(w => w.Length))
            {
                if (start >= 0 && at <= end + gapBytes && Math.Max(end, at + length) - start <= maxBytes)
                {
                    end = Math.Max(end, at + length);
                    continue;
                }
                if (start >= 0) result.Add((group.Key, start, end - start));
                start = at;
                end = at + length;
            }
            if (start >= 0) result.Add((group.Key, start, end - start));
        }
        return result;
    }

    protected void Send(byte[] frame)
    {
        var stream = _stream ?? throw new IOException("연결되지 않았습니다.");
        stream.Write(frame);
        TxFrames++;
        LastFrameHex = Convert.ToHexString(frame.AsSpan(0, Math.Min(frame.Length, 64)));
    }

    protected byte[] ReadExactly(int count)
    {
        var stream = _stream ?? throw new IOException("연결되지 않았습니다.");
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

    protected void CountReceived() => RxFrames++;

    public void Dispose()
    {
        _cts.Cancel();
        _thread?.Join(2000);
        CloseConnection();
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>"host", "host:port", "host:port/a/b" → (host, port, 뒤에 붙은 숫자들).</summary>
    public static (string Host, int Port, int[] Extra) ParseEndpoint(string? endpoint, int defaultPort)
    {
        var parts = (endpoint ?? "").Trim().Split('/');
        var host = parts[0];
        var port = defaultPort;
        var colon = host.LastIndexOf(':');
        if (colon > 0)
        {
            if (int.TryParse(host[(colon + 1)..], out var p)) port = p;
            host = host[..colon];
        }
        return (host, port, parts.Skip(1).Select(x => int.TryParse(x, out var n) ? n : -1).ToArray());
    }
}

/// <summary>
/// <see cref="PolledPlcIoClient"/>를 쓰는 드라이버의 공통 부분: 프로젝트 I/O·축 레지스터를 주소로 풀고, 실장비 입출력을 넘겨 준다.
/// 가상(루프백) 모드의 모의 통신은 파생 클래스가 그대로 맡는다.
/// </summary>
public abstract class PolledPlcFieldDriver(FieldDriverSpec spec) : IFieldDriverPlugin, IRealIoDriver, IRealRegisterAccess
{
    protected delegate bool AddressParser(string? text, out PlcAddress address);

    private PolledPlcIoClient? _io;

    public FieldDriverSpec Spec { get; } = spec;
    public string DriverId => Spec.Id;

    protected long LoopbackTx, LoopbackRx, LoopbackErrors;
    protected string LoopbackHex = "", Activity = "Initialized";

    protected abstract string ProtocolName { get; }
    protected abstract string BitExample { get; }
    protected abstract string WordExample { get; }
    protected abstract string DoubleWordExample { get; }
    protected abstract AddressParser ParseBit { get; }
    protected abstract AddressParser ParseWord { get; }
    protected abstract AddressParser ParseDoubleWord { get; }
    protected abstract PolledPlcIoClient CreateClient(PlcIoMap map);
    protected abstract void LoopbackCycle(Core.Safety.EquipmentRuntimeContext ctx);

    /// <summary>32비트 값의 워드 순서. 기종의 기본 정수형(DINT)과 같게 둔다.</summary>
    protected abstract bool LowWordFirst(AxisMotionSpec motion);

    /// <summary>기종 고유의 주소 배치 확인. 하나라도 있으면 통신을 시작하지 않는다.</summary>
    protected virtual IEnumerable<string> CheckMap(PlcIoMap map) => [];

    public void SyncCycle(Core.Safety.EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;
        if (Spec.UseLoopbackSimulation)
        {
            LoopbackCycle(ctx);
            return;
        }
        Activity = _io switch
        {
            null => "실장비 모드가 아니거나 이 드라이버에 매핑된 I/O가 없습니다.",
            { Status: "Connected" } => $"{ProtocolName} 입력 {_io.BoundInputs.PopCount()}점 · AI {_io.BoundAnalogInputs.Count}점 통신 정상",
            { LastError.Length: > 0 } => $"통신 끊김: {_io.LastError}",
            _ => "연결 중"
        };
    }

    public IReadOnlyList<string> ConfigureRealIo(EquipmentProject project)
    {
        StopRealIo();
        var problems = new List<string>();
        if (!Spec.Enabled || Spec.UseLoopbackSimulation) return problems;

        var bits = new List<PlcBitBinding>();
        var analogs = new List<PlcAnalogBinding>();
        var registers = new List<PlcRegisterBinding>();
        bool Mine(string? driverId) => string.Equals(driverId, Spec.Id, StringComparison.OrdinalIgnoreCase);

        foreach (var p in project.IoPoints.Where(p => Mine(p.DriverId)))
        {
            var digital = p.Direction is "DI" or "DO";
            var input = p.Direction is "DI" or "AI";
            if (!(digital ? ParseBit : ParseWord)(p.Address, out var address))
            {
                problems.Add($"{p.Id}: {ProtocolName} 주소 '{p.Address}'를 읽을 수 없습니다 (예: {(digital ? BitExample : WordExample)}).");
                continue;
            }
            if (!input && !address.IsWritable)
            {
                problems.Add($"{p.Id}: 출력을 읽기 전용 영역 '{p.Address}'에 쓸 수 없습니다.");
                continue;
            }
            if (digital) bits.Add(new PlcBitBinding(p.Channel, input, address));
            else analogs.Add(new PlcAnalogBinding(p.Channel, input, address, p.Scale, p.Offset));
        }

        foreach (var ax in project.Axes.Where(a => a.Motion is not null && Mine(a.Motion.DriverId)))
        {
            var m = ax.Motion!;
            void Add(string key, string? text, bool write, string label)
            {
                if (ParseDoubleWord(text, out var address) && (!write || address.IsWritable))
                    registers.Add(new PlcRegisterBinding($"axis:{ax.Id}:{key}", address, write, LowWordFirst(m)));
                else problems.Add($"{ax.Id}: {label} 레지스터 '{text}'가 올바르지 않습니다 (예: {DoubleWordExample}).");
            }
            Add("target", m.TargetPosRegister, true, "목표 위치");
            if (!string.IsNullOrWhiteSpace(m.TargetVelRegister)) Add("vel", m.TargetVelRegister, true, "목표 속도");
            Add("actual", m.ActualPosRegister, false, "현재 위치");
        }

        var map = new PlcIoMap(bits, analogs, registers);
        var conflicts = CheckMap(map).ToList();
        problems.AddRange(conflicts);
        // 배치가 잘못되면 PLC 메모리를 망가뜨릴 수 있으므로 통신을 아예 시작하지 않는다
        if (!map.IsEmpty && conflicts.Count == 0) _io = CreateClient(map);
        return problems;
    }

    public void StopRealIo()
    {
        _io?.Dispose();
        _io = null;
    }

    public RealIoInputs ReadInputs()
    {
        if (_io is null) return new RealIoInputs(false, DigitalBankSnapshot.Empty, DigitalBankSnapshot.Empty, TimeSpan.MaxValue, "매핑 없음");
        var ok = _io.TryGetInputs(out var banks, out var ai, out var age);
        return new RealIoInputs(ok, banks, _io.BoundInputs, age,
            ok ? "" : _io.LastError.Length > 0 ? _io.LastError : "아직 한 번도 응답이 없습니다", ai, _io.BoundAnalogInputs);
    }

    public void PublishOutputs(DigitalBankSnapshot doBanks, IReadOnlyDictionary<int, double>? analogOutputs = null) => _io?.SetDesiredOutputs(doBanks, analogOutputs);
    public bool OutputsSent => _io?.OutputsSent ?? true;

    public bool TryGetRegister(string key, out int value)
    {
        value = 0;
        return _io is not null && _io.TryGetRegister(key, out value);
    }

    public void SetRegister(string key, int value) => _io?.SetRegister(key, value);

    public DriverTelemetrySnapshot GetSnapshot() => new(
        Spec.Id, Spec.Name, Spec.Protocol, Spec.Endpoint, Spec.Enabled, Spec.UseLoopbackSimulation,
        !Spec.Enabled ? "Disabled" : Spec.UseLoopbackSimulation ? "LoopbackActive" : _io?.Status ?? "NotMapped",
        _io?.TxFrames ?? LoopbackTx, _io?.RxFrames ?? LoopbackRx, _io?.Errors ?? LoopbackErrors,
        _io?.LastFrameHex ?? LoopbackHex, Activity);

    public void Dispose()
    {
        StopRealIo();
        GC.SuppressFinalize(this);
    }
}
