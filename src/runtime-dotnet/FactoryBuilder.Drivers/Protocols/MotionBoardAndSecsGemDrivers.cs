using System.Buffers.Binary;
using System.Text;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Drivers.Protocols;

/// <summary>
/// Motion Controller SDK Adapter (Ajinextek AXL / Beckhoff TwinCAT ADS Hal Bridge Pattern).
/// </summary>
public sealed class MotionBoardSdkFieldDriver : IFieldDriverPlugin
{
    private long _txFrames;
    private long _rxFrames;
    private string _lastActivity = "SDK Ring0 Ready";
    private string _lastHex = "";

    public FieldDriverSpec Spec { get; }

    public MotionBoardSdkFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;
        _txFrames++;
        _rxFrames++;

        // Build compact 16-byte PDO diagnostic frame [Axis0_ActualPos(f32), Axis1_ActualPos(f32), Flags(u32), ScanLow(u32)]
        Span<byte> pdo = stackalloc byte[16];
        var x = ctx.Axes.TryGetValue("Axis_X", out var axX) ? (float)axX.ActualPos : 0f;
        var z = ctx.Axes.TryGetValue("Axis_Z", out var axZ) ? (float)axZ.ActualPos : 0f;
        BinaryPrimitives.WriteSingleLittleEndian(pdo[..4], x);
        BinaryPrimitives.WriteSingleLittleEndian(pdo.Slice(4, 4), z);
        BinaryPrimitives.WriteUInt32LittleEndian(pdo.Slice(8, 4), ctx.Bus.IsEStopLatched ? 0xDEADu : 0x0001u);
        BinaryPrimitives.WriteUInt32LittleEndian(pdo.Slice(12, 4), (uint)(ctx.Bus.ScanCount & 0xFFFFFFFF));

        _lastHex = Convert.ToHexString(pdo);
        _lastActivity = $"PDO Sync Axes={ctx.Axes.Count} (X={x:F1}, Z={z:F1})";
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
        0,
        _lastHex,
        _lastActivity);

    public void Dispose() { }
}

/// <summary>
/// SEMI E37 HSMS (High-Speed SECS Message Services) + SEMI E5/E30 GEM Equipment Driver.
/// Encodes 10-byte HSMS headers + SECS-II items and logs SML (SECS Message Language) telegrams.
/// </summary>
public static class HsmsSecsCodec
{
    public static byte[] BuildHsmsDataFrame(ushort sessionId, byte stream, byte function, bool waitBit, uint systemBytes, ReadOnlySpan<byte> secsIiBody)
    {
        var msgLen = (uint)(10 + secsIiBody.Length);
        var frame = new byte[4 + msgLen];

        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), msgLen);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), sessionId);
        frame[6] = (byte)((waitBit ? 0x80 : 0x00) | (stream & 0x7F));
        frame[7] = function;
        frame[8] = 0x00; // PType = 0 (SECS-II Encoding)
        frame[9] = 0x00; // SType = 0 (Data Message)
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(10, 4), systemBytes);
        secsIiBody.CopyTo(frame.AsSpan(14));
        return frame;
    }

    public static byte[] EncodeAsciiItem(string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        var len = (byte)Math.Min(bytes.Length, 255);
        var item = new byte[2 + len];
        item[0] = 0x41; // Format 010000 (ASCII) | 1 length byte
        item[1] = len;
        bytes.AsSpan(0, len).CopyTo(item.AsSpan(2));
        return item;
    }
}

public sealed class SecsGemHsmsFieldDriver : IFieldDriverPlugin
{
    private readonly List<SecsGemTraceEntry> _traces = [];
    private readonly Lock _sync = new();
    private uint _sysBytes = 100;
    private long _txFrames;
    private long _rxFrames;
    private string _lastHex = "";
    private string _lastActivity = "HSMS SELECTED (COMM ESTABLISHED)";

    public FieldDriverSpec Spec { get; }

    public SecsGemHsmsFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        // Record initial S1F13/S1F14 Establish Communications handshake on startup
        PublishEstablishComm();
    }

    public IReadOnlyList<SecsGemTraceEntry> RecentTraces
    {
        get { lock (_sync) return _traces.TakeLast(50).Reverse().ToList(); }
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        // Periodic HSMS Linktest / keepalive every 50 cycles
    }

    public void PublishEstablishComm()
    {
        var body = HsmsSecsCodec.EncodeAsciiItem("FactoryBuilder_v0.3");
        var hsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 13, waitBit: true, ++_sysBytes, body);
        var smlReq = "S1F13 W /* Establish Communications Request */\n<L [2]\n  <A \"FactoryBuilder\">\n  <A \"0.3.0\">\n>.";
        RecordTrace("EQP->HOST", "S1F13", "Establish Communications Req", smlReq, hsms, isTx: true);

        var ackHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 14, waitBit: false, _sysBytes, [0x21, 0x01, 0x00]);
        var smlRsp = "S1F14 /* Establish Communications Ack */\n<L [2]\n  <B 0x00> /* COMMACK = Accepted */\n  <L [2] <A \"MES_HOST\"> <A \"1.0\">>\n>.";
        RecordTrace("HOST->EQP", "S1F14", "Establish Communications Ack", smlRsp, ackHsms, isTx: false);
    }

    public void PublishEventReport(int ceid, string eventName, string packMlState, string recipeId, int prodCount)
    {
        var body = HsmsSecsCodec.EncodeAsciiItem($"{ceid}:{eventName}");
        var hsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 6, 11, waitBit: true, ++_sysBytes, body);
        var sml =
            $"S6F11 W /* Event Report Send ({eventName}) */\n" +
            $"<L [3]\n" +
            $"  <U4 {_sysBytes}> /* DATAID */\n" +
            $"  <U4 {ceid}> /* CEID */\n" +
            $"  <L [1]\n" +
            $"    <L [2] <U4 100> <L [3] <A \"{packMlState}\"> <A \"{recipeId}\"> <U4 {prodCount}>>>\n" +
            $"  >\n" +
            $">.";
        RecordTrace("EQP->HOST", "S6F11", $"CEID {ceid} ({eventName})", sml, hsms, isTx: true);

        if (Spec.UseLoopbackSimulation)
        {
            var ack = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 6, 12, waitBit: false, _sysBytes, [0x21, 0x01, 0x00]);
            RecordTrace("HOST->EQP", "S6F12", "Event Report Acknowledge (ACKC6=0)", "S6F12\n<B 0x00>.", ack, isTx: false);
        }
    }

    public void PublishAlarmReport(int alarmCode, bool setAlarm, string alarmText)
    {
        var alcd = setAlarm ? "0x86" : "0x06";
        var safeText = alarmText.Length > 60 ? alarmText[..60] : alarmText;
        var body = HsmsSecsCodec.EncodeAsciiItem(safeText);
        var hsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 5, 1, waitBit: true, ++_sysBytes, body);
        var sml =
            $"S5F1 W /* Alarm Report Send */\n" +
            $"<L [3]\n" +
            $"  <B {alcd}> /* ALCD ({(setAlarm ? "SET" : "CLEAR")}) */\n" +
            $"  <U4 {alarmCode}> /* ALID */\n" +
            $"  <A \"{safeText}\"> /* ALTX */\n" +
            $">.";
        RecordTrace("EQP->HOST", "S5F1", $"ALID #{alarmCode} {(setAlarm ? "SET" : "CLR")}", sml, hsms, isTx: true);

        if (Spec.UseLoopbackSimulation)
        {
            var ack = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 5, 2, waitBit: false, _sysBytes, [0x21, 0x01, 0x00]);
            RecordTrace("HOST->EQP", "S5F2", "Alarm Report Acknowledge (ACKC5=0)", "S5F2\n<B 0x00>.", ack, isTx: false);
        }
    }

    public bool TriggerManualExchange(string kind, string recipeId, string packMlState, int prodCount)
    {
        switch (kind)
        {
            case "S1F1":
                var req = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 1, waitBit: true, ++_sysBytes, []);
                RecordTrace("EQP->HOST", "S1F1", "Are You There Request", "S1F1 W.", req, isTx: true);
                var rsp = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 2, waitBit: false, _sysBytes, HsmsSecsCodec.EncodeAsciiItem("ONLINE_REMOTE"));
                RecordTrace("HOST->EQP", "S1F2", "On Line Data", "S1F2\n<L [2] <A \"FactoryBuilder\"> <A \"0.3.0\">>.", rsp, isTx: false);
                return true;

            case "S1F13":
                PublishEstablishComm();
                return true;

            case "S6F11":
                PublishEventReport(9001, "ManualOperatorSnapshot", packMlState, recipeId, prodCount);
                return true;

            default:
                return false;
        }
    }

    private void RecordTrace(string dir, string sf, string title, string sml, byte[] hsmsBytes, bool isTx)
    {
        lock (_sync)
        {
            if (isTx) _txFrames++;
            else _rxFrames++;

            var hex = Convert.ToHexString(hsmsBytes.AsSpan(0, Math.Min(hsmsBytes.Length, 24)));
            _lastHex = hex;
            _lastActivity = $"{sf} {title}";
            _traces.Add(new SecsGemTraceEntry(DateTime.UtcNow, dir, sf, title, sml, hex));
            if (_traces.Count > 120) _traces.RemoveAt(0);
        }
    }

    public DriverTelemetrySnapshot GetSnapshot() => new(
        Spec.Id,
        Spec.Name,
        Spec.Protocol,
        Spec.Endpoint,
        Spec.Enabled,
        Spec.UseLoopbackSimulation,
        Spec.Enabled ? "HSMS SELECTED" : "Disabled",
        _txFrames,
        _rxFrames,
        0,
        _lastHex,
        _lastActivity);

    public void Dispose() { }
}
