using System.Buffers.Binary;
using System.Net.Sockets;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Drivers.Protocols;

/// <summary>
/// Standard Modbus Application Protocol v1.1b over TCP/IP (MBAP 7-byte header + PDU).
/// </summary>
public static class ModbusTcpCodec
{
    public static byte[] BuildWriteMultipleCoilsFrame(ushort txId, byte unitId, ushort startAddress, ushort bitCount, ulong coilMask)
    {
        var byteCount = (byte)((bitCount + 7) / 8);
        var pduLen = 6 + byteCount; // FC(1) + StartAddr(2) + Qty(2) + ByteCount(1) + Data(N)
        var frame = new byte[6 + 1 + pduLen];

        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0x0000); // Protocol ID = 0
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(1 + pduLen));
        frame[6] = unitId;
        frame[7] = 0x0F; // FC 15: Write Multiple Coils
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10, 2), bitCount);
        frame[12] = byteCount;

        for (var i = 0; i < byteCount; i++)
        {
            frame[13 + i] = (byte)((coilMask >> (i * 8)) & 0xFF);
        }
        return frame;
    }

    public static byte[] BuildReadDiscreteInputsFrame(ushort txId, byte unitId, ushort startAddress, ushort inputCount)
    {
        var frame = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0x0000);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), 6);
        frame[6] = unitId;
        frame[7] = 0x02; // FC 02: Read Discrete Inputs
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10, 2), inputCount);
        return frame;
    }

    public static byte[] SimulateSlaveResponse(ReadOnlySpan<byte> request, ulong simulatedDiMask)
    {
        var txId = BinaryPrimitives.ReadUInt16BigEndian(request[..2]);
        var unitId = request[6];
        var fc = request[7];

        if (fc == 0x0F)
        {
            // Echo startAddress(2) + quantity(2)
            var resp = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), txId);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 6);
            resp[6] = unitId;
            resp[7] = 0x0F;
            request.Slice(8, 4).CopyTo(resp.AsSpan(8, 4));
            return resp;
        }

        if (fc == 0x02)
        {
            var qty = BinaryPrimitives.ReadUInt16BigEndian(request.Slice(10, 2));
            var byteCount = (byte)((qty + 7) / 8);
            var resp = new byte[9 + byteCount];
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), txId);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), (ushort)(3 + byteCount));
            resp[6] = unitId;
            resp[7] = 0x02;
            resp[8] = byteCount;
            for (var i = 0; i < byteCount; i++)
            {
                resp[9 + i] = (byte)((simulatedDiMask >> (i * 8)) & 0xFF);
            }
            return resp;
        }

        return [];
    }

    public static bool TryParseDiscreteInputsResponse(ReadOnlySpan<byte> response, out ulong mask)
    {
        mask = 0;
        if (response.Length < 9 || response[7] != 0x02) return false;
        var byteCount = response[8];
        if (response.Length < 9 + byteCount) return false;
        for (var i = 0; i < byteCount && i < 8; i++)
        {
            mask |= (ulong)response[9 + i] << (i * 8);
        }
        return true;
    }
}

public sealed class ModbusTcpFieldDriver : IFieldDriverPlugin
{
    private ushort _txSeq;
    private long _txFrames;
    private long _rxFrames;
    private long _errors;
    private string _status = "Ready";
    private string _lastHex = "";
    private string _lastActivity = "Initialized";

    public FieldDriverSpec Spec { get; }

    public ModbusTcpFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        _status = spec.Enabled ? (spec.UseLoopbackSimulation ? "LoopbackActive" : "Standby") : "Disabled";
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        var doMask = ctx.Bus.ReadDoMask();
        var txFrame = ModbusTcpCodec.BuildWriteMultipleCoilsFrame(++_txSeq, 1, 0, 16, doMask);
        _txFrames++;
        _lastHex = Convert.ToHexString(txFrame);

        if (Spec.UseLoopbackSimulation)
        {
            var rxFrame = ModbusTcpCodec.SimulateSlaveResponse(txFrame, ctx.Bus.ReadDiMask());
            if (rxFrame.Length >= 12 && rxFrame[7] == 0x0F)
            {
                _rxFrames++;
                _status = "LoopbackActive";
                _lastActivity = $"FC0F Coils[0..15]=0x{doMask & 0xFFFF:X4} synced";
            }
            return;
        }

        // Physical TCP mode attempt (non-blocking short timeout)
        try
        {
            var parts = Spec.Endpoint.Split(':');
            var host = parts[0];
            var port = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : 502;
            using var client = new TcpClient();
            if (!client.ConnectAsync(host, port).Wait(80))
            {
                _errors++;
                _status = "Disconnected";
                _lastActivity = $"Connect timeout ({Spec.Endpoint})";
                return;
            }
            var stream = client.GetStream();
            stream.Write(txFrame);
            Span<byte> buf = stackalloc byte[32];
            var read = stream.Read(buf);
            if (read >= 12)
            {
                _rxFrames++;
                _status = "Connected";
                _lastActivity = $"Physical PLC FC0F OK ({read}B)";
            }
        }
        catch (Exception ex)
        {
            _errors++;
            _status = "Faulted";
            _lastActivity = ex.Message;
        }
    }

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

    public void Dispose() { }
}
