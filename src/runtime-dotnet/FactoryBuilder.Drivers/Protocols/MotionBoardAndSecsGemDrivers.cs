using System.Buffers.Binary;
using System.Globalization;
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
/// SEMI E30 GEM Control State Model (VID ControlState: 1=EquipmentOffline, 4=OnlineLocal, 5=OnlineRemote).
/// </summary>
public enum GemControlState
{
    EquipmentOffline = 1,
    OnlineLocal = 4,
    OnlineRemote = 5
}

public sealed record SecsHostCommandResult(
    bool Accepted,
    byte HcackCode,
    string HcackLabel,
    string ControlState,
    string Message);

public sealed record SecsRecipeTransferResult(
    bool Accepted,
    byte Ackc7Code,
    string Ppid,
    string Message);

public sealed record SecsCarrierActionResult(
    bool Accepted,
    byte CaackCode,
    string CarrierId,
    string CarrierAction,
    string Message);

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
    private string _lastActivity = "HSMS SELECTED (ONLINE-REMOTE)";
    private GemControlState _controlState = GemControlState.OnlineRemote;

    public FieldDriverSpec Spec { get; }

    public GemControlState ControlState
    {
        get { lock (_sync) return _controlState; }
    }

    public SecsGemHsmsFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        // Record initial S1F13/S1F14 Establish Communications handshake on startup
        PublishEstablishComm();
    }

    public IReadOnlyList<SecsGemTraceEntry> RecentTraces
    {
        get { lock (_sync) return _traces.TakeLast(60).Reverse().ToList(); }
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        // Periodic HSMS Linktest / keepalive managed passively
    }

    public void SetControlState(GemControlState newState, string packMlState, string recipeId, int prodCount)
    {
        lock (_sync)
        {
            _controlState = newState;
        }

        if (newState == GemControlState.EquipmentOffline)
        {
            var req = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 15, waitBit: true, ++_sysBytes, []);
            RecordTrace("HOST->EQP", "S1F15", "Request OFF-LINE", "S1F15 W.", req, isTx: false);
            var rsp = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 16, waitBit: false, _sysBytes, [0x21, 0x01, 0x00]);
            RecordTrace("EQP->HOST", "S1F16", "OFF-LINE Acknowledge (OFLACK=0)", "S1F16\n<B 0x00>.", rsp, isTx: true);
        }
        else
        {
            var req = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 17, waitBit: true, ++_sysBytes, []);
            RecordTrace("HOST->EQP", "S1F17", "Request ON-LINE", "S1F17 W.", req, isTx: false);
            var rsp = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 18, waitBit: false, _sysBytes, [0x21, 0x01, 0x00]);
            RecordTrace("EQP->HOST", "S1F18", $"ON-LINE Ack ({newState})", "S1F18\n<B 0x00>.", rsp, isTx: true);
            PublishEventReport(1010, $"ControlState->{newState}", packMlState, recipeId, prodCount);
        }
    }

    public SecsHostCommandResult HandleHostRemoteCommand(
        string rcmd,
        IReadOnlyDictionary<string, string>? cpParams,
        Func<string, IReadOnlyDictionary<string, string>, (byte Hcack, string Detail)> executor)
    {
        var normalizedRcmd = (rcmd ?? "").Trim().ToUpperInvariant();
        var prms = cpParams ?? new Dictionary<string, string>();
        var currentCtrl = ControlState;

        var paramLines = new StringBuilder();
        foreach (var kv in prms)
        {
            paramLines.AppendLine($"    <L [2] <A \"{kv.Key}\"> <A \"{kv.Value}\">>");
        }

        var inboundBody = HsmsSecsCodec.EncodeAsciiItem($"RCMD:{normalizedRcmd}");
        var inboundHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 2, 41, waitBit: true, ++_sysBytes, inboundBody);
        var s2f41Sml =
            $"S2F41 W /* Host Command Send ({normalizedRcmd}) */\n" +
            $"<L [2]\n" +
            $"  <A \"{normalizedRcmd}\">\n" +
            $"  <L [{prms.Count}]\n" +
            paramLines +
            $"  >\n" +
            $">.";
        RecordTrace("HOST->EQP", "S2F41", $"RCMD {normalizedRcmd}", s2f41Sml, inboundHsms, isTx: false);

        if (currentCtrl != GemControlState.OnlineRemote)
        {
            const byte hcackBlocked = 0x02; // Cannot Perform Now (SEMI E5 Table)
            var rejHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 2, 42, waitBit: false, _sysBytes, [0x21, 0x01, hcackBlocked]);
            var rejSml =
                $"S2F42 /* Host Command Acknowledge */\n" +
                $"<L [2]\n" +
                $"  <B 0x02> /* HCACK = Cannot Perform Now (State={currentCtrl}, requires OnlineRemote) */\n" +
                $"  <L [0]>\n" +
                $">.";
            RecordTrace("EQP->HOST", "S2F42", $"HCACK=0x02 Rejected ({currentCtrl})", rejSml, rejHsms, isTx: true);
            return new SecsHostCommandResult(
                false,
                hcackBlocked,
                "HCACK_CANNOT_PERFORM_NOW",
                currentCtrl.ToString(),
                $"Host RCMD '{normalizedRcmd}' rejected (HCACK=0x02): Equipment is in '{currentCtrl}' mode (OnlineRemote required).");
        }

        var (hcack, detail) = executor(normalizedRcmd, prms);
        var ackLabel = hcack switch
        {
            0x00 => "HCACK_OK",
            0x01 => "HCACK_INVALID_COMMAND",
            0x02 => "HCACK_CANNOT_PERFORM_NOW",
            0x03 => "HCACK_PARAMETER_INVALID",
            0x04 => "HCACK_PERFORMED_LATER",
            _ => $"HCACK_0x{hcack:X2}"
        };

        var rspHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 2, 42, waitBit: false, _sysBytes, [0x21, 0x01, hcack]);
        var s2f42Sml =
            $"S2F42 /* Host Command Acknowledge */\n" +
            $"<L [2]\n" +
            $"  <B 0x{hcack:X2}> /* {ackLabel}: {detail} */\n" +
            $"  <L [0]>\n" +
            $">.";
        RecordTrace("EQP->HOST", "S2F42", $"{ackLabel} ({normalizedRcmd})", s2f42Sml, rspHsms, isTx: true);

        return new SecsHostCommandResult(hcack is 0x00 or 0x04, hcack, ackLabel, currentCtrl.ToString(), detail);
    }

    public SecsRecipeTransferResult HandleHostRecipeDownloadS7F3(
        string ppid,
        string? displayName,
        IReadOnlyDictionary<string, double> parameters,
        Func<RecipeSpec, (byte Ackc7, string Detail)> installer)
    {
        var cleanPpid = (ppid ?? "").Trim();
        var bodySummary = string.Join(", ", parameters.Select(kv => $"{kv.Key}={kv.Value.ToString("G", CultureInfo.InvariantCulture)}"));
        var reqHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 7, 3, waitBit: true, ++_sysBytes, HsmsSecsCodec.EncodeAsciiItem(cleanPpid));
        var s7f3Sml =
            $"S7F3 W /* Process Program Send */\n" +
            $"<L [2]\n" +
            $"  <A \"{cleanPpid}\"> /* PPID */\n" +
            $"  <A \"{{{bodySummary}}}\"> /* PPBODY */\n" +
            $">.";
        RecordTrace("HOST->EQP", "S7F3", $"PP Send ({cleanPpid})", s7f3Sml, reqHsms, isTx: false);

        if (ControlState == GemControlState.EquipmentOffline)
        {
            var rejHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 7, 4, waitBit: false, _sysBytes, [0x21, 0x01, 0x01]);
            RecordTrace("EQP->HOST", "S7F4", "ACKC7=0x01 Permission Denied (Offline)", "S7F4\n<B 0x01>.", rejHsms, isTx: true);
            return new SecsRecipeTransferResult(false, 0x01, cleanPpid, "Rejected S7F3 download: Equipment is Offline (ACKC7=0x01).");
        }

        if (string.IsNullOrWhiteSpace(cleanPpid))
        {
            var badHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 7, 4, waitBit: false, _sysBytes, [0x21, 0x01, 0x04]);
            RecordTrace("EQP->HOST", "S7F4", "ACKC7=0x04 PPID Empty", "S7F4\n<B 0x04>.", badHsms, isTx: true);
            return new SecsRecipeTransferResult(false, 0x04, cleanPpid, "PPID must not be empty (ACKC7=0x04).");
        }

        var spec = new RecipeSpec
        {
            Id = cleanPpid,
            Name = string.IsNullOrWhiteSpace(displayName) ? $"MES Host PP ({cleanPpid})" : displayName.Trim(),
            Parameters = new Dictionary<string, double>(parameters)
        };

        var (ackc7, detail) = installer(spec);
        var ackHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 7, 4, waitBit: false, _sysBytes, [0x21, 0x01, ackc7]);
        var s7f4Sml = $"S7F4 /* Process Program Acknowledge */\n<B 0x{ackc7:X2}> /* {(ackc7 == 0 ? "Accepted" : detail)} */.";
        RecordTrace("EQP->HOST", "S7F4", $"ACKC7=0x{ackc7:X2} ({cleanPpid})", s7f4Sml, ackHsms, isTx: true);

        return new SecsRecipeTransferResult(ackc7 == 0x00, ackc7, cleanPpid, detail);
    }

    public IReadOnlyList<string> PublishRecipeDirectoryS7F19(IReadOnlyList<RecipeSpec> recipes)
    {
        var ids = recipes.Select(r => r.Id).ToList();
        var reqHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 7, 19, waitBit: true, ++_sysBytes, []);
        RecordTrace("HOST->EQP", "S7F19", "Current EPPD Request", "S7F19 W.", reqHsms, isTx: false);

        var sb = new StringBuilder();
        sb.AppendLine($"S7F20 /* Current EPPD Data ({ids.Count} PPIDs) */");
        sb.AppendLine($"<L [{ids.Count}]");
        foreach (var id in ids)
        {
            sb.AppendLine($"  <A \"{id}\">");
        }
        sb.Append(">.");

        var rspHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 7, 20, waitBit: false, _sysBytes, HsmsSecsCodec.EncodeAsciiItem(string.Join(",", ids)));
        RecordTrace("EQP->HOST", "S7F20", $"EPPD List ({ids.Count} Recipes)", sb.ToString(), rspHsms, isTx: true);
        return ids;
    }

    public SecsCarrierActionResult HandleHostCarrierActionS3F17(
        string carrierAction,
        string carrierId,
        string lotId,
        IReadOnlyList<int> slotMap,
        Func<string, string, IReadOnlyList<int>, (bool Accepted, byte Caack, string Detail)> handler)
    {
        var act = (carrierAction ?? "ProceedWithCarrier").Trim();
        var cid = (carrierId ?? "FOUP-301A").Trim();
        var slotStr = string.Join(" ", slotMap);
        var reqHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 3, 17, waitBit: true, ++_sysBytes, HsmsSecsCodec.EncodeAsciiItem($"{act}:{cid}"));
        var s3f17Sml =
            $"S3F17 W /* Carrier Action Request (SEMI E87 CMS) */\n" +
            $"<L [5]\n" +
            $"  <U4 {_sysBytes}> /* DATAID */\n" +
            $"  <A \"{act}\"> /* CARRIERACTION */\n" +
            $"  <A \"{cid}\"> /* CARRIERSPEC */\n" +
            $"  <U1 1> /* PTN = LP1 */\n" +
            $"  <L [2]\n" +
            $"    <L [2] <A \"LOTID\"> <A \"{lotId}\">>\n" +
            $"    <L [2] <A \"SLOTMAP\"> <U1 [{slotMap.Count}] {slotStr}>>\n" +
            $"  >\n" +
            $">.";
        RecordTrace("HOST->EQP", "S3F17", $"CarrierAction {act} ({cid})", s3f17Sml, reqHsms, isTx: false);

        if (ControlState == GemControlState.EquipmentOffline)
        {
            var rejHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 3, 18, waitBit: false, _sysBytes, [0x21, 0x01, 0x02]);
            RecordTrace("EQP->HOST", "S3F18", "CAACK=0x02 Cannot Perform Now (Offline)", "S3F18\n<L [2] <B 0x02> <L [0]>>.", rejHsms, isTx: true);
            return new SecsCarrierActionResult(false, 0x02, cid, act, "Rejected S3F17 CarrierAction: Equipment is Offline (CAACK=0x02).");
        }

        var (accepted, caack, detail) = handler(act, cid, slotMap);
        var rspHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 3, 18, waitBit: false, _sysBytes, [0x21, 0x01, caack]);
        var s3f18Sml =
            $"S3F18 /* Carrier Action Acknowledge */\n" +
            $"<L [2]\n" +
            $"  <B 0x{caack:X2}> /* CAACK: {detail} */\n" +
            $"  <L [0]>\n" +
            $">.";
        RecordTrace("EQP->HOST", "S3F18", $"CAACK=0x{caack:X2} ({act})", s3f18Sml, rspHsms, isTx: true);

        return new SecsCarrierActionResult(accepted && caack == 0x00, caack, cid, act, detail);
    }

    public void PublishEstablishComm()
    {
        var body = HsmsSecsCodec.EncodeAsciiItem("FactoryBuilder_v1.4");
        var hsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 13, waitBit: true, ++_sysBytes, body);
        var smlReq = "S1F13 W /* Establish Communications Request */\n<L [2]\n  <A \"FactoryBuilder\">\n  <A \"1.4.0\">\n>.";
        RecordTrace("EQP->HOST", "S1F13", "Establish Communications Req", smlReq, hsms, isTx: true);

        var ackHsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 14, waitBit: false, _sysBytes, [0x21, 0x01, 0x00]);
        var smlRsp = "S1F14 /* Establish Communications Ack */\n<L [2]\n  <B 0x00> /* COMMACK = Accepted */\n  <L [2] <A \"MES_EAP_HOST\"> <A \"1.4\">>\n>.";
        RecordTrace("HOST->EQP", "S1F14", "Establish Communications Ack", smlRsp, ackHsms, isTx: false);
    }

    public void PublishEventReport(int ceid, string eventName, string packMlState, string recipeId, int prodCount)
    {
        if (ControlState == GemControlState.EquipmentOffline) return;

        var body = HsmsSecsCodec.EncodeAsciiItem($"{ceid}:{eventName}");
        var hsms = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 6, 11, waitBit: true, ++_sysBytes, body);
        var sml =
            $"S6F11 W /* Event Report Send ({eventName}) */\n" +
            $"<L [3]\n" +
            $"  <U4 {_sysBytes}> /* DATAID */\n" +
            $"  <U4 {ceid}> /* CEID */\n" +
            $"  <L [1]\n" +
            $"    <L [2] <U4 100> <L [4] <A \"{ControlState}\"> <A \"{packMlState}\"> <A \"{recipeId}\"> <U4 {prodCount}>>>\n" +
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
        if (ControlState == GemControlState.EquipmentOffline) return;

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

    public bool TriggerManualExchange(string kind, string recipeId, string packMlState, int prodCount, IReadOnlyList<RecipeSpec>? allRecipes = null)
    {
        switch (kind)
        {
            case "S1F1":
                var req = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 1, waitBit: true, ++_sysBytes, []);
                RecordTrace("EQP->HOST", "S1F1", "Are You There Request", "S1F1 W.", req, isTx: true);
                var rsp = HsmsSecsCodec.BuildHsmsDataFrame(0x0001, 1, 2, waitBit: false, _sysBytes, HsmsSecsCodec.EncodeAsciiItem(ControlState.ToString()));
                RecordTrace("HOST->EQP", "S1F2", "On Line Data", "S1F2\n<L [2] <A \"FactoryBuilder\"> <A \"1.4.0\">>.", rsp, isTx: false);
                return true;

            case "S1F13":
                PublishEstablishComm();
                return true;

            case "S6F11":
                PublishEventReport(9001, "ManualOperatorSnapshot", packMlState, recipeId, prodCount);
                return true;

            case "S7F19":
                PublishRecipeDirectoryS7F19(allRecipes ?? [new RecipeSpec { Id = recipeId }]);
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

    public DriverTelemetrySnapshot GetSnapshot()
    {
        var ctrl = ControlState;
        var stateLabel = !Spec.Enabled
            ? "Disabled"
            : ctrl switch
            {
                GemControlState.OnlineRemote => "HSMS ONLINE-REMOTE",
                GemControlState.OnlineLocal => "HSMS ONLINE-LOCAL",
                _ => "HSMS OFFLINE"
            };

        return new DriverTelemetrySnapshot(
            Spec.Id,
            Spec.Name,
            Spec.Protocol,
            Spec.Endpoint,
            Spec.Enabled,
            Spec.UseLoopbackSimulation,
            stateLabel,
            _txFrames,
            _rxFrames,
            0,
            _lastHex,
            _lastActivity);
    }

    public void Dispose() { }
}
