# FactoryBuilder v1.9.0 — Autonomous Lights-Out Fab FA Platform (7-Segment S-Curve · Ubuntu Server RT/Watchdog · CC-Link IE · DeviceNet · PROFINET · FANUC FOCAS · RFID/S3F17 Genealogy · R2R APC · 3D Blackbox · SEMI E84 & Fleet · BangDB)

**무인 자동화(Lights-Out Fab) 양산 설비 및 베이(Bay) 통합 제어 프레임워크 · 3차 Jerk 제한 7구간 $C^2$ S-Curve 모션 궤적 플래너 · 무모니터(Headless) Ubuntu Server 22.04/24.04 LTS 실시간(`PREEMPT_RT` · `isolcpus` · `/dev/watchdog` `#7001`) 네이티브 운영 스택 · 14대 산업용 필드버스/CNC/모션 드라이버 완비(`CC-Link IE` · `ODVA DeviceNet` · `PROFINET IO RT` · `FANUC FOCAS2 CNC` · `EtherCAT` · `Siemens S7` · `MELSEC 3E` · `LS XGT` · `Modbus TCP` · `OPC-UA` · `SECS/GEM`) · 임베디드 BangDB([knoxxr/bangdb](https://github.com/knoxxr/bangdb)) 통합 솔루션**

---

## 아키텍처 구성 (`v1.9.0`: Phase 1 ~ Phase 13 전 계층 양산 완비)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE (13개 전문 탭) & Touch HMI** | `src/studio-app/public/` | • **S-Curve 모션 · Ubuntu RT 관제 (탭 13)**: 3차 Jerk 제한 7구간 $C^2$ S-Curve vs 사다리꼴 4채널 동기 파형 설계기(위치·속도·가속도·Jerk 및 85Hz 잔류진동 저감률), Ubuntu Server `PREEMPT_RT` / `isolcpus` / `FB_HOST` LAN 바인딩 진단, 6구간 마이크로초(`µs`) 스캔 지터 히스토그램 및 `#7001` 워치독 결함 주입<br>• **자재 역추적 · R2R 보정 · 3D 블랙박스 (탭 12)**, **SEMI E84 물류 & 플릿 관제 (탭 11)**, **웨이퍼/트레이 맵 & OEE (탭 10)**, **BangDB · SPC/FDC (탭 9)**, **비전 & 캘리브레이션 (탭 8)**, **100Hz 오실로스코프 (탭 7)**, **4대 필드버스·CNC & 양방향 GEM (탭 4)**, **I/O Force & 래더 (탭 2)**, **스마트 한국어 호버 도움말 (`tooltip.js`)**, **오퍼레이터 터치 HMI (`hmi.html`)** |
| **L3 Precision S-Curve Motion & Linux RT Watchdog** | `FactoryBuilder.Core/MotionAndRt` | • **7구간 $C^2$ S-Curve 플래너 (`SevenSegmentSCurvePlanner`)**: 풀크루즈(7구간), 삼각가속(5구간), 단거리(6구간), 미세스텝(4구간 순수 Jerk 펄스) 해석적 궤적 및 기구 잔류진동 억제율 계산<br>• **Ubuntu Server 네트워크 리졸버 & RT 워치독 (`ServerNetworkBindResolver`, `LinuxRtKernelAndWatchdogMonitor`)**: `FB_HOST=0.0.0.0` 헤드리스 LAN 개방, `/sys/kernel/realtime` · `/sys/devices/system/cpu/isolated` 감지, `/dev/watchdog` 하트비트(`'V'` 매직 종료), 마이크로초 지터 가드밴드(`#7001` / `SOP-RT-7001`) |
| **L3 Traceability, Closed-Loop R2R APC & Blackbox** | `FactoryBuilder.Core/Traceability` | • **RFID/S3F17 & 단품 계보 관리 (`RfidAndGenealogyManager`)**: SEMI E87/E99 캐리어 UID·Lot·25슬롯 검수, Cross-Slot 착공 차단(`#6001`), 단품 시리얼(`e-DHR`) BangDB 영속화<br>• **폐루프 자동 공정 보정기 (`RunToRunApcController`)**: 스핀들 열변위 추종 EWMA 역보정($u_{k+1}=\operatorname{clamp}(u_k-\lambda e_k, \pm U_{\max})$) 및 가드밴드 클램프(`#6002`)<br>• **사고 블랙박스 포렌식 리코더 (`BlackboxFlightRecorder`)**: 상시 50Hz 기구·센서 순환 기록 후 알람 전후 프레임을 불변 캡슐(`INC-xxxx`)로 동결 보존 |
| **L3 Bay Logistics, Wafer Map, OEE & Ladder** | `FactoryBuilder.Core/Logistics` · `Production` · `Diagnostics` | SEMI E84-1109 PIO(`TP1~TP5` `#5001`, 라이트커튼 `#5002`), `CELL-01~04` TOC 플릿 관제, SEMI E142 빈 맵, SEMI E10 OEE·SOP(`#1001~#7001`), 안전 I/O Force & IEC 61131-3 비주얼 래더(`LD`) |
| **L3 BangDB Historian, SPC & FDC Analytics** | `src/bangdb/` & `FactoryBuilder.Core/Analytics` | 순수 Go 정적 컴파일 임베디드 **[BangDB](https://github.com/knoxxr/bangdb) (`v0.7.73`, B+Tree + WAL `factory_historian.bangdb`)**, 내장 웹 콘솔(`18080`) + Wire(`7432`), $C_p / C_{pk} / P_{pk}$, Nelson 규칙, FDC 예지보전(`#4001`) |
| **L2 Hardware SDKs, CNC & Industrial Fieldbus** | `FactoryBuilder.Drivers` | **SECS/GEM HSMS**, **CC-Link IE Field Basic (`UDP 61450`, `SLMP 0x0E00`)**, **ODVA DeviceNet (`CAN 11-bit Group 2 Poll & CIP`)**, **PROFINET IO RT (`EtherType 0x8892`)**, **FANUC FOCAS2 CNC (`TCP 8193`, `0xA0A0A0A0`)**, **Ajinextek AXL**, **ACS Motion**, **EtherCAT Master (CiA-402 + ADS)**, **OPC-UA**, **Siemens S7**, **LS XGT**, **MELSEC 3E**, **Modbus TCP** |
| **L1 Native HAL Kernel & Ubuntu Deploy** | `src/hal-native/` & `deploy/ubuntu/` | Rust C-ABI(`factory_hal.dll` / `libfactory_hal.so`) **256 DI/DO (4×64-bit) · 32 AI/AO (f64)** Lock-Free Atomic 프로세스 이미지 및 E-Stop 전 채널 차단 래치, Ubuntu Server `systemd` 데몬(`CAP_NET_RAW`, `LimitRTPRIO=95`), 원클릭 인스톨러(`install-ubuntu-server.sh`), 멀티스테이지 `Dockerfile` |

---

## 빠른 실행 및 배포 가이드 (Quick Start)

### 1. Windows / Linux 개발·운용 실행
```powershell
# Windows 원클릭 실행
.\scripts\start-studio.ps1

# 폐쇄망 오프라인 빌드 (.NET 9 / .NET 10 SDK 자동 호환)
dotnet build src/runtime-dotnet/FactoryBuilder.sln --configfile src/runtime-dotnet/NuGet.offline.Config
```
- **엔지니어링 Studio IDE (`v1.9.0`, 설계·연결·시험·생산 순서의 메뉴)**: http://127.0.0.1:5180
  - **처음 쓰는 분**: 프로그램을 열면 **홈**에 7단계 진행 순서가 나옵니다. 끝낸 단계는 체크되고, 지금 할 단계가 강조됩니다. 메뉴는 왼쪽에 `설계 → 연결 → 시험 → 생산` 순서로 있습니다.
  - 전문가용 화면(코드 생성, 물류, 자재 추적, 모션 등)은 왼쪽 아래 `전문가 화면 보기`를 눌러야 나옵니다.
  - `설계 › 설비 구성`에서 축·실린더·진공·I/O·신호·알람·레시피·유닛을 추가하고 이름을 바꿉니다. 이름을 바꾸면 스텝·조건식·인터락·C# 스크립트에서 쓰이는 곳이 함께 바뀌고, 지우기 전에는 쓰이는 곳을 보여 줍니다. 편집하는 동안 서버가 계속 검사해 고칠 것을 `⚠ 고칠 것 N건`으로 알려 줍니다.
  - 운전 바 아래 **다음 할 일** 줄이 지금 눌러야 할 버튼을 알려 주고, 알람이 나면 원인과 복구 순서를 번호로 보여 줍니다.
  - 모르는 용어는 `도움말 › 용어 사전`에서 현장(PLC) 용어와 나란히 찾아볼 수 있습니다 (예: 시퀀스 = SFC, 전이 = 스텝 진행 조건).
- **가상 시운전**: 실제 장비 없이 [원점 초기화] → [자동 시작]으로 가상 설비를 돌리고, 시퀀스 그림의 현재 스텝과 기구 상태 패널로 확인합니다. 대상 장비의 제어 주기·지터는 `scripts/jitter-bench/run-scenario.sh`로 실측합니다.
- **내장 BangDB 웹 콘솔 & BangDB Manager `/v1` API**: http://127.0.0.1:18080 (`bangdb://127.0.0.1:7432`)
- **현장 오퍼레이터 터치 HMI**: http://127.0.0.1:5180/hmi.html (설비 이름 아래에 실장비인지 가상 설비인지 표시. 엔지니어/관리자 PIN은 서버 환경변수 `FB_PIN_ENGINEER` / `FB_PIN_ADMIN`으로 설정 — 현장 설치 시 기본값을 반드시 변경)

#### 시퀀스 작성
- **스텝 동작 15종**: 기다리기(`None`, `Dwell`, `DwellRecipeParam`) · 움직이기(`MoveAxisNamed`, `MoveAxisAbs`, `MoveAxisRel`, `CylinderActuate`, `VacuumActuate`) · 출력과 신호(`SetOutput`, `SetAnalog`, `SetSignal`) · 생산과 알람(`JudgePart`, `IncrementCycleCount`, `RaiseAlarm`) · 고급(`InvokeCustomHook`). 숫자가 들어가는 자리에는 `Recipe.항목이름`을 쓸 수 있습니다.
- **조건식**: 괄호, `&&` `||` `!`, 비교, 사칙연산을 씁니다. 예: `(DI_PartPresent == 1 || Recipe.DryRun == 1) && Axis_Z.InPos(Pos_SafeUp)`. **모르는 이름이 든 조건은 참이 되지 않고, 그런 프로젝트는 자동 시작을 거부**합니다(어디가 틀렸는지 함께 표시).
- **인터락**: 축(`MoveAny`/`MovePositive`/`MoveNegative`/`Home`), 실린더(`ActuateFwd`/`ActuateBwd`), 진공(`Suction`/`Release`), 출력(`OutputOn`/`OutputOff`), 설비 전체(`SystemExecute`)를 막습니다. 움직이는 도중에 조건이 깨지면 축을 세웁니다.
- **저장 규칙**: 설비를 만들 수 없는 오류(중복 이름, 빠진 배선 등)는 저장을 거부합니다. 그 밖의 오류는 저장은 되지만 고칠 때까지 자동 시작이 막힙니다. 다른 화면에서 먼저 저장했으면 덮어쓰기 전에 묻습니다. 직전 파일은 `project.json.bak`으로 남습니다.

#### 버전 관리
- **저장할 때마다 버전이 하나 남습니다.** 따로 할 일은 없습니다. 내용이 같으면 새 버전을 만들지 않습니다. 왼쪽 메뉴의 `버전 기록`이나 위쪽의 `버전 N`에서 봅니다.
- **바뀐 것 보기**: 버전마다 무엇이 어떻게 바뀌었는지(예: `Axis_X › Pos_PickTray 위치 80 → 82.5`) 보여 줍니다. 직전 버전 또는 지금 편집 중인 내용과 비교할 수 있고, 저장하지 않은 변경도 저장 전에 확인합니다.
- **이름과 메모**: 출하 버전처럼 중요한 것에 이름을 붙입니다. 저장할 때 메모를 남길 수도 있습니다. 만든 사람은 `내 이름`에 적어 두면 기록됩니다(로그인과는 별개이며 스스로 적는 값입니다).
- **되돌리기**: 예전 내용으로 **새 버전을 만듭니다**. 지금 버전은 지워지지 않습니다. 운전 중에는 거부합니다. `새 프로젝트로 복사`와 `파일로 받기`도 됩니다.
- **보관**: `data/versions/`에 프로젝트별로 저장합니다. 이름 없는 버전은 최근 300개까지, 이름을 붙인 버전과 첫 버전은 계속 남습니다. 예전 스냅샷은 처음 한 번 자동으로 가져옵니다. 다른 디스크로의 백업은 따로 하세요.
- 자동 점검 성적서에는 점검한 버전 번호가 적힙니다. 그 뒤에 프로젝트가 바뀌면 홈에서 다시 점검하라고 알려 줍니다.
- API: `GET /api/versions`, `GET /api/versions/{n}`, `POST /api/versions/compare`, `POST /api/versions/{n}/describe`, `POST /api/versions/{n}/restore` (이전 `/api/snapshots`는 없어졌습니다).

#### 생산 운전
- **완료 후 정지**: 지금 만드는 제품까지 끝내고 일시정지합니다(`POST /api/command/cycle-stop`). **스텝 건너뛰기**는 알람 설정에서 `무시`를 허용한 알람으로 멈췄을 때만 됩니다(`/api/command/skip-step`).
- **신호탑·부저**: `DO_TowerLampRed` / `Yellow` / `Green` / `Buzzer` 이름의 출력이 있으면 설비 상태에 맞춰 켭니다. 화면의 램프도 같은 값입니다. `부저 끄기`는 알람을 지우지 않습니다.
- **이력**: 알람 이력, 자주 나는 알람, 시간대별 생산 실적을 `생산 › 알람 · 생산 이력`과 HMI에서 보고 CSV로 받습니다(`data/alarm_history.jsonl`, `data/production_history.jsonl`에 저장되어 다시 켜도 남습니다). API: `/api/alarms/history`, `/api/alarms/statistics`, `/api/production/runs`.
- **연결 끊김**: 서버에서 3초 동안 소식이 없으면 화면을 흐리게 하고 끊김을 알립니다. 화면의 비상정지가 서버에 닿지 않으면 **현장 EMO 버튼을 누르라고** 바로 경고합니다.

#### 실장비 연결 (가상 설비 → 실제 PLC)
- Studio `연결 › PLC · 통신`의 **실장비 연결 · I/O 주소**에서 설비 모드를 `실장비`로 바꾸고, 모든 입출력에 드라이버와 주소를 지정한 뒤 정지 상태에서 저장합니다. (`equipment.plantMode: "Real"`, 환경변수 `FB_PLANT_MODE`가 우선)
- **실통신 I/O 드라이버 (256 DI/DO 채널 `0..255`, 32 AI/AO 채널 `0..31` + `Scale`/`Offset` 스케일링 지원)**:
  - **Modbus TCP (`ModbusTcp`)**: 디지털 입력 `DI:n`(FC02) 또는 `COIL:n`(FC01), 디지털 출력 `COIL:n`(FC0F), 아날로그 입력 `IR:n`(FC04)/`HR:n`(FC03), 아날로그 출력 `HR:n`(FC06/FC10). 엔드포인트 `IP:포트/유닛ID`. 원자적 쓰기 스냅샷 및 120레지스터 청킹 지원.
  - **Mitsubishi MELSEC MC 3E Binary TCP (`MelsecMc3E`)**: 비트 디바이스 `X/Y/M/L/B:n` (`0x0401`/`0x1401` sub `0x0001`), 워드/아날로그 디바이스 `D/W/ZR:n` (sub `0x0000`). 엔드포인트 `IP:포트`.
  - **Siemens S7 (`SiemensS7`, ISO-on-TCP)**: 비트 `DB10.DBX0.3`/`M10.3`/`I0.0`/`Q0.0`, 아날로그 `DB10.DBW4`/`MW20`/`IW64`/`QW80`, 축 레지스터 `DB14.DBD0`/`MD20`. 엔드포인트 `IP:102/랙/슬롯`(S7-1200·1500은 `/0/1`, S7-300은 `/0/2`). S7-1200·1500은 PLC에서 PUT/GET 허용과 DB의 `최적화된 블록 액세스` 해제가 필요합니다.
  - **LS XGT FEnet (`LsXgtFenet`)**: 비트 `M0010A`(워드 10의 비트 A)/`D100.A`, 아날로그 `D100`, 축 레지스터 `D300`(2워드). 엔드포인트 `IP:2004`. 출력 비트는 워드 단위로 쓰므로 **입력과 출력을 같은 워드에 두지 마세요**(저장 전 검사로 막습니다).
  - ⚠️ S7과 XGT는 공개된 프로토콜 자료와 모의 PLC 서버로만 검증했습니다. **실제 PLC에서는 출력이 안전한 상태에서 I/O를 한 점씩 먼저 확인하세요.**
  - 그 외 필드버스/모션/물류(EtherCAT, AXL, ACS, Vision, E84 등)는 프로토콜 코덱·SIL 시뮬레이션 계층으로 동작하며, 실장비 모드에서는 Studio 가상 전용 탭에 안내 배너가 표시되고 시뮬레이션 전용 API(`/api/vision/inspect`, `/api/logistics/e84/handoff`)는 차단(HTTP 409)됩니다.
- 통신은 제어 스캔과 분리된 전용 백그라운드 스레드에서 연결을 유지하며, 입력 응답이 300ms 넘게 없으면 **#8100 실장비 I/O 통신 끊김** 알람과 함께 비상정지하고 해당 드라이버의 입력을 모두 OFF로 둡니다.
- 실장비 모드에서는 가상 설비와 가상 고장 주입이 꺼지고, 매핑되지 않은 입력은 OFF입니다. 출력(256 DO + 32 AO)은 처음(또는 가상→실장비 전환 시) 모두 OFF/0으로 시작하며, 실린더·진공 상태는 실제 필드 DI 비트를 반영합니다.
- 축은 가짜 원점을 잡지 않습니다. **PLC 위치결정 축**(위 네 프로토콜의 32비트 레지스터)으로 연결하면 [원점 초기화] 때 원점 미완료 축에 원점 요청을 보내고, 모든 축의 원점 완료를 기다린 뒤(`원점 복귀 중`, [정지]로 취소 가능) 준비 완료가 됩니다. 제한시간을 넘기면 **#8201**, 연결이 없는 축은 **#8200**, PLC 축 알람 신호는 **#8202**(운전 중이면 일시정지).
  - 원점은 축의 `원점 순서(homeOrder)`가 작은 것부터 잡습니다. 부딪칠 수 있는 축(보통 Z)을 먼저 보내세요. 실린더는 모든 축이 원점을 잡은 뒤 후진하며, `원점 전에 후진(retractBeforeHoming)`을 켜면 축보다 먼저 후진시킵니다. 후진 센서가 오지 않으면 **#8203**.
  - 신호 약속: `[원점 시작] ON → PLC 원점 복귀 → [원점 완료] ON → [원점 시작] OFF`, `[목표 위치 레지스터(32비트) + 선택적 목표 속도 레지스터(targetVelRegister)] 쓰기 → [이동 시작] ON → PLC [이동 중] ON → [이동 시작] OFF → 이동 끝나면 [이동 중] OFF`.
  - 비상정지 시 대기 중이던 `MoveStart`/`HomeStart` 요청을 즉시 초기화하며, `[정지]` 시 선택적 `stopDo` 정지 펄스를 출력합니다.
  - Studio **축 연결 (PLC 위치결정)** 표에서 지정하며, `축 신호 자동 만들기`는 빈 채널에 신호 4개와 레지스터를 자동 생성합니다(PLC 프로그램과 맞춰 조정).
- 비상정지 인터락은 운전 중이 아니어도 항상 감시합니다. 실장비로 켜면 통신이 붙기 전 입력이 OFF라 비상정지 상태로 시작하며, 통신·EMO가 정상이 되면 [알람 해제]로 복구합니다.
- **생존 신호(Heartbeat)**: `설비 기본`에서 정하면 PC는 `heartbeatDo`를 0.5초마다 바꾸고, `plcHeartbeatDi`가 제한 시간 동안 바뀌지 않으면 비상정지합니다. **PC가 멈추는 경우는 PLC가 `heartbeatDo`를 보고 스스로 설비를 세우도록 짜야 합니다.**
- 프로그램을 정상 종료하면 실장비 출력을 모두 끕니다. 꺼지면 떨어지는 물건이 있으면 `outputsOnShutdown: "Hold"`로 마지막 상태를 유지합니다.
- 재시작하면 마지막으로 쓰던 프로젝트로 다시 뜹니다(`data/active-project.json`, `FB_PROJECT` 환경변수가 우선). 그 파일이 깨졌으면 직전 저장본(`.bak`), 그것도 안 되면 기본 템플릿으로 뜨고 화면에 이유를 알립니다.

#### 안전·보안·성능 기본 동작 (현장 적용 전 확인)
- **권한·세션·감사 로그**: 로그인 없이 접속하면 *이 PC(루프백)*에서만 엔지니어, 다른 PC에서는 운전자(Operator)입니다. 리버스 프록시 뒤에서는 `FB_TRUST_LOOPBACK=0`으로 모든 접속에 로그인을 요구하세요. 로그인 세션은 `FB_SESSION_TTL_MINUTES`(기본 480분) 후 자동 만료되며, HMI/Studio 잠금 시 `POST /api/auth/logout`으로 토큰을 즉시 폐기합니다. 모든 감사 로그(JSONL/CSV)에는 수행자(`Actor`)가 함께 기록됩니다.
- **CORS & PIN**: CORS는 기본적으로 동일 출처만 허용하며, 외부 도메인이 필요할 때만 `FB_CORS_ORIGINS`(쉼표 구분)로 명시합니다. `FB_PIN_ENGINEER` / `FB_PIN_ADMIN`을 정하지 않으면 기본 PIN은 이 PC에서만 통합니다(다른 PC에서는 로그인 거부). PIN을 5번 틀리면 1분간 잠깁니다.
- **운전 중 변경 금지**: 자동 운전·일시정지 중에는 저장·프로젝트 전환·버전 되돌리기·**레시피 전환(`POST /api/command/recipe`)**이 모두 거부(HTTP 409)됩니다(정지·준비 완료·생산 완료·비상정지 상태에서만 가능). 저장해도 비상정지 래치와 출력(DO/AO)은 바뀌지 않습니다.
- **수동 조작 및 I/O Force 안전 보호**: 축 이동·실린더·진공·아날로그 출력(`AnalogOut`)·강제 출력은 자동 운전 중에 거부됩니다. 실장비 모드에서는 **비상정지 DI(`emergencyAbort: true`)의 Force가 차단**되며, 활성화된 I/O Force가 남아 있는 상태에서는 **자동 시작(`Start`)이 차단**됩니다.
- **비상정지 해제**: [알람 해제]/[원점 초기화]는 비상정지 인터락(`emergencyAbort: true`) 조건이 실제 입력에서 모두 정상일 때만 래치를 풉니다. **소프트웨어 래치는 하드웨어 안전 회로(안전 릴레이·안전 PLC)를 대신하지 않습니다.**
- **비동기 영속화 & 경량 Telemetry**: 호스트 런타임에서는 BangDB 이력 저장과 `AuditHistoryStore` JSONL 기록이 `Channel` 백그라운드 워커로 분리되어 제어 스캔 루프를 블로킹하지 않습니다. 20Hz `/ws/telemetry`는 직렬화 프레임 버퍼를 다수 클라이언트 간 공유하며, 무거운 진단 블록은 2Hz로 갱신합니다.
- **데이터 정직성**: OEE, RT 스캔 지터, 액추에이터 응답시간은 가짜 초기 시드 없이 0에서 시작합니다(데모 시드는 가상 설비 모드에서 `FB_SEED_DEMO_DATA=1`을 명시한 경우에만 생성). RT 허용치 초과 알람은 대상 장비에서 `FB_RT_WATCHDOG_ENFORCE=1`로 켭니다.
- **스텝 스크립트**: 파일·네트워크·프로세스·리플렉션 등 위험 API를 쓰는 C# 스크립트는 컴파일 단계에서 거부됩니다(완전한 격리는 아니며 무한 루프는 막지 못함). 컴파일은 프로젝트를 열거나 저장할 때 미리 하므로 운전 중에 제어 스캔을 멈추지 않습니다.

### 2. 무모니터(Headless) Ubuntu Server 22.04 / 24.04 LTS 현장 설치
```bash
# 방법 A: 베어메탈 systemd 데몬 원클릭 설치 (CAP_NET_RAW, LimitRTPRIO=95, FB_HOST=0.0.0.0 자동 구성)
sudo bash deploy/ubuntu/install-ubuntu-server.sh --bind 0.0.0.0 --port 5180

# 방법 B: Docker Compose 컨테이너 스택 기동 (Rust HAL + Go BangDB + .NET 9 멀티스테이지, data & projects 볼륨 영속화)
docker compose up -d --build
```

### 3. End-to-End 자동 검증 스위트 실행 (`109/109 PASS`)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build            # 전체
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build -- --core  # 1~75만
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build -- --new   # 76~109만 (둘을 동시에 돌려도 됩니다)
node --test src/studio-app/tests/project-refs.test.cjs                             # Studio 이름 바꾸기·조건식
```
- `Test 1 ~ 22`: L1 Rust HAL, 코드생성, 인터락, 병렬 Lot, 결함 복구, 디버거, Roslyn, PLC/OPC-UA 드라이버, RBAC, 시맨틱 Diff, 100Hz 오실로스코프, 자동 FAT(`6/6 PASS`)
- `Test 23 ~ 34`: AXL / ACS / EtherCAT SDK, 서브픽셀 ZNCC 비전 & 캘리브레이션, 임베디드 BangDB(`knoxxr/bangdb`) B+Tree WAL 히스토리안, SPC $C_p/C_{pk}$ & FDC 예지보전
- `Test 35 ~ 48`: 양방향 SECS/GEM, SEMI E142 빈 맵, I/O Force & 래더(`LD`), SEMI E10 OEE·SOP, SEMI E84 & 플릿 TOC, RFID/S3F17 & 단품 계보(`e-DHR`), R2R EWMA APC(`#6002`), 50Hz 블랙박스 포렌식 리코더
- `Test 49 ~ 56`: CC-Link IE (`SLMP 0x0E00`), ODVA DeviceNet (`CAN & CIP`), PROFINET IO RT (`0x8892`), FANUC FOCAS2 CNC, Ubuntu Server LAN 바인딩, 7구간 $C^2$ S-Curve, 마이크로초 지터 히스토그램 & 하드웨어 워치독(`#7001`), Ubuntu `systemd`·Docker 무결성
- `Test 57 ~ 66`: Clean Starter 프로젝트 & 워크스페이스 관리, 운전 중 핫 리로드 차단, 비상정지 복구 안전 게이트, 정적 식/심볼 검증, 스텝 스크립트 API 차단, Modbus TCP 실통신 I/O 및 PLC 위치결정 축 원점/이동 핸드셰이크
- `Test 67 ~ 75`: **E-Stop 시 PLC `MoveStart` 초기화·`TargetVelRegister`·`StopDo`, 안전 DI Force 및 Force 활성 시 Start 차단, 세션 TTL/로그아웃/Actor 감사 로그, 운전 중 레시피 전환 차단, 256 DI/DO + 32 AI/AO L1 Rust HAL, Modbus TCP 아날로그 스케일링 및 수식 평가, 실통신 MELSEC MC 3E Binary TCP 종단간 제어, 비동기 BangDB/Audit `Channel` 영속화 검증**
- `Test 76 ~ 109`: 조건식 문법과 저장 전 검증, 새 스텝 명령, 완료 후 정지·스텝 건너뛰기, 이동 중 인터락, 신호탑, 알람·생산 이력, Siemens S7·LS XGT 종단간 제어(모의 PLC), 원점 순서, 생존 신호, 종료 때 출력 처리, 스키마와 모델 대조, 버전 이력(기록·비교·되돌리기·복구·예전 스냅샷 가져오기), 스크립트 사전 컴파일

### 4. 폐쇄망(Fab) 반입용 독립 배포 아카이브 패키징 (`Windows x64` & `Ubuntu Server x64`)
```powershell
.\scripts\package-fab-release.ps1 -Version "1.9.0"
.\scripts\package-ubuntu-server.ps1 -Version "1.9.0"
```
