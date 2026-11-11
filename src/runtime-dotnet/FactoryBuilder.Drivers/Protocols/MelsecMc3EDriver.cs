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

public sealed class MelsecMc3EFieldDriver : IFieldDriverPlugin
{
    private long _txFrames;
    private long _rxFrames;
    private readonly long _errors = 0;
    private string _lastHex = "";
    private string _lastActivity = "Initialized";

    public FieldDriverSpec Spec { get; }

    public MelsecMc3EFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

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

        if (Spec.UseLoopbackSimulation)
        {
            var rx = MelsecMc3ECodec.SimulatePlc3EAckResponse(0x0000);
            if (MelsecMc3ECodec.TryParse3EResponse(rx, out var endCode) && endCode == 0)
            {
                _rxFrames++;
                _lastActivity = $"3E Write D100..D102 OK (EndCode=0x0000)";
            }
        }
    }

    public DriverTelemetrySnapshot GetSnapshot() => new(
        Spec.Id,
        Spec.Name,
        Spec.Protocol,
        Spec.Endpoint,
        Spec.Enabled,
        Spec.UseLoopbackSimulation,
        Spec.Enabled ? (Spec.UseLoopbackSimulation ? "LoopbackActive" : "Standby") : "Disabled",
        _txFrames,
        _rxFrames,
        _errors,
        _lastHex,
        _lastActivity);

    public void Dispose() { }
}
