using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;
using FactoryBuilder.Drivers.HardwareSdk;
using FactoryBuilder.Drivers.Protocols;

namespace FactoryBuilder.Drivers;

public sealed record DriverTelemetrySnapshot(
    string Id,
    string Name,
    string Protocol,
    string Endpoint,
    bool Enabled,
    bool UseLoopbackSimulation,
    string Status,
    long TxFrames,
    long RxFrames,
    long ErrorCount,
    string LastFrameHex,
    string LastActivity);

public sealed record SecsGemTraceEntry(
    DateTime TimestampUtc,
    string Direction,
    string StreamFunction,
    string Title,
    string SmlText,
    string HsmsHex);

public interface IFieldDriverPlugin : IDisposable
{
    FieldDriverSpec Spec { get; }
    DriverTelemetrySnapshot GetSnapshot();
    void SyncCycle(EquipmentRuntimeContext ctx);
}

/// <summary>실장비 입력 스냅샷: 유효 여부, 256비트 입력 뱅크, 담당 채널 뱅크, 아날로그 입력, 마지막 성공 이후 시간.</summary>
public readonly record struct RealIoInputs(
    bool Valid,
    Core.Hal.DigitalBankSnapshot InputBanks,
    Core.Hal.DigitalBankSnapshot BoundBanks,
    TimeSpan Age,
    string Error,
    IReadOnlyDictionary<int, double>? AnalogInputs = null,
    IReadOnlyList<int>? BoundAnalogInputs = null);

/// <summary>
/// 실장비 모드에서 프로세스 이미지와 실제 입출력(최대 256 DI/DO + 32 AI/AO)을 주고받는 드라이버.
/// 통신은 드라이버 자체 스레드에서 하고, 제어 스캔은 스냅샷 교환만 한다.
/// </summary>
public interface IRealIoDriver
{
    string DriverId { get; }
    /// <summary>프로젝트 I/O 중 이 드라이버에 매핑된 점으로 통신을 시작한다. 주소 문제를 돌려준다.</summary>
    IReadOnlyList<string> ConfigureRealIo(EquipmentProject project);
    void StopRealIo();
    RealIoInputs ReadInputs();
    void PublishOutputs(Core.Hal.DigitalBankSnapshot doBanks, IReadOnlyDictionary<int, double>? analogOutputs = null);
    /// <summary>마지막으로 넘긴 출력이 장비에 써졌으면 true (통신이 꺼져 있거나 담당 출력이 없어도 true).</summary>
    bool OutputsSent { get; }
}

public sealed class FieldDriverManager : IDisposable
{
    private readonly List<(IFieldDriverPlugin Driver, double ElapsedMs)> _entries = [];
    private SecsGemHsmsFieldDriver? _secsGemDriver;
    private OpcUaFieldDriver? _opcUaDriver;
    private EtherCatMasterFieldDriver? _etherCatDriver;
    private CCLinkIeFieldDriver? _ccLinkDriver;
    private DeviceNetFieldDriver? _deviceNetDriver;
    private ProfinetIoFieldDriver? _profinetDriver;
    private FanucFocasFieldDriver? _focasDriver;
    private readonly Lock _sync = new();

    public FieldDriverManager(IEnumerable<FieldDriverSpec> specs)
    {
        Rebuild(specs);
    }

    public static string NormalizeProtocolKey(string? rawProtocol)
    {
        var key = (rawProtocol ?? "").Trim().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        return key switch
        {
            "modbustcp" or "modbus" => "ModbusTcp",
            "melsecmc3e" or "melsec" or "mc3e" => "MelsecMc3E",
            "siemenss7" or "s7" => "SiemensS7",
            "lsxgtfenet" or "xgt" or "lsxgt" => "LsXgtFenet",
            "opcua" => "OpcUa",
            "ajinaxl" or "motionboardsdk" => "AjinAxl",
            "acsmotion" or "acs" => "AcsMotion",
            "ethercatmaster" or "ethercat" => "EtherCatMaster",
            "secsgemhsms" or "secsgem" or "hsms" => "SecsGemHsms",
            "cclinkie" or "cclink" or "cclinkiefieldbasic" => "CCLinkIe",
            "devicenet" or "declvicenet" or "odvadevicenet" => "DeviceNet",
            "profinetio" or "profinet" or "propfinet" or "pniort" => "ProfinetIo",
            "fanucfocas" or "focas" or "focas2" => "FanucFocas",
            _ => rawProtocol ?? "ModbusTcp"
        };
    }

    public void Rebuild(IEnumerable<FieldDriverSpec> specs)
    {
        lock (_sync)
        {
            foreach (var (drv, _) in _entries) drv.Dispose();
            _entries.Clear();
            _secsGemDriver = null;
            _opcUaDriver = null;
            _etherCatDriver = null;
            _ccLinkDriver = null;
            _deviceNetDriver = null;
            _profinetDriver = null;
            _focasDriver = null;

            foreach (var spec in specs)
            {
                var canonical = NormalizeProtocolKey(spec.Protocol);
                IFieldDriverPlugin plugin = canonical switch
                {
                    "ModbusTcp" => new ModbusTcpFieldDriver(spec),
                    "MelsecMc3E" => new MelsecMc3EFieldDriver(spec),
                    "SiemensS7" => new SiemensS7FieldDriver(spec),
                    "LsXgtFenet" => new LsXgtFenetFieldDriver(spec),
                    "OpcUa" => new OpcUaFieldDriver(spec),
                    "AjinAxl" => new AjinextekAxlFieldDriver(spec),
                    "AcsMotion" => new AcsMotionFieldDriver(spec),
                    "EtherCatMaster" => new EtherCatMasterFieldDriver(spec),
                    "SecsGemHsms" => new SecsGemHsmsFieldDriver(spec),
                    "CCLinkIe" => new CCLinkIeFieldDriver(spec),
                    "DeviceNet" => new DeviceNetFieldDriver(spec),
                    "ProfinetIo" => new ProfinetIoFieldDriver(spec),
                    "FanucFocas" => new FanucFocasFieldDriver(spec),
                    _ => new ModbusTcpFieldDriver(spec)
                };

                switch (plugin)
                {
                    case SecsGemHsmsFieldDriver gem: _secsGemDriver = gem; break;
                    case OpcUaFieldDriver opc: _opcUaDriver = opc; break;
                    case EtherCatMasterFieldDriver ec: _etherCatDriver = ec; break;
                    case CCLinkIeFieldDriver cc: _ccLinkDriver = cc; break;
                    case DeviceNetFieldDriver dn: _deviceNetDriver = dn; break;
                    case ProfinetIoFieldDriver pn: _profinetDriver = pn; break;
                    case FanucFocasFieldDriver fc: _focasDriver = fc; break;
                }
                _entries.Add((plugin, 0.0));
            }
        }
    }

    /// <summary>실장비 모드면 매핑된 드라이버의 통신을 시작하고, 아니면 멈춘다. 설정 문제 목록을 돌려준다.</summary>
    public IReadOnlyList<string> ConfigureRealIo(EquipmentProject project, bool realMode)
    {
        lock (_sync)
        {
            var problems = new List<string>();
            foreach (var (drv, _) in _entries)
            {
                if (drv is not IRealIoDriver io) continue;
                if (realMode) problems.AddRange(io.ConfigureRealIo(project));
                else io.StopRealIo();
            }
            return problems;
        }
    }

    /// <summary>motion 설정이 있는 축마다 PLC 위치결정 축을 만든다 (실장비 모드 전용). 설정 문제는 problems에 쌓는다.</summary>
    public IReadOnlyList<PlcPositioningAxis> BuildPlcAxes(EquipmentProject project, Core.Hal.IProcessImageBus bus, List<string> problems)
    {
        var result = new List<PlcPositioningAxis>();
        var io = project.IoPoints.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        lock (_sync)
        {
            foreach (var ax in project.Axes.Where(a => a.Motion is not null))
            {
                var m = ax.Motion!;
                var drv = _entries.Select(e => e.Driver).FirstOrDefault(d => string.Equals(d.Spec.Id, m.DriverId, StringComparison.OrdinalIgnoreCase));
                if (drv is not IRealRegisterAccess regs)
                {
                    problems.Add($"{ax.Id}: 위치결정 드라이버 '{m.DriverId}'가 없거나 레지스터를 지원하지 않습니다 (지원: Modbus TCP, MELSEC MC 3E, Siemens S7, LS XGT FEnet).");
                    continue;
                }
                int? Ch(string? id, string dir, string label, bool required)
                {
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        if (required) problems.Add($"{ax.Id}: '{label}' 신호가 지정되지 않았습니다.");
                        return null;
                    }
                    if (!io.TryGetValue(id, out var p) || p.Direction != dir)
                    {
                        problems.Add($"{ax.Id}: '{label}' 신호 '{id}'가 {dir} I/O에 없습니다.");
                        return null;
                    }
                    return p.Channel;
                }
                var hs = Ch(m.HomeStartDo, "DO", "원점 시작", true);
                var hd = Ch(m.HomeDoneDi, "DI", "원점 완료", true);
                var ms = Ch(m.MoveStartDo, "DO", "이동 시작", true);
                var bz = Ch(m.BusyDi, "DI", "이동 중", true);
                var al = Ch(m.AlarmDi, "DI", "축 알람", false);
                var st = Ch(m.StopDo, "DO", "축 정지", false);
                if (hs is null || hd is null || ms is null || bz is null) continue;
                result.Add(new PlcPositioningAxis(ax, bus, regs, hs.Value, hd.Value, ms.Value, bz.Value, al, st));
            }
        }
        return result;
    }

    /// <summary>
    /// 실제 입력(최대 256 DI + 32 AI)을 프로세스 이미지에 반영한다. 통신이 끊겼거나 응답이 오래되면
    /// 그 드라이버가 담당하는 입력을 모두 OFF / 0.0으로 두고(끊김 = 안전 쪽) 문제를 돌려준다.
    /// </summary>
    public IReadOnlyList<string> ApplyRealInputs(Core.Hal.IProcessImageBus bus, TimeSpan staleAfter)
    {
        var faults = new List<string>();
        lock (_sync)
        {
            foreach (var (drv, _) in _entries)
            {
                if (drv is not IRealIoDriver io) continue;
                var snap = io.ReadInputs();
                var hasAnalog = snap.BoundAnalogInputs is { Count: > 0 };
                if (!snap.BoundBanks.IsAnySet && !hasAnalog) continue;
                var healthy = snap.Valid && snap.Age <= staleAfter;
                if (!healthy)
                {
                    faults.Add(snap.Valid
                        ? $"{io.DriverId}: 입력 응답이 {snap.Age.TotalMilliseconds:F0}ms 동안 없습니다"
                        : $"{io.DriverId}: {snap.Error}");
                }
                if (snap.BoundBanks.IsAnySet)
                {
                    for (var ch = 0; ch < Core.Hal.IProcessImageBus.MaxDigitalChannels; ch++)
                    {
                        if (!snap.BoundBanks.GetBit(ch)) continue;
                        bus.WriteDi(ch, healthy && snap.InputBanks.GetBit(ch));
                    }
                }
                if (hasAnalog)
                {
                    foreach (var ch in snap.BoundAnalogInputs!)
                    {
                        var val = healthy && snap.AnalogInputs is not null && snap.AnalogInputs.TryGetValue(ch, out var v) ? v : 0.0;
                        bus.WriteAi(ch, val);
                    }
                }
            }
        }
        return faults;
    }

    /// <summary>프로세스 이미지의 출력(256 DO + 32 AO)을 실장비 드라이버에 넘긴다. 스캔 끝에 한 번 부른다.</summary>
    /// <param name="overlay">비상정지 중에도 내보내야 하는 비구동 출력(생존 신호·적색등·부저). 프로세스 이미지 값보다 우선한다.</param>
    public void PublishRealOutputs(Core.Hal.IProcessImageBus bus, IReadOnlyList<int>? aoChannels = null, IReadOnlyList<(int Channel, bool Value)>? overlay = null)
    {
        var banks = bus.ReadDoBanks();
        if (overlay is not null)
        {
            foreach (var (channel, value) in overlay) banks = banks.WithBit(channel, value);
        }
        Dictionary<int, double>? aoValues = null;
        if (aoChannels is { Count: > 0 })
        {
            aoValues = new Dictionary<int, double>(aoChannels.Count);
            foreach (var ch in aoChannels) aoValues[ch] = bus.ReadAo(ch);
        }
        lock (_sync)
        {
            foreach (var (drv, _) in _entries)
            {
                if (drv is IRealIoDriver io) io.PublishOutputs(banks, aoValues);
            }
        }
    }

    /// <summary>마지막으로 넘긴 출력이 실제로 전송될 때까지 기다린다 (프로그램 종료 전). 시간을 넘기면 false.</summary>
    public bool WaitForOutputsSent(TimeSpan timeout)
    {
        List<IRealIoDriver> drivers;
        lock (_sync) drivers = _entries.Select(e => e.Driver).OfType<IRealIoDriver>().ToList();
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (drivers.Any(d => !d.OutputsSent))
        {
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(10);
        }
        return true;
    }

    public void StepDrivers(EquipmentRuntimeContext ctx, double dtMs)
    {
        lock (_sync)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var (drv, elapsed) = _entries[i];
                if (!drv.Spec.Enabled) continue;

                elapsed += dtMs;
                if (elapsed >= Math.Max(drv.Spec.PollIntervalMs, 10))
                {
                    elapsed = 0;
                    drv.SyncCycle(ctx);
                }
                _entries[i] = (drv, elapsed);
            }
        }
    }

    public void NotifyPackMlStateChanged(string prevState, string newState, string recipeId, int prodCount)
    {
        lock (_sync)
        {
            _secsGemDriver?.PublishEventReport(1001, $"PackML:{prevState}->{newState}", newState, recipeId, prodCount);
        }
    }

    public void NotifyLotCompleted(string recipeId, int prodCount)
    {
        lock (_sync)
        {
            _secsGemDriver?.PublishEventReport(2001, "LotCompleted", "COMPLETE", recipeId, prodCount);
        }
    }

    public void NotifySecsGemEvent(int ceid, string eventName, string packMlState, string recipeId, int prodCount)
    {
        lock (_sync)
        {
            _secsGemDriver?.PublishEventReport(ceid, eventName, packMlState, recipeId, prodCount);
        }
    }

    public void NotifyAlarmRaised(ActiveAlarmEntry alarm)
    {
        lock (_sync)
        {
            _secsGemDriver?.PublishAlarmReport(alarm.Code, setAlarm: true, alarm.Message);
        }
    }

    public bool TriggerManualGemMessage(string kind, string recipeId, string packMlState, int prodCount, IReadOnlyList<RecipeSpec>? allRecipes = null)
    {
        lock (_sync)
        {
            if (_secsGemDriver is null) return false;
            return _secsGemDriver.TriggerManualExchange(kind, recipeId, packMlState, prodCount, allRecipes);
        }
    }

    public GemControlState GetGemControlState()
    {
        lock (_sync)
        {
            return _secsGemDriver?.ControlState ?? GemControlState.EquipmentOffline;
        }
    }

    public bool SetGemControlState(GemControlState newState, string packMlState, string recipeId, int prodCount)
    {
        lock (_sync)
        {
            if (_secsGemDriver is null) return false;
            _secsGemDriver.SetControlState(newState, packMlState, recipeId, prodCount);
            return true;
        }
    }

    public SecsHostCommandResult DispatchHostRemoteCommand(
        string rcmd,
        IReadOnlyDictionary<string, string>? cpParams,
        Func<string, IReadOnlyDictionary<string, string>, (byte Hcack, string Detail)> executor)
    {
        lock (_sync)
        {
            if (_secsGemDriver is null)
            {
                return new SecsHostCommandResult(false, 0x02, "NO_SECSGEM_DRIVER", "EquipmentOffline", "SECS/GEM driver is not configured.");
            }
            return _secsGemDriver.HandleHostRemoteCommand(rcmd, cpParams, executor);
        }
    }

    public SecsRecipeTransferResult DispatchHostRecipeDownloadS7F3(
        string ppid,
        string? displayName,
        IReadOnlyDictionary<string, double> parameters,
        Func<RecipeSpec, (byte Ackc7, string Detail)> installer)
    {
        lock (_sync)
        {
            if (_secsGemDriver is null)
            {
                return new SecsRecipeTransferResult(false, 0x01, ppid, "SECS/GEM driver is not configured.");
            }
            return _secsGemDriver.HandleHostRecipeDownloadS7F3(ppid, displayName, parameters, installer);
        }
    }

    public SecsCarrierActionResult DispatchCarrierActionS3F17(
        string carrierAction,
        string carrierId,
        string lotId,
        IReadOnlyList<int> slotMap,
        Func<string, string, IReadOnlyList<int>, (bool Accepted, byte Caack, string Detail)> handler)
    {
        lock (_sync)
        {
            if (_secsGemDriver is null)
            {
                return new SecsCarrierActionResult(false, 0x02, carrierId, carrierAction, "SECS/GEM driver is not configured.");
            }
            return _secsGemDriver.HandleHostCarrierActionS3F17(carrierAction, carrierId, lotId, slotMap, handler);
        }
    }

    public IReadOnlyList<string> RequestRecipeDirectoryS7F19(IReadOnlyList<RecipeSpec> recipes)
    {
        lock (_sync)
        {
            return _secsGemDriver?.PublishRecipeDirectoryS7F19(recipes) ?? [];
        }
    }

    public IReadOnlyList<DriverTelemetrySnapshot> GetDriverSnapshots()
    {
        lock (_sync)
        {
            return _entries.Select(e => e.Driver.GetSnapshot()).ToList();
        }
    }

    public IReadOnlyList<SecsGemTraceEntry> GetSecsGemTraces()
    {
        lock (_sync)
        {
            return _secsGemDriver?.RecentTraces ?? [];
        }
    }

    public IReadOnlyList<OpcUaNodeValue> GetOpcUaNodes()
    {
        lock (_sync)
        {
            return _opcUaDriver?.GetAddressSpaceSnapshot() ?? [];
        }
    }

    public IReadOnlyList<HardwareSdkDiagnosticSnapshot> GetHardwareSdkDiagnostics()
    {
        lock (_sync)
        {
            var list = new List<HardwareSdkDiagnosticSnapshot>();
            foreach (var (drv, _) in _entries)
            {
                switch (drv)
                {
                    case AjinextekAxlFieldDriver axl:
                        list.Add(axl.GetSdkDiagnostics());
                        break;
                    case AcsMotionFieldDriver acs:
                        list.Add(acs.GetSdkDiagnostics());
                        break;
                    case EtherCatMasterFieldDriver ec:
                        list.Add(ec.GetSdkDiagnostics());
                        break;
                }
            }
            return list;
        }
    }

    public IReadOnlyList<EtherCatSlaveInfo> GetEtherCatSlaves()
    {
        lock (_sync)
        {
            return _etherCatDriver?.GetSlaveTopology() ?? [];
        }
    }

    public IReadOnlyList<CCLinkStationSnapshot> GetCCLinkStations()
    {
        lock (_sync)
        {
            return _ccLinkDriver?.GetStations() ?? [];
        }
    }

    public IReadOnlyList<DeviceNetNodeSnapshot> GetDeviceNetNodes()
    {
        lock (_sync)
        {
            return _deviceNetDriver?.GetNodes() ?? [];
        }
    }

    public IReadOnlyList<ProfinetSlotSnapshot> GetProfinetSlots()
    {
        lock (_sync)
        {
            return _profinetDriver?.GetSlots() ?? [];
        }
    }

    public FanucFocasTelemetrySnapshot? GetFanucFocasTelemetry()
    {
        lock (_sync)
        {
            return _focasDriver?.GetCncTelemetry();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var (drv, _) in _entries) drv.Dispose();
            _entries.Clear();
        }
    }
}
