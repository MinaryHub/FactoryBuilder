using System.Globalization;
using System.Text;
using FactoryBuilder.Core.Safety;
using FactoryBuilder.SimEngine;

namespace FactoryBuilder.Sequencer.Diagnostics;

public sealed record OscilloscopeSample(
    ulong ScanCount,
    double TimeSec,
    string PackMlState,
    double AxisXPos,
    double AxisXVel,
    double AxisZPos,
    double AxisZVel,
    double AxisThetaPos,
    double VacuumKpa,
    double ClampStroke);

public sealed record StepTimingStat(
    string UnitId,
    string StateId,
    string StateName,
    double LastDurationMs,
    double AvgDurationMs,
    double MaxDurationMs,
    int HitCount);

/// <summary>
/// Deterministic 100Hz Ring Buffer for Digital Storage Oscilloscope (DSO) motion/vacuum waveform capture.
/// </summary>
public sealed class HighSpeedTraceBuffer
{
    private readonly OscilloscopeSample[] _ring;
    private int _head;
    private int _count;
    private double _accumulatedSec;
    private readonly Lock _sync = new();

    public int Capacity { get; }
    public bool IsFrozen { get; private set; }

    public HighSpeedTraceBuffer(int capacity = 500)
    {
        Capacity = Math.Max(60, capacity);
        _ring = new OscilloscopeSample[Capacity];
    }

    public void SetFrozen(bool frozen)
    {
        lock (_sync) IsFrozen = frozen;
    }

    public void Clear()
    {
        lock (_sync)
        {
            _head = 0;
            _count = 0;
            _accumulatedSec = 0;
        }
    }

    public void CaptureCycle(EquipmentRuntimeContext ctx, VirtualPlantSimulator sim, string packMlState, double dtMs)
    {
        lock (_sync)
        {
            _accumulatedSec += dtMs / 1000.0;
            if (IsFrozen) return;

            var xPos = 0.0; var xVel = 0.0;
            if (ctx.Project.Axes.FirstOrDefault(a => a.Id == "Axis_X") is { } specX)
            {
                var sx = ctx.Bus.ReadAxis(specX.AxisIndex);
                xPos = Math.Round(sx.ActualPos, 2);
                xVel = Math.Round(sx.ActualVel, 1);
            }

            var zPos = 0.0; var zVel = 0.0;
            if (ctx.Project.Axes.FirstOrDefault(a => a.Id == "Axis_Z") is { } specZ)
            {
                var sz = ctx.Bus.ReadAxis(specZ.AxisIndex);
                zPos = Math.Round(sz.ActualPos, 2);
                zVel = Math.Round(sz.ActualVel, 1);
            }

            var tPos = 0.0;
            if (ctx.Project.Axes.FirstOrDefault(a => a.Id == "Axis_Theta") is { } specT)
            {
                tPos = Math.Round(ctx.Bus.ReadAxis(specT.AxisIndex).ActualPos, 3);
            }

            var vac = sim.GetVacuumTelemetry().FirstOrDefault()?.PressureKpa ?? 0.0;
            var clamp = sim.GetCylinderTelemetry().FirstOrDefault()?.StrokeRatio ?? 0.0;

            _ring[_head] = new OscilloscopeSample(
                ctx.Bus.ScanCount,
                Math.Round(_accumulatedSec, 3),
                packMlState,
                xPos,
                xVel,
                zPos,
                zVel,
                tPos,
                vac,
                clamp);

            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
    }

    public IReadOnlyList<OscilloscopeSample> GetSamples(int maxSamples = 240)
    {
        lock (_sync)
        {
            var take = Math.Min(_count, Math.Max(10, maxSamples));
            var list = new List<OscilloscopeSample>(take);
            var start = (_head - take + Capacity) % Capacity;
            for (var i = 0; i < take; i++)
            {
                list.Add(_ring[(start + i) % Capacity]);
            }
            return list;
        }
    }

    public string ExportCsv()
    {
        var samples = GetSamples(Capacity);
        var sb = new StringBuilder();
        sb.AppendLine("ScanCount,TimeSec,PackMlState,AxisX_PosMm,AxisX_VelMmS,AxisZ_PosMm,AxisZ_VelMmS,AxisTheta_Deg,Vacuum_kPa,Clamp_StrokeRatio");
        foreach (var s in samples)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{s.ScanCount},{s.TimeSec:F3},{s.PackMlState},{s.AxisXPos:F3},{s.AxisXVel:F1},{s.AxisZPos:F3},{s.AxisZVel:F1},{s.AxisThetaPos:F3},{s.VacuumKpa:F1},{s.ClampStroke:F3}"));
        }
        return sb.ToString();
    }
}
