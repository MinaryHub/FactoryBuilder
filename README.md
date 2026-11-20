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
| **L1 Native HAL Kernel & Ubuntu Deploy** | `src/hal-native/` & `deploy/ubuntu/` | Rust C-ABI(`factory_hal.dll` / `libfactory_hal.so`) Lock-Free Atomic DI/DO 및 E-Stop 래치, Ubuntu Server `systemd` 데몬(`CAP_NET_RAW`, `LimitRTPRIO=95`), 원클릭 인스톨러(`install-ubuntu-server.sh`), 멀티스테이지 `Dockerfile` |

---

## 빠른 실행 및 배포 가이드 (Quick Start)

### 1. Windows 개발/운용 PC 실행
```powershell
.\scripts\start-studio.ps1
```
- **엔지니어링 Studio IDE (`v1.9.0`, 설계·연결·검증·생산/분석·고급 5개 모드)**: http://127.0.0.1:5180
  - **처음 쓰는 분**: 처음 열면 `🧭 시작 가이드`(7단계)가 뜹니다. 화면은 입문자용 **기본 보기**로 시작하며, 전문가용 화면(고급 모드, 코드 생성, 결함 주입 등)은 헤더의 `👁 기본 보기` 버튼으로 **전체 보기**로 바꾸면 나타납니다.
  - 운전 바 아래 **다음 할 일** 줄이 지금 눌러야 할 버튼을 알려 주고, 알람이 나면 원인과 복구 순서를 번호로 보여 줍니다.
  - 모르는 용어는 `📖 용어 사전`에서 현장(PLC) 용어와 나란히 찾아볼 수 있습니다 (예: 시퀀스 = SFC, 전이 = 스텝 진행 조건).
- **가상 시운전**: 실제 장비 없이 [원점 초기화] → [자동 시작]으로 가상 설비를 돌리고, 시퀀스 그림의 현재 스텝과 기구 상태 패널로 확인합니다. 대상 장비의 제어 주기·지터는 `scripts/jitter-bench/run-scenario.sh`로 실측합니다.
- **내장 BangDB 웹 콘솔 & BangDB Manager `/v1` API**: http://127.0.0.1:18080 (`bangdb://127.0.0.1:7432`)
- **현장 오퍼레이터 터치 HMI**: http://127.0.0.1:5180/hmi.html (엔지니어/관리자 PIN은 서버 환경변수 `FB_PIN_ENGINEER` / `FB_PIN_ADMIN`으로 설정 — 현장 설치 시 기본값을 반드시 변경)

#### 실장비 연결 (가상 설비 → 실제 PLC)
- Studio `연결 · 티칭 › 통신`의 **실장비 연결 · I/O 주소**에서 설비 모드를 `실장비`로 바꾸고, 모든 입출력에 드라이버와 주소를 지정한 뒤 정지 상태에서 저장합니다. (`equipment.plantMode: "Real"`, 환경변수 `FB_PLANT_MODE`가 우선)
- 현재 실장비 입출력 드라이버: **Modbus TCP** — 입력 `DI:n`(FC02) 또는 `COIL:n`(FC01), 출력 `COIL:n`(FC0F). 엔드포인트 `IP:포트/유닛ID`. 통신은 제어 스캔과 분리된 전용 스레드에서 연결을 유지하며 돕니다.
- 실장비 모드에서는 가상 설비와 가상 고장 주입이 꺼지고, 매핑되지 않은 입력은 OFF입니다. 출력은 처음(또는 가상→실장비 전환 시) 모두 OFF로 시작합니다.
- 입력 응답이 300ms 넘게 없으면 **#8100 실장비 I/O 통신 끊김** 알람과 함께 비상정지하고, 그 드라이버의 입력을 모두 OFF로 둡니다.
- 축은 가짜 원점을 잡지 않습니다. **PLC 위치결정 축**(Modbus TCP)으로 연결하면 [원점 초기화] 때 원점 미완료 축에 원점 요청을 보내고, 모든 축의 원점 완료를 기다린 뒤(`원점 복귀 중`, [정지]로 취소 가능) 준비 완료가 됩니다. 제한시간을 넘기면 **#8201**, 연결이 없는 축은 **#8200**, PLC 축 알람 신호는 **#8202**(운전 중이면 일시정지).
  - 신호 약속: `[원점 시작] ON → PLC 원점 복귀 → [원점 완료] ON → [원점 시작] OFF`, `목표 위치 레지스터(HR, 32비트) 쓰기 → [이동 시작] ON → PLC [이동 중] ON → [이동 시작] OFF → 이동 끝나면 [이동 중] OFF`. 현재 위치는 HR/IR 32비트(`countsPerUnit`로 단위 환산, 워드 순서 `LowHigh` 기본).
  - Studio **축 연결 (PLC 위치결정)** 표에서 지정하며, `축 신호 자동 만들기`는 빈 채널에 신호 4개와 HR:100~/IR:200~ 레지스터를 만들어 줍니다(PLC 프로그램과 맞춰 고칠 것).
- 비상정지 인터락은 운전 중이 아니어도 항상 감시합니다. 실장비로 켜면 통신이 붙기 전 입력이 OFF라 비상정지 상태로 시작하며, 통신·EMO가 정상이 되면 [알람 해제]로 복구합니다.
- 재시작하면 마지막으로 쓰던 프로젝트로 다시 뜹니다(`data/active-project.json`, `FB_PROJECT` 환경변수가 우선).

#### 안전·보안 기본 동작 (현장 적용 전 확인)
- **권한**: 로그인 없이 접속하면 *이 PC(루프백)*에서만 엔지니어, 다른 PC에서는 운전자(Operator)입니다. 리버스 프록시 뒤에서는 `FB_TRUST_LOOPBACK=0`으로 모든 접속에 로그인을 요구하세요.
- **PIN**: `FB_PIN_ENGINEER` / `FB_PIN_ADMIN`을 정하지 않으면 기본 PIN은 이 PC에서만 통합니다(다른 PC에서는 로그인 거부). Ubuntu 설치 스크립트는 무작위 PIN을 `/etc/factorybuilder/factorybuilder.env`에 만듭니다. PIN을 5번 틀리면 1분간 잠깁니다.
- **운전 중 변경 금지**: 자동 운전·일시정지 중에는 저장·프로젝트 전환·스냅샷 복원이 거부됩니다(정지·준비 완료·생산 완료·비상정지 상태에서만 가능). 저장해도 비상정지 래치와 출력(DO)은 바뀌지 않습니다.
- **수동 조작**: 축 이동·실린더·진공·강제 출력은 자동 운전 중에 거부됩니다(일시정지·정지 후 사용). 실린더 후진과 진공 파기도 인터락 규칙(`ActuateBwd`, `Release`) 대상입니다.
- **비상정지 해제**: [알람 해제]/[원점 초기화]는 비상정지 인터락(`emergencyAbort: true`) 조건이 실제 입력에서 모두 정상일 때만 래치를 풉니다. **소프트웨어 래치는 하드웨어 안전 회로(안전 릴레이·안전 PLC)를 대신하지 않습니다.**
- **스텝 스크립트**: 파일·네트워크·프로세스·리플렉션 등 위험 API를 쓰는 C# 스크립트는 컴파일 단계에서 거부됩니다(완전한 격리는 아니며 무한 루프는 막지 못함).
- **가상 설비 표시**: 운전 바의 `🧪 가상 설비`가 보이면 센서 값·응답시간·품질 데이터는 실제 측정값이 아닙니다. 데모용 SPC 기준 샘플은 `FB_SEED_DEMO_DATA=1`일 때만 만듭니다. RT 진단의 스캔 지터는 실측값이며, 허용치 초과 알람은 대상 장비에서 `FB_RT_WATCHDOG_ENFORCE=1`로 켭니다.

### 2. 무모니터(Headless) Ubuntu Server 22.04 / 24.04 LTS 현장 설치
```bash
# 방법 A: 베어메탈 systemd 데몬 원클릭 설치 (CAP_NET_RAW, LimitRTPRIO=95, FB_HOST=0.0.0.0 자동 구성)
sudo bash deploy/ubuntu/install-ubuntu-server.sh --bind 0.0.0.0 --port 5180

# 방법 B: Docker Compose 컨테이너 스택 기동 (Rust HAL + Go BangDB + .NET 9 멀티스테이지 빌드)
docker compose up -d --build
```

### 3. End-to-End 자동 검증 스위트 실행 (`56/56 PASS`)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
- `Test 1 ~ 22`: L1 Rust HAL, 코드생성, 인터락, 병렬 Lot, 결함 복구, 디버거, Roslyn, PLC/OPC-UA 드라이버, RBAC, 시맨틱 Diff, 100Hz 오실로스코프, 자동 FAT(`6/6 PASS`)
- `Test 23 ~ 34`: AXL / ACS / EtherCAT SDK, 서브픽셀 ZNCC 비전 & 캘리브레이션, 임베디드 BangDB(`knoxxr/bangdb`) B+Tree WAL 히스토리안, SPC $C_p/C_{pk}$ & FDC 예지보전
- `Test 35 ~ 48`: 양방향 SECS/GEM, SEMI E142 빈 맵, I/O Force & 래더(`LD`), SEMI E10 OEE·SOP, SEMI E84 & 플릿 TOC, RFID/S3F17 & 단품 계보(`e-DHR`), R2R EWMA APC(`#6002`), 50Hz 블랙박스 3D 리플레이
- `Test 49 ~ 52`: **CC-Link IE (`SLMP 0x0E00`), ODVA DeviceNet (`CAN 0x42D/0x385 & CIP`), PROFINET IO RT (`0x8892`), FANUC FOCAS2 CNC (`O1024`, `28500 RPM`) 11-드라이버 통합 매트릭스**
- `Test 53 ~ 56`: **Ubuntu Server LAN 바인딩(`0.0.0.0`), 7구간 $C^2$ S-Curve 정밀 궤적(360mm 풀스트로크 & 5mm 미세스텝), 마이크로초 지터 히스토그램 & 하드웨어 워치독(`#7001`/`SOP-RT-7001`), Ubuntu `systemd`·LF 인스톨러·Docker 무결성 검증**

### 4. 폐쇄망(Fab) 반입용 독립 배포 아카이브 패키징 (`Windows x64` & `Ubuntu Server x64`)
```powershell
.\scripts\package-fab-release.ps1 -Version "1.9.0"
.\scripts\package-ubuntu-server.ps1 -Version "1.9.0"
```
