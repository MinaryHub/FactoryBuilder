using System.Buffers.Binary;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Drivers.Protocols;

/// <summary>
/// Mitsubishi MELSEC QnA-Compatible 3E Binary Frame Protocol Codec (Subheader 0x50 0x00).
/// </summary>
public static class MelsecMc3ECodec
{
    public const byte DeviceCodeD = 0xA8; // Data Register D*
    public const byte DeviceCodeM = 0x90; // Internal Relay M*
    public const byte DeviceCodeX = 0x9C; // Input X*
    public const byte DeviceCodeY = 0x9D; // Output Y*

    public static byte[] BuildBatchWriteWordsFrame(byte deviceCode, uint headAddress, ReadOnlySpan<ushort> words)
    {
        var dataByteLen = 12 + words.Length * 2; // Timer(2)+Cmd(2)+Sub(2)+Head(3)+Dev(1)+Pts(2)+Words(2N)
        var frame = new byte[9 + dataByteLen];

        // 3E Subheader (0x50, 0x00) + Access Route (Net=0x00, PC=0xFF, IO=0x03FF LE, Station=0x00)
        frame[0] = 0x50;
        frame[1] = 0x00;
        frame[2] = 0x00; // Network No
        frame[3] = 0xFF; // PC No
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 0x03FF); // Request dest module I/O
        frame[6] = 0x00; // Station No
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7, 2), (ushort)dataByteLen);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(9, 2), 0x0010); // Monitoring timer (4s)
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(11, 2), 0x1401); // Command: Batch Write
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(13, 2), 0x0000); // Subcommand: Word units

        // 3-byte Little-Endian head device number
        frame[15] = (byte)(headAddress & 0xFF);
        frame[16] = (byte)((headAddress >> 8) & 0xFF);
        frame[17] = (byte)((headAddress >> 16) & 0xFF);
        frame[18] = deviceCode;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(19, 2), (ushort)words.Length);

        for (var i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(21 + i * 2, 2), words[i]);
        }
        return frame;
    }

    public static byte[] BuildBatchReadWordsFrame(byte deviceCode, uint headAddress, ushort wordCount)
    {
        var frame = new byte[21];
        frame[0] = 0x50;
        frame[1] = 0x00;
        frame[2] = 0x00;
        frame[3] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 0x03FF);
        frame[6] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7, 2), 12); // Length
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(9, 2), 0x0010);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(11, 2), 0x0401); // Command: Batch Read
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(13, 2), 0x0000);
        frame[15] = (byte)(headAddress & 0xFF);
        frame[16] = (byte)((headAddress >> 8) & 0xFF);
        frame[17] = (byte)((headAddress >> 16) & 0xFF);
        frame[18] = deviceCode;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(19, 2), wordCount);
        return frame;
    }

    public static byte[] BuildBatchReadBitsFrame(byte deviceCode, uint headAddress, ushort bitCount)
    {
        var frame = new byte[21];
        frame[0] = 0x50;
        frame[1] = 0x00;
        frame[2] = 0x00;
        frame[3] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 0x03FF);
        frame[6] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7, 2), 12);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(9, 2), 0x0010);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(11, 2), 0x0401); // Batch Read
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(13, 2), 0x0001); // Subcommand: Bit units
        frame[15] = (byte)(headAddress & 0xFF);
        frame[16] = (byte)((headAddress >> 8) & 0xFF);
        frame[17] = (byte)((headAddress >> 16) & 0xFF);
        frame[18] = deviceCode;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(19, 2), bitCount);
        return frame;
    }

    public static byte[] BuildBatchWriteBitsFrame(byte deviceCode, uint headAddress, ReadOnlySpan<bool> bits)
    {
        var payloadLen = (bits.Length + 1) / 2;
        var dataByteLen = 12 + payloadLen;
        var frame = new byte[9 + dataByteLen];
        frame[0] = 0x50;
        frame[1] = 0x00;
        frame[2] = 0x00;
        frame[3] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 0x03FF);
        frame[6] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7, 2), (ushort)dataByteLen);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(9, 2), 0x0010);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(11, 2), 0x1401); // Batch Write
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(13, 2), 0x0001); // Subcommand: Bit units
        frame[15] = (byte)(headAddress & 0xFF);
        frame[16] = (byte)((headAddress >> 8) & 0xFF);
        frame[17] = (byte)((headAddress >> 16) & 0xFF);
        frame[18] = deviceCode;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(19, 2), (ushort)bits.Length);
        for (var i = 0; i < bits.Length; i++)
        {
            if (bits[i])
            {
                frame[21 + i / 2] |= (i % 2 == 0) ? (byte)0x10 : (byte)0x01;
            }
        }
        return frame;
    }

    public static byte[] SimulatePlc3EAckResponse(ushort endCode = 0x0000)
    {
        var resp = new byte[11];
        resp[0] = 0xD0; // 3E Response Subheader
        resp[1] = 0x00;
        resp[2] = 0x00;
        resp[3] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), 0x03FF);
        resp[6] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(7, 2), 2); // EndCode length = 2
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(9, 2), endCode);
        return resp;
    }

    public static bool TryParse3EResponse(ReadOnlySpan<byte> frame, out ushort endCode)
    {
        endCode = 0xFFFF;
        if (frame.Length < 11 || frame[0] != 0xD0 || frame[1] != 0x00) return false;
        endCode = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(9, 2));
        return true;
    }
}

public sealed class MelsecMc3EFieldDriver : IFieldDriverPlugin, IRealIoDriver, IRealRegisterAccess
{
    private MelsecMc3EIoClient? _io;
    private long _txFrames;
    private long _rxFrames;
    private long _errors;
    private string _status = "Standby";
    private string _lastHex = "";
    private string _lastActivity = "Initialized";

    public FieldDriverSpec Spec { get; }
    public string DriverId => Spec.Id;

    public MelsecMc3EFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        _status = spec.Enabled ? (spec.UseLoopbackSimulation ? "LoopbackActive" : "Standby") : "Disabled";
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        if (Spec.UseLoopbackSimulation)
        {
            // Map D100 = DO bitmask low16, D101 = Axis_X pos * 10, D102 = Axis_Z pos * 10
            var xPos = ctx.Axes.TryGetValue("Axis_X", out var axX) ? (short)Math.Clamp(axX.ActualPos * 10, -32000, 32000) : (short)0;
            var zPos = ctx.Axes.TryGetValue("Axis_Z", out var axZ) ? (short)Math.Clamp(axZ.ActualPos * 10, -32000, 32000) : (short)0;
            ReadOnlySpan<ushort> dWords =
            [
                (ushort)(ctx.Bus.ReadDoMask() & 0xFFFF),
                (ushort)xPos,
                (ushort)zPos
            ];

            var tx = MelsecMc3ECodec.BuildBatchWriteWordsFrame(MelsecMc3ECodec.DeviceCodeD, 100, dWords);
            _txFrames++;
            _lastHex = Convert.ToHexString(tx);
            var rx = MelsecMc3ECodec.SimulatePlc3EAckResponse(0x0000);
            if (MelsecMc3ECodec.TryParse3EResponse(rx, out var endCode) && endCode == 0)
            {
                _rxFrames++;
                _status = "LoopbackActive";
                _lastActivity = $"3E Write D100..D102 OK (EndCode=0x0000)";
            }
            return;
        }

        if (_io is null)
        {
            _status = "NotMapped";
            _lastActivity = "실장비 모드가 아니거나 이 드라이버에 매핑된 I/O가 없습니다.";
            return;
        }

        _txFrames = _io.TxFrames;
        _rxFrames = _io.RxFrames;
        _errors = _io.Errors;
        _status = _io.Status;
        if (!string.IsNullOrEmpty(_io.LastFrameHex)) _lastHex = _io.LastFrameHex;
        _lastActivity = _io.Status == "Connected"
            ? $"MELSEC 3E DI {_io.InputBindings.Count}점 · AI {_io.AnalogInputBindings.Count}점 통신 정상"
            : $"통신 끊김: {_io.LastError}";
    }

    public IReadOnlyList<string> ConfigureRealIo(EquipmentProject project)
    {
        StopRealIo();
        var problems = new List<string>();
        if (!Spec.Enabled || Spec.UseLoopbackSimulation) return problems;

        var bits = new List<MelsecBitBinding>();
        var analogs = new List<MelsecAnalogBinding>();
        foreach (var p in project.IoPoints.Where(p => string.Equals(p.DriverId, Spec.Id, StringComparison.OrdinalIgnoreCase)))
        {
            if (!MelsecAddress.TryParse(p.Address, out var addr))
            {
                problems.Add($"{p.Id}: MELSEC 3E 주소 '{p.Address}'를 읽을 수 없습니다 (예: X:0, Y:0, M:100, D:100).");
                continue;
            }
            if (p.Direction is "DI" or "DO")
            {
                var isInput = p.Direction == "DI";
                if (!addr.IsBitDevice)
                {
                    problems.Add($"{p.Id}: 디지털 {p.Direction}는 비트 디바이스(X/Y/M/L/B)여야 합니다.");
                    continue;
                }
                if (!isInput && !addr.IsWritable)
                {
                    problems.Add($"{p.Id}: 출력(DO)은 X 디바이스에 쓸 수 없습니다 (Y/M/L/B 사용).");
                    continue;
                }
                bits.Add(new MelsecBitBinding(p.Channel, isInput, addr));
            }
            else if (p.Direction is "AI" or "AO")
            {
                if (!addr.IsWordDevice)
                {
                    problems.Add($"{p.Id}: 아날로그 {p.Direction}는 워드 디바이스(D/W/ZR)여야 합니다.");
                    continue;
                }
                analogs.Add(new MelsecAnalogBinding(p.Channel, p.Direction == "AI", addr, p.Scale, p.Offset));
            }
        }

        var registers = new List<MelsecRegisterBinding>();
        foreach (var ax in project.Axes.Where(a => a.Motion is not null && string.Equals(a.Motion.DriverId, Spec.Id, StringComparison.OrdinalIgnoreCase)))
        {
            var m = ax.Motion!;
            var lowFirst = !string.Equals(m.WordOrder, "HighLow", StringComparison.OrdinalIgnoreCase);
            if (MelsecAddress.TryParse(m.TargetPosRegister, out var tgt) && tgt.IsWordDevice)
                registers.Add(new MelsecRegisterBinding($"axis:{ax.Id}:target", tgt, IsWrite: true, lowFirst));
            else problems.Add($"{ax.Id}: 목표 위치 레지스터 '{m.TargetPosRegister}'가 MELSEC 워드 주소(D:/W:/ZR:)가 아닙니다.");

            if (!string.IsNullOrWhiteSpace(m.TargetVelRegister))
            {
                if (MelsecAddress.TryParse(m.TargetVelRegister, out var vel) && vel.IsWordDevice)
                    registers.Add(new MelsecRegisterBinding($"axis:{ax.Id}:vel", vel, IsWrite: true, lowFirst));
                else problems.Add($"{ax.Id}: 목표 속도 레지스터 '{m.TargetVelRegister}'가 MELSEC 워드 주소(D:/W:/ZR:)가 아닙니다.");
            }

            if (MelsecAddress.TryParse(m.ActualPosRegister, out var act) && act.IsWordDevice)
                registers.Add(new MelsecRegisterBinding($"axis:{ax.Id}:actual", act, IsWrite: false, lowFirst));
            else problems.Add($"{ax.Id}: 현재 위치 레지스터 '{m.ActualPosRegister}'가 MELSEC 워드 주소(D:/W:/ZR:)가 아닙니다.");
        }

        if (bits.Count > 0 || analogs.Count > 0 || registers.Count > 0)
        {
            _io = new MelsecMc3EIoClient(Spec.Endpoint, bits, Spec.PollIntervalMs, registers: registers, analogBindings: analogs);
            _status = "Connecting";
        }
        return problems;
    }

    public void StopRealIo()
    {
        _io?.Dispose();
        _io = null;
    }

    public RealIoInputs ReadInputs()
    {
        if (_io is null) return new RealIoInputs(false, Core.Hal.DigitalBankSnapshot.Empty, Core.Hal.DigitalBankSnapshot.Empty, TimeSpan.MaxValue, "매핑 없음");
        var bound = Core.Hal.DigitalBankSnapshot.Empty;
        foreach (var b in _io.InputBindings) bound = bound.WithBit(b.Channel, true);
        var boundAi = _io.AnalogInputBindings.Select(a => a.Channel).ToList();
        var ok = _io.TryGetInputs(out var banks, out var aiVals, out var age);
        return new RealIoInputs(
            ok,
            banks,
            bound,
            age,
            ok ? "" : (_io.LastError.Length > 0 ? _io.LastError : "아직 한 번도 응답이 없습니다"),
            aiVals,
            boundAi);
    }

    public void PublishOutputs(Core.Hal.DigitalBankSnapshot doBanks, IReadOnlyDictionary<int, double>? analogOutputs = null) =>
        _io?.SetDesiredOutputs(doBanks, analogOutputs);

    public bool OutputsSent => _io?.OutputsSent ?? true;

    public bool TryGetRegister(string key, out int value)
    {
        value = 0;
        return _io is not null && _io.TryGetRegister(key, out value);
    }

    public void SetRegister(string key, int value) => _io?.SetRegister(key, value);

    public DriverTelemetrySnapshot GetSnapshot() => new(
        Spec.Id,
        Spec.Name,
        Spec.Protocol,
        Spec.Endpoint,
        Spec.Enabled,
        Spec.UseLoopbackSimulation,
        _status,
        _txFrames,
        _rxFrames,
        _errors,
        _lastHex,
        _lastActivity);

    public void Dispose() => StopRealIo();
}
