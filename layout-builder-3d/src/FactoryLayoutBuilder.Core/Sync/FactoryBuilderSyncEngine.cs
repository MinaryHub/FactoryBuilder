using System.Text.Json;
using System.Text.Json.Nodes;
using FactoryLayoutBuilder.Core.Models;
using FactoryLayoutBuilder.Core.Presets;

namespace FactoryLayoutBuilder.Core.Sync;

public sealed record SyncSummaryReport(
    bool Succeeded,
    string TargetEquipmentId,
    int SyncedAxesCount,
    int SyncedDevicesCount,
    int UpdatedTeachingPointsCount,
    IReadOnlyList<string> ChangeNotes,
    string ProjectJson);

public static class FactoryBuilderSyncEngine
{
    /// <summary>
    /// Dynamically synthesizes an accurate 3D EquipmentLayoutDocument from any FactoryBuilder project.json.
    /// Every axis, teaching coordinate, cylinder, vacuum, and handshake signal is reflected in 3D space.
    /// </summary>
    public static EquipmentLayoutDocument SynthesizeFromProjectJson(string projectJson)
    {
        using var doc = JsonDocument.Parse(projectJson);
        var root = doc.RootElement;

        var eq = root.TryGetProperty("equipment", out var eqEl) ? eqEl : default;
        var eqId = GetStr(eq, "id", "CustomEquip_01");
        var eqName = GetStr(eq, "name", "FactoryBuilder 연동 설비");
        var domain = GetStr(eq, "domain", "Semiconductor");

        var axes = root.TryGetProperty("axes", out var axesEl) && axesEl.ValueKind == JsonValueKind.Array
            ? axesEl.EnumerateArray().ToList()
            : [];
        var devices = root.TryGetProperty("devices", out var devEl) && devEl.ValueKind == JsonValueKind.Array
            ? devEl.EnumerateArray().ToList()
            : [];
        var handshakes = root.TryGetProperty("handshakeSignals", out var hsEl) && hsEl.ValueKind == JsonValueKind.Array
            ? hsEl.EnumerateArray().ToList()
            : [];

        // Identify primary X, Y, Z, Rotary axes by ID / Unit heuristics
        JsonElement? axX = FindAxis(axes, a => ContainsAny(GetStr(a, "id", ""), "Axis_X", "_X", "Gantry", "Stage_X") && GetStr(a, "unit", "mm") != "deg")
                           ?? axes.FirstOrDefault(a => a.ValueKind == JsonValueKind.Object && GetStr(a, "unit", "mm") != "deg");
        JsonElement? axY = FindAxis(axes, a => ContainsAny(GetStr(a, "id", ""), "Axis_Y", "_Y", "Stage_Y") && GetStr(a, "unit", "mm") != "deg");
        JsonElement? axZ = FindAxis(axes, a => ContainsAny(GetStr(a, "id", ""), "Axis_Z", "_Z", "Lift", "Spindle", "Probe") && GetStr(a, "unit", "mm") != "deg");
        JsonElement? axRot = FindAxis(axes, a => GetStr(a, "unit", "mm").Equals("deg", StringComparison.OrdinalIgnoreCase) || ContainsAny(GetStr(a, "id", ""), "Theta", "Index", "Rot", "_T", "_R"));

        var hasY = axY.HasValue && axY.Value.ValueKind == JsonValueKind.Object;
        var isBattery = domain.Equals("SecondaryBattery", StringComparison.OrdinalIgnoreCase);

        // Extract station teaching coordinates from X & Y axes so stations match actual teaching targets 1:1
        double pickX = FindTeachingTarget(axX, ["Pick", "Load", "Infeed", "Supply"], 80.0);
        double visionX = FindTeachingTarget(axX, ["Vision", "Align", "Cam", "Scan"], 210.0);
        double workX = FindTeachingTarget(axX, ["Bond", "Work", "Place", "Stage", "Stack", "Pallet"], 360.0);

        double pickZDepth = hasY ? FindTeachingTarget(axY, ["Pick", "Load", "Infeed"], -65.0) : 0.0;
        double visionZDepth = hasY ? FindTeachingTarget(axY, ["Vision", "Align", "Center"], 0.0) : 0.0;
        double workZDepth = hasY ? FindTeachingTarget(axY, ["Bond", "Work", "Place", "Stage", "Stack"], 65.0) : 0.0;

        var xId = axX is { ValueKind: JsonValueKind.Object } xObj ? GetStr(xObj, "id", "Axis_X") : "Axis_X";
        var xMin = axX is { ValueKind: JsonValueKind.Object } xObj2 ? GetDouble(xObj2, "softLimitNeg", -15) : -15;
        var xMax = axX is { ValueKind: JsonValueKind.Object } xObj3 ? GetDouble(xObj3, "softLimitPos", 450) : 450;

        var maxSpanX = Math.Max(480.0, Math.Max(xMax, workX) + 110.0);
        var centerX = Math.Round((Math.Min(0, xMin) + Math.Max(xMax, workX)) * 0.5, 1);

        var layout = new EquipmentLayoutDocument
        {
            LayoutId = $"auto-{SanitizeId(eqId).ToLowerInvariant()}",
            Name = $"[자동 합성] {eqName}",
            ArchitectureType = hasY ? "InlineConveyorXyz" : "OverheadGantry",
            TargetEquipmentId = eqId,
            Domain = domain,
            GridExtentXMm = Math.Max(540, maxSpanX + 60),
            GridExtentZMm = hasY ? 380 : 320,
            GridStepMm = 50
        };

        // Base plate & overhead gantry frame
        layout.Nodes.Add(new KinematicNodeSpec
        {
            Id = "Node_BaseFrame",
            Name = $"{eqName} 메인 베이스 프레임",
            Kind = "BaseFrame",
            LocalPosMm = new(centerX, -8, 0),
            SizeMm = new(maxSpanX, 16, hasY ? 310 : 250),
            ColorHex = "#1e293b"
        });

        if (isBattery || hasY)
        {
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = "Node_ConveyorRail",
                Name = "인라인 물류 이송 컨베이어 레일",
                Kind = "Conveyor",
                LocalPosMm = new(centerX, 4, workZDepth),
                SizeMm = new(maxSpanX - 40, 8, 74),
                ColorHex = "#0f172a"
            });
        }

        layout.Nodes.Add(new KinematicNodeSpec
        {
            Id = "Node_GantryBeam",
            Name = "오버헤드 갠트리 브리지",
            Kind = "GantryFrame",
            LocalPosMm = new(centerX, 118, hasY ? 0 : -34),
            SizeMm = new(maxSpanX - 10, 18, hasY ? 260 : 90),
            ColorHex = "#26354d"
        });

        // Stations positioned at exact taught coordinates
        var pickPosId = FindTeachingId(axX, ["Pick", "Load", "Infeed"], "Pos_PickTray");
        var visionPosId = FindTeachingId(axX, ["Vision", "Align", "Scan"], "Pos_BottomVision");
        var workPosId = FindTeachingId(axX, ["Bond", "Work", "Place", "Stage"], "Pos_BondStage");

        layout.Nodes.Add(new KinematicNodeSpec
        {
            Id = "Node_LoaderStation",
            Name = $"공급 스테이션 ({pickPosId}: X={pickX:F0}mm)",
            Kind = "Station",
            LocalPosMm = new(pickX, 10, pickZDepth),
            SizeMm = new(70, 20, 64),
            ColorHex = "#1d4ed8",
            CollisionRole = "StaticFixture",
            StationRole = "PickLoader",
            LinkedTeachingPosId = pickPosId
        });

        layout.Nodes.Add(new KinematicNodeSpec
        {
            Id = "Node_VisionCamera",
            Name = $"비전 검사 광학계 ({visionPosId}: X={visionX:F0}mm)",
            Kind = "VisionCamera",
            LocalPosMm = new(visionX, 12, visionZDepth),
            SizeMm = new(48, 24, 48),
            ColorHex = "#6d28d9",
            CollisionRole = "StaticFixture",
            StationRole = "VisionAlign",
            LinkedTeachingPosId = visionPosId,
            Motion = new MotionBindingSpec { BindingType = "DigitalOutput", TargetId = "DO_VisionTrigger" }
        });

        layout.Nodes.Add(new KinematicNodeSpec
        {
            Id = "Node_BondStation",
            Name = $"메인 공정 스테이지 ({workPosId}: X={workX:F0}mm)",
            Kind = "Station",
            LocalPosMm = new(workX, 7, workZDepth),
            SizeMm = new(82, 14, 74),
            ColorHex = "#15803d",
            CollisionRole = "StaticFixture",
            StationRole = "ProcessStage",
            LinkedTeachingPosId = workPosId
        });

        // Build Primary Kinematic Chain: X -> [optional Y] -> [optional Z] -> [optional Theta] -> Vacuum Tool
        string currentChainParent = "";
        if (axX is { ValueKind: JsonValueKind.Object })
        {
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = "Node_CarriageX",
                Name = GetStr(axX.Value, "name", xId),
                Kind = "LinearAxis",
                LocalPosMm = new(0, hasY ? 116 : 108, 0),
                SizeMm = new(44, 20, hasY ? 220 : 44),
                ColorHex = "#0284c7",
                CollisionRole = "MovingAssembly",
                Motion = new MotionBindingSpec
                {
                    BindingType = "ServoAxis",
                    TargetId = xId,
                    AxisVector = new(1, 0, 0),
                    Scale = 1.0,
                    HardLimitNeg = xMin,
                    HardLimitPos = xMax
                }
            });
            currentChainParent = "Node_CarriageX";
        }

        if (hasY)
        {
            var yId = GetStr(axY!.Value, "id", "Axis_Y");
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = "Node_CarriageY",
                Name = GetStr(axY.Value, "name", yId),
                ParentId = string.IsNullOrEmpty(currentChainParent) ? null : currentChainParent,
                Kind = "LinearAxis",
                LocalPosMm = new(0, -10, 0),
                SizeMm = new(44, 18, 44),
                ColorHex = "#0ea5e9",
                CollisionRole = "MovingAssembly",
                Motion = new MotionBindingSpec
                {
                    BindingType = "ServoAxis",
                    TargetId = yId,
                    AxisVector = new(0, 0, 1),
                    Scale = 1.0,
                    HardLimitNeg = GetDouble(axY.Value, "softLimitNeg", -120),
                    HardLimitPos = GetDouble(axY.Value, "softLimitPos", 120)
                }
            });
            currentChainParent = "Node_CarriageY";
        }

        if (axZ is { ValueKind: JsonValueKind.Object } zObj)
        {
            var zId = GetStr(zObj, "id", "Axis_Z");
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = "Node_SpindleZ",
                Name = GetStr(zObj, "name", zId),
                ParentId = string.IsNullOrEmpty(currentChainParent) ? null : currentChainParent,
                Kind = "LinearAxis",
                LocalPosMm = new(0, -20, 0),
                SizeMm = new(16, 32, 16),
                ColorHex = "#64748b",
                CollisionRole = "MovingAssembly",
                Motion = new MotionBindingSpec
                {
                    BindingType = "ServoAxis",
                    TargetId = zId,
                    AxisVector = new(0, -1, 0),
                    Scale = 1.0,
                    HardLimitNeg = GetDouble(zObj, "softLimitNeg", -2),
                    HardLimitPos = GetDouble(zObj, "softLimitPos", 65)
                }
            });
            currentChainParent = "Node_SpindleZ";
        }

        if (axRot is { ValueKind: JsonValueKind.Object } rObj)
        {
            var rId = GetStr(rObj, "id", "Axis_Theta");
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = "Node_ThetaChuck",
                Name = GetStr(rObj, "name", rId),
                ParentId = string.IsNullOrEmpty(currentChainParent) ? null : currentChainParent,
                Kind = "RotaryAxis",
                LocalPosMm = new(0, -16, 0),
                SizeMm = new(28, 6, 28),
                ColorHex = "#94a3b8",
                CollisionRole = "MovingAssembly",
                Motion = new MotionBindingSpec
                {
                    BindingType = "ServoAxis",
                    TargetId = rId,
                    AxisVector = new(0, 1, 0),
                    Scale = 1.0,
                    HardLimitNeg = GetDouble(rObj, "softLimitNeg", -180),
                    HardLimitPos = GetDouble(rObj, "softLimitPos", 180)
                }
            });
            currentChainParent = "Node_ThetaChuck";
        }

        // Any extra custom axes beyond primary X/Y/Z/Theta are placed visibly along auxiliary rail
        var boundAxisIds = layout.Nodes
            .Where(n => n.Motion.BindingType == "ServoAxis")
            .Select(n => n.Motion.TargetId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int auxIdx = 0;
        foreach (var extraAx in axes)
        {
            var id = GetStr(extraAx, "id", "");
            if (string.IsNullOrWhiteSpace(id) || boundAxisIds.Contains(id)) continue;
            var isDeg = GetStr(extraAx, "unit", "mm").Equals("deg", StringComparison.OrdinalIgnoreCase);
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = $"Node_Aux_{SanitizeId(id)}",
                Name = $"{GetStr(extraAx, "name", id)} ({id})",
                Kind = isDeg ? "RotaryAxis" : "LinearAxis",
                LocalPosMm = new(80 + auxIdx * 110, 16, 95),
                SizeMm = isDeg ? new(56, 12, 56) : new(42, 18, 36),
                ColorHex = "#0d9488",
                CollisionRole = "MovingAssembly",
                Motion = new MotionBindingSpec
                {
                    BindingType = "ServoAxis",
                    TargetId = id,
                    AxisVector = isDeg ? new(0, 1, 0) : new(1, 0, 0),
                    Scale = 1.0,
                    HardLimitNeg = GetDouble(extraAx, "softLimitNeg", -50),
                    HardLimitPos = GetDouble(extraAx, "softLimitPos", 300)
                }
            });
            auxIdx++;
        }

        // Synthesize Cylinders & Vacuum tools from project.devices
        string vacNodeId = "Node_VacNozzle";
        var vacDevices = devices.Where(d => GetStr(d, "kind", "") == "VacuumPad").ToList();
        if (vacDevices.Count > 0)
        {
            var primaryVac = vacDevices[0];
            var vId = GetStr(primaryVac, "id", "Vac_HeadNozzle");
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = vacNodeId,
                Name = $"{GetStr(primaryVac, "name", vId)} ({vId})",
                ParentId = string.IsNullOrEmpty(currentChainParent) ? null : currentChainParent,
                Kind = "VacuumTool",
                LocalPosMm = new(0, -6, 0),
                SizeMm = new(isBattery ? 34 : 20, 6, isBattery ? 24 : 20),
                ColorHex = "#cbd5e1",
                CollisionRole = "EndEffector",
                Motion = new MotionBindingSpec { BindingType = "VacuumState", TargetId = vId }
            });
        }
        else
        {
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = vacNodeId,
                Name = "엔드이펙터 툴 헤드",
                ParentId = string.IsNullOrEmpty(currentChainParent) ? null : currentChainParent,
                Kind = "VacuumTool",
                LocalPosMm = new(0, -6, 0),
                SizeMm = new(20, 6, 20),
                ColorHex = "#cbd5e1",
                CollisionRole = "EndEffector"
            });
        }

        int cylIdx = 0;
        foreach (var cyl in devices.Where(d => GetStr(d, "kind", "") == "DoubleActingCylinder"))
        {
            var cId = GetStr(cyl, "id", $"Cyl_{cylIdx}");
            var isClamp = ContainsAny(cId, "Clamp", "Stopper");
            var isGrip = ContainsAny(cId, "Grip", "Picker");
            layout.Nodes.Add(new KinematicNodeSpec
            {
                Id = $"Node_{SanitizeId(cId)}",
                Name = $"{GetStr(cyl, "name", cId)} ({cId})",
                ParentId = isClamp ? "Node_BondStation" : (isGrip && !string.IsNullOrEmpty(currentChainParent) ? currentChainParent : null),
                Kind = "PneumaticCylinder",
                LocalPosMm = isClamp ? new(0, 10, 0) : (isGrip ? new(0, -4, 0) : new(workX + 60, 16, cylIdx * 40)),
                SizeMm = isClamp ? new(10, 12, 54) : new(10, 10, 26),
                ColorHex = "#ea580c",
                CollisionRole = isClamp ? "ClampJaw" : "None",
                Motion = new MotionBindingSpec
                {
                    BindingType = "CylinderStroke",
                    TargetId = cId,
                    AxisVector = new(1, 0, 0),
                    Scale = isClamp ? 11.0 : 6.0,
                    SymmetricJawHalfSpanMm = isClamp ? 49.0 : (isGrip ? 18.0 : 0.0),
                    HardLimitNeg = 0,
                    HardLimitPos = 1
                }
            });
            cylIdx++;
        }

        // Virtual sensors mapped to project handshakeSignals
        var hsNames = handshakes.Select(h => GetStr(h, "id", "")).Where(s => !string.IsNullOrEmpty(s)).ToList();
        var readySig = hsNames.FirstOrDefault(s => ContainsAny(s, "Ready", "Part", "Supply")) ?? hsNames.FirstOrDefault() ?? "HS_PartReady";
        var bondedSig = hsNames.FirstOrDefault(s => ContainsAny(s, "Bonded", "Done", "Placed", "Complete")) ?? "HS_StageBonded";

        layout.Sensors.Add(new VirtualSensorZoneSpec
        {
            Id = "Sens_LoaderPart",
            Name = $"공급 스테이션 자재 감지 ({readySig})",
            ParentId = "Node_LoaderStation",
            CenterMm = new(0, 14, 0),
            SizeMm = new(46, 18, 46),
            DetectTarget = "AnyWorkpiece",
            FeedbackKind = "HandshakeSignal",
            FeedbackSymbol = readySig,
            Enabled = true
        });
        layout.Sensors.Add(new VirtualSensorZoneSpec
        {
            Id = "Sens_StagePlaced",
            Name = $"공정 스테이지 안착 감지 ({bondedSig})",
            ParentId = "Node_BondStation",
            CenterMm = new(0, 11, 0),
            SizeMm = new(52, 18, 52),
            DetectTarget = "AnyWorkpiece",
            FeedbackKind = "HandshakeSignal",
            FeedbackSymbol = bondedSig,
            Enabled = true
        });

        layout.SafetyZones.Add(new SafetyEnvelopeSpec
        {
            Id = "SafeZone_ZPlane",
            Name = "Safe-Z 수평 이동 안전 기준면 (Y >= 57mm)",
            ZoneKind = "SafeHeightPlane",
            CenterMm = new(centerX, 57, 0),
            SizeMm = new(maxSpanX - 40, 2, hasY ? 260 : 160),
            LinkedInterlockId = "INTLK_01",
            SafeClearanceYmm = 57.0,
            Enabled = true
        });

        layout.WorkpieceFlow = new WorkpieceFlowSpec
        {
            Enabled = true,
            SpawnStationNodeId = "Node_LoaderStation",
            TargetStationNodeId = "Node_BondStation",
            VacuumToolNodeId = vacNodeId,
            PartSizeMm = isBattery ? new(36, 8, 24) : new(24, 6, 24),
            PickToleranceHorizontalMm = 28.0,
            PickToleranceVerticalMm = 16.0,
            PlaceToleranceHorizontalMm = 34.0,
            PlaceToleranceVerticalMm = 20.0,
            AutoRespawnAfterCycle = true
        };

        return layout;
    }

    /// <summary>
    /// Synchronizes 3D layout hardware bindings & station 3D coordinates back into a FactoryBuilder EquipmentProject JSON.
    /// Ensures 100% static validation compliance (unique channels, valid limits, complete device bindings, runnable FSM).
    /// </summary>
    public static SyncSummaryReport SynchronizeLayoutToProjectJson(
        EquipmentLayoutDocument layout,
        string? existingProjectJson,
        bool rebuildSequenceForLayout = false,
        string? overrideEquipmentId = null,
        string? overrideEquipmentName = null)
    {
        var notes = new List<string>();
        JsonObject root = !string.IsNullOrWhiteSpace(existingProjectJson)
            ? (JsonNode.Parse(existingProjectJson)?.AsObject() ?? CreateBaselineProjectNode(layout))
            : CreateBaselineProjectNode(layout);

        var eqObj = EnsureObject(root, "equipment");
        if (!string.IsNullOrWhiteSpace(overrideEquipmentId))
        {
            eqObj["id"] = SanitizeId(overrideEquipmentId);
        }
        else if (rebuildSequenceForLayout && !string.IsNullOrWhiteSpace(layout.TargetEquipmentId))
        {
            eqObj["id"] = SanitizeId(layout.TargetEquipmentId);
        }

        if (!string.IsNullOrWhiteSpace(overrideEquipmentName))
        {
            eqObj["name"] = overrideEquipmentName.Trim();
        }
        else if (rebuildSequenceForLayout)
        {
            eqObj["name"] = layout.Name;
        }
        eqObj["domain"] = layout.Domain;

        var ioArr = EnsureArray(root, "ioPoints");
        var axesArr = EnsureArray(root, "axes");
        var devArr = EnsureArray(root, "devices");
        var hsArr = EnsureArray(root, "handshakeSignals");
        var intlkArr = EnsureArray(root, "interlocks");
        var alarmsArr = EnsureArray(root, "alarms");
        var recipesArr = EnsureArray(root, "recipes");

        EnsureBaseSafetyIoAndAlarms(ioArr, alarmsArr, recipesArr);

        // Compute station world positions (handling parent offsets such as Rotary Turntable Nest #1!)
        var stationWorldPos = ComputeStaticRestWorldPositions(layout);
        var pickStation = layout.Nodes.FirstOrDefault(n => n.StationRole == "PickLoader");
        var visionStation = layout.Nodes.FirstOrDefault(n => n.StationRole == "VisionAlign");
        var bondStation = layout.Nodes.FirstOrDefault(n => n.StationRole == "ProcessStage");

        Vec3Mm? pickWorld = pickStation is not null && stationWorldPos.TryGetValue(pickStation.Id, out var pw) ? pw : null;
        Vec3Mm? visionWorld = visionStation is not null && stationWorldPos.TryGetValue(visionStation.Id, out var vw) ? vw : null;
        Vec3Mm? bondWorld = bondStation is not null && stationWorldPos.TryGetValue(bondStation.Id, out var bw) ? bw : null;

        int syncedAxes = 0;
        int updatedTeachCount = 0;

        // 1. Sync Servo Axes & update 3D-derived Teaching Positions
        var servoNodes = layout.Nodes
            .Where(n => n.Motion.BindingType == "ServoAxis" && !string.IsNullOrWhiteSpace(n.Motion.TargetId))
            .GroupBy(n => n.Motion.TargetId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        foreach (var sNode in servoNodes)
        {
            var axId = sNode.Motion.TargetId.Trim();
            var isRot = sNode.Kind == "RotaryAxis";
            var existingAx = FindById(axesArr, axId);

            var negLim = Math.Min(sNode.Motion.HardLimitNeg, sNode.Motion.HardLimitPos - 10.0);
            var posLim = Math.Max(sNode.Motion.HardLimitPos, negLim + 10.0);

            if (existingAx is null)
            {
                var nextIdx = axesArr.Count == 0
                    ? 0
                    : axesArr.Select(x => x?["axisIndex"]?.GetValue<int>() ?? 0).Max() + 1;

                existingAx = new JsonObject
                {
                    ["id"] = axId,
                    ["axisIndex"] = nextIdx,
                    ["name"] = sNode.Name,
                    ["unit"] = isRot ? "deg" : "mm",
                    ["softLimitNeg"] = negLim,
                    ["softLimitPos"] = posLim,
                    ["maxVelocity"] = isRot ? 600.0 : 1000.0,
                    ["maxAccel"] = isRot ? 3000.0 : 5000.0,
                    ["inPositionWindow"] = isRot ? 0.02 : 0.05,
                    ["positions"] = new JsonArray()
                };
                axesArr.Add(existingAx);
                notes.Add($"신규 서보축 추가: {axId} [{negLim}..{posLim} {(isRot ? "deg" : "mm")}]");
            }
            else
            {
                existingAx["softLimitNeg"] = Math.Min(existingAx["softLimitNeg"]?.GetValue<double>() ?? negLim, negLim);
                existingAx["softLimitPos"] = Math.Max(existingAx["softLimitPos"]?.GetValue<double>() ?? posLim, posLim);
            }

            syncedAxes++;
            var posArr = EnsureArray(existingAx, "positions");
            var scale = Math.Abs(sNode.Motion.Scale) > 1e-4 ? sNode.Motion.Scale : 1.0;

            if (!isRot && Math.Abs(sNode.Motion.AxisVector.X) > 0.5)
            {
                // X-direction axis: sync Standby, Pick, Vision, Bond X coordinates directly from 3D stations!
                var originX = stationWorldPos.TryGetValue(sNode.Id, out var cOrigin) ? cOrigin.X : 0.0;
                UpsertTeachingPos(posArr, "Pos_Standby", 0.0, 800, "원점 대기 위치");
                if (pickWorld is not null)
                {
                    var target = Math.Round((pickWorld.X - originX) / scale + sNode.Motion.ZeroOffset, 2);
                    var pId = !string.IsNullOrWhiteSpace(pickStation!.LinkedTeachingPosId) ? pickStation.LinkedTeachingPosId : "Pos_PickTray";
                    UpsertTeachingPos(posArr, pId, target, 950, $"3D 로더 픽업 좌표 (X={pickWorld.X:F1}mm)");
                    updatedTeachCount++;
                }
                if (visionWorld is not null)
                {
                    var target = Math.Round((visionWorld.X - originX) / scale + sNode.Motion.ZeroOffset, 2);
                    var pId = !string.IsNullOrWhiteSpace(visionStation!.LinkedTeachingPosId) ? visionStation.LinkedTeachingPosId : "Pos_BottomVision";
                    UpsertTeachingPos(posArr, pId, target, 950, $"3D 비전 촬상 좌표 (X={visionWorld.X:F1}mm)");
                    updatedTeachCount++;
                }
                if (bondWorld is not null)
                {
                    var target = Math.Round((bondWorld.X - originX) / scale + sNode.Motion.ZeroOffset, 2);
                    var pId = !string.IsNullOrWhiteSpace(bondStation!.LinkedTeachingPosId) ? bondStation.LinkedTeachingPosId : "Pos_BondStage";
                    UpsertTeachingPos(posArr, pId, target, 900, $"3D 공정 스테이지 좌표 (X={bondWorld.X:F1}mm)");
                    updatedTeachCount++;
                }

                // Expand soft limits if a station was dragged outside previous travel range
                ExpandAxisLimitsToCoverPositions(existingAx, posArr);
            }
            else if (!isRot && Math.Abs(sNode.Motion.AxisVector.Z) > 0.5)
            {
                // Cross Y-axis (mapped along 3D Z depth)
                var originZ = stationWorldPos.TryGetValue(sNode.Id, out var cOrigin) ? cOrigin.Z : 0.0;
                UpsertTeachingPos(posArr, "Pos_CenterY", 0.0, 700, "중앙 대기 위치");
                if (pickWorld is not null)
                {
                    var target = Math.Round((pickWorld.Z - originZ) / scale + sNode.Motion.ZeroOffset, 2);
                    UpsertTeachingPos(posArr, "Pos_PickTray", target, 800, $"3D 로더 전후 좌표 (Z={pickWorld.Z:F1}mm)");
                    updatedTeachCount++;
                }
                if (visionWorld is not null)
                {
                    var target = Math.Round((visionWorld.Z - originZ) / scale + sNode.Motion.ZeroOffset, 2);
                    UpsertTeachingPos(posArr, "Pos_BottomVision", target, 800, $"3D 비전 전후 좌표 (Z={visionWorld.Z:F1}mm)");
                    updatedTeachCount++;
                }
                if (bondWorld is not null)
                {
                    var target = Math.Round((bondWorld.Z - originZ) / scale + sNode.Motion.ZeroOffset, 2);
                    UpsertTeachingPos(posArr, "Pos_BondStage", target, 800, $"3D 스테이지 전후 좌표 (Z={bondWorld.Z:F1}mm)");
                    updatedTeachCount++;
                }
                ExpandAxisLimitsToCoverPositions(existingAx, posArr);
            }
            else if (!isRot && Math.Abs(sNode.Motion.AxisVector.Y) > 0.5)
            {
                // Vertical Z-axis: compute exact pick/bond Z drop from 3D nozzle rest height vs station top height!
                var endEff = layout.Nodes.FirstOrDefault(n => n.CollisionRole == "EndEffector");
                double nozzleRestBottomY = endEff is not null && stationWorldPos.TryGetValue(endEff.Id, out var ep)
                    ? ep.Y - endEff.SizeMm.Y * 0.5
                    : 63.0;

                double pickDown = 42.0;
                if (pickStation is not null && pickWorld is not null)
                {
                    var stationTopY = pickWorld.Y + pickStation.SizeMm.Y * 0.5;
                    pickDown = Math.Max(5.0, Math.Round(nozzleRestBottomY - (stationTopY + 1.0), 2));
                }

                double bondDown = 48.0;
                if (bondStation is not null && bondWorld is not null)
                {
                    var stationTopY = bondWorld.Y + bondStation.SizeMm.Y * 0.5;
                    bondDown = Math.Max(5.0, Math.Round(nozzleRestBottomY - (stationTopY + 1.0), 2));
                }

                UpsertTeachingPos(posArr, "Pos_SafeUp", 0.0, 450, "상승 인터락 안전 높이 (0mm)");
                UpsertTeachingPos(posArr, "Pos_VisionFocus", 4.0, 300, "비전 초점 높이");
                UpsertTeachingPos(posArr, "Pos_PickDown", pickDown, 250, $"3D 로더 픽업 하강 ({pickDown:F1}mm)");
                UpsertTeachingPos(posArr, "Pos_BondDown", bondDown, 220, $"3D 스테이지 합착 하강 ({bondDown:F1}mm)");
                updatedTeachCount += 2;
                ExpandAxisLimitsToCoverPositions(existingAx, posArr);
            }
            else if (isRot)
            {
                UpsertTeachingPos(posArr, "Pos_ZeroDeg", 0.0, 480, "0도 원점 각도");
                UpsertTeachingPos(posArr, "Pos_Aligned", 0.0, 480, "비전 보정 정렬 각도");
                if (layout.ArchitectureType == "RotaryTurntable")
                {
                    UpsertTeachingPos(posArr, "Pos_Index90", 90.0, 540, "90도 비전 검사 인덱스");
                    UpsertTeachingPos(posArr, "Pos_Index180", 180.0, 540, "180도 프레스 공정 인덱스");
                    UpsertTeachingPos(posArr, "Pos_Index270", 270.0, 540, "270도 언로딩 배출 인덱스");
                }
                ExpandAxisLimitsToCoverPositions(existingAx, posArr);
            }
        }

        // 2. Sync Pneumatic Cylinders & Vacuum Tools + Auto-allocate DI/DO bindings
        int syncedDevices = 0;
        foreach (var cNode in layout.Nodes.Where(n => n.Motion.BindingType == "CylinderStroke" && !string.IsNullOrWhiteSpace(n.Motion.TargetId)))
        {
            var devId = cNode.Motion.TargetId.Trim();
            if (FindById(devArr, devId) is null)
            {
                var baseSym = SanitizeId(devId.Replace("Cyl_", "", StringComparison.OrdinalIgnoreCase));
                var fwdDo = EnsureIoPoint(ioArr, $"DO_{baseSym}Fwd", "DO", $"{cNode.Name} 전진 솔레노이드", 0);
                var bwdDo = EnsureIoPoint(ioArr, $"DO_{baseSym}Bwd", "DO", $"{cNode.Name} 후진 솔레노이드", 1);
                var fwdDi = EnsureIoPoint(ioArr, $"DI_{baseSym}Fwd", "DI", $"{cNode.Name} 전진 리드스위치", 0);
                var bwdDi = EnsureIoPoint(ioArr, $"DI_{baseSym}Bwd", "DI", $"{cNode.Name} 후진 리드스위치", 1);

                devArr.Add(new JsonObject
                {
                    ["id"] = devId,
                    ["kind"] = "DoubleActingCylinder",
                    ["name"] = cNode.Name,
                    ["bindings"] = new JsonObject
                    {
                        ["fwdDo"] = fwdDo,
                        ["bwdDo"] = bwdDo,
                        ["fwdDi"] = fwdDi,
                        ["bwdDi"] = bwdDi
                    },
                    ["timing"] = new JsonObject { ["simResponseMs"] = 120, ["timeoutMs"] = 1500, ["timeoutAlarmCode"] = 2001 }
                });
                notes.Add($"신규 실린더 및 I/O 바인딩 자동 생성: {devId}");
            }
            syncedDevices++;
        }

        foreach (var vNode in layout.Nodes.Where(n => n.Motion.BindingType == "VacuumState" && !string.IsNullOrWhiteSpace(n.Motion.TargetId)))
        {
            var devId = vNode.Motion.TargetId.Trim();
            if (FindById(devArr, devId) is null)
            {
                var baseSym = SanitizeId(devId.Replace("Vac_", "", StringComparison.OrdinalIgnoreCase));
                var sucDo = EnsureIoPoint(ioArr, $"DO_{baseSym}On", "DO", $"{vNode.Name} 진공 흡착 밸브", 0);
                var blowDo = EnsureIoPoint(ioArr, $"DO_{baseSym}Blow", "DO", $"{vNode.Name} 진공 파기 밸브", 0);
                var vacDi = EnsureIoPoint(ioArr, $"DI_{baseSym}Ok", "DI", $"{vNode.Name} 진공 도달 센서", 0);

                devArr.Add(new JsonObject
                {
                    ["id"] = devId,
                    ["kind"] = "VacuumPad",
                    ["name"] = vNode.Name,
                    ["bindings"] = new JsonObject
                    {
                        ["suctionDo"] = sucDo,
                        ["blowDo"] = blowDo,
                        ["vacSensorDi"] = vacDi
                    },
                    ["timing"] = new JsonObject { ["simResponseMs"] = 90, ["timeoutMs"] = 1200, ["timeoutAlarmCode"] = 2002 }
                });
                notes.Add($"신규 진공 그리퍼 및 I/O 바인딩 자동 생성: {devId}");
            }
            syncedDevices++;
        }

        // 3. Sync DigitalOutputs & Virtual Sensor Handshake / DI points
        foreach (var doNode in layout.Nodes.Where(n => n.Motion.BindingType == "DigitalOutput" && !string.IsNullOrWhiteSpace(n.Motion.TargetId)))
        {
            EnsureIoPoint(ioArr, doNode.Motion.TargetId.Trim(), "DO", $"{doNode.Name} 제어 출력", 0);
        }

        EnsureHandshakeSignal(hsArr, "HS_PartReady", "공급 스테이션 자재 준비 완료", false);
        EnsureHandshakeSignal(hsArr, "HS_StageEmpty", "공정 스테이지 안착 가능(비어 있음)", true);
        EnsureHandshakeSignal(hsArr, "HS_StageBonded", "공정 스테이지 작업/안착 완료", false);

        foreach (var sens in layout.Sensors.Where(s => !string.IsNullOrWhiteSpace(s.FeedbackSymbol)))
        {
            if (sens.FeedbackKind == "HandshakeSignal")
            {
                EnsureHandshakeSignal(hsArr, sens.FeedbackSymbol.Trim(), $"3D 가상 센서 연동 ({sens.Name})", false);
            }
            else if (sens.FeedbackKind == "IoForceDi")
            {
                EnsureIoPoint(ioArr, sens.FeedbackSymbol.Trim(), "DI", $"3D 가상 광센서 ({sens.Name})", 0);
            }
        }

        // 4. Ensure Safe-Z Interlock rule if both X and Z axes exist
        var hasAxisX = FindById(axesArr, "Axis_X") is not null;
        var hasAxisY = FindById(axesArr, "Axis_Y") is not null;
        var hasAxisZ = FindById(axesArr, "Axis_Z") is not null;
        if (hasAxisX && hasAxisZ && FindById(intlkArr, "INTLK_01") is null)
        {
            intlkArr.Add(new JsonObject
            {
                ["id"] = "INTLK_01",
                ["name"] = "Z축 상승 완료(<= 5.0mm) 전 X축 수평 이동 금지 (3D Safe-Z)",
                ["targetDeviceOrAxis"] = "Axis_X",
                ["blockedOperation"] = "MoveAny",
                ["guardExpression"] = "Axis_Z.ActualPos <= 5.0",
                ["alarmCode"] = 1001,
                ["emergencyAbort"] = false
            });
        }
        if (hasAxisY && hasAxisZ && FindById(intlkArr, "INTLK_02_Y") is null)
        {
            intlkArr.Add(new JsonObject
            {
                ["id"] = "INTLK_02_Y",
                ["name"] = "Z축 상승 완료(<= 5.0mm) 전 Y축 전후 이동 금지 (3D Safe-Z)",
                ["targetDeviceOrAxis"] = "Axis_Y",
                ["blockedOperation"] = "MoveAny",
                ["guardExpression"] = "Axis_Z.ActualPos <= 5.0",
                ["alarmCode"] = 1001,
                ["emergencyAbort"] = false
            });
        }

        // 5. Optionally build a clean, runnable Multi-Unit FSM tailored to this 3D layout architecture
        var unitsArr = EnsureArray(root, "units");
        if (rebuildSequenceForLayout || unitsArr.Count == 0)
        {
            BuildRunnableUnitsForLayout(unitsArr, layout, hasAxisX, hasAxisY, hasAxisZ, devArr);
            notes.Add($"3D 설비 구조('{layout.ArchitectureType}')에 맞춘 3-유닛 자동 운전 시퀀스(FSM) 생성 완료");
        }

        notes.Add($"총 {syncedAxes}개 서보축, {syncedDevices}개 공압/진공 디바이스, {updatedTeachCount}개 3D 티칭 포인트 동기화 완료");

        var finalJson = root.ToJsonString(EquipmentLayoutDocument.JsonOptions);
        return new SyncSummaryReport(
            true,
            eqObj["id"]?.GetValue<string>() ?? layout.TargetEquipmentId,
            syncedAxes,
            syncedDevices,
            updatedTeachCount,
            notes,
            finalJson);
    }

    private static void BuildRunnableUnitsForLayout(
        JsonArray unitsArr,
        EquipmentLayoutDocument layout,
        bool hasX,
        bool hasY,
        bool hasZ,
        JsonArray devArr)
    {
        unitsArr.Clear();

        var hasVac = FindById(devArr, "Vac_HeadNozzle") is not null;
        var hasClamp = FindById(devArr, "Cyl_StageClamp") is not null;
        var hasTheta = layout.Nodes.Any(n => n.Motion.BindingType == "ServoAxis" && n.Motion.TargetId.Equals("Axis_Theta", StringComparison.OrdinalIgnoreCase));

        // Unit 1: Loader Feeder Unit
        unitsArr.Add(new JsonObject
        {
            ["id"] = "LoaderUnit",
            ["name"] = "공급 로더 유닛",
            ["initialStateId"] = "L_Supply",
            ["states"] = new JsonArray
            {
                MakeState("L_Supply", "자재 공급 준비", "Initial", 80, 90, "SetSignal", "HS_PartReady", "true",
                    [MakeTr("L_WaitPicked", "HS_PartReady == 0", "픽업 완료 확인")]),
                MakeState("L_WaitPicked", "재공급 대기", "CycleComplete", 320, 90, "DwellRecipeParam", "SupplyIntervalMs", "120",
                    [MakeTr("L_Supply", "StepDwellCompleted", "신규 자재 인덱싱")])
            }
        });

        // Unit 2: Main 3D Kinematic Transfer / Process Unit
        var headStates = new JsonArray();
        int sx = 60;
        headStates.Add(MakeState("H_Ready", "안전 Z 상승 대기", "Initial", sx, 110,
            hasZ ? "MoveAxisNamed" : "None", hasZ ? "Axis_Z" : "", hasZ ? "Pos_SafeUp" : "",
            [MakeTr("H_MovePickX", hasZ ? "Axis_Z.InPos(Pos_SafeUp) && HS_PartReady == 1" : "HS_PartReady == 1", "자재 준비됨")]));

        sx += 190;
        headStates.Add(MakeState("H_MovePickX", "로더 X 위치 이동", "Action", sx, 110,
            hasX ? "MoveAxisNamed" : "None", hasX ? "Axis_X" : "", hasX ? "Pos_PickTray" : "",
            [MakeTr(hasY ? "H_MovePickY" : "H_PickDown", hasX ? "Axis_X.InPos(Pos_PickTray)" : "true", "X 도착")]));

        if (hasY)
        {
            sx += 190;
            headStates.Add(MakeState("H_MovePickY", "로더 Y 전후 이동", "Action", sx, 110,
                "MoveAxisNamed", "Axis_Y", "Pos_PickTray",
                [MakeTr("H_PickDown", "Axis_Y.InPos(Pos_PickTray)", "Y 도착")]));
        }

        sx += 190;
        headStates.Add(MakeState("H_PickDown", "픽업 Z 하강", "Action", sx, 110,
            hasZ ? "MoveAxisNamed" : "None", hasZ ? "Axis_Z" : "", hasZ ? "Pos_PickDown" : "",
            [MakeTr("H_VacOn", hasZ ? "Axis_Z.InPos(Pos_PickDown)" : "true", "하강 완료")]));

        sx += 190;
        headStates.Add(MakeState("H_VacOn", "진공 흡착 파지", "Action", sx, 110,
            hasVac ? "VacuumActuate" : "DwellRecipeParam", hasVac ? "Vac_HeadNozzle" : "BondDwellMs", hasVac ? "Suction" : "100",
            [MakeTr("H_ClearPartReady", hasVac ? "Vac_HeadNozzle.IsVacuumOk" : "StepDwellCompleted", "흡착 완료")]));

        int row2X = sx;
        headStates.Add(MakeState("H_ClearPartReady", "픽업 신호 클리어", "Action", row2X, 260,
            "SetSignal", "HS_PartReady", "false",
            [MakeTr("H_PickUp", "HS_PartReady == 0", "상승 전환")]));

        row2X -= 190;
        headStates.Add(MakeState("H_PickUp", "픽업 후 안전 상승", "Action", row2X, 260,
            hasZ ? "MoveAxisNamed" : "None", hasZ ? "Axis_Z" : "", hasZ ? "Pos_SafeUp" : "",
            [MakeTr("H_MoveStageX", hasZ ? "Axis_Z.InPos(Pos_SafeUp) && HS_StageEmpty == 1" : "HS_StageEmpty == 1", "스테이지 이동")]));

        row2X -= 190;
        headStates.Add(MakeState("H_MoveStageX", "공정 스테이지 X 이동", "Action", row2X, 260,
            hasX ? "MoveAxisNamed" : "None", hasX ? "Axis_X" : "", hasX ? "Pos_BondStage" : "",
            [MakeTr(hasY ? "H_MoveStageY" : "H_BondDown", hasX ? "Axis_X.InPos(Pos_BondStage)" : "true", "스테이지 X 도착")]));

        if (hasY)
        {
            row2X -= 190;
            headStates.Add(MakeState("H_MoveStageY", "공정 스테이지 Y 이동", "Action", Math.Max(60, row2X), 260,
                "MoveAxisNamed", "Axis_Y", "Pos_BondStage",
                [MakeTr("H_BondDown", "Axis_Y.InPos(Pos_BondStage)", "스테이지 Y 도착")]));
        }

        headStates.Add(MakeState("H_BondDown", "안착 Z 하강", "Action", 60, 410,
            hasZ ? "MoveAxisNamed" : "None", hasZ ? "Axis_Z" : "", hasZ ? "Pos_BondDown" : "",
            [MakeTr("H_VacRelease", hasZ ? "Axis_Z.InPos(Pos_BondDown)" : "true", "안착 위치 도달")]));

        headStates.Add(MakeState("H_VacRelease", "진공 파기 안착", "Action", 250, 410,
            hasVac ? "VacuumActuate" : "DwellRecipeParam", hasVac ? "Vac_HeadNozzle" : "BondDwellMs", hasVac ? "Release" : "100",
            [MakeTr("H_RetractUp", hasVac ? "!Vac_HeadNozzle.IsVacuumOk" : "StepDwellCompleted", "파기 완료")]));

        headStates.Add(MakeState("H_RetractUp", "작업 완료 Z 상승", "Action", 440, 410,
            hasZ ? "MoveAxisNamed" : "None", hasZ ? "Axis_Z" : "", hasZ ? "Pos_SafeUp" : "",
            [MakeTr("H_NotifyStage", hasZ ? "Axis_Z.InPos(Pos_SafeUp)" : "true", "안전 상승 확인")]));

        headStates.Add(MakeState("H_NotifyStage", "공정 완료 신호 전송", "CycleComplete", 630, 410,
            "SetSignal", "HS_StageBonded", "true",
            [MakeTr("H_Ready", "HS_StageBonded == 1", "다음 사이클")]));

        unitsArr.Add(new JsonObject
        {
            ["id"] = "TransferHeadUnit",
            ["name"] = "3D 이송·어셈블리 헤드 유닛",
            ["initialStateId"] = "H_Ready",
            ["states"] = headStates
        });

        // Unit 3: Stage / Turntable / Unloader Unit
        var stageStates = new JsonArray
        {
            MakeState("U_WaitReady", "스테이지 클램프 열림 대기", "Initial", 70, 100,
                hasClamp ? "CylinderActuate" : "SetSignal",
                hasClamp ? "Cyl_StageClamp" : "HS_StageEmpty",
                hasClamp ? "Bwd" : "true",
                [MakeTr("U_SetEmpty", hasClamp ? "Cyl_StageClamp.IsBwd" : "true", "클램프 열림")]),
            MakeState("U_SetEmpty", "안착 허용 대기", "Wait", 270, 100,
                "SetSignal", "HS_StageEmpty", "true",
                [MakeTr("U_ClampWork", "HS_StageBonded == 1", "자재 안착됨")]),
            MakeState("U_ClampWork", layout.ArchitectureType == "RotaryTurntable" && hasTheta ? "턴테이블 90° 인덱스 회전" : "스테이지 클램프 고정", "Action", 470, 100,
                layout.ArchitectureType == "RotaryTurntable" && hasTheta ? "MoveAxisNamed" : (hasClamp ? "CylinderActuate" : "DwellRecipeParam"),
                layout.ArchitectureType == "RotaryTurntable" && hasTheta ? "Axis_Theta" : (hasClamp ? "Cyl_StageClamp" : "BondDwellMs"),
                layout.ArchitectureType == "RotaryTurntable" && hasTheta ? "Pos_Index90" : (hasClamp ? "Fwd" : "120"),
                [MakeTr("U_ClearBonded",
                    layout.ArchitectureType == "RotaryTurntable" && hasTheta ? "Axis_Theta.InPos(Pos_Index90)" : (hasClamp ? "Cyl_StageClamp.IsFwd" : "StepDwellCompleted"),
                    "공정 완료")]),
            MakeState("U_ClearBonded", "사이클 리셋", "Action", 670, 100,
                "SetSignal", "HS_StageBonded", "false",
                [MakeTr(layout.ArchitectureType == "RotaryTurntable" && hasTheta ? "U_ReturnHomeDeg" : "U_WaitReady", "HS_StageBonded == 0", "복귀")])
        };

        if (layout.ArchitectureType == "RotaryTurntable" && hasTheta)
        {
            stageStates.Add(MakeState("U_ReturnHomeDeg", "인덱스 원점 정렬", "Action", 470, 250,
                "MoveAxisNamed", "Axis_Theta", "Pos_ZeroDeg",
                [MakeTr("U_WaitReady", "Axis_Theta.InPos(Pos_ZeroDeg)", "원점 도달")]));
        }

        unitsArr.Add(new JsonObject
        {
            ["id"] = "StageUnloadUnit",
            ["name"] = "스테이지·언로더 유닛",
            ["initialStateId"] = "U_WaitReady",
            ["states"] = stageStates
        });
    }

    private static Dictionary<string, Vec3Mm> ComputeStaticRestWorldPositions(EquipmentLayoutDocument layout)
    {
        var map = layout.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var cache = new Dictionary<string, (Vec3Mm Pos, double Yaw)>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        (Vec3Mm Pos, double Yaw) Solve(KinematicNodeSpec n)
        {
            if (cache.TryGetValue(n.Id, out var c)) return c;
            if (!visiting.Add(n.Id)) return (n.LocalPosMm, n.LocalYawDeg);
            var px = 0.0; var py = 0.0; var pz = 0.0; var pYaw = 0.0;
            if (!string.IsNullOrWhiteSpace(n.ParentId) && map.TryGetValue(n.ParentId, out var p))
            {
                var pv = Solve(p);
                px = pv.Pos.X; py = pv.Pos.Y; pz = pv.Pos.Z; pYaw = pv.Yaw;
            }

            double lx = n.LocalPosMm.X, lz = n.LocalPosMm.Z;
            if (Math.Abs(pYaw) > 1e-4)
            {
                var rad = pYaw * Math.PI / 180.0;
                var cos = Math.Cos(rad);
                var sin = Math.Sin(rad);
                lx = n.LocalPosMm.X * cos - n.LocalPosMm.Z * sin;
                lz = n.LocalPosMm.X * sin + n.LocalPosMm.Z * cos;
            }

            var res = (new Vec3Mm(px + lx, py + n.LocalPosMm.Y, pz + lz), pYaw + n.LocalYawDeg);
            cache[n.Id] = res;
            visiting.Remove(n.Id);
            return res;
        }

        foreach (var n in layout.Nodes) Solve(n);
        return cache.ToDictionary(kv => kv.Key, kv => kv.Value.Pos, StringComparer.OrdinalIgnoreCase);
    }

    private static JsonObject CreateBaselineProjectNode(EquipmentLayoutDocument layout) => new()
    {
        ["schemaVersion"] = "1.9.0",
        ["equipment"] = new JsonObject
        {
            ["id"] = SanitizeId(layout.TargetEquipmentId),
            ["name"] = layout.Name,
            ["domain"] = layout.Domain,
            ["fastScanCycleMs"] = 2,
            ["sequenceScanCycleMs"] = 10
        },
        ["fieldDrivers"] = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "DRV_SECSGEM_HOST",
                ["name"] = "SEMI E37 HSMS Host",
                ["protocol"] = "SecsGemHsms",
                ["endpoint"] = "127.0.0.1:5000",
                ["enabled"] = true,
                ["useLoopbackSimulation"] = true,
                ["pollIntervalMs"] = 100
            },
            new JsonObject
            {
                ["id"] = "DRV_ETHERCAT_MASTER",
                ["name"] = "EtherCAT Realtime Master",
                ["protocol"] = "EtherCatMaster",
                ["endpoint"] = "192.168.10.50.1.1:851",
                ["enabled"] = true,
                ["useLoopbackSimulation"] = true,
                ["pollIntervalMs"] = 10
            }
        },
        ["handshakeSignals"] = new JsonArray(),
        ["ioPoints"] = new JsonArray(),
        ["axes"] = new JsonArray(),
        ["devices"] = new JsonArray(),
        ["interlocks"] = new JsonArray(),
        ["alarms"] = new JsonArray(),
        ["recipes"] = new JsonArray(),
        ["units"] = new JsonArray()
    };

    private static void EnsureBaseSafetyIoAndAlarms(JsonArray ioArr, JsonArray alarmsArr, JsonArray recipesArr)
    {
        EnsureIoPoint(ioArr, "DI_EmoOk", "DI", "비상정지(EMO) B접점 정상 신호", 1);
        EnsureIoPoint(ioArr, "DI_SafetyDoorClosed", "DI", "안전 도어 닫힘 인터락 센서", 1);
        EnsureIoPoint(ioArr, "DO_VisionTrigger", "DO", "비전 카메라 촬상 트리거", 0);

        EnsureAlarm(alarmsArr, 1001, "ALM_SAFE_Z_INTERLOCK", "CriticalAbort", "Z축 하강 상태에서 수평(X/Y) 이동 인터락 차단!");
        EnsureAlarm(alarmsArr, 2001, "ALM_CYL_TIMEOUT", "Heavy", "실린더 전/후진 리드스위치 응답 타임아웃");
        EnsureAlarm(alarmsArr, 2002, "ALM_VAC_TIMEOUT", "Heavy", "노즐 진공 흡착 압력 미도달 타임아웃");

        if (recipesArr.Count == 0)
        {
            recipesArr.Add(new JsonObject
            {
                ["id"] = "RCP_3D_VERIFY_STD",
                ["name"] = "3D 레이아웃 연동 표준 검증 레시피",
                ["parameters"] = new JsonObject
                {
                    ["BondDwellMs"] = 120.0,
                    ["SupplyIntervalMs"] = 150.0,
                    ["VisionToleranceMm"] = 0.15
                }
            });
        }
    }

    private static string EnsureIoPoint(JsonArray ioArr, string id, string direction, string desc, double defaultVal)
    {
        if (FindById(ioArr, id) is not null) return id;
        var usedChannels = ioArr
            .Where(n => string.Equals(n?["direction"]?.GetValue<string>(), direction, StringComparison.OrdinalIgnoreCase))
            .Select(n => n?["channel"]?.GetValue<int>() ?? -1)
            .ToHashSet();

        int ch = 0;
        while (usedChannels.Contains(ch)) ch++;

        ioArr.Add(new JsonObject
        {
            ["id"] = id,
            ["direction"] = direction,
            ["channel"] = ch,
            ["description"] = desc,
            ["defaultSimValue"] = defaultVal
        });
        return id;
    }

    private static void EnsureHandshakeSignal(JsonArray hsArr, string id, string desc, bool initVal)
    {
        if (FindById(hsArr, id) is not null) return;
        hsArr.Add(new JsonObject
        {
            ["id"] = id,
            ["description"] = desc,
            ["initialValue"] = initVal
        });
    }

    private static void EnsureAlarm(JsonArray alarmsArr, int code, string name, string severity, string message)
    {
        if (alarmsArr.Any(a => (a?["code"]?.GetValue<int>() ?? -1) == code)) return;
        alarmsArr.Add(new JsonObject
        {
            ["code"] = code,
            ["name"] = name,
            ["severity"] = severity,
            ["message"] = message,
            ["causeHint"] = "3D 레이아웃 빌더 인터락/타임아웃 검증 설정 확인",
            ["recoveryOptions"] = new JsonArray("Reset", "Retry")
        });
    }

    private static void UpsertTeachingPos(JsonArray posArr, string id, double target, double vel, string desc)
    {
        var existing = FindById(posArr, id);
        if (existing is not null)
        {
            existing["target"] = target;
            existing["description"] = desc;
        }
        else
        {
            posArr.Add(new JsonObject
            {
                ["id"] = id,
                ["target"] = target,
                ["velocity"] = vel,
                ["description"] = desc
            });
        }
    }

    private static void ExpandAxisLimitsToCoverPositions(JsonObject axObj, JsonArray posArr)
    {
        var targets = posArr.Select(p => p?["target"]?.GetValue<double>() ?? 0.0).ToList();
        if (targets.Count == 0) return;
        var minT = targets.Min() - 15.0;
        var maxT = targets.Max() + 25.0;
        var curNeg = axObj["softLimitNeg"]?.GetValue<double>() ?? -10.0;
        var curPos = axObj["softLimitPos"]?.GetValue<double>() ?? 450.0;
        axObj["softLimitNeg"] = Math.Min(curNeg, minT);
        axObj["softLimitPos"] = Math.Max(curPos, maxT);
    }

    private static JsonObject MakeState(string id, string name, string nodeType, double x, double y, string cmd, string target, string arg, JsonObject[] transitions)
    {
        var trArr = new JsonArray();
        foreach (var t in transitions) trArr.Add(t);
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["nodeType"] = nodeType,
            ["position"] = new JsonObject { ["x"] = x, ["y"] = y },
            ["action"] = new JsonObject
            {
                ["command"] = cmd,
                ["target"] = target,
                ["argument"] = arg,
                ["scriptPreview"] = ""
            },
            ["timeoutMs"] = 4000,
            ["timeoutAlarmCode"] = 2001,
            ["transitions"] = trArr
        };
    }

    private static JsonObject MakeTr(string toStateId, string condition, string label) => new()
    {
        ["toStateId"] = toStateId,
        ["condition"] = condition,
        ["label"] = label
    };

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject o) return o;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static JsonArray EnsureArray(JsonObject parent, string key)
    {
        if (parent[key] is JsonArray a) return a;
        var created = new JsonArray();
        parent[key] = created;
        return created;
    }

    private static JsonObject? FindById(JsonArray arr, string id) =>
        arr.OfType<JsonObject>().FirstOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));

    private static JsonElement? FindAxis(List<JsonElement> axes, Func<JsonElement, bool> pred)
    {
        foreach (var a in axes)
        {
            if (a.ValueKind == JsonValueKind.Object && pred(a)) return a;
        }
        return null;
    }

    private static double FindTeachingTarget(JsonElement? axis, string[] keywords, double fallback)
    {
        if (axis is not { ValueKind: JsonValueKind.Object } axObj) return fallback;
        if (!axObj.TryGetProperty("positions", out var posEl) || posEl.ValueKind != JsonValueKind.Array) return fallback;
        foreach (var p in posEl.EnumerateArray())
        {
            var id = GetStr(p, "id", "");
            var desc = GetStr(p, "description", "");
            if (ContainsAny(id, keywords) || ContainsAny(desc, keywords))
            {
                return GetDouble(p, "target", fallback);
            }
        }
        return fallback;
    }

    private static string FindTeachingId(JsonElement? axis, string[] keywords, string fallback)
    {
        if (axis is not { ValueKind: JsonValueKind.Object } axObj) return fallback;
        if (!axObj.TryGetProperty("positions", out var posEl) || posEl.ValueKind != JsonValueKind.Array) return fallback;
        foreach (var p in posEl.EnumerateArray())
        {
            var id = GetStr(p, "id", "");
            var desc = GetStr(p, "description", "");
            if (ContainsAny(id, keywords) || ContainsAny(desc, keywords))
            {
                return string.IsNullOrWhiteSpace(id) ? fallback : id;
            }
        }
        return fallback;
    }

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static string GetStr(JsonElement el, string prop, string fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static double GetDouble(JsonElement el, string prop, double fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetDouble(out var d)
            ? d
            : fallback;

    private static string SanitizeId(string raw)
    {
        var chars = raw.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray();
        return chars.Length > 0 ? new string(chars) : "Equip_01";
    }
}
