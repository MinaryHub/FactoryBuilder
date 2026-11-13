# FactoryLayoutBuilder 3D (독립 실행형 3D 설비 레이아웃 빌더 & HIL 검증기)

`FactoryLayoutBuilder 3D`는 `FactoryBuilder` 제어기(`http://127.0.0.1:5180`)와 네트워크(HTTP REST + WebSocket 20Hz)로 연동되어, **실제 자동화 설비와 동일한 1:1 밀리미터(mm) 기구학 환경에서 시퀀스·티칭 좌표·안전 인터락·센서 피드백을 검증**하기 위한 별도 프로젝트입니다.

## 핵심 설계 목적 및 기능

1. **선언형 기구학 트리 조립 (`Parent ▸ Child` Forward Kinematics)**
   - 직교 서보축(`LinearAxis`), 회전 턴테이블/θ축(`RotaryAxis`), 공압 실린더(`PneumaticCylinder`), 진공 그리퍼(`VacuumTool`), 공정 스테이션(`Station`), 컨베이어(`Conveyor`), 비전 광학계(`VisionCamera`)를 다단 계층으로 조립합니다.
   - 4종의 산업용 아키텍처 프리셋 기본 내장:
     - `semi-gantry-bonder`: 오버헤드 X-Z-θ 다이 본더
     - `battery-xyz-conveyor`: 2차전지 인라인 컨베이어 + 3축(X-Y-Z-θ) 셀 스태커
     - `rotary-index-4st`: 4분할 로터리 인덱스 턴테이블(0°/90°/180°/270° 공전 네스트)
     - `dual-xy-wafer-stage`: 하부 적층형 XYθ 정밀 웨이퍼 스테이지 + 상부 Z 프로브

2. **설비 근접 물리/제어 검증 (Virtual Commissioning)**
   - **3D 기구 간섭·충돌 검출(AABB Interference)**: Safe-Z 인터락 누락이나 잘못된 Z 하강량으로 인해 스핀들/노즐이 스테이션·비전 카메라·클램프 조와 충돌하는 순간 즉시 검출하고(선택 시 `PackML Abort` 자동 발령), 충돌 쌍을 기록합니다.
   - **실물 자재 파지·이송·안착 물리 검증**: 진공 ON 시점에 노즐 끝단과 3D 자재의 실제 거리가 공차 이내일 때만 자재가 픽업됩니다. 티칭 좌표가 어긋나면 **`AIR_PICK_FAULT` (허공 흡착)** 또는 **`PART_DROP_FAULT` (자재 낙하)**를 검출합니다.
   - **3D 가상 광센서 폐루프 피드백(HIL Closed-Loop)**: 3D 감지 영역 내에 자재나 이동체가 진입하면 `FactoryBuilder`의 `HandshakeSignal` 또는 `DI` 입력 접점을 자동으로 ON/OFF 피드백합니다.
   - **양방향 프로젝트 동기화**:
     - `FB 설비 → 3D 자동구성`: `FactoryBuilder`에서 설비 프로젝트를 전환하면 축/티칭/디바이스 구성을 분석하여 3D 레이아웃을 자동 재합성합니다.
     - `3D 치수/티칭 → FB 동기화` 및 `신규 설비로 FB 배포`: 3D 공간에서 배치한 스테이션 좌표와 추가 축/디바이스를 역산하여 `FactoryBuilder`의 티칭 포지션 및 실행 가능한 다중 유닛 FSM 프로젝트로 즉시 배포합니다.

## 빌드 및 실행

```powershell
cd layout-builder-3d
dotnet build FactoryLayoutBuilder.sln --configfile NuGet.offline.Config
dotnet run --project src\FactoryLayoutBuilder.Tests\FactoryLayoutBuilder.Tests.csproj --no-build
dotnet run --project src\FactoryLayoutBuilder.Host\FactoryLayoutBuilder.Host.csproj --no-build
```

- 기본 접속 주소: http://127.0.0.1:5190
- 연동 대상 기본값: http://127.0.0.1:5180 (`FactoryBuilder.Host`)
