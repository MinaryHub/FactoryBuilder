using System.Buffers.Binary;
using System.Text;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Drivers.Protocols;

/// <summary>
/// Siemens S7 ISO-on-TCP (RFC 1006 TPKT + ISO 8073 COTP + S7Comm 0x32) Binary Frame Codec.
/// </summary>
public static class SiemensS7Codec
{
    public const byte S7ProtocolId = 0x32;
    public const byte RosctrJob = 0x01;
    public const byte RosctrAckData = 0x03;
    public const byte FuncWriteVar = 0x05;
    public const byte AreaDataBlock = 0x84;

    public static byte[] BuildWriteDbWordsFrame(ushort pduRef, ushort dbNumber, ushort startByteOffset, ReadOnlySpan<ushort> words)
    {
        var bytePayloadLen = words.Length * 2;
        const int paramLen = 14;
        var dataLen = 4 + bytePayloadLen;
        var totalLen = 4 + 3 + 10 + paramLen + dataLen; // TPKT(4) + COTP(3) + S7Header(10) + Param(14) + Data

        var frame = new byte[totalLen];
        // TPKT Header (RFC 1006)
        frame[0] = 0x03; // Version 3
        frame[1] = 0x00; // Reserved
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)totalLen);

        // COTP DT Data (ISO 8073)
        frame[4] = 0x02; // Header length
        frame[5] = 0xF0; // DT Data
        frame[6] = 0x80; // Last data unit (EOT)

        // S7Comm Job Header (10 bytes)
        frame[7] = S7ProtocolId;
        frame[8] = RosctrJob;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(9, 2), 0x0000); // Redundancy ID
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(11, 2), pduRef);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(13, 2), paramLen);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(15, 2), (ushort)dataLen);

        // S7 Parameter: Write Var (0x05), ItemCount=1, S7Any specification (0x12, 0x0A, 0x10)
        frame[17] = FuncWriteVar;
        frame[18] = 0x01; // 1 item
        frame[19] = 0x12; // Variable spec
        frame[20] = 0x0A; // Remaining length
        frame[21] = 0x10; // Syntax ID: S7ANY
        frame[22] = 0x04; // Transport size: WORD (2 bytes)
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(23, 2), (ushort)words.Length);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(25, 2), dbNumber);
        frame[27] = AreaDataBlock;
        var bitAddress = (uint)(startByteOffset * 8);
        frame[28] = (byte)((bitAddress >> 16) & 0xFF);
        frame[29] = (byte)((bitAddress >> 8) & 0xFF);
        frame[30] = (byte)(bitAddress & 0xFF);

        // S7 Data Item: ReturnCode(0x00), TransportSize(0x04 = Byte/Word/DWord in bits), BitLength, Payload
        frame[31] = 0x00;
        frame[32] = 0x04; // Bit-sized length indicator
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(33, 2), (ushort)(bytePayloadLen * 8));
        for (var i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(35 + i * 2, 2), words[i]);
        }

        return frame;
    }

    public static byte[] SimulateS7WriteAckResponse(ushort pduRef, byte itemReturnCode = 0xFF)
    {
        // TPKT(4) + COTP(3) + S7 Ack_Data Header(12) + Param(2) + Data(1) = 22 bytes
        var resp = new byte[22];
        resp[0] = 0x03;
        resp[1] = 0x00;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 22);
        resp[4] = 0x02;
        resp[5] = 0xF0;
        resp[6] = 0x80;

        resp[7] = S7ProtocolId;
        resp[8] = RosctrAckData;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(11, 2), pduRef);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(13, 2), 2); // Param len
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(15, 2), 1); // Data len
        resp[17] = 0x00; // Error class
        resp[18] = 0x00; // Error code
        resp[19] = FuncWriteVar;
        resp[20] = 0x01; // Item count
        resp[21] = itemReturnCode; // 0xFF = Success
        return resp;
    }

    public static bool TryParseS7WriteAck(ReadOnlySpan<byte> frame, out ushort pduRef, out bool accepted)
    {
        pduRef = 0;
        accepted = false;
        if (frame.Length < 22 || frame[0] != 0x03 || frame[7] != S7ProtocolId || frame[8] != RosctrAckData)
        {
            return false;
        }
        pduRef = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(11, 2));
        var errClass = frame[17];
        var errCode = frame[18];
        var itemRet = frame[21];
        accepted = errClass == 0 && errCode == 0 && itemRet == 0xFF;
        return true;
    }
}

public sealed class SiemensS7FieldDriver(FieldDriverSpec spec) : PolledPlcFieldDriver(spec)
{
    private ushort _pduSeq = 1;

    protected override string ProtocolName => "Siemens S7";
    protected override string BitExample => "DB10.DBX0.0, M10.3, I0.0, Q0.0";
    protected override string WordExample => "DB10.DBW4, MW20, IW64, QW80";
    protected override string DoubleWordExample => "DB10.DBD8, MD20";
    protected override AddressParser ParseBit => PlcAddress.TryParseS7Bit;
    protected override AddressParser ParseWord => PlcAddress.TryParseS7Word;
    protected override AddressParser ParseDoubleWord => PlcAddress.TryParseS7DoubleWord;
    protected override PolledPlcIoClient CreateClient(PlcIoMap map) => new SiemensS7IoClient(Spec.Endpoint, map, Spec.PollIntervalMs);

    /// <summary>S7의 DINT는 항상 상위 워드가 먼저다. 프로젝트의 워드 순서 설정과 관계없이 PLC의 DINT 태그와 그대로 맞는다.</summary>
    protected override bool LowWordFirst(AxisMotionSpec motion) => false;

    protected override void LoopbackCycle(EquipmentRuntimeContext ctx)
    {
        var xMm10 = ctx.Axes.TryGetValue("Axis_X", out var axX) ? (short)Math.Clamp(axX.ActualPos * 10, -32000, 32000) : (short)0;
        var zMm10 = ctx.Axes.TryGetValue("Axis_Z", out var axZ) ? (short)Math.Clamp(axZ.ActualPos * 10, -32000, 32000) : (short)0;
        ReadOnlySpan<ushort> dbWords =
        [
            (ushort)(ctx.Bus.ReadDiMask() & 0xFFFF),
            (ushort)(ctx.Bus.ReadDoMask() & 0xFFFF),
            (ushort)xMm10,
            (ushort)zMm10
        ];

        var pdu = _pduSeq++;
        var tx = SiemensS7Codec.BuildWriteDbWordsFrame(pdu, dbNumber: 100, startByteOffset: 0, dbWords);
        LoopbackTx++;
        LoopbackHex = Convert.ToHexString(tx);

        var rx = SiemensS7Codec.SimulateS7WriteAckResponse(pdu, 0xFF);
        if (SiemensS7Codec.TryParseS7WriteAck(rx, out _, out var ok) && ok)
        {
            LoopbackRx++;
            Activity = $"S7Comm Write DB100.DBW0..6 OK (PDU #{pdu}, Ret=0xFF)";
        }
        else
        {
            LoopbackErrors++;
        }
    }
}

/// <summary>
/// LS Electric XGT FENet Dedicated Binary Protocol Codec ("LSIS-XGT" 20-byte Company Header, TCP Port 2004).
/// </summary>
public static class LsXgtFenetCodec
{
    private static ReadOnlySpan<byte> CompanySignature => "LSIS-XGT\0\0"u8;

    public static byte[] BuildContinuousWriteBytesFrame(ushort invokeId, string blockVariable, ReadOnlySpan<byte> data)
    {
        var varBytes = Encoding.ASCII.GetBytes(blockVariable); // e.g. "%DB0200"
        var bodyLen = 2 + 2 + 2 + 2 + 2 + varBytes.Length + 2 + data.Length;
        var frame = new byte[20 + bodyLen];

        CompanySignature.CopyTo(frame.AsSpan(0, 10));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(10, 2), 0x0000); // PLC Info
        frame[12] = 0xA0; // CPU Info: XGK/XGI
        frame[13] = 0x33; // Source of Frame: 0x33 = Client -> PLC
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(14, 2), invokeId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(16, 2), (ushort)bodyLen);
        frame[18] = 0x00; // FENet Slot/Base
        frame[19] = ComputeByteSum(frame.AsSpan(0, 19));

        var o = 20;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(o, 2), 0x0058); o += 2; // Command: Write Request
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(o, 2), 0x0014); o += 2; // DataType: Continuous Byte
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(o, 2), 0x0000); o += 2; // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(o, 2), 0x0001); o += 2; // Block Count = 1
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(o, 2), (ushort)varBytes.Length); o += 2;
        varBytes.CopyTo(frame.AsSpan(o, varBytes.Length)); o += varBytes.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(o, 2), (ushort)data.Length); o += 2;
        data.CopyTo(frame.AsSpan(o, data.Length));

        return frame;
    }

    public static byte[] SimulateXgtWriteAckResponse(ushort invokeId, ushort errorStatus = 0x0000)
    {
        const int bodyLen = 10; // Cmd(2)=0x0059 + Type(2)=0x0014 + Res(2) + ErrState(2) + BlockCnt(2)
        var resp = new byte[20 + bodyLen];
        CompanySignature.CopyTo(resp.AsSpan(0, 10));
        resp[12] = 0xA0;
        resp[13] = 0x11; // 0x11 = PLC Server -> Client
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(14, 2), invokeId);
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(16, 2), bodyLen);
        resp[19] = ComputeByteSum(resp.AsSpan(0, 19));

        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(20, 2), 0x0059); // Write Response
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(22, 2), 0x0014);
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(26, 2), errorStatus);
        BinaryPrimitives.WriteUInt16LittleEndian(resp.AsSpan(28, 2), 0x0001);
        return resp;
    }

    public static bool TryParseXgtWriteAck(ReadOnlySpan<byte> frame, out ushort invokeId, out ushort errorStatus)
    {
        invokeId = 0;
        errorStatus = 0xFFFF;
        if (frame.Length < 30 || !frame.Slice(0, 8).SequenceEqual("LSIS-XGT"u8) || frame[13] != 0x11)
        {
            return false;
        }
        invokeId = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(14, 2));
        var cmd = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(20, 2));
        if (cmd != 0x0059) return false;
        errorStatus = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(26, 2));
        return true;
    }

    private static byte ComputeByteSum(ReadOnlySpan<byte> headerBytes)
    {
        var sum = 0;
        foreach (var b in headerBytes) sum += b;
        return (byte)(sum & 0xFF);
    }
}

public sealed class LsXgtFenetFieldDriver(FieldDriverSpec spec) : PolledPlcFieldDriver(spec)
{
    private ushort _invokeId = 1;

    protected override string ProtocolName => "LS XGT";
    protected override string BitExample => "M0010A, D100.0, %MX160";
    protected override string WordExample => "D100, M0010, %DW100";
    protected override string DoubleWordExample => "D100, %DD50";
    protected override AddressParser ParseBit => PlcAddress.TryParseXgtBit;
    protected override AddressParser ParseWord => PlcAddress.TryParseXgtWord;
    protected override AddressParser ParseDoubleWord => PlcAddress.TryParseXgtDoubleWord;
    protected override PolledPlcIoClient CreateClient(PlcIoMap map) => new LsXgtIoClient(Spec.Endpoint, map, Spec.PollIntervalMs);

    protected override bool LowWordFirst(AxisMotionSpec motion) => !string.Equals(motion.WordOrder, "HighLow", StringComparison.OrdinalIgnoreCase);

    /// <summary>출력 워드는 PC가 통째로 쓴다. 같은 워드에서 입력을 읽으면 PLC가 켠 비트를 PC가 지우게 된다.</summary>
    protected override IEnumerable<string> CheckMap(PlcIoMap map)
    {
        var outputWords = map.Bits.Where(b => !b.IsInput).Select(b => (b.Address.Area, b.Address.Byte / 2)).ToHashSet();
        return map.Bits.Where(b => b.IsInput && outputWords.Contains((b.Address.Area, b.Address.Byte / 2)))
            .Select(b => $"입력 채널 {b.Channel}이(가) 출력과 같은 워드({b.Address.Area}{b.Address.Byte / 2})에 있습니다. 출력 워드는 PC 전용이어야 합니다.");
    }

    protected override void LoopbackCycle(EquipmentRuntimeContext ctx)
    {
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(0, 2), (ushort)(ctx.Bus.ReadDiMask() & 0xFFFF));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(2, 2), (ushort)(ctx.Bus.ReadDoMask() & 0xFFFF));
        var xVal = ctx.Axes.TryGetValue("Axis_X", out var axX) ? (short)Math.Clamp(axX.ActualPos * 10, -32000, 32000) : (short)0;
        var zVal = ctx.Axes.TryGetValue("Axis_Z", out var axZ) ? (short)Math.Clamp(axZ.ActualPos * 10, -32000, 32000) : (short)0;
        BinaryPrimitives.WriteInt16LittleEndian(payload.Slice(4, 2), xVal);
        BinaryPrimitives.WriteInt16LittleEndian(payload.Slice(6, 2), zVal);

        var inv = _invokeId++;
        var tx = LsXgtFenetCodec.BuildContinuousWriteBytesFrame(inv, "%DB0200", payload);
        LoopbackTx++;
        LoopbackHex = Convert.ToHexString(tx);

        var rx = LsXgtFenetCodec.SimulateXgtWriteAckResponse(inv, 0x0000);
        if (LsXgtFenetCodec.TryParseXgtWriteAck(rx, out _, out var err) && err == 0)
        {
            LoopbackRx++;
            Activity = $"XGT FENet Write %DB0200 (8B) OK (Invoke #{inv})";
        }
        else
        {
            LoopbackErrors++;
        }
    }
}

public sealed record OpcUaNodeValue(
    string NodeId,
    string BrowseName,
    string DataType,
    string Value,
    string Quality,
    DateTime SourceTimestampUtc);

/// <summary>
/// OPC-UA Binary TCP SecureConversation ("MSGF") & Equipment Information Model Node Bridge.
/// </summary>
public sealed class OpcUaFieldDriver : IFieldDriverPlugin
{
    private uint _seqNum = 1;
    private long _txFrames;
    private long _rxFrames;
    private readonly long _errors = 0;
    private string _lastHex = "";
    private string _lastActivity = "Initialized (opc.tcp AddressSpace Ready)";
    private List<OpcUaNodeValue> _nodes = [];
    private readonly Lock _nodeLock = new();

    public FieldDriverSpec Spec { get; }

    public OpcUaFieldDriver(FieldDriverSpec spec) => Spec = spec;

    public IReadOnlyList<OpcUaNodeValue> GetAddressSpaceSnapshot()
    {
        lock (_nodeLock) return _nodes.ToList();
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        var now = DateTime.UtcNow;
        var eqId = ctx.Project.Equipment.Id;
        var updatedNodes = new List<OpcUaNodeValue>
        {
            new($"ns=2;s={eqId}.System.ScanCount", "ScanCount", "UInt64", ctx.Bus.ScanCount.ToString(), "Good", now),
            new($"ns=2;s={eqId}.Safety.EStopLatched", "EStopLatched", "Boolean", ctx.Bus.IsEStopLatched.ToString(), ctx.Bus.IsEStopLatched ? "Uncertain" : "Good", now),
            new($"ns=2;s={eqId}.HAL.DI_BitMask", "DI_BitMask", "UInt64", $"0x{ctx.Bus.ReadDiMask():X8}", "Good", now),
            new($"ns=2;s={eqId}.HAL.DO_BitMask", "DO_BitMask", "UInt64", $"0x{ctx.Bus.ReadDoMask():X8}", "Good", now),
            new($"ns=2;s={eqId}.Recipe.ActiveId", "ActiveRecipeId", "String", ctx.Recipes.ActiveRecipe.Id, "Good", now)
        };

        foreach (var ax in ctx.Project.Axes)
        {
            var snap = ctx.Bus.ReadAxis(ax.AxisIndex);
            updatedNodes.Add(new($"ns=2;s={eqId}.Axes.{ax.Id}.ActualPos", $"{ax.Id}.ActualPos", "Double", $"{snap.ActualPos:F3} {ax.Unit}", "Good", now));
            updatedNodes.Add(new($"ns=2;s={eqId}.Axes.{ax.Id}.ActualVel", $"{ax.Id}.ActualVel", "Double", $"{snap.ActualVel:F1} {ax.Unit}/s", "Good", now));
        }

        foreach (var sig in ctx.GetSignalSnapshots())
        {
            updatedNodes.Add(new($"ns=2;s={eqId}.Handshakes.{sig.Id}", sig.Id, "Boolean", sig.Value.ToString(), "Good", now));
        }

        lock (_nodeLock)
        {
            _nodes = updatedNodes;
        }

        // Build OPC-UA Binary SecureConversation PublishNotification frame ("MSGF")
        var frame = BuildOpcUaPublishFrame(_seqNum++, (ushort)updatedNodes.Count, ctx.Bus.ReadDoMask());
        _txFrames++;
        _rxFrames++;
        _lastHex = Convert.ToHexString(frame);
        _lastActivity = $"OPC-UA PublishResponse ({updatedNodes.Count} MonitoredItems, Good)";
    }

    public static byte[] BuildOpcUaPublishFrame(uint sequenceNumber, ushort monitoredItemCount, ulong sampleMask)
    {
        // OPC-UA TCP Connection Protocol "MSGF" (28 bytes)
        var frame = new byte[28];
        frame[0] = (byte)'M';
        frame[1] = (byte)'S';
        frame[2] = (byte)'G';
        frame[3] = (byte)'F'; // Final chunk
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), 28); // MessageSize
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8, 4), 1);  // SecureChannelId
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12, 4), 1); // SecurityTokenId
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16, 4), sequenceNumber);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(20, 4), sequenceNumber); // RequestId
        // FourByteNodeId for PublishResponse (0x01, 0x00, 0x3D, 0x03 = Numeric 829) + count
        frame[24] = 0x01;
        frame[25] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(26, 2), (ushort)((monitoredItemCount ^ (ushort)(sampleMask & 0xFF)) | 0x0300));
        return frame;
    }

    public DriverTelemetrySnapshot GetSnapshot() => new(
        Spec.Id,
        Spec.Name,
        Spec.Protocol,
        Spec.Endpoint,
        Spec.Enabled,
        Spec.UseLoopbackSimulation,
        Spec.Enabled ? "AddressSpaceLive" : "Disabled",
        _txFrames,
        _rxFrames,
        _errors,
        _lastHex,
        _lastActivity);

    public void Dispose() { }
}
