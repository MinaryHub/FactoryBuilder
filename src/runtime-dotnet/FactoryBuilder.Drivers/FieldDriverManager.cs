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
