using FactoryLayoutBuilder.Core.Models;

namespace FactoryLayoutBuilder.Core.Simulation;

public sealed class LayoutVerificationFrame
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public IReadOnlyList<SolvedNodePose> Nodes { get; init; } = [];
    public SolvedWorkpieceState? Workpiece { get; init; }
    public IReadOnlyList<SensorEvaluationState> Sensors { get; init; } = [];
    public VerificationScorecard Scorecard { get; init; } = new();
    public IReadOnlyList<VerificationEventEntry> RecentEvents { get; init; } = [];
}

public sealed class KinematicVerificationEngine
{
    private readonly object _sync = new();
    private EquipmentLayoutDocument _layout;
    private readonly VerificationScorecard _scorecard = new();
    private readonly LinkedList<VerificationEventEntry> _events = new();

    // Workpiece internal state
    private string _wpState = "AtSource"; // AtSource | PickedByTool | PlacedAtTarget | DroppedFault
    private Vec3Mm _wpWorldPos = new(80, 23, 0);
    private double _wpYawDeg;
    private int _completedTransfers;
    private bool _prevVacActive;
    private bool _prevColliding;
    private bool _prevSafeZBreach;
    private readonly HashSet<string> _latchedOvertravelAxes = new(StringComparer.OrdinalIgnoreCase);

    // Manual offline preview overrides when FactoryBuilder is disconnected or user tests slider jogs
    private readonly Dictionary<string, double> _localPreviewValues = new(StringComparer.OrdinalIgnoreCase);

    public KinematicVerificationEngine(EquipmentLayoutDocument initialLayout)
    {
        _layout = initialLayout;
        ResetVerificationState();
    }

    public EquipmentLayoutDocument CurrentLayout
    {
        get { lock (_sync) return _layout; }
    }

    public void SetLayout(EquipmentLayoutDocument layout, bool resetCounters = true)
    {
        lock (_sync)
        {
            _layout = layout;
            if (resetCounters)
            {
                ResetVerificationInternal();
            }
            else if (_wpState == "AtSource")
            {
                SnapWorkpieceToSourceInternal();
            }
        }
    }

    public void SetLocalPreviewOverride(string symbolId, double value)
    {
        lock (_sync)
        {
            _localPreviewValues[symbolId] = value;
        }
    }

    public void ClearLocalPreviewOverrides()
    {
        lock (_sync)
        {
            _localPreviewValues.Clear();
        }
    }

    public void ResetVerificationState()
    {
        lock (_sync)
        {
            ResetVerificationInternal();
        }
    }

    public void RespawnWorkpiece()
    {
        lock (_sync)
        {
            SnapWorkpieceToSourceInternal();
            AppendEvent("Info", "PickPlace", "WP_RESPAWN", "3D 테스트 자재(Workpiece)가 공급 스테이션 원위치에 리스폰되었습니다.");
        }
    }

    private void ResetVerificationInternal()
    {
        _scorecard.CollisionCount = 0;
        _scorecard.AirPickFaultCount = 0;
        _scorecard.MidAirDropFaultCount = 0;
        _scorecard.OvertravelFaultCount = 0;
        _scorecard.SafeZBreachWhileMovingCount = 0;
        _scorecard.SuccessfulPickCount = 0;
        _scorecard.SuccessfulPlaceCount = 0;
        _scorecard.CurrentlyColliding = false;
        _scorecard.ActiveInterferencePairs.Clear();
        _scorecard.AxisMaxObservedPos.Clear();
        _scorecard.AxisMinObservedPos.Clear();

        _prevVacActive = false;
        _prevColliding = false;
        _prevSafeZBreach = false;
        _latchedOvertravelAxes.Clear();
        _completedTransfers = 0;
        _events.Clear();

        SnapWorkpieceToSourceInternal();
        AppendEvent("Info", "Sync", "VERIFY_READY", $"3D 설비 검증 엔진 초기화 완료 — 레이아웃 '{_layout.Name}' ({_layout.Nodes.Count}개 기구 노드).");
    }

    private void SnapWorkpieceToSourceInternal()
    {
        _wpState = "AtSource";
        _wpYawDeg = 0;
        var map = _layout.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        if (map.TryGetValue(_layout.WorkpieceFlow.SpawnStationNodeId, out var src))
        {
            var world = ResolveStaticWorldPos(src, map, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            var topY = world.Y + src.SizeMm.Y * 0.5 + _layout.WorkpieceFlow.PartSizeMm.Y * 0.5;
            _wpWorldPos = new Vec3Mm(world.X, topY, world.Z);
        }
        else
        {
            _wpWorldPos = new Vec3Mm(80, 23, 0);
        }
    }

    private static Vec3Mm ResolveStaticWorldPos(KinematicNodeSpec n, Dictionary<string, KinematicNodeSpec> map, HashSet<string> vis)
    {
        if (!vis.Add(n.Id)) return n.LocalPosMm;
        if (string.IsNullOrWhiteSpace(n.ParentId) || !map.TryGetValue(n.ParentId, out var p))
        {
            return new Vec3Mm(n.LocalPosMm.X, n.LocalPosMm.Y, n.LocalPosMm.Z);
        }
        var pw = ResolveStaticWorldPos(p, map, vis);
        var (rx, rz) = RotateXz(n.LocalPosMm.X, n.LocalPosMm.Z, p.LocalYawDeg);
        return new Vec3Mm(pw.X + rx, pw.Y + n.LocalPosMm.Y, pw.Z + rz);
    }

    public LayoutVerificationFrame Step(ExternalControllerTelemetry? telemetry)
    {
        lock (_sync)
        {
            var nodeMap = _layout.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
            var solvedCache = new Dictionary<string, (Vec3Mm Center, double YawDeg, double CtrlVal, bool SignalActive, double JawSpan)>(StringComparer.OrdinalIgnoreCase);
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            (Vec3Mm Center, double YawDeg, double CtrlVal, bool SignalActive, double JawSpan) ResolveNode(KinematicNodeSpec spec)
            {
                if (solvedCache.TryGetValue(spec.Id, out var cached)) return cached;
                if (!visiting.Add(spec.Id))
                {
                    return (new Vec3Mm(spec.LocalPosMm.X, spec.LocalPosMm.Y, spec.LocalPosMm.Z), spec.LocalYawDeg, 0, false, 0);
                }

                Vec3Mm parentCenter = new(0, 0, 0);
                double parentYawDeg = 0.0;
                if (!string.IsNullOrWhiteSpace(spec.ParentId) && nodeMap.TryGetValue(spec.ParentId, out var parentSpec))
                {
                    var p = ResolveNode(parentSpec);
                    parentCenter = p.Center;
                    parentYawDeg = p.YawDeg;
                }

                // Read bound controller value
                var (ctrlVal, sigActive) = ReadBoundValue(spec.Motion, telemetry);
                double dx = 0, dy = 0, dz = 0, localMotionYaw = 0, jawSpan = 0;

                if (spec.Motion.BindingType == "ServoAxis")
                {
                    var delta = (ctrlVal - spec.Motion.ZeroOffset) * spec.Motion.Scale;
                    if (spec.Kind == "RotaryAxis")
                    {
                        localMotionYaw = delta * (Math.Abs(spec.Motion.AxisVector.Y) >= 0.1 ? Math.Sign(spec.Motion.AxisVector.Y) : 1.0);
                    }
                    else
                    {
                        var (avx, avz) = RotateXz(spec.Motion.AxisVector.X, spec.Motion.AxisVector.Z, spec.LocalYawDeg);
                        dx = avx * delta;
                        dy = spec.Motion.AxisVector.Y * delta;
                        dz = avz * delta;
                    }

                    // Track min/max stroke & mechanical hard-limit overtravel
                    if (!string.IsNullOrWhiteSpace(spec.Motion.TargetId))
                    {
                        var axId = spec.Motion.TargetId;
                        _scorecard.AxisMaxObservedPos[axId] = _scorecard.AxisMaxObservedPos.TryGetValue(axId, out var prevMax)
                            ? Math.Max(prevMax, ctrlVal) : ctrlVal;
                        _scorecard.AxisMinObservedPos[axId] = _scorecard.AxisMinObservedPos.TryGetValue(axId, out var prevMin)
                            ? Math.Min(prevMin, ctrlVal) : ctrlVal;

                        var over = ctrlVal < spec.Motion.HardLimitNeg - 0.05 || ctrlVal > spec.Motion.HardLimitPos + 0.05;
                        if (over && _latchedOvertravelAxes.Add(spec.Id))
                        {
                            _scorecard.OvertravelFaultCount++;
                            AppendEvent("Critical", "Overtravel", "MECH_OVERTRAVEL",
                                $"기구 하드스토퍼 초과 감지: {spec.Name} ({axId}={ctrlVal:F2}, 허용 [{spec.Motion.HardLimitNeg}..{spec.Motion.HardLimitPos}])");
                        }
                        else if (!over)
                        {
                            _latchedOvertravelAxes.Remove(spec.Id);
                        }
                    }
                }
                else if (spec.Motion.BindingType == "CylinderStroke")
                {
                    if (spec.Motion.SymmetricJawHalfSpanMm > 0.01)
                    {
                        jawSpan = Math.Max(4.0, spec.Motion.SymmetricJawHalfSpanMm - spec.Motion.Scale * ctrlVal);
                    }
                    else
                    {
                        var delta = (ctrlVal - spec.Motion.ZeroOffset) * spec.Motion.Scale;
                        var (avx, avz) = RotateXz(spec.Motion.AxisVector.X, spec.Motion.AxisVector.Z, spec.LocalYawDeg);
                        dx = avx * delta;
                        dy = spec.Motion.AxisVector.Y * delta;
                        dz = avz * delta;
                    }
                }

                // Apply parent Yaw rotation around Y-axis to local offset
                var relX = spec.LocalPosMm.X + dx;
                var relY = spec.LocalPosMm.Y + dy;
                var relZ = spec.LocalPosMm.Z + dz;
                var (rotX, rotZ) = RotateXz(relX, relZ, parentYawDeg);

                var worldCenter = new Vec3Mm(
                    Math.Round(parentCenter.X + rotX, 3),
                    Math.Round(parentCenter.Y + relY, 3),
                    Math.Round(parentCenter.Z + rotZ, 3));

                var totalYaw = NormalizeDeg(parentYawDeg + spec.LocalYawDeg + localMotionYaw);
                var res = (worldCenter, totalYaw, ctrlVal, sigActive, Math.Round(jawSpan, 3));
                solvedCache[spec.Id] = res;
                visiting.Remove(spec.Id);
                return res;
            }

            foreach (var n in _layout.Nodes)
            {
                ResolveNode(n);
            }

            // 2. Collision / Interference Detection (3D yaw-aware AABB between MovingAssembly/EndEffector and StaticFixture/ClampJaw)
            var collidingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var interferencePairs = new List<string>();

            var movers = _layout.Nodes.Where(n => n.CollisionRole is "MovingAssembly" or "EndEffector").ToList();
            var obstacles = _layout.Nodes.Where(n => n.CollisionRole is "StaticFixture" or "ClampJaw").ToList();

            foreach (var mov in movers)
            {
                var mp = solvedCache[mov.Id];
                var movEffSize = EffectiveRotatedSize(mov.SizeMm, mp.YawDeg);

                foreach (var obs in obstacles)
                {
                    if (string.Equals(mov.Id, obs.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    if (AreStructurallyAttached(mov, obs, nodeMap)) continue;

                    var op = solvedCache[obs.Id];
                    var obsEffSize = EffectiveRotatedSize(obs.SizeMm, op.YawDeg);

                    if (obs.CollisionRole == "ClampJaw" && op.JawSpan > 0.01)
                    {
                        var (jx, jz) = RotateXz(op.JawSpan, 0, op.YawDeg);
                        var leftJaw = new Vec3Mm(op.Center.X - jx, op.Center.Y, op.Center.Z - jz);
                        var rightJaw = new Vec3Mm(op.Center.X + jx, op.Center.Y, op.Center.Z + jz);
                        if (BoxesOverlap(mp.Center, movEffSize, leftJaw, obsEffSize, 0.4) ||
                            BoxesOverlap(mp.Center, movEffSize, rightJaw, obsEffSize, 0.4))
                        {
                            collidingIds.Add(mov.Id);
                            collidingIds.Add(obs.Id);
                            interferencePairs.Add($"{mov.Name} ↔ {obs.Name}");
                        }
                    }
                    else if (BoxesOverlap(mp.Center, movEffSize, op.Center, obsEffSize, 0.4))
                    {
                        collidingIds.Add(mov.Id);
                        collidingIds.Add(obs.Id);
                        interferencePairs.Add($"{mov.Name} ↔ {obs.Name}");
                    }
                }
            }

            var nowColliding = interferencePairs.Count > 0;
            _scorecard.CurrentlyColliding = nowColliding;
            _scorecard.ActiveInterferencePairs = interferencePairs;

            if (nowColliding && !_prevColliding)
            {
                _scorecard.CollisionCount++;
                AppendEvent("Critical", "Collision", "COLLISION_3D",
                    $"3D 기구 물리 충돌 발생! [{string.Join(", ", interferencePairs)}]");
            }
            _prevColliding = nowColliding;

            // 3. Safe-Z Interlock Clearance Plane check while horizontal axes are in motion
            var endEffector = _layout.Nodes.FirstOrDefault(n => n.CollisionRole == "EndEffector");
            var safePlane = _layout.SafetyZones.FirstOrDefault(z => z.Enabled && z.ZoneKind == "SafeHeightPlane");
            var safeZBreachNow = false;
            if (endEffector is not null && safePlane is not null && solvedCache.TryGetValue(endEffector.Id, out var effPose))
            {
                var effBottomY = effPose.Center.Y - endEffector.SizeMm.Y * 0.5;
                var horizontalMoving = telemetry?.Connected == true && _layout.Nodes.Any(n =>
                    n.Motion.BindingType == "ServoAxis" &&
                    n.Kind == "LinearAxis" &&
                    (Math.Abs(n.Motion.AxisVector.X) > 0.5 || Math.Abs(n.Motion.AxisVector.Z) > 0.5) &&
                    telemetry.Axes.TryGetValue(n.Motion.TargetId, out var axLive) &&
                    axLive.IsBusy && Math.Abs(axLive.ActualVel) > 5.0);

                if (effBottomY < safePlane.SafeClearanceYmm - 0.5 && horizontalMoving)
                {
                    safeZBreachNow = true;
                    if (!_prevSafeZBreach)
                    {
                        _scorecard.SafeZBreachWhileMovingCount++;
                        AppendEvent("Warning", "Interlock", "SAFE_Z_BREACH",
                            $"인터락 위험 감시: 노즐 하단(Y={effBottomY:F1}mm)이 안전면(Y={safePlane.SafeClearanceYmm:F1}mm) 아래에 있는 상태에서 수평축 이동 감지!");
                    }
                }
            }
            _prevSafeZBreach = safeZBreachNow;

            // 4. Workpiece Pick-and-Place & Material Flow Physics
            SolvedWorkpieceState? wpSnapshot = null;
            if (_layout.WorkpieceFlow.Enabled)
            {
                wpSnapshot = StepWorkpiecePhysics(solvedCache, nodeMap, telemetry);
            }

            // 5. Virtual 3D Proximity / Photo-Sensor Zones (supports ParentId attachment!)
            var solvedNodes = _layout.Nodes.Select(n =>
            {
                var p = solvedCache[n.Id];
                return new SolvedNodePose(
                    n.Id,
                    n.Name,
                    n.ParentId,
                    n.Kind,
                    n.CollisionRole,
                    n.StationRole,
                    n.LinkedTeachingPosId,
                    p.Center,
                    n.SizeMm,
                    p.YawDeg,
                    n.ColorHex,
                    collidingIds.Contains(n.Id),
                    p.SignalActive,
                    p.CtrlVal,
                    p.JawSpan);
            }).ToList();

            var sensorStates = EvaluateSensors(solvedNodes, wpSnapshot);

            return new LayoutVerificationFrame
            {
                TimestampUtc = DateTime.UtcNow,
                Nodes = solvedNodes,
                Workpiece = wpSnapshot,
                Sensors = sensorStates,
                Scorecard = CloneScorecard(),
                RecentEvents = _events.ToList()
            };
        }
    }

    private SolvedWorkpieceState StepWorkpiecePhysics(
        Dictionary<string, (Vec3Mm Center, double YawDeg, double CtrlVal, bool SignalActive, double JawSpan)> solvedCache,
        Dictionary<string, KinematicNodeSpec> nodeMap,
        ExternalControllerTelemetry? telemetry)
    {
        var flow = _layout.WorkpieceFlow;
        var hasTool = nodeMap.TryGetValue(flow.VacuumToolNodeId, out var toolSpec) && solvedCache.TryGetValue(flow.VacuumToolNodeId, out _);
        var hasSource = nodeMap.TryGetValue(flow.SpawnStationNodeId, out var srcSpec) && solvedCache.TryGetValue(flow.SpawnStationNodeId, out _);
        var hasTarget = nodeMap.TryGetValue(flow.TargetStationNodeId, out var dstSpec) && solvedCache.TryGetValue(flow.TargetStationNodeId, out _);

        var toolPose = hasTool ? solvedCache[flow.VacuumToolNodeId] : (Center: new Vec3Mm(0, 66, 0), YawDeg: 0.0, CtrlVal: 0.0, SignalActive: false, JawSpan: 0.0);
        var srcPose = hasSource ? solvedCache[flow.SpawnStationNodeId] : (Center: new Vec3Mm(80, 10, 0), YawDeg: 0.0, CtrlVal: 0.0, SignalActive: false, JawSpan: 0.0);
        var dstPose = hasTarget ? solvedCache[flow.TargetStationNodeId] : (Center: new Vec3Mm(360, 7, 0), YawDeg: 0.0, CtrlVal: 0.0, SignalActive: false, JawSpan: 0.0);

        var vacActive = toolPose.SignalActive;
        var partHalfH = flow.PartSizeMm.Y * 0.5;
        var toolHalfH = (toolSpec?.SizeMm.Y ?? 6.0) * 0.5;
        var srcTopCenterY = srcPose.Center.Y + (srcSpec?.SizeMm.Y ?? 20.0) * 0.5 + partHalfH;
        var dstTopCenterY = dstPose.Center.Y + (dstSpec?.SizeMm.Y ?? 14.0) * 0.5 + partHalfH;

        if (_wpState == "AtSource")
        {
            _wpWorldPos = new Vec3Mm(srcPose.Center.X, srcTopCenterY, srcPose.Center.Z);
            _wpYawDeg = srcPose.YawDeg;
        }
        else if (_wpState == "PlacedAtTarget")
        {
            _wpWorldPos = new Vec3Mm(dstPose.Center.X, dstTopCenterY, dstPose.Center.Z);
            _wpYawDeg = dstPose.YawDeg;
        }

        if (vacActive && !_prevVacActive)
        {
            var nozzleTipY = toolPose.Center.Y - toolHalfH;
            var wpTopY = _wpWorldPos.Y + partHalfH;
            var horizDist = Math.Sqrt(Math.Pow(toolPose.Center.X - _wpWorldPos.X, 2) + Math.Pow(toolPose.Center.Z - _wpWorldPos.Z, 2));
            var vertDist = Math.Abs(nozzleTipY - wpTopY);

            if ((_wpState is "AtSource" or "PlacedAtTarget") &&
                horizDist <= flow.PickToleranceHorizontalMm &&
                vertDist <= flow.PickToleranceVerticalMm)
            {
                _wpState = "PickedByTool";
                _scorecard.SuccessfulPickCount++;
                AppendEvent("Pass", "PickPlace", "PICK_OK",
                    $"자재 픽업 성공: 노즐({toolPose.Center.X:F1}, {nozzleTipY:F1}, {toolPose.Center.Z:F1}mm) — 오차 ΔH={horizDist:F1}mm, ΔV={vertDist:F1}mm");
            }
            else
            {
                _scorecard.AirPickFaultCount++;
                AppendEvent("Critical", "PickPlace", "AIR_PICK_FAULT",
                    $"허공 흡착(Air-Pick) 결함! 노즐=({toolPose.Center.X:F1}, {nozzleTipY:F1}, {toolPose.Center.Z:F1}mm) vs 자재=({_wpWorldPos.X:F1}, {wpTopY:F1}, {_wpWorldPos.Z:F1}mm) [ΔH={horizDist:F1}mm > 허용 {flow.PickToleranceHorizontalMm}mm 또는 ΔV={vertDist:F1}mm]");
            }
        }

        if (_wpState == "PickedByTool")
        {
            if (vacActive)
            {
                _wpWorldPos = new Vec3Mm(
                    toolPose.Center.X,
                    Math.Round(toolPose.Center.Y - toolHalfH - partHalfH, 3),
                    toolPose.Center.Z);
                _wpYawDeg = toolPose.YawDeg;
            }
            else
            {
                var distToTargetH = Math.Sqrt(Math.Pow(_wpWorldPos.X - dstPose.Center.X, 2) + Math.Pow(_wpWorldPos.Z - dstPose.Center.Z, 2));
                var distToTargetV = Math.Abs(_wpWorldPos.Y - dstTopCenterY);

                var distToSrcH = Math.Sqrt(Math.Pow(_wpWorldPos.X - srcPose.Center.X, 2) + Math.Pow(_wpWorldPos.Z - srcPose.Center.Z, 2));
                var distToSrcV = Math.Abs(_wpWorldPos.Y - srcTopCenterY);

                if (distToTargetH <= flow.PlaceToleranceHorizontalMm && distToTargetV <= flow.PlaceToleranceVerticalMm)
                {
                    _wpState = "PlacedAtTarget";
                    _wpWorldPos = new Vec3Mm(dstPose.Center.X, dstTopCenterY, dstPose.Center.Z);
                    _wpYawDeg = toolPose.YawDeg;
                    _completedTransfers++;
                    _scorecard.SuccessfulPlaceCount++;
                    AppendEvent("Pass", "PickPlace", "PLACE_OK",
                        $"타겟 스테이지 안착 성공 (#{_completedTransfers}): 위치({dstPose.Center.X:F1}, {dstPose.Center.Z:F1}mm), 오차 ΔH={distToTargetH:F1}mm, ΔV={distToTargetV:F1}mm");
                }
                else if (distToSrcH <= flow.PickToleranceHorizontalMm && distToSrcV <= flow.PlaceToleranceVerticalMm)
                {
                    _wpState = "AtSource";
                    _wpWorldPos = new Vec3Mm(srcPose.Center.X, srcTopCenterY, srcPose.Center.Z);
                    AppendEvent("Info", "PickPlace", "RETURN_SOURCE", "자재가 공급 스테이션 원위치에 재안착되었습니다.");
                }
                else
                {
                    _wpState = "DroppedFault";
                    _wpWorldPos = new Vec3Mm(_wpWorldPos.X, partHalfH, _wpWorldPos.Z);
                    _scorecard.MidAirDropFaultCount++;
                    AppendEvent("Critical", "PickPlace", "PART_DROP_FAULT",
                        $"자재 낙하/이탈 사고! 파기 위치({_wpWorldPos.X:F1}, {_wpWorldPos.Z:F1}mm)가 타겟 스테이지({dstPose.Center.X:F1}, {dstPose.Center.Z:F1}mm) 허용 반경({flow.PlaceToleranceHorizontalMm}mm)을 벗어났습니다 (ΔH={distToTargetH:F1}mm, ΔV={distToTargetV:F1}mm).");
                }
            }
        }

        if (flow.AutoRespawnAfterCycle && _wpState == "PlacedAtTarget" && !vacActive)
        {
            var stageBondedSignal = telemetry?.HandshakeSignals.TryGetValue("HS_StageBonded", out var sb) == true && sb;
            var headRetractedHigh = (toolPose.Center.Y - toolHalfH) >= dstTopCenterY + 26.0;
            if (headRetractedHigh && !stageBondedSignal)
            {
                _wpState = "AtSource";
                _wpWorldPos = new Vec3Mm(srcPose.Center.X, srcTopCenterY, srcPose.Center.Z);
                _wpYawDeg = srcPose.YawDeg;
            }
        }

        _prevVacActive = vacActive;

        var carrier = _wpState switch
        {
            "PickedByTool" => flow.VacuumToolNodeId,
            "PlacedAtTarget" => flow.TargetStationNodeId,
            "AtSource" => flow.SpawnStationNodeId,
            _ => "Floor_Dropped"
        };

        return new SolvedWorkpieceState(
            _wpState,
            new Vec3Mm(_wpWorldPos.X, _wpWorldPos.Y, _wpWorldPos.Z),
            flow.PartSizeMm,
            _wpYawDeg,
            carrier,
            _completedTransfers);
    }

    private List<SensorEvaluationState> EvaluateSensors(List<SolvedNodePose> nodes, SolvedWorkpieceState? wp)
    {
        var nodeById = nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var list = new List<SensorEvaluationState>(_layout.Sensors.Count);

        foreach (var s in _layout.Sensors)
        {
            Vec3Mm worldCenter;
            double yawDeg = 0;

            if (!string.IsNullOrWhiteSpace(s.ParentId) && nodeById.TryGetValue(s.ParentId, out var parentNode))
            {
                var (rx, rz) = RotateXz(s.CenterMm.X, s.CenterMm.Z, parentNode.YawDeg);
                worldCenter = new Vec3Mm(
                    Math.Round(parentNode.WorldCenterMm.X + rx, 3),
                    Math.Round(parentNode.WorldCenterMm.Y + s.CenterMm.Y, 3),
                    Math.Round(parentNode.WorldCenterMm.Z + rz, 3));
                yawDeg = parentNode.YawDeg;
            }
            else
            {
                worldCenter = new Vec3Mm(s.CenterMm.X, s.CenterMm.Y, s.CenterMm.Z);
            }

            var effSensorSize = EffectiveRotatedSize(s.SizeMm, yawDeg);
            bool hit = false;
            string hitBy = "";

            if (s.Enabled)
            {
                if (s.DetectTarget == "AnyWorkpiece" && wp is not null)
                {
                    if (BoxesOverlap(worldCenter, effSensorSize, wp.WorldCenterMm, wp.SizeMm, 0.0))
                    {
                        hit = true;
                        hitBy = $"Workpiece({wp.State})";
                    }
                }
                else if (s.DetectTarget == "AnyMovingTool")
                {
                    var m = nodes.FirstOrDefault(n =>
                        n.CollisionRole is "MovingAssembly" or "EndEffector" &&
                        BoxesOverlap(worldCenter, effSensorSize, n.WorldCenterMm, EffectiveRotatedSize(n.SizeMm, n.YawDeg), 0.0));
                    if (m is not null)
                    {
                        hit = true;
                        hitBy = m.Id;
                    }
                }
                else if (s.DetectTarget == "SpecificNode" && !string.IsNullOrWhiteSpace(s.TargetNodeId))
                {
                    if (nodeById.TryGetValue(s.TargetNodeId, out var target) &&
                        BoxesOverlap(worldCenter, effSensorSize, target.WorldCenterMm, EffectiveRotatedSize(target.SizeMm, target.YawDeg), 0.0))
                    {
                        hit = true;
                        hitBy = target.Id;
                    }
                }
            }

            var output = s.InvertLogic ? !hit : hit;
            list.Add(new SensorEvaluationState(
                s.Id, s.Name, s.ParentId, worldCenter, s.SizeMm, yawDeg,
                hit, output, s.FeedbackKind, s.FeedbackSymbol, hitBy));
        }
        return list;
    }

    private (double Value, bool SignalActive) ReadBoundValue(MotionBindingSpec m, ExternalControllerTelemetry? tel)
    {
        if (string.IsNullOrWhiteSpace(m.TargetId) || m.BindingType == "None")
        {
            return (0.0, false);
        }

        if (_localPreviewValues.TryGetValue(m.TargetId, out var manualOverride))
        {
            return (manualOverride, manualOverride > 0.5);
        }

        if (tel is null || !tel.Connected)
        {
            return (0.0, false);
        }

        return m.BindingType switch
        {
            "ServoAxis" => tel.Axes.TryGetValue(m.TargetId, out var ax) ? (ax.ActualPos, ax.IsBusy) : (0.0, false),
            "CylinderStroke" => tel.Cylinders.TryGetValue(m.TargetId, out var cyl) ? (cyl.StrokeRatio, cyl.IsFwdSensor) : (0.0, false),
            "VacuumState" => tel.Vacuums.TryGetValue(m.TargetId, out var vac) ? (vac.PressureKpa, vac.IsVacSensor) : (0.0, false),
            "DigitalOutput" => tel.IoValues.TryGetValue(m.TargetId, out var ioVal) ? (ioVal, ioVal > 0.5) : (0.0, false),
            "HandshakeSignal" => tel.HandshakeSignals.TryGetValue(m.TargetId, out var hs) ? (hs ? 1.0 : 0.0, hs) : (0.0, false),
            _ => (0.0, false)
        };
    }

    private static (double X, double Z) RotateXz(double x, double z, double yawDeg)
    {
        if (Math.Abs(yawDeg) < 1e-4) return (x, z);
        var rad = yawDeg * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return (x * cos - z * sin, x * sin + z * cos);
    }

    private static Vec3Mm EffectiveRotatedSize(Vec3Mm size, double yawDeg)
    {
        if (Math.Abs(yawDeg) < 1e-3) return size;
        var rad = yawDeg * Math.PI / 180.0;
        var c = Math.Abs(Math.Cos(rad));
        var s = Math.Abs(Math.Sin(rad));
        return new Vec3Mm(size.X * c + size.Z * s, size.Y, size.X * s + size.Z * c);
    }

    private static bool AreStructurallyAttached(
        KinematicNodeSpec a,
        KinematicNodeSpec b,
        Dictionary<string, KinematicNodeSpec> map)
    {
        if ((a.CollisionRole == "EndEffector" && b.CollisionRole == "ClampJaw") ||
            (b.CollisionRole == "EndEffector" && a.CollisionRole == "ClampJaw"))
        {
            return false;
        }
        return IsAncestor(a.Id, b, map) || IsAncestor(b.Id, a, map);
    }

    private static bool IsAncestor(string candidateAncestorId, KinematicNodeSpec node, Dictionary<string, KinematicNodeSpec> map)
    {
        var cur = node.ParentId;
        var guard = 0;
        while (!string.IsNullOrWhiteSpace(cur) && guard++ < 16)
        {
            if (string.Equals(cur, candidateAncestorId, StringComparison.OrdinalIgnoreCase)) return true;
            cur = map.TryGetValue(cur, out var p) ? p.ParentId : null;
        }
        return false;
    }

    private static bool BoxesOverlap(Vec3Mm c1, Vec3Mm s1, Vec3Mm c2, Vec3Mm s2, double marginMm)
    {
        var ox = (s1.X * 0.5 + s2.X * 0.5) - Math.Abs(c1.X - c2.X);
        var oy = (s1.Y * 0.5 + s2.Y * 0.5) - Math.Abs(c1.Y - c2.Y);
        var oz = (s1.Z * 0.5 + s2.Z * 0.5) - Math.Abs(c1.Z - c2.Z);
        return ox > marginMm && oy > marginMm && oz > marginMm;
    }

    private static double NormalizeDeg(double deg)
    {
        var r = deg % 360.0;
        if (r > 180.0) r -= 360.0;
        if (r < -180.0) r += 360.0;
        return Math.Round(r, 3);
    }

    private VerificationScorecard CloneScorecard() => new()
    {
        CollisionCount = _scorecard.CollisionCount,
        AirPickFaultCount = _scorecard.AirPickFaultCount,
        MidAirDropFaultCount = _scorecard.MidAirDropFaultCount,
        OvertravelFaultCount = _scorecard.OvertravelFaultCount,
        SafeZBreachWhileMovingCount = _scorecard.SafeZBreachWhileMovingCount,
        SuccessfulPickCount = _scorecard.SuccessfulPickCount,
        SuccessfulPlaceCount = _scorecard.SuccessfulPlaceCount,
        CurrentlyColliding = _scorecard.CurrentlyColliding,
        ActiveInterferencePairs = [.. _scorecard.ActiveInterferencePairs],
        AxisMaxObservedPos = new Dictionary<string, double>(_scorecard.AxisMaxObservedPos, StringComparer.OrdinalIgnoreCase),
        AxisMinObservedPos = new Dictionary<string, double>(_scorecard.AxisMinObservedPos, StringComparer.OrdinalIgnoreCase)
    };

    private void AppendEvent(string severity, string category, string code, string message)
    {
        _events.AddFirst(new VerificationEventEntry(DateTime.UtcNow, severity, category, code, message));
        while (_events.Count > 80)
        {
            _events.RemoveLast();
        }
    }
}
