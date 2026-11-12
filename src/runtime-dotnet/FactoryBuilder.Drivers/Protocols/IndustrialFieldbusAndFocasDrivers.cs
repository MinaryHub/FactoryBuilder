using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Drivers.Protocols;

// =================================================================================================
// 1. CC-Link IE Field Basic (CLPA SLMP UDP Port 61450 — Cyclic RY/RX Bits & RWw/RWr Link Words)
// =================================================================================================

public sealed record CCLinkStationSnapshot(
    int StationNo,
    string StationModel,
    int OccupiedStations,
    string State,
    string RyOutputHex,
    string RxInputHex,
    string RWwPreview,
    string RWrPreview);

/// <summary>
/// CLPA CC-Link IE Field Basic Binary Codec (SLMP Subheader 0x5400 / 0xD400, Command 0x0E00 Cyclic Data).
/// </summary>
public static class CCLinkIeCodec
{
    public const ushort SubheaderReq = 0x0054;  // Wire bytes: 0x54, 0x00
    public const ushort SubheaderResp = 0x00D4; // Wire bytes: 0xD4, 0x00
    public const ushort CommandCyclicIo = 0x0E00;
    public const int DefaultUdpPort = 61450;

    public static byte[] BuildMasterCyclicFrame(
        ushort serialNo,
        byte groupNo,
        ulong ryBitMask,
        ReadOnlySpan<ushort> rwwWords)
    {
        // Header(15) + Cmd/Subcmd(4) + ProtoVer/Group/State(4) + RY(8) + RWw(N*2) + CRC16(2)
        var rwwBytes = rwwWords.Length * 2;
        var dataLen = 2 + 4 + 4 + 8 + rwwBytes + 2; // MonitoringTimer(2) + Cmd(4) + Meta(4) + RY(8) + RWw + CRC(2)
        var totalLen = 13 + dataLen;
        var frame = new byte[totalLen];

        // SLMP 4E Binary Frame Header
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), SubheaderReq); // 0x54, 0x00
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), serialNo);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 0x0000);       // Reserved
        frame[6] = 0x00;                                                            // Network No
        frame[7] = 0xFF;                                                            // PC No (All stations)
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8, 2), 0x03FF);       // Dest Module I/O
        frame[10] = 0x00;                                                           // Multidrop
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(11, 2), (ushort)dataLen);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(13, 2), 0x0010);      // Monitoring Timer (4s)

        // CC-Link IE Field Basic Cyclic Command (0x0E00)
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(15, 2), CommandCyclicIo);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(17, 2), 0x0000);      // Subcommand
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(19, 2), 0x0001);      // Protocol Version 1
        frame[21] = groupNo;                                                        // Cyclic Group No
        frame[22] = 0x01;                                                           // Cyclic Link Active Flag

        // 64-bit RY Output Area (8 bytes)
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(23, 8), ryBitMask);

        // RWw Link Registers (16-bit LE words)
        var offset = 31;
        for (var i = 0; i < rwwWords.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(offset + i * 2, 2), rwwWords[i]);
        }

        // CCITT-16 Checksum over frame[0 .. totalLen - 2]
        var crc = ComputeCrc16Ccitt(frame.AsSpan(0, totalLen - 2));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(totalLen - 2, 2), crc);
        return frame;
    }

    public static byte[] SimulateSlaveCyclicResponse(
        ushort serialNo,
        byte stationNo,
        ulong rxBitMask,
        ReadOnlySpan<ushort> rwrWords,
        ushort endCode = 0x0000)
    {
        var rwrBytes = rwrWords.Length * 2;
        var dataLen = 2 + 2 + 8 + rwrBytes + 2; // EndCode(2) + StationMeta(2) + RX(8) + RWr + CRC(2)
        var totalLen = 13 + dataLen;
        var resp = new byte[totalLen];

        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(0, 2), SubheaderResp); // 0xD4, 0x00
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(2, 2), serialNo);
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(4, 2), 0x0000);
        resp[6] = 0x00;
        resp[7] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(8, 2), 0x03FF);
        resp[10] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(11, 2), (ushort)dataLen);
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(13, 2), endCode);

        resp[15] = stationNo;
        resp[16] = 0x01; // Slave Cyclic Run Healthy
        BinaryPrimitives.WriteUInt64LittleEndian(resp.AsSpan(17, 8), rxBitMask);

        var offset = 25;
        for (var i = 0; i < rwrWords.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(offset + i * 2, 2), rwrWords[i]);
        }

        var crc = ComputeCrc16Ccitt(resp.AsSpan(0, totalLen - 2));
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(totalLen - 2, 2), crc);
        return resp;
    }

    public static bool TryParseSlaveCyclicResponse(
        ReadOnlySpan<byte> frame,
        out ushort serialNo,
        out byte stationNo,
        out ushort endCode,
        out ulong rxBitMask)
    {
        serialNo = 0;
        stationNo = 0;
        endCode = 0xFFFF;
        rxBitMask = 0;

        if (frame.Length < 27) return false;
        var sub = BinaryPrimitives.ReadUInt16LittleEndian(frame[..2]);
        if (sub != SubheaderResp) return false;

        var expectedCrc = ComputeCrc16Ccitt(frame[..^2]);
        var actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(frame[^2..]);
        if (expectedCrc != actualCrc) return false;

        serialNo = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(2, 2));
        endCode = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(13, 2));
        stationNo = frame[15];
        rxBitMask = BinaryPrimitives.ReadUInt64LittleEndian(frame.Slice(17, 8));
        return endCode == 0x0000;
    }

    public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }
        return crc;
    }
}

public sealed class CCLinkIeFieldDriver : IFieldDriverPlugin
{
    private readonly Lock _sync = new();
    private ushort _serial = 1;
    private long _txFrames;
    private long _rxFrames;
    private long _errors;
    private string _lastHex = "";
    private string _lastActivity = "Initialized (CC-Link IE Field Basic UDP 61450)";
    private List<CCLinkStationSnapshot> _stations = [];

    public FieldDriverSpec Spec { get; }

    public CCLinkIeFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        UpdateStationSnapshots(0, 0, 0, 0);
    }

    public IReadOnlyList<CCLinkStationSnapshot> GetStations()
    {
        lock (_sync) return _stations.ToList();
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        var diMask = ctx.Bus.ReadDiMask();
        var doMask = ctx.Bus.ReadDoMask();
        var xUm10 = ctx.Axes.TryGetValue("Axis_X", out var axX) ? (short)Math.Clamp(axX.ActualPos * 100.0, -32000, 32000) : (short)0;
        var zUm10 = ctx.Axes.TryGetValue("Axis_Z", out var axZ) ? (short)Math.Clamp(axZ.ActualPos * 100.0, -32000, 32000) : (short)0;

        ushort seq;
        lock (_sync) seq = _serial++;

        ReadOnlySpan<ushort> rww =
        [
            (ushort)(doMask & 0xFFFF),
            (ushort)xUm10,
            (ushort)zUm10,
            seq
        ];

        var tx = CCLinkIeCodec.BuildMasterCyclicFrame(seq, groupNo: 1, ryBitMask: doMask, rww);

        lock (_sync)
        {
            _txFrames++;
            _lastHex = Convert.ToHexString(tx);
        }

        if (Spec.UseLoopbackSimulation)
        {
            ReadOnlySpan<ushort> rwr =
            [
                (ushort)(diMask & 0xFFFF),
                (ushort)xUm10,
                (ushort)zUm10,
                0x00A5
            ];
            var rx = CCLinkIeCodec.SimulateSlaveCyclicResponse(seq, stationNo: 1, rxBitMask: diMask, rwr);
            if (CCLinkIeCodec.TryParseSlaveCyclicResponse(rx, out _, out var stNo, out _, out var rxBits))
            {
                lock (_sync)
                {
                    _rxFrames++;
                    _lastActivity = $"Cyclic 0x0E00 Sync OK (ST#{stNo}..#4, RY=0x{doMask & 0xFFFF:X4}, RX=0x{rxBits & 0xFFFF:X4})";
                    UpdateStationSnapshots(doMask, rxBits, xUm10, zUm10);
                }
            }
            else
            {
                lock (_sync) _errors++;
            }
        }
        else
        {
            TryExchangeLiveUdp(tx, doMask, diMask, xUm10, zUm10);
        }
    }

    private void TryExchangeLiveUdp(byte[] tx, ulong doMask, ulong diMask, short xVal, short zVal)
    {
        try
        {
            if (!NetworkEndpointHelper.TryParseHostPort(Spec.Endpoint, CCLinkIeCodec.DefaultUdpPort, out var host, out var port))
            {
                lock (_sync) { _errors++; _lastActivity = $"Invalid UDP endpoint: {Spec.Endpoint}"; }
                return;
            }
            using var udp = new UdpClient();
            udp.Client.SendTimeout = 80;
            udp.Client.ReceiveTimeout = 80;
            udp.Send(tx, tx.Length, host, port);
            var remoteEp = new IPEndPoint(IPAddress.Any, 0);
            var rx = udp.Receive(ref remoteEp);
            if (CCLinkIeCodec.TryParseSlaveCyclicResponse(rx, out _, out var stNo, out _, out var rxBits))
            {
                lock (_sync)
                {
                    _rxFrames++;
                    _lastActivity = $"Live UDP Cyclic OK from {remoteEp} (ST#{stNo})";
                    UpdateStationSnapshots(doMask, rxBits, xVal, zVal);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _errors++;
                _lastActivity = $"UDP Standby/Timeout ({ex.GetType().Name})";
            }
        }
    }

    private void UpdateStationSnapshots(ulong doMask, ulong diMask, short xVal, short zVal)
    {
        _stations =
        [
            new(1, "NZ2GF2B1-32DTE (32-pt Remote DIO)", 1, "CYCLIC_RUN", $"0x{(doMask & 0xFFFF):X4}", $"0x{(diMask & 0xFFFF):X4}", $"RWw00=0x{(doMask & 0xFFFF):X4}", $"RWr00=0x{(diMask & 0xFFFF):X4}"),
            new(2, "MR-J5W2-44G-N1 (Dual Servo Amp)", 2, "CYCLIC_RUN", $"0x{((doMask >> 16) & 0xFFFF):X4}", $"0x{((diMask >> 16) & 0xFFFF):X4}", $"RWw01={xVal}", $"RWr01={xVal}"),
            new(4, "SMC EX600-SMJ1 (Pneumatic Valve Bank)", 1, "CYCLIC_RUN", $"0x{(doMask & 0x00FF):X4}", "0x0003", $"RWw02={zVal}", "RWr02=-82kPa")
        ];
    }

    public DriverTelemetrySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new(
                Spec.Id,
                Spec.Name,
                Spec.Protocol,
                Spec.Endpoint,
                Spec.Enabled,
                Spec.UseLoopbackSimulation,
                Spec.Enabled ? (Spec.UseLoopbackSimulation ? "LoopbackActive" : (_errors == 0 && _rxFrames > 0 ? "Online" : "Standby")) : "Disabled",
                _txFrames,
                _rxFrames,
                _errors,
                _lastHex,
                _lastActivity);
        }
    }

    public void Dispose() { }
}

// =================================================================================================
// 2. ODVA DeviceNet (CAN 11-Bit ID Group 2 Poll I/O + CIP Explicit Messaging Class 0x04 Assembly)
// =================================================================================================

public sealed record DeviceNetNodeSnapshot(
    int MacId,
    string VendorProduct,
    string Profile,
    string ConnectionType,
    int CanIdHex,
    string ProducedIoHex,
    string ConsumedIoHex,
    string State);

/// <summary>
/// ODVA DeviceNet Frame Codec (11-bit CAN Identifier + Group 2 Poll I/O &amp; Explicit CIP 0x0E/0x10).
/// Encapsulated in deterministic 16-byte CAN-FD/Ethernet Gateway frame:
/// [0..1]=Magic 'DN' (0x44, 0x4E), [2..3]=11-bit CAN_ID (uint16 BE), [4]=DLC (0..8), [5..12]=CAN Data (8B), [13]=XOR Checksum.
/// </summary>
public static class DeviceNetCodec
{
    public const byte CipServiceGetAttrSingle = 0x0E;
    public const byte CipServiceSetAttrSingle = 0x10;
    public const byte CipClassIdentity = 0x01;
    public const byte CipClassAssembly = 0x04;

    /// <summary>
    /// Computes Group 2 Master Poll Command 11-bit CAN Identifier: 10_MMMMMM_101 (0x405 | (macId &lt;&lt; 3)).
    /// </summary>
    public static ushort GetGroup2PollCommandCanId(byte macId) =>
        (ushort)(0x0400 | ((macId & 0x3F) << 3) | 0x05);

    /// <summary>
    /// Computes Group 2 Slave Poll Response 11-bit CAN Identifier: 0111_MMMMMM (0x380 | macId).
    /// </summary>
    public static ushort GetGroup2PollResponseCanId(byte macId) =>
        (ushort)(0x0380 | (macId & 0x3F));

    /// <summary>
    /// Computes Group 2 Explicit Request 11-bit CAN Identifier: 10_MMMMMM_100 (0x404 | (macId &lt;&lt; 3)).
    /// </summary>
    public static ushort GetGroup2ExplicitReqCanId(byte macId) =>
        (ushort)(0x0400 | ((macId & 0x3F) << 3) | 0x04);

    /// <summary>
    /// Computes Group 2 Explicit Response 11-bit CAN Identifier: 10_MMMMMM_011 (0x403 | (macId &lt;&lt; 3)).
    /// </summary>
    public static ushort GetGroup2ExplicitRespCanId(byte macId) =>
        (ushort)(0x0400 | ((macId & 0x3F) << 3) | 0x03);

    public static byte[] BuildPollIoCommandFrame(byte slaveMacId, ReadOnlySpan<byte> outputAssemblyBytes)
    {
        var dlc = (byte)Math.Min(8, outputAssemblyBytes.Length);
        var canId = GetGroup2PollCommandCanId(slaveMacId);
        return PackGatewayCanFrame(canId, outputAssemblyBytes[..dlc]);
    }

    public static byte[] SimulatePollIoResponseFrame(byte slaveMacId, ReadOnlySpan<byte> inputAssemblyBytes)
    {
        var dlc = (byte)Math.Min(8, inputAssemblyBytes.Length);
        var canId = GetGroup2PollResponseCanId(slaveMacId);
        return PackGatewayCanFrame(canId, inputAssemblyBytes[..dlc]);
    }

    public static bool TryParsePollIoResponse(
        ReadOnlySpan<byte> frame,
        out byte slaveMacId,
        out ushort canId,
        out byte[] inputBytes)
    {
        slaveMacId = 0;
        canId = 0;
        inputBytes = [];
        if (!TryUnpackGatewayCanFrame(frame, out canId, out var data)) return false;
        if ((canId & 0x07C0) != 0x0380) return false;

        slaveMacId = (byte)(canId & 0x3F);
        inputBytes = data;
        return true;
    }

    public static byte[] BuildExplicitCipRequestFrame(
        byte masterMacId,
        byte destMacId,
        byte serviceCode,
        byte classId,
        byte instanceId,
        byte attributeId,
        ReadOnlySpan<byte> writeValue = default)
    {
        Span<byte> canData = stackalloc byte[8];
        var len = Math.Min(3, writeValue.Length);
        // Byte 0: Frag=0 (bit7), XID=1 (bit6), Master MAC ID (bits 5..0)
        canData[0] = (byte)(0x40 | (masterMacId & 0x3F));
        canData[1] = (byte)(serviceCode & 0x7F);
        canData[2] = classId;
        canData[3] = instanceId;
        canData[4] = attributeId;
        for (var i = 0; i < len; i++) canData[5 + i] = writeValue[i];

        var canId = GetGroup2ExplicitReqCanId(destMacId);
        return PackGatewayCanFrame(canId, canData[..(5 + len)]);
    }

    public static byte[] SimulateExplicitCipResponseFrame(
        byte masterMacId,
        byte slaveMacId,
        byte requestServiceCode,
        ReadOnlySpan<byte> responseData)
    {
        Span<byte> canData = stackalloc byte[8];
        var len = Math.Min(6, responseData.Length);
        canData[0] = (byte)(0x40 | (masterMacId & 0x3F));
        canData[1] = (byte)((requestServiceCode & 0x7F) | 0x80); // Success response bit7 = 1
        for (var i = 0; i < len; i++) canData[2 + i] = responseData[i];

        var canId = GetGroup2ExplicitRespCanId(slaveMacId);
        return PackGatewayCanFrame(canId, canData[..(2 + len)]);
    }

    public static bool TryParseExplicitCipResponse(
        ReadOnlySpan<byte> frame,
        out byte slaveMacId,
        out byte serviceReply,
        out byte[] payload)
    {
        slaveMacId = 0;
        serviceReply = 0;
        payload = [];
        if (!TryUnpackGatewayCanFrame(frame, out var canId, out var data) || data.Length < 2) return false;
        if ((canId & 0x0407) != 0x0403) return false;

        slaveMacId = (byte)((canId >> 3) & 0x3F);
        serviceReply = data[1];
        payload = data[2..];
        return (serviceReply & 0x80) != 0 && serviceReply != 0x94; // 0x94 = Error Response
    }

    private static byte[] PackGatewayCanFrame(ushort canId11Bit, ReadOnlySpan<byte> data)
    {
        var frame = new byte[14];
        frame[0] = (byte)'D';
        frame[1] = (byte)'N';
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)(canId11Bit & 0x07FF));
        var dlc = (byte)Math.Min(8, data.Length);
        frame[4] = dlc;
        data[..dlc].CopyTo(frame.AsSpan(5, dlc));

        byte xor = 0;
        for (var i = 0; i < 13; i++) xor ^= frame[i];
        frame[13] = xor;
        return frame;
    }

    private static bool TryUnpackGatewayCanFrame(ReadOnlySpan<byte> frame, out ushort canId, out byte[] data)
    {
        canId = 0;
        data = [];
        if (frame.Length != 14 || frame[0] != (byte)'D' || frame[1] != (byte)'N') return false;

        byte xor = 0;
        for (var i = 0; i < 13; i++) xor ^= frame[i];
        if (xor != frame[13]) return false;

        canId = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(2, 2)) & 0x07FF);
        var dlc = frame[4];
        if (dlc > 8) return false;
        data = frame.Slice(5, dlc).ToArray();
        return true;
    }
}

public sealed class DeviceNetFieldDriver : IFieldDriverPlugin
{
    private readonly Lock _sync = new();
    private readonly byte[] _polledMacs = [5, 11, 22];
    private int _roundRobinIdx;
    private long _txFrames;
    private long _rxFrames;
    private long _errors;
    private string _lastHex = "";
    private string _lastActivity = "Initialized (ODVA DeviceNet 500kbps Scanner MAC#00)";
    private List<DeviceNetNodeSnapshot> _nodes = [];

    public FieldDriverSpec Spec { get; }

    public DeviceNetFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        UpdateNodeTable(0, 0);
    }

    public IReadOnlyList<DeviceNetNodeSnapshot> GetNodes()
    {
        lock (_sync) return _nodes.ToList();
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        var doWord = (ushort)(ctx.Bus.ReadDoMask() & 0xFFFF);
        var diWord = (ushort)(ctx.Bus.ReadDiMask() & 0xFFFF);

        byte targetMac;
        lock (_sync)
        {
            targetMac = _polledMacs[_roundRobinIdx % _polledMacs.Length];
            _roundRobinIdx++;
        }

        Span<byte> outAssy150 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(outAssy150[..2], doWord);
        outAssy150[2] = targetMac;
        outAssy150[3] = 0x01; // Run/Idle Header = Run

        var tx = DeviceNetCodec.BuildPollIoCommandFrame(targetMac, outAssy150);
        lock (_sync)
        {
            _txFrames++;
            _lastHex = Convert.ToHexString(tx);
        }

        if (Spec.UseLoopbackSimulation)
        {
            Span<byte> inAssy100 = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(inAssy100[..2], diWord);
            inAssy100[2] = 0x00; // Device status OK
            inAssy100[3] = targetMac;

            var rx = DeviceNetCodec.SimulatePollIoResponseFrame(targetMac, inAssy100);
            if (DeviceNetCodec.TryParsePollIoResponse(rx, out var rxMac, out var rxCanId, out var inBytes) && rxMac == targetMac)
            {
                var inVal = inBytes.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(inBytes) : (ushort)0;
                lock (_sync)
                {
                    _rxFrames++;
                    _lastActivity = $"Group2 Poll MAC#{rxMac:D2} OK (CAN_ID=0x{rxCanId:X3}, Out150=0x{doWord:X4}, In100=0x{inVal:X4})";
                    UpdateNodeTable(doWord, inVal);
                }
            }
            else
            {
                lock (_sync) _errors++;
            }
        }
    }

    private void UpdateNodeTable(ushort doWord, ushort diWord)
    {
        _nodes =
        [
            new(0, "Allen-Bradley 1756-DNB Scanner", "Scanner Master", "Master (500 kbps)", 0x000, "-", "-", "ESTABLISHED"),
            new(5, "SMC EX260-SDN1 Solenoid Manifold", "Pneumatic Valve Island", "Group 2 Poll (Assy 150)", DeviceNetCodec.GetGroup2PollCommandCanId(5), "0x0001", $"0x{doWord:X4}", "I/O POLLING"),
            new(11, "OMRON DRT2-ID16 Photo Sensor Terminal", "Generic Discrete I/O", "Group 2 Poll (Assy 100)", DeviceNetCodec.GetGroup2PollResponseCanId(11), $"0x{diWord:X4}", "0x0000", "I/O POLLING"),
            new(22, "Keyence NU-DN1 Laser Sensor Unit", "Process Gauge", "Explicit CIP (0x0E/0x04)", DeviceNetCodec.GetGroup2ExplicitReqCanId(22), "0x01F4", "0x0001", "ONLINE")
        ];
    }

    public DriverTelemetrySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new(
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
        }
    }

    public void Dispose() { }
}

// =================================================================================================
// 3. PROFINET IO Real-Time (IEC 61158 EtherType 0x8892, FrameID 0x8000 RT_CLASS_1 + DCP 0xFEFE)
// =================================================================================================

public sealed record ProfinetSlotSnapshot(
    string StationName,
    int Slot,
    int Subslot,
    string ModuleIdent,
    string Direction,
    string IopsStatus,
    string DataPreviewHex,
    ushort CycleCounter);

/// <summary>
/// PROFINET IO RT_CLASS_1 Cyclic Frame &amp; DCP Identify Codec (EtherType 0x8892).
/// </summary>
public static class ProfinetIoRtCodec
{
    public const ushort EtherTypeProfinet = 0x8892;
    public const ushort FrameIdRtClass1Base = 0x8000;
    public const ushort FrameIdDcpIdentifyReq = 0xFEFE;
    public const byte IoPsGood = 0x80;
    public const byte ApduDataStatusHealthyRun = 0x35; // Primary(0x01) | DataValid(0x04) | Run(0x10) | StationOK(0x20)

    public static byte[] BuildRtCyclicFrame(
        ushort frameId,
        ushort cycleCounter,
        ushort processWord0,
        ushort processWord1,
        short servoSetpointX,
        short servoSetpointZ,
        byte dataStatus = ApduDataStatusHealthyRun)
    {
        // Ethernet Header: DstMAC(6) + SrcMAC(6) + EtherType(2) = 14 bytes
        // PROFINET RT PDU: FrameID(2) + C_SDU(40 bytes min) + CycleCounter(2) + DataStatus(1) + TransferStatus(1) = 46 bytes -> Total 60 bytes
        var frame = new byte[60];

        // Destination MAC (Siemens ET200SP IO-Device OUI 00:0E:8C:AA:10:01)
        frame[0] = 0x00; frame[1] = 0x0E; frame[2] = 0x8C; frame[3] = 0xAA; frame[4] = 0x10; frame[5] = 0x01;
        // Source MAC (FactoryBuilder IO-Controller 02:FB:00:00:00:01)
        frame[6] = 0x02; frame[7] = 0xFB; frame[8] = 0x00; frame[9] = 0x00; frame[10] = 0x00; frame[11] = 0x01;

        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12, 2), EtherTypeProfinet);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(14, 2), frameId);

        // Slot 0 DAP IOCS
        frame[16] = IoPsGood;
        // Slot 1 Input Submodule IOCS
        frame[17] = IoPsGood;
        // Slot 2 DQ 16x24VDC Output Data (2B) + IOPS
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(18, 2), processWord0);
        frame[20] = IoPsGood;
        // Slot 3 Aux Word + SINAMICS Telegram 105 Setpoints + IOPS
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(21, 2), processWord1);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(23, 2), (ushort)servoSetpointX);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(25, 2), (ushort)servoSetpointZ);
        frame[27] = IoPsGood;

        // Remaining C_SDU zero-padded up to byte 55
        // APDU Status Trailer [56..59]
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(56, 2), cycleCounter);
        frame[58] = dataStatus;
        frame[59] = 0x00; // TransferStatus = OK
        return frame;
    }

    public static byte[] BuildDcpIdentifyRequestFrame(string stationNameOfStation)
    {
        var nameBytes = Encoding.ASCII.GetBytes(stationNameOfStation);
        var blockLen = nameBytes.Length;
        var paddedBlockLen = (blockLen % 2 == 0) ? blockLen : blockLen + 1;
        var dcpDataLen = 4 + paddedBlockLen; // Option(1) + Suboption(1) + BlockLen(2) + Name
        var totalLen = Math.Max(60, 16 + 10 + dcpDataLen);
        var frame = new byte[totalLen];

        // PROFINET Multicast DCP Identify MAC: 01-0E-CF-00-00-00
        frame[0] = 0x01; frame[1] = 0x0E; frame[2] = 0xCF; frame[3] = 0x00; frame[4] = 0x00; frame[5] = 0x00;
        frame[6] = 0x02; frame[7] = 0xFB; frame[8] = 0x00; frame[9] = 0x00; frame[10] = 0x00; frame[11] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12, 2), EtherTypeProfinet);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(14, 2), FrameIdDcpIdentifyReq);

        // DCP Header: ServiceId=0x05(Identify), ServiceType=0x00(Request), Xid(4B), ResponseDelay(2B), DCPDataLength(2B)
        frame[16] = 0x05;
        frame[17] = 0x00;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(18, 4), 0x01020304);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(22, 2), 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(24, 2), (ushort)dcpDataLen);

        // Block: DeviceProperties(0x02), Suboption NameOfStation(0x02)
        frame[26] = 0x02;
        frame[27] = 0x02;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(28, 2), (ushort)blockLen);
        nameBytes.CopyTo(frame.AsSpan(30, blockLen));
        return frame;
    }

    public static bool TryParseRtCyclicFrame(
        ReadOnlySpan<byte> frame,
        out ushort frameId,
        out ushort cycleCounter,
        out byte dataStatus,
        out ushort word0,
        out bool providerGood)
    {
        frameId = 0;
        cycleCounter = 0;
        dataStatus = 0;
        word0 = 0;
        providerGood = false;

        if (frame.Length < 60) return false;
        var etherType = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(12, 2));
        if (etherType != EtherTypeProfinet) return false;

        frameId = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(14, 2));
        if (frameId < FrameIdRtClass1Base || frameId > 0xFBFF) return false;

        word0 = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(18, 2));
        var iops = frame[20];
        cycleCounter = BinaryPrimitives.ReadUInt16BigEndian(frame[^4..^2]);
        dataStatus = frame[^2];
        var transferStatus = frame[^1];

        providerGood = iops == IoPsGood && (dataStatus & 0x35) == 0x35 && transferStatus == 0x00;
        return true;
    }
}

public sealed class ProfinetIoFieldDriver : IFieldDriverPlugin
{
    private readonly Lock _sync = new();
    private ushort _cycleCounter = 32;
    private long _txFrames;
    private long _rxFrames;
    private long _errors;
    private string _lastHex = "";
    private string _lastActivity = "Initialized (PROFINET IO RT_CLASS_1 EtherType 0x8892)";
    private List<ProfinetSlotSnapshot> _slots = [];

    public FieldDriverSpec Spec { get; }

    public ProfinetIoFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        UpdateSlotSnapshots(0, 0, 0, 0, 32);
    }

    public IReadOnlyList<ProfinetSlotSnapshot> GetSlots()
    {
        lock (_sync) return _slots.ToList();
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        var doWord = (ushort)(ctx.Bus.ReadDoMask() & 0xFFFF);
        var diWord = (ushort)(ctx.Bus.ReadDiMask() & 0xFFFF);
        var xSet = ctx.Axes.TryGetValue("Axis_X", out var axX) ? (short)Math.Clamp(axX.ActualPos * 10.0, -32000, 32000) : (short)0;
        var zSet = ctx.Axes.TryGetValue("Axis_Z", out var axZ) ? (short)Math.Clamp(axZ.ActualPos * 10.0, -32000, 32000) : (short)0;

        ushort cyc;
        lock (_sync)
        {
            _cycleCounter = unchecked((ushort)(_cycleCounter + 32)); // 32 * 31.25us = 1.0ms IRT/RT base
            cyc = _cycleCounter;
        }

        var tx = ProfinetIoRtCodec.BuildRtCyclicFrame(0x8000, cyc, doWord, diWord, xSet, zSet);
        lock (_sync)
        {
            _txFrames++;
            _lastHex = Convert.ToHexString(tx);
        }

        if (Spec.UseLoopbackSimulation)
        {
            var rx = ProfinetIoRtCodec.BuildRtCyclicFrame(0x8001, cyc, diWord, doWord, xSet, zSet);
            if (ProfinetIoRtCodec.TryParseRtCyclicFrame(rx, out var rxFid, out var rxCyc, out var ds, out _, out var good) && good)
            {
                lock (_sync)
                {
                    _rxFrames++;
                    _lastActivity = $"PNIO RT FrameID=0x{rxFid:X4} OK (Cycle={rxCyc}, DataStatus=0x{ds:X2}, IOPS=0x80 GOOD)";
                    UpdateSlotSnapshots(diWord, doWord, xSet, zSet, rxCyc);
                }
            }
            else
            {
                lock (_sync) _errors++;
            }
        }
    }

    private void UpdateSlotSnapshots(ushort diWord, ushort doWord, short xSet, short zSet, ushort cyc)
    {
        _slots =
        [
            new("et200sp-cell01", 0, 1, "IM 155-6 PN HF (DAP V4.2)", "System", "0x80 GOOD", "ARP/LLDP OK", cyc),
            new("et200sp-cell01", 1, 1, "DI 16x24VDC HF (6ES7131-6BH00)", "Input (2B)", "0x80 GOOD", $"0x{diWord:X4}", cyc),
            new("et200sp-cell01", 2, 1, "DQ 16x24VDC/0.5A HF (6ES7132-6BH00)", "Output (2B)", "0x80 GOOD", $"0x{doWord:X4}", cyc),
            new("sinamics-s210-ax", 1, 1, "SINAMICS S210 PN (Telegram 105)", "Drive PZD", "0x80 GOOD", $"X={xSet / 10.0:F1}mm, Z={zSet / 10.0:F1}mm", cyc)
        ];
    }

    public DriverTelemetrySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new(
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
        }
    }

    public void Dispose() { }
}

// =================================================================================================
// 4. FANUC FOCAS2 Ethernet CNC Protocol (TCP Port 8193 — 0xA0A0A0A0 Header, StatInfo, AbsPos, Spindle, PMC)
// =================================================================================================

public sealed record FanucFocasTelemetrySnapshot(
    string CncSeries,
    string ActiveProgram,
    string CncMode,
    string RunState,
    bool EmergencyActive,
    bool CncAlarmActive,
    double AbsXMm,
    double AbsYMm,
    double AbsZMm,
    int ActualSpindleRpm,
    double SpindleLoadPct,
    int FeedRateMmMin,
    string PmcG0008Hex,
    string PmcR0100Hex,
    short FocasReturnCode);

/// <summary>
/// FANUC FOCAS2 Ethernet Packet Codec (10-Byte Encapsulation Header 0xA0A0A0A0 + FlibHndl3 &amp; CNC Read Blocks).
/// </summary>
public static class FanucFocasCodec
{
    public const uint MagicPreamble = 0xA0A0A0A0;
    public const int DefaultTcpPort = 8193;
    public const short EwOk = 0;

    public static byte[] BuildFlibHndl3ConnectFrame()
    {
        // Standard 12-byte FOCAS2 TCP Session Open Request: A0 A0 A0 A0 00 01 01 01 00 02 00 02
        return [0xA0, 0xA0, 0xA0, 0xA0, 0x00, 0x01, 0x01, 0x01, 0x00, 0x02, 0x00, 0x02];
    }

    public static byte[] SimulateFlibHndl3ConnectAckFrame(ushort sessionHandle = 0x0001)
    {
        var resp = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(0, 4), MagicPreamble);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(6, 2), 0x0102); // Connect Ack
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(8, 2), 0x0002);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(10, 2), sessionHandle);
        return resp;
    }

    public static byte[] BuildCncStatusAndPosRequestFrame(ushort invokeId, ushort pmcR0100CommandWord)
    {
        // 10-byte FOCAS2 Header + 10-byte Sub-Request Block (cnc_statinfo + cnc_abs + cnc_acts + pmc_wrpmcrng)
        var frame = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), MagicPreamble);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6, 2), 0x2101); // FOCAS2 Function Request
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8, 2), 10);     // Payload length = 10B

        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10, 2), invokeId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12, 2), 0x0018); // Func: Composite StatInfo + AbsPos + Spindle
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(14, 2), 0x0005); // PMC Address Kind: R-Relay
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(16, 2), 100);    // R0100
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(18, 2), pmcR0100CommandWord);
        return frame;
    }

    public static byte[] SimulateCncStatusAndPosResponseFrame(
        ushort invokeId,
        short ewResult,
        ushort progNumber,
        byte autMode,
        byte runMode,
        byte emergencyFlag,
        byte alarmFlag,
        int absXUm,
        int absYUm,
        int absZUm,
        int spindleRpm,
        ushort spindleLoadDeciPct,
        int feedMmMin,
        ushort pmcG0008Word,
        ushort pmcR0100Echo)
    {
        const int bodyLen = 34;
        var resp = new byte[10 + bodyLen];
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(0, 4), MagicPreamble);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(6, 2), 0x2102); // FOCAS2 Function Reply
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(8, 2), bodyLen);

        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(10, 2), invokeId);
        BinaryPrimitives.WriteInt16BigEndian(resp.AsSpan(12, 2), ewResult);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(14, 2), progNumber);
        resp[16] = autMode;       // 1=MDI, 2=MEM, 4=EDIT, 5=HND, 6=JOG
        resp[17] = runMode;       // 0=STOP, 2=HOLD, 3=STaRT
        resp[18] = emergencyFlag; // 0=Normal, 1=EMG
        resp[19] = alarmFlag;     // 0=No Alarm, 1=ALM
        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(20, 4), absXUm);
        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(24, 4), absYUm);
        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(28, 4), absZUm);
        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(32, 4), spindleRpm);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(36, 2), spindleLoadDeciPct);
        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(38, 4), feedMmMin);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(42, 2), (ushort)(pmcG0008Word ^ pmcR0100Echo));
        return resp;
    }

    public static bool TryParseCncStatusAndPosResponse(
        ReadOnlySpan<byte> frame,
        out ushort invokeId,
        out FanucFocasTelemetrySnapshot snapshot)
    {
        invokeId = 0;
        snapshot = DefaultSnapshot();
        if (frame.Length < 44) return false;

        var magic = BinaryPrimitives.ReadUInt32BigEndian(frame[..4]);
        var pktType = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(6, 2));
        var payloadLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(8, 2));
        if (magic != MagicPreamble || pktType != 0x2102 || frame.Length < 10 + payloadLen) return false;

        invokeId = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(10, 2));
        var ewCode = BinaryPrimitives.ReadInt16BigEndian(frame.Slice(12, 2));
        var progNo = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(14, 2));
        var aut = frame[16];
        var run = frame[17];
        var emg = frame[18];
        var alm = frame[19];
        var xUm = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(20, 4));
        var yUm = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(24, 4));
        var zUm = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(28, 4));
        var rpm = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(32, 4));
        var loadDeci = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(36, 2));
        var feed = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(38, 4));
        var pmcWord = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(42, 2));

        var modeStr = aut switch
        {
            1 => "MDI",
            2 => "MEM",
            4 => "EDIT",
            5 => "HND",
            6 => "JOG",
            _ => "MEM"
        };
        var runStr = run switch
        {
            0 => "STOP",
            2 => "HOLD",
            3 => "STaRT",
            _ => "READY"
        };

        snapshot = new FanucFocasTelemetrySnapshot(
            "FANUC Series 31i-MODEL B5",
            $"O{progNo:D4}",
            modeStr,
            runStr,
            emg != 0,
            alm != 0,
            Math.Round(xUm / 1000.0, 3),
            Math.Round(yUm / 1000.0, 3),
            Math.Round(zUm / 1000.0, 3),
            rpm,
            Math.Round(loadDeci / 10.0, 1),
            feed,
            emg != 0 ? "0x0000 (*ESP=0)" : "0x0010 (*ESP=1)",
            $"0x{pmcWord:X4}",
            ewCode);
        return ewCode == EwOk;
    }

    public static FanucFocasTelemetrySnapshot DefaultSnapshot() => new(
        "FANUC Series 31i-MODEL B5",
        "O1024",
        "MEM",
        "STOP",
        false,
        false,
        0.0,
        0.0,
        0.0,
        0,
        0.0,
        0,
        "0x0010 (*ESP=1)",
        "0x0000",
        EwOk);
}

public sealed class FanucFocasFieldDriver : IFieldDriverPlugin
{
    private readonly Lock _sync = new();
    private ushort _invokeSeq = 1;
    private long _txFrames;
    private long _rxFrames;
    private long _errors;
    private string _lastHex = "";
    private string _lastActivity = "Initialized (FANUC FOCAS2 TCP Port 8193)";
    private FanucFocasTelemetrySnapshot _latestCnc = FanucFocasCodec.DefaultSnapshot();

    public FieldDriverSpec Spec { get; }

    public FanucFocasFieldDriver(FieldDriverSpec spec) => Spec = spec;

    public FanucFocasTelemetrySnapshot GetCncTelemetry()
    {
        lock (_sync) return _latestCnc;
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        var estop = ctx.Bus.IsEStopLatched;
        var hasAlarm = ctx.Alarms.HasAnyAlarm;
        var doWord = (ushort)(ctx.Bus.ReadDoMask() & 0xFFFF);

        var xAxis = ctx.Axes.Values.FirstOrDefault();
        var zAxis = ctx.Axes.Values.Skip(1).FirstOrDefault();
        var isMoving = ctx.Axes.Values.Any(a => a.IsBusy);

        var xUm = (int)Math.Round((xAxis?.ActualPos ?? 0.0) * 1000.0);
        var yUm = (int)Math.Round((ctx.Axes.Values.Skip(2).FirstOrDefault()?.ActualPos ?? 0.0) * 1000.0);
        var zUm = (int)Math.Round((zAxis?.ActualPos ?? 0.0) * 1000.0);

        ushort inv;
        lock (_sync) inv = _invokeSeq++;

        var tx = FanucFocasCodec.BuildCncStatusAndPosRequestFrame(inv, doWord);
        lock (_sync)
        {
            _txFrames++;
            _lastHex = Convert.ToHexString(tx);
        }

        if (Spec.UseLoopbackSimulation)
        {
            byte runByte = estop ? (byte)0 : (isMoving || doWord != 0 ? (byte)3 : (byte)0);
            var rpm = estop ? 0 : (runByte == 3 ? 28500 + (inv % 7) * 15 : 3000);
            var loadDeci = (ushort)(estop ? 0 : (runByte == 3 ? 314 + (inv % 9) : 65));
            var feed = estop ? 0 : (isMoving ? 1800 : 0);

            var rx = FanucFocasCodec.SimulateCncStatusAndPosResponseFrame(
                inv,
                ewResult: FanucFocasCodec.EwOk,
                progNumber: 1024,
                autMode: 2, // MEM
                runMode: runByte,
                emergencyFlag: estop ? (byte)1 : (byte)0,
                alarmFlag: hasAlarm ? (byte)1 : (byte)0,
                absXUm: xUm,
                absYUm: yUm,
                absZUm: zUm,
                spindleRpm: rpm,
                spindleLoadDeciPct: loadDeci,
                feedMmMin: feed,
                pmcG0008Word: estop ? (ushort)0x0000 : (ushort)0x0010,
                pmcR0100Echo: doWord);

            if (FanucFocasCodec.TryParseCncStatusAndPosResponse(rx, out _, out var snap))
            {
                lock (_sync)
                {
                    _rxFrames++;
                    _latestCnc = snap;
                    _lastActivity = $"FOCAS2 EW_OK ({snap.ActiveProgram} {snap.CncMode}/{snap.RunState}, X={snap.AbsXMm:F3}, S={snap.ActualSpindleRpm}rpm)";
                }
            }
            else
            {
                lock (_sync) _errors++;
            }
        }
        else
        {
            TryPollLiveFocasTcp();
        }
    }

    private void TryPollLiveFocasTcp()
    {
        try
        {
            if (!NetworkEndpointHelper.TryParseHostPort(Spec.Endpoint, FanucFocasCodec.DefaultTcpPort, out var host, out var port))
            {
                lock (_sync) { _errors++; _lastActivity = $"Invalid FOCAS endpoint: {Spec.Endpoint}"; }
                return;
            }
            using var tcp = new TcpClient();
            var ar = tcp.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(120))
            {
                lock (_sync) { _errors++; _lastActivity = $"FOCAS2 TCP Connect Timeout ({host}:{port})"; }
                return;
            }
            tcp.EndConnect(ar);
            tcp.SendTimeout = 120;
            tcp.ReceiveTimeout = 120;
            var stream = tcp.GetStream();
            var openReq = FanucFocasCodec.BuildFlibHndl3ConnectFrame();
            stream.Write(openReq, 0, openReq.Length);
            var ackBuf = new byte[16];
            var read = stream.Read(ackBuf, 0, ackBuf.Length);
            if (read >= 10 && BinaryPrimitives.ReadUInt32BigEndian(ackBuf.AsSpan(0, 4)) == FanucFocasCodec.MagicPreamble)
            {
                lock (_sync)
                {
                    _rxFrames++;
                    _lastActivity = $"FOCAS2 Live Session Connected ({host}:{port})";
                }
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _errors++;
                _lastActivity = $"FOCAS2 TCP Standby ({ex.GetType().Name})";
            }
        }
    }

    public DriverTelemetrySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new(
                Spec.Id,
                Spec.Name,
                Spec.Protocol,
                Spec.Endpoint,
                Spec.Enabled,
                Spec.UseLoopbackSimulation,
                Spec.Enabled ? (Spec.UseLoopbackSimulation ? "LoopbackActive" : (_errors == 0 && _rxFrames > 0 ? "Online" : "Standby")) : "Disabled",
                _txFrames,
                _rxFrames,
                _errors,
                _lastHex,
                _lastActivity);
        }
    }

    public void Dispose() { }
}

internal static class NetworkEndpointHelper
{
    public static bool TryParseHostPort(string endpoint, int defaultPort, out string host, out int port)
    {
        host = "127.0.0.1";
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(endpoint)) return false;

        var trimmed = endpoint.Trim();
        var schemeIdx = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0) trimmed = trimmed[(schemeIdx + 3)..];
        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx >= 0) trimmed = trimmed[..slashIdx];

        var colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx > 0 && int.TryParse(trimmed[(colonIdx + 1)..], out var parsedPort) && parsedPort is > 0 and <= 65535)
        {
            host = trimmed[..colonIdx];
            port = parsedPort;
            return !string.IsNullOrWhiteSpace(host);
        }

        host = trimmed;
        return !string.IsNullOrWhiteSpace(host);
    }
}
