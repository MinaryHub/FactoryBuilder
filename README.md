# FactoryBuilder v1.5.0 — Fab Mass-Production FA Platform (BangDB Historian · Bidirectional SECS/GEM · Wafer Map · Ladder · OEE · SPC/FDC · Vision)

**공장자동화(FA) 양산 설비 통합 제어 프레임워크 · 임베디드 BangDB([knoxxr/bangdb](https://github.com/knoxxr/bangdb) B+Tree WAL) 이력 엔진 · 양방향 SECS/GEM 호스트 원격 제어(`S2F41/S2F42 RCMD` & `S7F3/S7F4` 레시피 전송) · SEMI E142 2D 웨이퍼/셀 트레이 빈 맵 · I/O 강제(Force) 시운전 & IEC 61131-3 비주얼 래더(`LD`) 모니터 · SEMI E10 OEE(`가동률×성능×양품률`) · MTBF/MTTR · SPC/FDC · 서브픽셀 ZNCC 비전 얼라인 & 3D 디지털 트윈 통합 솔루션**

---

## 아키텍처 구성 (`v1.5.0`: Phase 1 ~ Phase 9 전 계층 양산 완비)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE (10개 전문 탭) & Touch HMI** | `src/studio-app/public/` | • **웨이퍼/트레이 맵 & SEMI E10 OEE (탭 10)**: 원형 300mm 웨이퍼(`11×11`) 및 이차전지 셀 트레이(`6×8`) 실시간 빈 맵(`BIN1`/`BIN9`/`SKIP`, SEMI E142 XML 추출), OEE(`A×P×Q`), MTBF/MTTR 및 알람별 표준 복구 절차서(SOP)<br>• **I/O Force 시운전 & IEC 61131-3 래더 뷰어 (탭 2)**: 실시간 통전 네온 하이라이트 래더(`--\| \|--`, `--( SAFE )--`), 안전 I/O 강제 오버라이드, 실린더/진공 센서 응답시간(`ms`) 측정기<br>• **양방향 SECS/GEM 호스트 관제 (탭 4)**: `OnlineRemote / OnlineLocal / Offline` 제어 상태 전환, 호스트 `S2F41 RCMD`(`PP-SELECT`, `START`, `PAUSE`, `RESUME`), `S7F3` 레시피 다운로드<br>• **BangDB · SPC/FDC (탭 9)**: 내장 BangDB 웹 콘솔 연동(`127.0.0.1:18080`), **비전 & 캘리브레이션 (탭 8)**, **100Hz 오실로스코프 (탭 7)**, **스마트 호버 도움말 (`tooltip.js`)**, **오퍼레이터 터치 HMI (`hmi.html`)** |
| **L3 Production Wafer Map & SEMI E10 OEE** | `FactoryBuilder.Core/Production` | • **SEMI E142 서브스트레이트 빈 맵 (`SubstrateMapManager`)**: 지그재그(Boustrophedon) 스캔 진행, 작업자 다이 Skip 마스킹, E142 XML 내보내기<br>• **SEMI E10 RAM & OEE 분석기 (`SemiE10OeeTracker`)**: 6대 상태(`PRD/SBY/ENG/SDT/UDT/NST`) 시간 누적, OEE·MTBF·MTTR 산출, LOTO 안전 지침 포함 SOP 가이드 생성 |
| **L3 Commissioning Force & Ladder Compiler** | `FactoryBuilder.Core/Diagnostics` | • **안전 I/O Force 매니저 (`IoForceCommissioningManager`)**: 물리 시뮬레이션 이후 결정론적 DI/DO 오버라이드 고정, E-Stop 중 DO 강제 출력 원천 차단, 액추에이터 응답시간 실측<br>• **IEC 61131-3 래더 컴파일러 (`LadderLogicCompiler`)**: 선언형 인터락 수식을 직·병렬 접점 네트워크 및 실시간 통전 스키매틱으로 컴파일 |
| **L3 BangDB Historian, SPC & FDC Analytics** | `src/bangdb/` & `FactoryBuilder.Core/Analytics` | 순수 Go 임베디드 관계형/시계열 DB **[BangDB](https://github.com/knoxxr/bangdb) (`v0.7.73`, 단일 파일 B+Tree + WAL `factory_historian.bangdb`)**, 내장 웹 콘솔 & `/v1` BangDB Manager API(`127.0.0.1:18080`) + Wire 프로토콜(`127.0.0.1:7432`), $C_p / C_{pk} / P_{pk}$ 공정 능력 지수, Nelson 규칙(`Rule 1~4`), FDC EWMA/Z-Score 예지보전 알람(`#4001`) |
| **L3 Machine Vision & Calibration** | `FactoryBuilder.Core/Vision` | 2D ZNCC 템플릿 매칭 + 포물선 서브픽셀 보간(`0.12px`), Sobel 엣지·표면 이물 검사, $(A^T A)^{-1} A^T b$ Hand-Eye 아핀 행렬 솔버, 24-bit 어노테이션 BMP 아카이빙 |
| **L2 Hardware SDKs & Bidirectional SECS/GEM** | `FactoryBuilder.Drivers` | **양방향 SECS/GEM HSMS (`S1F13`, `S2F41/S2F42 RCMD`, `S5F1`, `S6F11`, `S7F3/S7F4`, `S7F19/S7F20`)**, **Ajinextek AXL (`AXL.dll`)**, **ACS Motion (`ACSCL_x64.dll`)**, **EtherCAT Master (CiA-402 LRW + TwinCAT ADS)**, **OPC-UA**, **Siemens S7**, **LS XGT**, **MELSEC 3E**, **Modbus TCP** |
| **L1 Native HAL Kernel** | `src/hal-native/` | Rust C-ABI(`factory_hal.dll`) 기반 Lock-Free Atomic DI/DO 비트마스크, 16축 슬롯, 커널 레벨 즉시 출력 차단 E-Stop 래치 |

---

## 빠른 실행 가이드 (Quick Start)

### 1. 전체 빌드 및 Studio / Touch HMI 서버 실행
```powershell
.\scripts\start-studio.ps1
```
- **엔지니어링 Studio IDE (`v1.5.0`)**: http://127.0.0.1:5180
- **내장 BangDB 웹 콘솔 & BangDB Manager `/v1` API**: http://127.0.0.1:18080 (`bangdb://127.0.0.1:7432`)
- **현장 오퍼레이터 터치 HMI**: http://127.0.0.1:5180/hmi.html (엔지니어 PIN: `1234`, 관리자 PIN: `9999`)

### 2. End-to-End 자동 검증 스위트 실행 (40종 전수 시나리오)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
검증 항목 (`40/40 PASS`):
- `Test 1 ~ 22`: L1 Rust HAL, 코드생성, 인터락, 병렬 Lot, 결함 복구, 디버거, Roslyn, PLC/OPC-UA 드라이버, RBAC, 시맨틱 Diff, 100Hz 오실로스코프, 자동 FAT(`6/6 PASS`)
- `Test 23 ~ 34`: Ajinextek AXL / ACS / EtherCAT CiA-402 SDK, 서브픽셀 ZNCC 비전 & 캘리브레이션, **임베디드 BangDB(`knoxxr/bangdb`) B+Tree WAL 히스토리안 & 무결성 검증**, SPC $C_p/C_{pk}$ & Nelson 규칙, FDC 예지보전 알람
- `Test 35 ~ 40`: **양방향 SECS/GEM `S2F41/S2F42 RCMD` (`OnlineLocal` 거부 & `OnlineRemote` 원격 기동)**, **`S7F3/S7F4` 레시피 다운로드 & `S7F19/S7F20` 목록 조회**, **SEMI E142 2D 웨이퍼/배터리 트레이 빈 맵 & XML 추출**, **I/O Force 오버라이드 & E-Stop 안전 차단**, **IEC 61131-3 비주얼 래더(`LD`) 통전 평가**, **SEMI E10 OEE(`A×P×Q`) · MTBF/MTTR · 알람 SOP 생성**

### 3. 폐쇄망(Fab) 반입용 독립 배포 패키지 생성 (`v1.5.0`)
```powershell
.\scripts\package-fab-release.ps1
```
