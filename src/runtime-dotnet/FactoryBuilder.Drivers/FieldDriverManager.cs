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
    private readonly Lock _sync = new();

    public FieldDriverManager(IEnumerable<FieldDriverSpec> specs)
    {
        Rebuild(specs);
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

            foreach (var spec in specs)
            {
                IFieldDriverPlugin plugin = spec.Protocol switch
                {
                    "ModbusTcp" => new ModbusTcpFieldDriver(spec),
                    "MelsecMc3E" => new MelsecMc3EFieldDriver(spec),
                    "SiemensS7" => new SiemensS7FieldDriver(spec),
                    "LsXgtFenet" => new LsXgtFenetFieldDriver(spec),
                    "OpcUa" => new OpcUaFieldDriver(spec),
                    "AjinAxl" => new AjinextekAxlFieldDriver(spec),
                    "MotionBoardSdk" => new AjinextekAxlFieldDriver(spec),
                    "AcsMotion" => new AcsMotionFieldDriver(spec),
                    "EtherCatMaster" => new EtherCatMasterFieldDriver(spec),
                    "SecsGemHsms" => new SecsGemHsmsFieldDriver(spec),
                    _ => new ModbusTcpFieldDriver(spec)
                };

                if (plugin is SecsGemHsmsFieldDriver gem)
                {
                    _secsGemDriver = gem;
                }
                if (plugin is OpcUaFieldDriver opc)
                {
                    _opcUaDriver = opc;
                }
                if (plugin is EtherCatMasterFieldDriver ec)
                {
                    _etherCatDriver = ec;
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

    public void NotifyAlarmRaised(ActiveAlarmEntry alarm)
    {
        lock (_sync)
        {
            _secsGemDriver?.PublishAlarmReport(alarm.Code, setAlarm: true, alarm.Message);
        }
    }

    public bool TriggerManualGemMessage(string kind, string recipeId, string packMlState, int prodCount)
    {
        lock (_sync)
        {
            if (_secsGemDriver is null) return false;
            return _secsGemDriver.TriggerManualExchange(kind, recipeId, packMlState, prodCount);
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

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var (drv, _) in _entries) drv.Dispose();
            _entries.Clear();
        }
    }
}
