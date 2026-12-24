using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.SimEngine;

public sealed class SimFaultState
{
    public bool EmoPressed { get; set; }
    public bool SafetyDoorOpen { get; set; }
    public bool StageClampSensorStuck { get; set; }
    public bool NozzleVacuumLeak { get; set; }
    public bool ForceVisionAlignNg { get; set; }
}

public sealed record CylinderTwinTelemetry(string Id, double StrokeRatio, bool IsFwdSensor, bool IsBwdSensor);
/// <param name="PressureMeasured">false면 압력 센서가 없어 PressureKpa는 뜻이 없다 (실장비에서 ON/OFF 센서만 있을 때).</param>
public sealed record VacuumTwinTelemetry(string Id, double PressureKpa, bool IsVacSensor, bool PressureMeasured = true);

public sealed class VirtualPlantSimulator
{
    private readonly EquipmentRuntimeContext _ctx;
    private readonly Dictionary<string, double> _cylStroke = new(StringComparer.OrdinalIgnoreCase); // 0.0 (Bwd) .. 1.0 (Fwd)
    private readonly Dictionary<string, double> _vacLevel = new(StringComparer.OrdinalIgnoreCase);  // 0.0 (Atm) .. 1.0 (-85kPa)

    public SimFaultState Faults { get; } = new();

    /// <param name="initializeOutputs">false면 출력(DO)은 건드리지 않는다 (핫리로드용).</param>
    public VirtualPlantSimulator(EquipmentRuntimeContext ctx, bool initializeOutputs = true)
    {
        _ctx = ctx;
        ResetPlantState(initializeOutputs);
    }

    public void ResetPlantState(bool initializeOutputs = true)
    {
        foreach (var dev in _ctx.Project.Devices)
        {
            if (dev.Kind == "DoubleActingCylinder") _cylStroke[dev.Id] = 0.0;
            else if (dev.Kind == "VacuumPad") _vacLevel[dev.Id] = 0.0;
        }
        _ctx.InitializeDefaultIo(initializeOutputs);
    }

    /// <summary>
    /// Advances virtual plant physics & sensor loopback by dtSeconds.
    /// Zero changes to control logic required (Pure Process Image SIL).
    /// </summary>
    public void StepPhysics(double dtSeconds)
    {
        if (dtSeconds <= 0) return;

        // 1. Master Safety Inputs & Fault Injections
        if (_ctx.IoBySymbol.TryGetValue("DI_EmoOk", out var emoIo))
        {
            _ctx.Bus.WriteDi(emoIo.Channel, !Faults.EmoPressed);
        }
        if (_ctx.IoBySymbol.TryGetValue("DI_SafetyDoorClosed", out var doorIo))
        {
            _ctx.Bus.WriteDi(doorIo.Channel, !Faults.SafetyDoorOpen);
        }

        // 2. Servo Axis Kinematic Integration
        foreach (var axisSpec in _ctx.Project.Axes)
        {
            var snap = _ctx.Bus.ReadAxis(axisSpec.AxisIndex);
            if (!snap.IsBusy || _ctx.Bus.IsEStopLatched)
            {
                continue;
            }

            var diff = snap.TargetPos - snap.ActualPos;
            var dist = Math.Abs(diff);
            var maxStep = Math.Max(snap.CmdVel, 10.0) * dtSeconds;

            if (dist <= Math.Max(maxStep, axisSpec.InPositionWindow))
            {
                var flags = (snap.StatusFlags | AxisStatusFlags.InPosition) & ~AxisStatusFlags.Busy;
                _ctx.Bus.WriteAxisFeedback(axisSpec.AxisIndex, snap.TargetPos, 0.0, flags);
            }
            else
            {
                var sign = Math.Sign(diff);
                var nextPos = snap.ActualPos + sign * maxStep;
                var flags = (snap.StatusFlags | AxisStatusFlags.Busy) & ~AxisStatusFlags.InPosition;
                _ctx.Bus.WriteAxisFeedback(axisSpec.AxisIndex, nextPos, sign * snap.CmdVel, flags);
            }
        }

        // 3. Double-Acting Cylinder Stroke & Reed Switch Simulation
        foreach (var dev in _ctx.Project.Devices.Where(d => d.Kind == "DoubleActingCylinder"))
        {
            var fwdDo = _ctx.IoBySymbol[dev.Bindings["fwdDo"]].Channel;
            var bwdDo = _ctx.IoBySymbol[dev.Bindings["bwdDo"]].Channel;
            var fwdDi = _ctx.IoBySymbol[dev.Bindings["fwdDi"]].Channel;
            var bwdDi = _ctx.IoBySymbol[dev.Bindings["bwdDi"]].Channel;

            var cmdFwd = _ctx.Bus.ReadDo(fwdDo);
            var cmdBwd = _ctx.Bus.ReadDo(bwdDo);
            var rate = dtSeconds / Math.Max(dev.Timing.SimResponseMs / 1000.0, 0.02);

            var stroke = _cylStroke.GetValueOrDefault(dev.Id, 0.0);
            if (Faults.StageClampSensorStuck && dev.Id.Contains("StageClamp", StringComparison.OrdinalIgnoreCase))
            {
                // Jammed mid-stroke: neither sensor turns ON!
                stroke = 0.5;
            }
            else if (cmdFwd && !cmdBwd)
            {
                stroke = Math.Min(1.0, stroke + rate);
            }
            else if (cmdBwd && !cmdFwd)
            {
                stroke = Math.Max(0.0, stroke - rate);
            }

            _cylStroke[dev.Id] = stroke;
            _ctx.Bus.WriteDi(fwdDi, stroke >= 0.98);
            _ctx.Bus.WriteDi(bwdDi, stroke <= 0.02);
        }

        // 4. Vacuum Pad Pressure & Suction Sensor Simulation
        foreach (var dev in _ctx.Project.Devices.Where(d => d.Kind == "VacuumPad"))
        {
            var sucDo = _ctx.IoBySymbol[dev.Bindings["suctionDo"]].Channel;
            var blowDo = _ctx.IoBySymbol[dev.Bindings["blowDo"]].Channel;
            var vacDi = _ctx.IoBySymbol[dev.Bindings["vacSensorDi"]].Channel;

            var cmdSuc = _ctx.Bus.ReadDo(sucDo);
            var cmdBlow = _ctx.Bus.ReadDo(blowDo);
            var rate = dtSeconds / Math.Max(dev.Timing.SimResponseMs / 1000.0, 0.02);

            var level = _vacLevel.GetValueOrDefault(dev.Id, 0.0);
            if (Faults.NozzleVacuumLeak)
            {
                level = Math.Max(0.0, level - rate * 2.0);
            }
            else if (cmdSuc && !cmdBlow)
            {
                level = Math.Min(1.0, level + rate);
            }
            else if (cmdBlow || !cmdSuc)
            {
                level = Math.Max(0.0, level - rate * 2.5);
            }

            _vacLevel[dev.Id] = level;
            _ctx.Bus.WriteDi(vacDi, level >= 0.90);
        }
    }

    public IReadOnlyList<CylinderTwinTelemetry> GetCylinderTelemetry() =>
        _ctx.Project.Devices
            .Where(d => d.Kind == "DoubleActingCylinder")
            .Select(d =>
            {
                var cyl = _ctx.Cylinders[d.Id];
                return new CylinderTwinTelemetry(d.Id, Math.Round(_cylStroke.GetValueOrDefault(d.Id), 3), cyl.IsFwd, cyl.IsBwd);
            })
            .ToList();

    public IReadOnlyList<VacuumTwinTelemetry> GetVacuumTelemetry() =>
        _ctx.Project.Devices
            .Where(d => d.Kind == "VacuumPad")
            .Select(d =>
            {
                var vac = _ctx.Vacuums[d.Id];
                var lvl = _vacLevel.GetValueOrDefault(d.Id);
                return new VacuumTwinTelemetry(d.Id, Math.Round(-85.0 * lvl, 1), vac.IsVacuumOk);
            })
            .ToList();
}
