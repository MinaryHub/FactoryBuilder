# FactoryLayoutBuilder 3D (독립 실행형 3D 설비 레이아웃 빌더 & HIL 검증기)

`FactoryLayoutBuilder 3D`는 `FactoryBuilder` 제어기(`http://127.0.0.1:5180`)와 네트워크(HTTP REST + WebSocket 20Hz)로 연동되어, **실제 자동화 설비와 동일한 1:1 밀리미터(mm) 기구학 환경에서 설비 레이아웃을 직관적으로 설계하고 시퀀스·티칭 좌표·안전 인터락·센서 피드백을 검증**하기 위한 별도 프로젝트입니다.

## 핵심 설계 목적 및 기능

1. **직관적인 1:1mm CAD 레이아웃 저작 UX (Phase 1 + Phase 2 내장)**
   - **다중 분할 도면 뷰포트 (`단일뷰` / `2분할: Top+3D` / `3분할: Top+Front+3D`)**: 평면도(`Top X-Z`)·정면도(`Front X-Y`) 직교 도면과 `3D 자유궤도`를 동시에 보며 원근 왜곡 없이 정밀 배치합니다.
   - **커서 고스트 배치 & 표면 자동 적층(Auto-Stacking) & 스마트 자동 부모 연결**: 팔레트 단품이나 복합 모듈 클릭 후 도면 원하는 곳을 찍으면 바닥(`Y=0mm`) 또는 지지 상면에 자동 밀착되며, 스테이션 위 클램프/광센서나 턴테이블 위 네스트는 `ParentId`가 자동 연결됩니다.
   - **직접 평면 드래그(`XZ`/`XY`) + 치수 스케일 그립(`■ W/H/D`)**: 선택 부품을 바로 드래그하여 수평 이동(`Alt+드래그`: 수직 높이 `Y` 조절)하고, 주황색 스케일 그립으로 가로·높이·깊이 치수를 마우스로 즉시 늘리고 줄입니다.
   - **자석 스마트 정렬선(Magnetic Guides) & 실시간 CAD 치수선**: 이웃 스테이션 중심선 및 `FactoryBuilder` 티칭 좌표(`🎯`)에 자동 자석 스냅(`Ctrl` 누르면 일시 해제)되며, 스테이션 간 피치·여유간격·노즐 하단 수직 클리어런스를 실시간 치수선으로 표시합니다.
   - **원클릭 복합 모듈 & 파라메트릭 자동 배치 마법사**:
     - 복합 모듈 4종: `스테이션+클램프+종속광센서 풀세트`, `2축(X-Z-θ) 헤드 세트`, `3축(X-Y-Z-θ) 직교 갠트리 세트`, `스토퍼·광센서 컨베이어 모듈`
     - 파라메트릭 마법사: **로터리 인덱스 턴테이블 `N분할(4/6/8/12)` 자동 생성** 및 **`행(Row)×열(Col)` 매트릭스 트레이 그리드 일괄 생성**
   - **60단계 Undo/Redo, 다중 선택 정렬·등간격 배분 & 씬 트리 드래그 부모 변경**:
     - `Ctrl+Z` / `Ctrl+Y`(취소/재실행), `Ctrl+D`(종속 부품 포함 복제), `R`(90° 회전), `G`(바닥 밀착), `F`(카메라 포커스), 방향키(`1mm` / `Shift+방향키` `10mm` 미세 이동)
     - 좌측 씬 트리에서 노드나 센서를 드래그&드롭하여 **월드 `[X, Y, Z]` 좌표를 그대로 유지한 채 부모 계층 변경** 지원

2. **설비 근접 물리/제어 검증 (Virtual Commissioning)**
   - **3D 기구 간섭·충돌 검출(Yaw 반영 AABB Interference)**: Safe-Z 인터락 누락이나 잘못된 Z 하강량으로 인해 노즐이 스테이션·비전 카메라·클램프 조와 충돌하는 순간 즉시 검출하고(`PackML Abort` 자동 발령 선택 가능), 충돌 쌍을 기록합니다.
   - **실물 자재 파지·이송·안착 물리 검증**: 티칭 좌표가 어긋나면 **`AIR_PICK_FAULT` (허공 흡착)** 또는 **`PART_DROP_FAULT` (자재 낙하)**를 즉시 검출합니다.
   - **부모 종속 3D 가상 광센서 폐루프 피드백(HIL)**: 스테이션에 종속된 광센서가 스테이션 이동·회전을 자동 추종하며, 자재 감지 시 `FactoryBuilder`의 `HandshakeSignal` 또는 `DI` 입력을 실시간 피드백합니다.
   - **양방향 프로젝트 동기화 (`⚡ 드래그 시 FB 티칭 실시간 추종` 포함)**: 3D 스테이션 배치 좌표를 `FactoryBuilder` 티칭값에 실시간 반영하거나 신규 실행 프로젝트로 배포합니다.

## 빌드 및 실행

**기본 사용법:** 별도 실행이 필요 없습니다. `FactoryBuilder.Host`가 3D 빌더를 같은 프로세스·포트에서 `/layout3d/`로 제공하며, Studio의 `설계 › 3D 레이아웃` 탭에서 바로 열립니다 (`FB_LAYOUT3D=on`, 기본값). 레이아웃 파일은 `data/layouts`(`FB_LAYOUTS_DIR`)에 저장됩니다.

**단독 실행 (개발용 / 3D를 별도 PC에서 돌리는 `FB_LAYOUT3D=remote:<url>` 구성):**

```powershell
cd layout-builder-3d
dotnet build FactoryLayoutBuilder.sln --configfile NuGet.offline.Config
dotnet run --project src\FactoryLayoutBuilder.Tests\FactoryLayoutBuilder.Tests.csproj --no-build
dotnet run --project src\FactoryLayoutBuilder.Host\FactoryLayoutBuilder.Host.csproj --no-build
```

- 기본 접속 주소: http://127.0.0.1:5190
- 연동 대상 기본값: http://127.0.0.1:5180 (`FactoryBuilder.Host`, 환경변수 `FLB_FB_URL`로 변경)
- FactoryBuilder 로그인 PIN은 `FB_PIN_ENGINEER` 환경변수로만 받습니다 (없으면 로그인하지 않음)
