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

/// <summary>256비트 디지털 입출력 스냅샷 (4개 64비트 뱅크).</summary>
public readonly record struct DigitalBankSnapshot(ulong B0, ulong B1, ulong B2, ulong B3)
{
    public static readonly DigitalBankSnapshot Empty = new(0, 0, 0, 0);

    public bool GetBit(int channel) => channel switch
    {
        >= 0 and < 64 => ((B0 >> channel) & 1UL) != 0,
        >= 64 and < 128 => ((B1 >> (channel - 64)) & 1UL) != 0,
        >= 128 and < 192 => ((B2 >> (channel - 128)) & 1UL) != 0,
        >= 192 and < 256 => ((B3 >> (channel - 192)) & 1UL) != 0,
        _ => false
    };

    public DigitalBankSnapshot WithBit(int channel, bool value) => channel switch
    {
        >= 0 and < 64 => this with { B0 = value ? (B0 | (1UL << channel)) : (B0 & ~(1UL << channel)) },
        >= 64 and < 128 => this with { B1 = value ? (B1 | (1UL << (channel - 64))) : (B1 & ~(1UL << (channel - 64))) },
        >= 128 and < 192 => this with { B2 = value ? (B2 | (1UL << (channel - 128))) : (B2 & ~(1UL << (channel - 128))) },
        >= 192 and < 256 => this with { B3 = value ? (B3 | (1UL << (channel - 192))) : (B3 & ~(1UL << (channel - 192))) },
        _ => this
    };

    public bool IsAnySet => (B0 | B1 | B2 | B3) != 0;

    public int PopCount() => System.Numerics.BitOperations.PopCount(B0) + System.Numerics.BitOperations.PopCount(B1)
                             + System.Numerics.BitOperations.PopCount(B2) + System.Numerics.BitOperations.PopCount(B3);
}

public interface IProcessImageBus : IDisposable
{
    public const int DigitalBankCount = 4;
    public const int MaxDigitalChannels = 256;
    public const int MaxAnalogChannels = 32;

    string BackendName { get; }
    ulong ReadDiMask();
    ulong ReadDiBank(int bank);
    DigitalBankSnapshot ReadDiBanks();
    bool ReadDi(int channel);
    void WriteDi(int channel, bool value);

    ulong ReadDoMask();
    ulong ReadDoBank(int bank);
    DigitalBankSnapshot ReadDoBanks();
    bool ReadDo(int channel);
    bool WriteDo(int channel, bool value);

    double ReadAi(int channel);
    void WriteAi(int channel, double value);
    double ReadAo(int channel);
    bool WriteAo(int channel, double value);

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
    public ulong ReadDiBank(int bank) => bank is >= 0 and < IProcessImageBus.DigitalBankCount ? fb_hal_read_di_bank(_ctx, (uint)bank) : 0UL;
    public DigitalBankSnapshot ReadDiBanks() => new(ReadDiBank(0), ReadDiBank(1), ReadDiBank(2), ReadDiBank(3));
    public bool ReadDi(int channel) => channel is >= 0 and < IProcessImageBus.MaxDigitalChannels && ((ReadDiBank(channel / 64) >> (channel % 64)) & 1UL) != 0;
    public void WriteDi(int channel, bool value) => fb_hal_write_di_bit(_ctx, (uint)channel, value);

    public ulong ReadDoMask() => fb_hal_read_do_mask(_ctx);
    public ulong ReadDoBank(int bank) => bank is >= 0 and < IProcessImageBus.DigitalBankCount ? fb_hal_read_do_bank(_ctx, (uint)bank) : 0UL;
    public DigitalBankSnapshot ReadDoBanks() => new(ReadDoBank(0), ReadDoBank(1), ReadDoBank(2), ReadDoBank(3));
    public bool ReadDo(int channel) => channel is >= 0 and < IProcessImageBus.MaxDigitalChannels && ((ReadDoBank(channel / 64) >> (channel % 64)) & 1UL) != 0;
    public bool WriteDo(int channel, bool value) => fb_hal_write_do_bit(_ctx, (uint)channel, value);

    public double ReadAi(int channel) => channel is >= 0 and < IProcessImageBus.MaxAnalogChannels ? fb_hal_read_ai(_ctx, (uint)channel) : 0.0;
    public void WriteAi(int channel, double value) { if (channel is >= 0 and < IProcessImageBus.MaxAnalogChannels) fb_hal_write_ai(_ctx, (uint)channel, value); }
    public double ReadAo(int channel) => channel is >= 0 and < IProcessImageBus.MaxAnalogChannels ? fb_hal_read_ao(_ctx, (uint)channel) : 0.0;
    public bool WriteAo(int channel, double value) => channel is >= 0 and < IProcessImageBus.MaxAnalogChannels && fb_hal_write_ao(_ctx, (uint)channel, value);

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
    private static extern ulong fb_hal_read_di_bank(IntPtr ctx, uint bank);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_write_di_bit(IntPtr ctx, uint channel, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong fb_hal_read_do_mask(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong fb_hal_read_do_bank(IntPtr ctx, uint bank);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool fb_hal_write_do_bit(IntPtr ctx, uint channel, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern double fb_hal_read_ai(IntPtr ctx, uint channel);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fb_hal_write_ai(IntPtr ctx, uint channel, double value);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern double fb_hal_read_ao(IntPtr ctx, uint channel);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool fb_hal_write_ao(IntPtr ctx, uint channel, double value);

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
    private readonly ulong[] _diBanks = new ulong[IProcessImageBus.DigitalBankCount];
    private readonly ulong[] _doBanks = new ulong[IProcessImageBus.DigitalBankCount];
    private readonly double[] _aiValues = new double[IProcessImageBus.MaxAnalogChannels];
    private readonly double[] _aoValues = new double[IProcessImageBus.MaxAnalogChannels];
    private bool _estopLatched;
    private ulong _scanCount;
    private readonly AxisSnapshot[] _axes = new AxisSnapshot[16];

    public string BackendName => "Managed Shared Process Image Fallback";

    public ulong ReadDiMask() => ReadDiBank(0);
    public ulong ReadDiBank(int bank)
    {
        if (bank is < 0 or >= IProcessImageBus.DigitalBankCount) return 0UL;
        lock (_sync) return _diBanks[bank];
    }
    public DigitalBankSnapshot ReadDiBanks()
    {
        lock (_sync) return new(_diBanks[0], _diBanks[1], _diBanks[2], _diBanks[3]);
    }
    public bool ReadDi(int channel) =>
        channel is >= 0 and < IProcessImageBus.MaxDigitalChannels && ((ReadDiBank(channel / 64) >> (channel % 64)) & 1UL) != 0;

    public void WriteDi(int channel, bool value)
    {
        if (channel is < 0 or >= IProcessImageBus.MaxDigitalChannels) return;
        var bank = channel / 64;
        var bit = 1UL << (channel % 64);
        lock (_sync)
        {
            if (value) _diBanks[bank] |= bit;
            else _diBanks[bank] &= ~bit;
        }
    }

    public ulong ReadDoMask() => ReadDoBank(0);
    public ulong ReadDoBank(int bank)
    {
        if (bank is < 0 or >= IProcessImageBus.DigitalBankCount) return 0UL;
        lock (_sync) return _doBanks[bank];
    }
    public DigitalBankSnapshot ReadDoBanks()
    {
        lock (_sync) return new(_doBanks[0], _doBanks[1], _doBanks[2], _doBanks[3]);
    }
    public bool ReadDo(int channel) =>
        channel is >= 0 and < IProcessImageBus.MaxDigitalChannels && ((ReadDoBank(channel / 64) >> (channel % 64)) & 1UL) != 0;

    public bool WriteDo(int channel, bool value)
    {
        if (channel is < 0 or >= IProcessImageBus.MaxDigitalChannels) return false;
        var bank = channel / 64;
        var bit = 1UL << (channel % 64);
        lock (_sync)
        {
            if (_estopLatched && value) return false;
            if (value) _doBanks[bank] |= bit;
            else _doBanks[bank] &= ~bit;
            return true;
        }
    }

    public double ReadAi(int channel)
    {
        if (channel is < 0 or >= IProcessImageBus.MaxAnalogChannels) return 0.0;
        lock (_sync) return _aiValues[channel];
    }

    public void WriteAi(int channel, double value)
    {
        if (channel is < 0 or >= IProcessImageBus.MaxAnalogChannels) return;
        lock (_sync) _aiValues[channel] = value;
    }

    public double ReadAo(int channel)
    {
        if (channel is < 0 or >= IProcessImageBus.MaxAnalogChannels) return 0.0;
        lock (_sync) return _aoValues[channel];
    }

    public bool WriteAo(int channel, double value)
    {
        if (channel is < 0 or >= IProcessImageBus.MaxAnalogChannels) return false;
        lock (_sync)
        {
            if (_estopLatched && Math.Abs(value) > 1e-9) return false;
            _aoValues[channel] = value;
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
            Array.Clear(_doBanks);
            Array.Clear(_aoValues);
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
