using System.Runtime.InteropServices;

namespace FactoryBuilder.Core.Hal;

[Flags]
public enum AxisStatusFlags : uint
{
    None = 0,
    ServoOn = 1 << 0,
    Homed = 1 << 1,
    Busy = 1 << 2,
    InPosition = 1 << 3,
    Alarm = 1 << 4
}

[StructLayout(LayoutKind.Sequential)]
public struct AxisSnapshot
{
    public double ActualPos;
    public double ActualVel;
    public double TargetPos;
    public double CmdVel;
    public double CmdAccel;
    public AxisStatusFlags StatusFlags;
    public uint ActiveMoveSeq;

    public readonly bool IsServoOn => StatusFlags.HasFlag(AxisStatusFlags.ServoOn);
    public readonly bool IsHomed => StatusFlags.HasFlag(AxisStatusFlags.Homed);
    public readonly bool IsBusy => StatusFlags.HasFlag(AxisStatusFlags.Busy);
    public readonly bool IsInPosition => StatusFlags.HasFlag(AxisStatusFlags.InPosition);
}

public interface IProcessImageBus : IDisposable
{
    string BackendName { get; }
    ulong ReadDiMask();
    bool ReadDi(int channel);
    void WriteDi(int channel, bool value);

    ulong ReadDoMask();
    bool ReadDo(int channel);
    bool WriteDo(int channel, bool value);

    bool IsEStopLatched { get; }
    void TripEStop();
    void ClearEStop();

    bool CommandAxisMove(int axisIndex, double targetPos, double velocity, double accel);
    void SetAxisHomed(int axisIndex, double homePos = 0.0);
    void StopAxis(int axisIndex);
    AxisSnapshot ReadAxis(int axisIndex);
    void WriteAxisFeedback(int axisIndex, double actualPos, double actualVel, AxisStatusFlags flags);

    ulong TickScan();
    ulong ScanCount { get; }
}

public sealed class NativeRustProcessImageBus : IProcessImageBus
{
    private const string DllName = "factory_hal";
    private IntPtr _ctx;

    public string BackendName => OperatingSystem.IsWindows()
        ? "Rust Native L1 Kernel (factory_hal.dll)"
        : (OperatingSystem.IsMacOS()
            ? "Rust Native L1 Kernel (libfactory_hal.dylib)"
            : "Rust Native L1 Kernel (libfactory_hal.so)");

    public NativeRustProcessImageBus()
    {
        _ctx = fb_hal_create();
        if (_ctx == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to initialize Rust Native Process Image context.");
        }
    }

    public static IProcessImageBus CreatePreferred()
    {
        try
        {
            return new NativeRustProcessImageBus();
        }
        catch
        {
            return new ManagedProcessImageBus();
        }
    }

    public ulong ReadDiMask() => fb_hal_read_di_mask(_ctx);
    public bool ReadDi(int channel) => channel is >= 0 and < 64 && ((ReadDiMask() >> channel) & 1UL) != 0;
    public void WriteDi(int channel, bool value) => fb_hal_write_di_bit(_ctx, (uint)channel, value);

    public ulong ReadDoMask() => fb_hal_read_do_mask(_ctx);
    public bool ReadDo(int channel) => channel is >= 0 and < 64 && ((ReadDoMask() >> channel) & 1UL) != 0;
    public bool WriteDo(int channel, bool value) => fb_hal_write_do_bit(_ctx, (uint)channel, value);

    public bool IsEStopLatched => fb_hal_is_estop_latched(_ctx);
    public void TripEStop() => fb_hal_trip_estop(_ctx);
    public void ClearEStop() => fb_hal_clear_estop(_ctx);

    public bool CommandAxisMove(int axisIndex, double targetPos, double velocity, double accel) =>
        fb_hal_command_axis_move(_ctx, (uint)axisIndex, targetPos, velocity, accel);

    public void SetAxisHomed(int axisIndex, double homePos = 0.0) =>
        fb_hal_set_axis_homed(_ctx, (uint)axisIndex, homePos);

    public void StopAxis(int axisIndex) => fb_hal_stop_axis(_ctx, (uint)axisIndex);

    public AxisSnapshot ReadAxis(int axisIndex)
    {
        fb_hal_read_axis_slot(_ctx, (uint)axisIndex, out var slot);
        return slot;
    }

    public void WriteAxisFeedback(int axisIndex, double actualPos, double actualVel, AxisStatusFlags flags) =>
        fb_hal_write_axis_feedback(_ctx, (uint)axisIndex, actualPos, actualVel, (uint)flags);

    public ulong TickScan() => fb_hal_tick_scan(_ctx);
    public ulong ScanCount => fb_hal_get_scan_count(_ctx);

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _ctx, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            fb_hal_destroy(handle);
        }
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fb_hal_create();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_destroy(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong fb_hal_read_di_mask(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_write_di_bit(IntPtr ctx, uint channel, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong fb_hal_read_do_mask(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool fb_hal_write_do_bit(IntPtr ctx, uint channel, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_trip_estop(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_clear_estop(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool fb_hal_is_estop_latched(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool fb_hal_command_axis_move(IntPtr ctx, uint axisIndex, double targetPos, double velocity, double accel);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_set_axis_homed(IntPtr ctx, uint axisIndex, double homePos);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_stop_axis(IntPtr ctx, uint axisIndex);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool fb_hal_read_axis_slot(IntPtr ctx, uint axisIndex, out AxisSnapshot outSlot);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool fb_hal_write_axis_feedback(IntPtr ctx, uint axisIndex, double actualPos, double actualVel, uint statusFlags);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong fb_hal_tick_scan(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong fb_hal_get_scan_count(IntPtr ctx);
}

public sealed class ManagedProcessImageBus : IProcessImageBus
{
    private readonly Lock _sync = new();
    private ulong _diMask;
    private ulong _doMask;
    private bool _estopLatched;
    private ulong _scanCount;
    private readonly AxisSnapshot[] _axes = new AxisSnapshot[16];

    public string BackendName => "Managed Shared Process Image Fallback";

    public ulong ReadDiMask() => Volatile.Read(ref _diMask);
    public bool ReadDi(int channel) => channel is >= 0 and < 64 && ((ReadDiMask() >> channel) & 1UL) != 0;

    public void WriteDi(int channel, bool value)
    {
        if (channel is < 0 or >= 64) return;
        lock (_sync)
        {
            if (value) _diMask |= 1UL << channel;
            else _diMask &= ~(1UL << channel);
        }
    }

    public ulong ReadDoMask() => Volatile.Read(ref _doMask);
    public bool ReadDo(int channel) => channel is >= 0 and < 64 && ((ReadDoMask() >> channel) & 1UL) != 0;

    public bool WriteDo(int channel, bool value)
    {
        if (channel is < 0 or >= 64) return false;
        lock (_sync)
        {
            if (_estopLatched && value) return false;
            if (value) _doMask |= 1UL << channel;
            else _doMask &= ~(1UL << channel);
            return true;
        }
    }

    public bool IsEStopLatched
    {
        get { lock (_sync) return _estopLatched; }
    }

    public void TripEStop()
    {
        lock (_sync)
        {
            _estopLatched = true;
            _doMask = 0;
            for (var i = 0; i < _axes.Length; i++)
            {
                _axes[i].CmdVel = 0;
                _axes[i].ActualVel = 0;
                _axes[i].TargetPos = _axes[i].ActualPos;
                _axes[i].StatusFlags &= ~AxisStatusFlags.Busy;
            }
        }
    }

    public void ClearEStop()
    {
        lock (_sync) _estopLatched = false;
    }

    public bool CommandAxisMove(int axisIndex, double targetPos, double velocity, double accel)
    {
        if (axisIndex is < 0 or >= 16) return false;
        lock (_sync)
        {
            if (_estopLatched) return false;
            ref var slot = ref _axes[axisIndex];
            slot.TargetPos = targetPos;
            slot.CmdVel = Math.Abs(velocity);
            slot.CmdAccel = Math.Abs(accel);
            slot.ActiveMoveSeq++;
            slot.StatusFlags |= AxisStatusFlags.ServoOn | AxisStatusFlags.Busy;
            slot.StatusFlags &= ~AxisStatusFlags.InPosition;
            return true;
        }
    }

    public void SetAxisHomed(int axisIndex, double homePos = 0.0)
    {
        if (axisIndex is < 0 or >= 16) return;
        lock (_sync)
        {
            ref var slot = ref _axes[axisIndex];
            slot.ActualPos = homePos;
            slot.TargetPos = homePos;
            slot.ActualVel = 0;
            slot.CmdVel = 0;
            slot.StatusFlags = AxisStatusFlags.ServoOn | AxisStatusFlags.Homed | AxisStatusFlags.InPosition;
        }
    }

    public void StopAxis(int axisIndex)
    {
        if (axisIndex is < 0 or >= 16) return;
        lock (_sync)
        {
            ref var slot = ref _axes[axisIndex];
            slot.TargetPos = slot.ActualPos;
            slot.CmdVel = 0;
            slot.ActualVel = 0;
            slot.StatusFlags &= ~AxisStatusFlags.Busy;
            slot.StatusFlags |= AxisStatusFlags.InPosition;
        }
    }

    public AxisSnapshot ReadAxis(int axisIndex)
    {
        if (axisIndex is < 0 or >= 16) return default;
        lock (_sync) return _axes[axisIndex];
    }

    public void WriteAxisFeedback(int axisIndex, double actualPos, double actualVel, AxisStatusFlags flags)
    {
        if (axisIndex is < 0 or >= 16) return;
        lock (_sync)
        {
            ref var slot = ref _axes[axisIndex];
            slot.ActualPos = actualPos;
            slot.ActualVel = actualVel;
            slot.StatusFlags = flags;
        }
    }

    public ulong TickScan() => Interlocked.Increment(ref _scanCount);
    public ulong ScanCount => Volatile.Read(ref _scanCount);
    public void Dispose() { }
}
