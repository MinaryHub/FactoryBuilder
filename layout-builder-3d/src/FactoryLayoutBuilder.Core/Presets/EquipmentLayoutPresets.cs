using FactoryLayoutBuilder.Core.Models;

namespace FactoryLayoutBuilder.Core.Presets;

public static class EquipmentLayoutPresets
{
    public sealed record PresetSummary(string PresetId, string Name, string ArchitectureType, string Domain, string Description);

    public static IReadOnlyList<PresetSummary> ListPresets() =>
    [
        new(
            "semi-gantry-bonder",
            "반도체 오버헤드 갠트리 다이 본더 (X-Z-θ)",
            "OverheadGantry",
            "Semiconductor",
            "FactoryBuilder 기본 반도체 본더와 1:1 치수 매칭 (Loader X=80mm, Vision X=210mm, Bond X=360mm, Safe-Z 5mm 인터락 검증)"),
        new(
            "battery-xyz-conveyor",
            "2차전지 인라인 컨베이어 + 3축(X-Y-Z-θ) 셀 스태커",
            "InlineConveyorXyz",
            "SecondaryBattery",
            "전면 인입 컨베이어(Z=-65mm)에서 후면 모듈 팔레트(Z=+65mm)로 X·Y·Z·θ 4자유도 이송 및 클램프 인터락 검증"),
        new(
            "rotary-index-4st",
            "4분할 로터리 인덱스 턴테이블 조립·검사기",
            "RotaryTurntable",
            "Semiconductor",
            "회전 인덱스 테이블(0°/90°/180°/270° 공전 네스트) + 로딩 픽앤플레이스 + 비전 검사 + 프레스 헤드 다중 유닛 검증"),
        new(
            "dual-xy-wafer-stage",
            "적층형 XYθ 정밀 웨이퍼 스테이지 & Z 프로브 검사기",
            "DualXyStage",
            "Semiconductor",
            "하부 Stage_X → Stage_Y → Theta 적층 이동 척과 상부 고정 브리지 Z 프로브/광학계 간 상대 기구학 검증")
    ];

    public static EquipmentLayoutDocument CreatePreset(string presetId) =>
        presetId.Trim().ToLowerInvariant() switch
        {
            "battery-xyz-conveyor" => CreateBatteryXyzConveyor(),
            "rotary-index-4st" => CreateRotaryIndexTurntable(),
            "dual-xy-wafer-stage" => CreateDualXyWaferStage(),
            _ => CreateSemiGantryBonder()
        };

    public static EquipmentLayoutDocument CreateSemiGantryBonder()
    {
        return new EquipmentLayoutDocument
        {
            LayoutId = "semi-gantry-bonder",
            Name = "반도체 오버헤드 갠트리 다이 본더 (X-Z-θ)",
            ArchitectureType = "OverheadGantry",
            TargetEquipmentId = "DieBonder_Cell01",
            Domain = "Semiconductor",
            GridExtentXMm = 540,
            GridExtentZMm = 320,
            GridStepMm = 50,
            Nodes =
            [
                new KinematicNodeSpec
                {
                    Id = "Node_BaseFrame",
                    Name = "석정반 베이스 프레임 (Granite Base)",
                    Kind = "BaseFrame",
                    LocalPosMm = new(215, -8, 0),
                    SizeMm = new(510, 16, 250),
                    ColorHex = "#1e293b",
                    CollisionRole = "None"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_GantryColLeft",
                    Name = "갠트리 좌측 지지 컬럼",
                    Kind = "GantryFrame",
                    LocalPosMm = new(-25, 62, -68),
                    SizeMm = new(24, 124, 28),
                    ColorHex = "#334155",
                    CollisionRole = "StaticFixture"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_GantryColRight",
                    Name = "갠트리 우측 지지 컬럼",
                    Kind = "GantryFrame",
                    LocalPosMm = new(455, 62, -68),
                    SizeMm = new(24, 124, 28),
                    ColorHex = "#334155",
                    CollisionRole = "StaticFixture"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_GantryBeam",
                    Name = "오버헤드 리니어 X 브리지 빔",
                    Kind = "GantryFrame",
                    LocalPosMm = new(215, 118, -34),
                    SizeMm = new(504, 18, 92),
                    ColorHex = "#26354d",
                    CollisionRole = "None"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_LoaderStation",
                    Name = "공급 웨이퍼/트레이 로더 (X=80mm)",
                    Kind = "Station",
                    LocalPosMm = new(80, 10, 0),
                    SizeMm = new(68, 20, 68),
                    ColorHex = "#1d4ed8",
                    CollisionRole = "StaticFixture",
                    StationRole = "PickLoader",
                    LinkedTeachingPosId = "Pos_PickTray"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VisionCamera",
                    Name = "하부 얼라인 비전 광학계 (X=210mm)",
                    Kind = "VisionCamera",
                    LocalPosMm = new(210, 12, 0),
                    SizeMm = new(46, 24, 46),
                    ColorHex = "#6d28d9",
                    CollisionRole = "StaticFixture",
                    StationRole = "VisionAlign",
                    LinkedTeachingPosId = "Pos_BottomVision",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "DigitalOutput",
                        TargetId = "DO_VisionTrigger"
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_BondStation",
                    Name = "본딩 히팅 스테이지 (X=360mm)",
                    Kind = "Station",
                    LocalPosMm = new(360, 7, 0),
                    SizeMm = new(78, 14, 78),
                    ColorHex = "#15803d",
                    CollisionRole = "StaticFixture",
                    StationRole = "ProcessStage",
                    LinkedTeachingPosId = "Pos_BondStage"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_StageClamp",
                    Name = "스테이지 양방향 공압 클램프",
                    ParentId = "Node_BondStation",
                    Kind = "PneumaticCylinder",
                    LocalPosMm = new(0, 10, 0),
                    SizeMm = new(10, 12, 54),
                    ColorHex = "#ea580c",
                    CollisionRole = "ClampJaw",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "CylinderStroke",
                        TargetId = "Cyl_StageClamp",
                        AxisVector = new(1, 0, 0),
                        Scale = 11.0,
                        SymmetricJawHalfSpanMm = 48.0,
                        HardLimitNeg = 0.0,
                        HardLimitPos = 1.0
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_CarriageX",
                    Name = "갠트리 X축 이동 새들 (Axis_X)",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, 108, 0),
                    SizeMm = new(44, 22, 44),
                    ColorHex = "#0284c7",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_X",
                        AxisVector = new(1, 0, 0),
                        Scale = 1.0,
                        ZeroOffset = 0.0,
                        HardLimitNeg = -10.0,
                        HardLimitPos = 450.0
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_SpindleZ",
                    Name = "본드 헤드 승강 Z축 스핀들 (Axis_Z)",
                    ParentId = "Node_CarriageX",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, -20, 0),
                    SizeMm = new(16, 32, 16),
                    ColorHex = "#64748b",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Z",
                        AxisVector = new(0, -1, 0),
                        Scale = 1.0,
                        ZeroOffset = 0.0,
                        HardLimitNeg = -2.0,
                        HardLimitPos = 65.0
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_ThetaChuck",
                    Name = "다이 회전 보정 θ축 블록 (Axis_Theta)",
                    ParentId = "Node_SpindleZ",
                    Kind = "RotaryAxis",
                    LocalPosMm = new(0, -16, 0),
                    SizeMm = new(28, 6, 28),
                    ColorHex = "#94a3b8",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Theta",
                        AxisVector = new(0, 1, 0),
                        Scale = 1.0,
                        ZeroOffset = 0.0,
                        HardLimitNeg = -180.0,
                        HardLimitPos = 180.0
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VacNozzle",
                    Name = "진공 흡착 콜렛 노즐 (Vac_HeadNozzle)",
                    ParentId = "Node_ThetaChuck",
                    Kind = "VacuumTool",
                    LocalPosMm = new(0, -6, 0),
                    SizeMm = new(20, 6, 20),
                    ColorHex = "#cbd5e1",
                    CollisionRole = "EndEffector",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "VacuumState",
                        TargetId = "Vac_HeadNozzle"
                    }
                }
            ],
            Sensors =
            [
                new VirtualSensorZoneSpec
                {
                    Id = "Sens_LoaderPart",
                    Name = "로더 포켓 자재 감지 포토센서",
                    ParentId = "Node_LoaderStation",
                    CenterMm = new(0, 14, 0),
                    SizeMm = new(44, 16, 44),
                    DetectTarget = "AnyWorkpiece",
                    FeedbackKind = "HandshakeSignal",
                    FeedbackSymbol = "HS_PartReady",
                    Enabled = true
                },
                new VirtualSensorZoneSpec
                {
                    Id = "Sens_StageBonded",
                    Name = "본드 스테이지 안착 완료 감지 센서",
                    ParentId = "Node_BondStation",
                    CenterMm = new(0, 11, 0),
                    SizeMm = new(50, 16, 50),
                    DetectTarget = "AnyWorkpiece",
                    FeedbackKind = "HandshakeSignal",
                    FeedbackSymbol = "HS_StageBonded",
                    Enabled = true
                }
            ],
            SafetyZones =
            [
                new SafetyEnvelopeSpec
                {
                    Id = "SafeZone_ZPlane",
                    Name = "Safe-Z 수평 이송 인터락 기준면 (Z <= 5.0mm / Y >= 57mm)",
                    ZoneKind = "SafeHeightPlane",
                    CenterMm = new(215, 57, 0),
                    SizeMm = new(460, 2, 160),
                    LinkedInterlockId = "INTLK_01",
                    SafeClearanceYmm = 57.0,
                    Enabled = true
                }
            ],
            WorkpieceFlow = new WorkpieceFlowSpec
            {
                Enabled = true,
                SpawnStationNodeId = "Node_LoaderStation",
                TargetStationNodeId = "Node_BondStation",
                VacuumToolNodeId = "Node_VacNozzle",
                PartSizeMm = new(24, 6, 24),
                PickToleranceHorizontalMm = 26.0,
                PickToleranceVerticalMm = 14.0,
                PlaceToleranceHorizontalMm = 32.0,
                PlaceToleranceVerticalMm = 18.0,
                AutoRespawnAfterCycle = true
            }
        };
    }

    public static EquipmentLayoutDocument CreateBatteryXyzConveyor()
    {
        return new EquipmentLayoutDocument
        {
            LayoutId = "battery-xyz-conveyor",
            Name = "2차전지 인라인 컨베이어 + 3축(X-Y-Z-θ) 셀 스태커",
            ArchitectureType = "InlineConveyorXyz",
            TargetEquipmentId = "BatteryStacker_XYZ01",
            Domain = "SecondaryBattery",
            GridExtentXMm = 560,
            GridExtentZMm = 380,
            GridStepMm = 50,
            Nodes =
            [
                new KinematicNodeSpec
                {
                    Id = "Node_BaseFrame",
                    Name = "스태커 메인 용접 프레임",
                    Kind = "BaseFrame",
                    LocalPosMm = new(220, -8, 0),
                    SizeMm = new(520, 16, 320),
                    ColorHex = "#1e293b"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_InfeedConveyor",
                    Name = "전면 셀 인입 컨베이어 라인 (Z=-65mm)",
                    Kind = "Conveyor",
                    LocalPosMm = new(130, 5, -65),
                    SizeMm = new(240, 10, 66),
                    ColorHex = "#0f172a"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_OutPalletConveyor",
                    Name = "후면 모듈 팔레트 컨베이어 라인 (Z=+65mm)",
                    Kind = "Conveyor",
                    LocalPosMm = new(290, 4, 65),
                    SizeMm = new(300, 8, 78),
                    ColorHex = "#0f172a"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_LoaderStation",
                    Name = "각형 셀 픽업 스토퍼 포켓 (X=80, Y=-65)",
                    Kind = "Station",
                    LocalPosMm = new(80, 10, -65),
                    SizeMm = new(74, 20, 54),
                    ColorHex = "#1d4ed8",
                    CollisionRole = "StaticFixture",
                    StationRole = "PickLoader",
                    LinkedTeachingPosId = "Pos_PickTray"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VisionCamera",
                    Name = "셀 QR/치수 얼라인 비전 (X=210, Y=0)",
                    Kind = "VisionCamera",
                    LocalPosMm = new(210, 12, 0),
                    SizeMm = new(52, 24, 52),
                    ColorHex = "#7e22ce",
                    CollisionRole = "StaticFixture",
                    StationRole = "VisionAlign",
                    LinkedTeachingPosId = "Pos_BottomVision",
                    Motion = new MotionBindingSpec { BindingType = "DigitalOutput", TargetId = "DO_VisionTrigger" }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_BondStation",
                    Name = "모듈 스태킹 매거진 팔레트 (X=360, Y=+65)",
                    Kind = "Station",
                    LocalPosMm = new(360, 7, 65),
                    SizeMm = new(92, 14, 70),
                    ColorHex = "#15803d",
                    CollisionRole = "StaticFixture",
                    StationRole = "ProcessStage",
                    LinkedTeachingPosId = "Pos_BondStage"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_StageClamp",
                    Name = "모듈 팔레트 정렬 클램프 실린더",
                    ParentId = "Node_BondStation",
                    Kind = "PneumaticCylinder",
                    LocalPosMm = new(0, 10, 0),
                    SizeMm = new(12, 14, 60),
                    ColorHex = "#f97316",
                    CollisionRole = "ClampJaw",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "CylinderStroke",
                        TargetId = "Cyl_StageClamp",
                        AxisVector = new(1, 0, 0),
                        Scale = 12.0,
                        SymmetricJawHalfSpanMm = 54.0,
                        HardLimitNeg = 0,
                        HardLimitPos = 1
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_GantryX",
                    Name = "갠트리 주행 X축 브리지 (Axis_X)",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, 118, 0),
                    SizeMm = new(42, 18, 250),
                    ColorHex = "#0369a1",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_X",
                        AxisVector = new(1, 0, 0),
                        Scale = 1.0,
                        HardLimitNeg = -15,
                        HardLimitPos = 450
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_CarriageY",
                    Name = "크로스 전후 이송 Y축 캐리지 (Axis_Y)",
                    ParentId = "Node_GantryX",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, -10, 0),
                    SizeMm = new(44, 18, 44),
                    ColorHex = "#0ea5e9",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Y",
                        AxisVector = new(0, 0, 1),
                        Scale = 1.0,
                        HardLimitNeg = -120,
                        HardLimitPos = 120
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_SpindleZ",
                    Name = "셀 그리퍼 승강 Z축 (Axis_Z)",
                    ParentId = "Node_CarriageY",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, -20, 0),
                    SizeMm = new(18, 32, 18),
                    ColorHex = "#64748b",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Z",
                        AxisVector = new(0, -1, 0),
                        Scale = 1.0,
                        HardLimitNeg = -2,
                        HardLimitPos = 65
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_ThetaChuck",
                    Name = "셀 극성 회전 θ축 (Axis_Theta)",
                    ParentId = "Node_SpindleZ",
                    Kind = "RotaryAxis",
                    LocalPosMm = new(0, -16, 0),
                    SizeMm = new(34, 6, 26),
                    ColorHex = "#94a3b8",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Theta",
                        AxisVector = new(0, 1, 0),
                        Scale = 1.0,
                        HardLimitNeg = -180,
                        HardLimitPos = 180
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VacNozzle",
                    Name = "대면적 진공 패드 그리퍼 (Vac_HeadNozzle)",
                    ParentId = "Node_ThetaChuck",
                    Kind = "VacuumTool",
                    LocalPosMm = new(0, -6, 0),
                    SizeMm = new(34, 6, 24),
                    ColorHex = "#cbd5e1",
                    CollisionRole = "EndEffector",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "VacuumState",
                        TargetId = "Vac_HeadNozzle"
                    }
                }
            ],
            Sensors =
            [
                new VirtualSensorZoneSpec
                {
                    Id = "Sens_InfeedCell",
                    Name = "인입 컨베이어 셀 도착 감지 센서",
                    ParentId = "Node_LoaderStation",
                    CenterMm = new(0, 14, 0),
                    SizeMm = new(56, 18, 46),
                    DetectTarget = "AnyWorkpiece",
                    FeedbackKind = "HandshakeSignal",
                    FeedbackSymbol = "HS_PartReady",
                    Enabled = true
                },
                new VirtualSensorZoneSpec
                {
                    Id = "Sens_PalletStacked",
                    Name = "모듈 팔레트 적재 감지 센서",
                    ParentId = "Node_BondStation",
                    CenterMm = new(0, 11, 0),
                    SizeMm = new(64, 18, 54),
                    DetectTarget = "AnyWorkpiece",
                    FeedbackKind = "HandshakeSignal",
                    FeedbackSymbol = "HS_StageBonded",
                    Enabled = true
                }
            ],
            SafetyZones =
            [
                new SafetyEnvelopeSpec
                {
                    Id = "SafeZone_ZPlane",
                    Name = "Safe-Z X/Y 갠트리 이송 안전면 (Z <= 5.0mm / Y >= 57mm)",
                    ZoneKind = "SafeHeightPlane",
                    CenterMm = new(220, 57, 0),
                    SizeMm = new(460, 2, 260),
                    LinkedInterlockId = "INTLK_01",
                    SafeClearanceYmm = 57.0,
                    Enabled = true
                }
            ],
            WorkpieceFlow = new WorkpieceFlowSpec
            {
                Enabled = true,
                SpawnStationNodeId = "Node_LoaderStation",
                TargetStationNodeId = "Node_BondStation",
                VacuumToolNodeId = "Node_VacNozzle",
                PartSizeMm = new(38, 8, 26),
                PickToleranceHorizontalMm = 32.0,
                PickToleranceVerticalMm = 16.0,
                PlaceToleranceHorizontalMm = 38.0,
                PlaceToleranceVerticalMm = 20.0,
                AutoRespawnAfterCycle = true
            }
        };
    }

    public static EquipmentLayoutDocument CreateRotaryIndexTurntable()
    {
        return new EquipmentLayoutDocument
        {
            LayoutId = "rotary-index-4st",
            Name = "4분할 로터리 인덱스 턴테이블 조립·검사기",
            ArchitectureType = "RotaryTurntable",
            TargetEquipmentId = "RotaryIndexer_4St01",
            Domain = "Semiconductor",
            GridExtentXMm = 540,
            GridExtentZMm = 380,
            GridStepMm = 50,
            Nodes =
            [
                new KinematicNodeSpec
                {
                    Id = "Node_BaseFrame",
                    Name = "턴테이블 설비 메인 베이스",
                    Kind = "BaseFrame",
                    LocalPosMm = new(210, -8, 0),
                    SizeMm = new(480, 16, 320),
                    ColorHex = "#1e293b"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_LoaderStation",
                    Name = "외곽 부품 공급 피더 (X=80mm)",
                    Kind = "Station",
                    LocalPosMm = new(80, 10, 0),
                    SizeMm = new(62, 20, 62),
                    ColorHex = "#1d4ed8",
                    CollisionRole = "StaticFixture",
                    StationRole = "PickLoader",
                    LinkedTeachingPosId = "Pos_PickTray"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_IndexTable",
                    Name = "중앙 4분할 인덱스 턴테이블 (Axis_Theta / Index)",
                    Kind = "RotaryAxis",
                    LocalPosMm = new(290, 4, 0),
                    SizeMm = new(190, 8, 190),
                    ColorHex = "#334155",
                    CollisionRole = "None",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Theta",
                        AxisVector = new(0, 1, 0),
                        Scale = 1.0,
                        HardLimitNeg = -360,
                        HardLimitPos = 720
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_BondStation",
                    Name = "인덱스 Nest #1 (로딩 포켓 -70mm → X=220mm)",
                    ParentId = "Node_IndexTable",
                    Kind = "Station",
                    LocalPosMm = new(-70, 6, 0),
                    SizeMm = new(46, 6, 46),
                    ColorHex = "#15803d",
                    CollisionRole = "StaticFixture",
                    StationRole = "ProcessStage",
                    LinkedTeachingPosId = "Pos_BondStage"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_Nest2_90",
                    Name = "인덱스 Nest #2 (90° 비전 검사 위치)",
                    ParentId = "Node_IndexTable",
                    Kind = "Station",
                    LocalPosMm = new(0, 6, -70),
                    SizeMm = new(46, 6, 46),
                    ColorHex = "#0f766e"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_Nest3_180",
                    Name = "인덱스 Nest #3 (180° 압입 공정 위치)",
                    ParentId = "Node_IndexTable",
                    Kind = "Station",
                    LocalPosMm = new(70, 6, 0),
                    SizeMm = new(46, 6, 46),
                    ColorHex = "#0f766e"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_Nest4_270",
                    Name = "인덱스 Nest #4 (270° 배출 위치)",
                    ParentId = "Node_IndexTable",
                    Kind = "Station",
                    LocalPosMm = new(0, 6, 70),
                    SizeMm = new(46, 6, 46),
                    ColorHex = "#0f766e"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VisionCamera",
                    Name = "상부 인덱스 비전 카메라 (ST2 90°)",
                    Kind = "VisionCamera",
                    LocalPosMm = new(290, 74, -70),
                    SizeMm = new(38, 28, 38),
                    ColorHex = "#7e22ce",
                    StationRole = "VisionAlign",
                    Motion = new MotionBindingSpec { BindingType = "DigitalOutput", TargetId = "DO_VisionTrigger" }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_PressCylinder",
                    Name = "ST3 공압 압입 실린더 헤드 (180°)",
                    Kind = "PneumaticCylinder",
                    LocalPosMm = new(360, 52, 0),
                    SizeMm = new(28, 34, 28),
                    ColorHex = "#ea580c",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "CylinderStroke",
                        TargetId = "Cyl_StageClamp",
                        AxisVector = new(0, -1, 0),
                        Scale = 22.0,
                        HardLimitNeg = 0,
                        HardLimitPos = 1
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_CarriageX",
                    Name = "로더 픽앤플레이스 X축 (Axis_X)",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, 108, 0),
                    SizeMm = new(40, 20, 40),
                    ColorHex = "#0284c7",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_X",
                        AxisVector = new(1, 0, 0),
                        Scale = 1.0,
                        HardLimitNeg = -10,
                        HardLimitPos = 320
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_SpindleZ",
                    Name = "로더 픽앤플레이스 Z축 (Axis_Z)",
                    ParentId = "Node_CarriageX",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, -22, 0),
                    SizeMm = new(16, 36, 16),
                    ColorHex = "#64748b",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Z",
                        AxisVector = new(0, -1, 0),
                        Scale = 1.0,
                        HardLimitNeg = -2,
                        HardLimitPos = 65
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VacNozzle",
                    Name = "로더 진공 픽업 노즐 (Vac_HeadNozzle)",
                    ParentId = "Node_SpindleZ",
                    Kind = "VacuumTool",
                    LocalPosMm = new(0, -20, 0),
                    SizeMm = new(20, 6, 20),
                    ColorHex = "#cbd5e1",
                    CollisionRole = "EndEffector",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "VacuumState",
                        TargetId = "Vac_HeadNozzle"
                    }
                }
            ],
            Sensors =
            [
                new VirtualSensorZoneSpec
                {
                    Id = "Sens_FeederPart",
                    Name = "피더 부품 감지 센서",
                    ParentId = "Node_LoaderStation",
                    CenterMm = new(0, 14, 0),
                    SizeMm = new(44, 16, 44),
                    DetectTarget = "AnyWorkpiece",
                    FeedbackKind = "HandshakeSignal",
                    FeedbackSymbol = "HS_PartReady",
                    Enabled = true
                },
                new VirtualSensorZoneSpec
                {
                    Id = "Sens_NestLoaded",
                    Name = "턴테이블 Nest 안착 감지 센서",
                    ParentId = "Node_BondStation",
                    CenterMm = new(0, 8, 0),
                    SizeMm = new(44, 18, 44),
                    DetectTarget = "AnyWorkpiece",
                    FeedbackKind = "HandshakeSignal",
                    FeedbackSymbol = "HS_StageBonded",
                    Enabled = true
                }
            ],
            SafetyZones =
            [
                new SafetyEnvelopeSpec
                {
                    Id = "SafeZone_ZPlane",
                    Name = "턴테이블 회전·이송 간섭 안전 높이 (Y >= 57mm)",
                    ZoneKind = "SafeHeightPlane",
                    CenterMm = new(200, 57, 0),
                    SizeMm = new(380, 2, 220),
                    LinkedInterlockId = "INTLK_01",
                    SafeClearanceYmm = 57.0,
                    Enabled = true
                }
            ],
            WorkpieceFlow = new WorkpieceFlowSpec
            {
                Enabled = true,
                SpawnStationNodeId = "Node_LoaderStation",
                TargetStationNodeId = "Node_BondStation",
                VacuumToolNodeId = "Node_VacNozzle",
                PartSizeMm = new(22, 6, 22),
                PickToleranceHorizontalMm = 28.0,
                PickToleranceVerticalMm = 16.0,
                PlaceToleranceHorizontalMm = 32.0,
                PlaceToleranceVerticalMm = 20.0,
                AutoRespawnAfterCycle = true
            }
        };
    }

    public static EquipmentLayoutDocument CreateDualXyWaferStage()
    {
        return new EquipmentLayoutDocument
        {
            LayoutId = "dual-xy-wafer-stage",
            Name = "적층형 XYθ 정밀 웨이퍼 스테이지 & Z 프로브 검사기",
            ArchitectureType = "DualXyStage",
            TargetEquipmentId = "WaferStage_XYT01",
            Domain = "Semiconductor",
            GridExtentXMm = 500,
            GridExtentZMm = 360,
            GridStepMm = 50,
            Nodes =
            [
                new KinematicNodeSpec
                {
                    Id = "Node_BaseFrame",
                    Name = "방진 에어마운트 석정반",
                    Kind = "BaseFrame",
                    LocalPosMm = new(200, -8, 0),
                    SizeMm = new(440, 16, 300),
                    ColorHex = "#1e293b"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_OpticsBridge",
                    Name = "중앙 고정 광학/프로브 브리지 아치",
                    Kind = "GantryFrame",
                    LocalPosMm = new(200, 112, 0),
                    SizeMm = new(56, 18, 260),
                    ColorHex = "#334155"
                },
                new KinematicNodeSpec
                {
                    Id = "Node_StageX",
                    Name = "하부 정밀 리니어 X 스테이지 (Axis_X)",
                    Kind = "LinearAxis",
                    LocalPosMm = new(80, 8, 0),
                    SizeMm = new(150, 12, 150),
                    ColorHex = "#0369a1",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_X",
                        AxisVector = new(1, 0, 0),
                        Scale = 0.5,
                        HardLimitNeg = -50,
                        HardLimitPos = 420
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_StageY",
                    Name = "적층 정밀 리니어 Y 스테이지 (Axis_Y)",
                    ParentId = "Node_StageX",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, 12, 0),
                    SizeMm = new(130, 12, 130),
                    ColorHex = "#0284c7",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Y",
                        AxisVector = new(0, 0, 1),
                        Scale = 1.0,
                        HardLimitNeg = -90,
                        HardLimitPos = 90
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_BondStation",
                    Name = "300mm 진공 웨이퍼 회전 척 (Axis_Theta)",
                    ParentId = "Node_StageY",
                    Kind = "RotaryAxis",
                    LocalPosMm = new(0, 10, 0),
                    SizeMm = new(110, 8, 110),
                    ColorHex = "#15803d",
                    CollisionRole = "StaticFixture",
                    StationRole = "ProcessStage",
                    LinkedTeachingPosId = "Pos_BondStage",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Theta",
                        AxisVector = new(0, 1, 0),
                        Scale = 1.0,
                        HardLimitNeg = -180,
                        HardLimitPos = 180
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_ProbeHeadZ",
                    Name = "수직 계측 Z 프로브 헤드 (Axis_Z)",
                    ParentId = "Node_OpticsBridge",
                    Kind = "LinearAxis",
                    LocalPosMm = new(0, -28, 0),
                    SizeMm = new(24, 38, 24),
                    ColorHex = "#64748b",
                    CollisionRole = "MovingAssembly",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "ServoAxis",
                        TargetId = "Axis_Z",
                        AxisVector = new(0, -1, 0),
                        Scale = 1.0,
                        HardLimitNeg = -2,
                        HardLimitPos = 60
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VacNozzle",
                    Name = "계측 컨택트 팁 / 노즐 (Vac_HeadNozzle)",
                    ParentId = "Node_ProbeHeadZ",
                    Kind = "VacuumTool",
                    LocalPosMm = new(0, -22, 0),
                    SizeMm = new(14, 8, 14),
                    ColorHex = "#e2e8f0",
                    CollisionRole = "EndEffector",
                    Motion = new MotionBindingSpec
                    {
                        BindingType = "VacuumState",
                        TargetId = "Vac_HeadNozzle"
                    }
                },
                new KinematicNodeSpec
                {
                    Id = "Node_VisionCamera",
                    Name = "동축 현미경 얼라인 카메라",
                    ParentId = "Node_OpticsBridge",
                    Kind = "VisionCamera",
                    LocalPosMm = new(38, -16, 0),
                    SizeMm = new(26, 26, 26),
                    ColorHex = "#7e22ce",
                    Motion = new MotionBindingSpec { BindingType = "DigitalOutput", TargetId = "DO_VisionTrigger" }
                }
            ],
            Sensors =
            [
                new VirtualSensorZoneSpec
                {
                    Id = "Sens_ChuckUnderOptics",
                    Name = "웨이퍼 척 프로브 정위치 진입 센서",
                    CenterMm = new(200, 34, 0),
                    SizeMm = new(60, 24, 60),
                    DetectTarget = "SpecificNode",
                    TargetNodeId = "Node_BondStation",
                    FeedbackKind = "HandshakeSignal",
                    FeedbackSymbol = "HS_PartReady",
                    Enabled = true
                }
            ],
            SafetyZones =
            [
                new SafetyEnvelopeSpec
                {
                    Id = "SafeZone_ProbeZ",
                    Name = "프로브 충돌 방지 안전 높이 (Y >= 52mm)",
                    ZoneKind = "SafeHeightPlane",
                    CenterMm = new(200, 52, 0),
                    SizeMm = new(340, 2, 220),
                    LinkedInterlockId = "INTLK_01",
                    SafeClearanceYmm = 52.0,
                    Enabled = true
                }
            ],
            WorkpieceFlow = new WorkpieceFlowSpec
            {
                Enabled = false,
                SpawnStationNodeId = "Node_BondStation",
                TargetStationNodeId = "Node_BondStation",
                VacuumToolNodeId = "Node_VacNozzle",
                PartSizeMm = new(70, 3, 70)
            }
        };
    }
}
