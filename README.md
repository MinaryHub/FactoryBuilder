# FactoryBuilder v1.8.0 — Autonomous Lights-Out Fab FA Platform (CC-Link IE · DeviceNet · PROFINET · FANUC FOCAS · RFID/S3F17 Genealogy · R2R APC · 3D Blackbox · SEMI E84 & Fleet · BangDB · SECS/GEM · Wafer Map · Ladder · OEE · SPC/FDC · Vision)

**무인 자동화(Lights-Out Fab) 양산 설비 및 베이(Bay) 통합 제어 프레임워크 · 14대 산업용 필드버스/CNC/모션 드라이버 완비(`CC-Link IE` · `ODVA DeviceNet` · `PROFINET IO RT` · `FANUC FOCAS2 CNC` · `EtherCAT` · `Siemens S7` · `MELSEC 3E` · `LS XGT` · `Modbus TCP` · `OPC-UA` · `SECS/GEM`) · 로드포트 RFID/25슬롯 매핑(`SEMI E87 S3F17`) & BangDB 단품 전수 역추적(`e-DHR`) · Run-to-Run(`R2R`) EWMA 폐루프 보정(`APC`) · 50Hz 사고 블랙박스 3D 타임트래블 리플레이 · SEMI E84 OHT/AGV 물류 & 멀티설비(`CELL-01 ~ 04`) TOC 관제 · 임베디드 BangDB([knoxxr/bangdb](https://github.com/knoxxr/bangdb)) 통합 솔루션**

---

## 아키텍처 구성 (`v1.8.0`: Phase 1 ~ Phase 12 전 계층 양산 완비)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE (12개 전문 탭) & Touch HMI** | `src/studio-app/public/` | • **자재 역추적 · R2R 보정 · 3D 블랙박스 (탭 12)**: 로드포트 RFID & 25슬롯 광학 매퍼(`Cross-Slot` 불량 감지 `#6001`, 호스트 `S3F17` 승인/취소), BangDB 단품 시리얼 검색·CSV 추출, 열변위 대응 R2R EWMA 폐루프 오프셋 보정 차트, 알람 전후 50Hz 블랙박스 3D 타임트래블 슬로모션 리플레이<br>• **SEMI E84 물류 & 멀티설비 라인 관제 (탭 11)**: 8핀 광통신 수동/자동 인가, 10채널 디지털 파형, OHT/AGV 궤도 및 4대 플릿 TOC 병목·라인 균형률(`LOB %`)<br>• **웨이퍼/트레이 맵 & SEMI E10 OEE (탭 10)**, **BangDB · SPC/FDC (탭 9)**, **비전 & 캘리브레이션 (탭 8)**, **100Hz 오실로스코프 (탭 7)**, **양방향 SECS/GEM (탭 4)**, **I/O Force & 래더 (탭 2)**, **스마트 한국어 호버 도움말 (`tooltip.js`)**, **오퍼레이터 터치 HMI (`hmi.html`)** |
| **L3 Traceability, Closed-Loop R2R APC & Blackbox** | `FactoryBuilder.Core/Traceability` | • **RFID/S3F17 & 단품 계보 관리 (`RfidAndGenealogyManager`)**: SEMI E87/E99 캐리어 UID·Lot·25슬롯 검수, Cross-Slot 착공 차단(`#6001`), 단품 시리얼(`DIE-...`/`CELL-...`) 1:1 생성 및 BangDB 영속화<br>• **폐루프 자동 공정 보정기 (`RunToRunApcController`)**: 스핀들 열변위 추종 EWMA 역보정($u_{k+1}=\operatorname{clamp}(u_k-\lambda e_k, \pm U_{\max})$) 및 가드밴드 클램프 경고(`#6002`)<br>• **사고 블랙박스 포렌식 리코더 (`BlackboxFlightRecorder`)**: 상시 50Hz 기구·센서 순환 기록 후 알람 순간 직전~직후 프레임을 불변 캡슐(`INC-xxxx`)로 동결 보존 |
| **L3 Bay Logistics & Fleet Supervisor** | `FactoryBuilder.Core/Logistics` | • **SEMI E84-1109 PIO 핸드셰이커 (`SemiE84Handshaker`)**: `TP1~TP5` 감시(`#5001`), 광학 안전 커튼(`#5002`), 반입 완료 시 자동 RFID 스캔 + `S3F17` 검증 + 무인 Auto-Lot 기동<br>• **멀티설비 플릿 관제 엔진 (`MultiCellFleetSupervisor`)**: `CELL-01 ~ 04` 인라인 동기화, TOC 병목 식별, 전 설비 일괄 제어 및 레시피 브로드캐스트 |
| **L3 Production Wafer Map & SEMI E10 OEE** | `FactoryBuilder.Core/Production` | SEMI E142 서브스트레이트 빈 맵(`SubstrateMapManager`, XML 내보내기), SEMI E10 RAM & OEE(`SemiE10OeeTracker`), `#1001 ~ #6002` 전 알람 표준 SOP 복구 가이드 |
| **L3 Commissioning Force & Ladder Compiler** | `FactoryBuilder.Core/Diagnostics` | 안전 I/O Force 오버라이드(`IoForceCommissioningManager`, E-Stop 중 DO 차단), 액추에이터 응답시간 실측, IEC 61131-3 비주얼 래더 컴파일러(`LadderLogicCompiler`) |
| **L3 BangDB Historian, SPC & FDC Analytics** | `src/bangdb/` & `FactoryBuilder.Core/Analytics` | 순수 Go 임베디드 **[BangDB](https://github.com/knoxxr/bangdb) (`v0.7.73`, B+Tree + WAL `factory_historian.bangdb`)**, `unit_genealogy_records` / `cycle_spc_samples` / `lot_summaries` / `fdc_anomaly_events` 영구 보존, 내장 웹 콘솔(`127.0.0.1:18080`) + Wire(`127.0.0.1:7432`), $C_p / C_{pk} / P_{pk}$, Nelson 규칙, FDC 예지보전(`#4001`) |
| **L3 Machine Vision & Calibration** | `FactoryBuilder.Core/Vision` | 2D ZNCC 템플릿 매칭 + 서브픽셀 보간(`0.12px`), Sobel 엣지·표면 이물 검사, Hand-Eye 아핀 캘리브레이션, 24-bit NG BMP 아카이빙 |
| **L2 Hardware SDKs, CNC & Industrial Fieldbus** | `FactoryBuilder.Drivers` | **양방향 SECS/GEM HSMS (`S1F13`, `S2F41/S2F42`, `S3F17/S3F18`, `S5F1`, `S6F11`, `S7F3/S7F4`, `S7F19/S7F20`)**, **CC-Link IE Field Basic (`UDP 61450`, `SLMP 0x0E00`)**, **ODVA DeviceNet (`CAN 11-bit Group 2 Poll & CIP`)**, **PROFINET IO RT (`EtherType 0x8892`, `RT_CLASS_1`)**, **FANUC FOCAS2 CNC (`TCP 8193`, `0xA0A0A0A0`)**, **Ajinextek AXL**, **ACS Motion**, **EtherCAT Master (CiA-402 + ADS)**, **OPC-UA**, **Siemens S7**, **LS XGT**, **MELSEC 3E**, **Modbus TCP** |
| **L1 Native HAL Kernel** | `src/hal-native/` | Rust C-ABI(`factory_hal.dll` / `libfactory_hal.so`) Lock-Free Atomic DI/DO 비트마스크, 16축 슬롯, 커널 레벨 즉시 출력 차단 E-Stop 래치 |

---

## 빠른 실행 가이드 (Quick Start)

### 1. 전체 빌드 및 Studio / Touch HMI 서버 실행
```powershell
.\scripts\start-studio.ps1
```
- **엔지니어링 Studio IDE (`v1.8.0`, 12개 탭)**: http://127.0.0.1:5180
- **내장 BangDB 웹 콘솔 & BangDB Manager `/v1` API**: http://127.0.0.1:18080 (`bangdb://127.0.0.1:7432`)
- **현장 오퍼레이터 터치 HMI**: http://127.0.0.1:5180/hmi.html (엔지니어 PIN: `1234`, 관리자 PIN: `9999`)

### 2. End-to-End 자동 검증 스위트 실행 (52종 전수 시나리오)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
검증 항목 (`48/48 PASS`):
- `Test 1 ~ 22`: L1 Rust HAL, 코드생성, 인터락, 병렬 Lot, 결함 복구, 디버거, Roslyn, PLC/OPC-UA 드라이버, RBAC, 시맨틱 Diff, 100Hz 오실로스코프, 자동 FAT(`6/6 PASS`)
- `Test 23 ~ 34`: Ajinextek AXL / ACS / EtherCAT CiA-402 SDK, 서브픽셀 ZNCC 비전 & 캘리브레이션, **임베디드 BangDB(`knoxxr/bangdb`) B+Tree WAL 히스토리안 & 무결성 검증**, SPC $C_p/C_{pk}$ & Nelson 규칙, FDC 예지보전
- `Test 35 ~ 44`: 양방향 SECS/GEM `S2F41/S7F3`, SEMI E142 웨이퍼/트레이 맵, I/O Force & 래더(`LD`), SEMI E10 OEE·SOP, **SEMI E84 OHT/AGV 핸드셰이크(`#5001/#5002`) & 4대 멀티설비 플릿 TOC 관제**
- `Test 45 ~ 48`: **SEMI E87 RFID & 25슬롯 Cross-Slot 착공 차단(`#6001`) + `S3F17/S3F18` 검증**, **BangDB 단품 전수 역추적(`e-DHR`) 시리얼 인덱스 조회 & CSV 추출**, **Run-to-Run(`R2R`) EWMA 폐루프 열변위 억제 & `±220um` 가드밴드 클램프(`#6002`)**, **50Hz 블랙박스 포렌식 리코더 사고 전후(`-ms..0ms..+ms`) 캡슐 동결 검증**

### 3. 폐쇄망(Fab) 반입용 독립 배포 패키지 생성 (`v1.7.0`)
```powershell
.\scripts\package-fab-release.ps1
```
