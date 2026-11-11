# FactoryBuilder v1.3.0 — Complete Enterprise FA Platform (SQLite · SPC/FDC · Vision · HW-SDK)

**공장자동화(FA) 표준 장비 제어 프레임워크 · 네이티브 SQLite(`winsqlite3.dll` WAL) 장기 이력 DB · SPC 공정 능력 지수($C_p / C_{pk} / P_{pk}$ & Nelson 관리도) · FDC 실시간 예지보전(EWMA · Z-Score · 설비 건강도) · 서브픽셀 ZNCC 비전 얼라인 & 3-Point 캘리브레이터 · 실물 모션/EtherCAT SDK(`AXL.dll` / `ACSCL_x64.dll` / `EtherCatMaster`) · 3D 디지털 트윈 · 현장 오퍼레이터 터치 HMI(`/hmi.html`) 통합 솔루션**

---

## 아키텍처 구성 (`v1.3.0`: Phase 1 ~ Phase 7 전 계층 완비)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE (9개 전문 탭) & Touch HMI** | `src/studio-app/public/` | • **SQLite · SPC/FDC 분석 워크스테이션 (탭 9)**: X-bar 관리도(`USL`/`UCL`/`CL`/`LCL`/`LSL`), $C_p \cdot C_{pk} \cdot P_{pk}$ 등급 판정, Nelson 이상 규칙 알림, FDC EWMA/Z-Score 레이더 및 장기 Lot 이력 테이블<br>• **비전 얼라인 & 캘리브레이션 (탭 8)**: 실시간 24-bit 어노테이션 BMP 뷰포트, 3-Point $(X,Y,\theta)$ 캘리브레이터, NG 아카이브 갤러리<br>• **하드웨어 SDK · EtherCAT · OPC-UA · GEM (탭 4)**, **100Hz 오실로스코프 & 병목 분석 (탭 7)**, **시맨틱 Diff (탭 3)**<br>• **현장 오퍼레이터 터치 HMI (`hmi.html`)**: 3색 경광등, UPH·택트 KPI, 실시간 FDC 건강도 배지, 비전 미니 모니터, PIN(`1234`/`9999`) 수동 조그 잠금 해제 |
| **L3 SQLite Historian, SPC & FDC Analytics** | `FactoryBuilder.Core/Analytics` | • **네이티브 SQLite WAL 히스토리안 (`NativeSqliteHistorianDb`)**: 외부 NuGet 없이 OS 내장 `winsqlite3.dll` 동적 P/Invoke로 `factory_historian.db` (`cycle_spc_samples`, `lot_summaries`, `fdc_anomaly_events`) 영구 적재<br>• **SPC 공정능력 계산기 (`SpcCapabilityCalculator`)**: $\overline{MR}/d_2$ 군내 표준편차 기반 $C_p, C_{pk}, P_{pk}$ 산출 및 Nelson 규칙(`Rule 1~4`, `OOS`) 검증<br>• **FDC 예지보전 모니터 (`FdcAnalyticsService`)**: 서보 부하 토크·진동·진공도 EWMA($\lambda=0.25$) 및 Z-Score 감시, 예지보전 알람(`#4001` + SECS/GEM `S5F1`) 자동 발행 |
| **L3 Machine Vision & Calibration** | `FactoryBuilder.Core/Vision` | 2D ZNCC 템플릿 매칭 + 포물선 서브픽셀 보간(`0.12px`), Sobel 엣지·표면 이물 검사, $(A^T A)^{-1} A^T b$ 최소자승 Hand-Eye 아핀 행렬 솔버, 24-bit 어노테이션 BMP 자동 아카이빙 |
| **L2 Hardware Vendor SDKs & Industrial Drivers (10종)** | `FactoryBuilder.Drivers` | **Ajinextek AXL (`AXL.dll`)**, **ACS Motion SPiiPlus (`ACSCL_x64.dll`)**, **EtherCAT Master (CiA-402 CoE LRW + TwinCAT ADS)**, **SECS/GEM HSMS**, **OPC-UA**, **Siemens S7**, **LS Electric XGT**, **Mitsubishi MELSEC 3E**, **Modbus TCP** |
| **L2 Equipment Runtime & Roslyn Engine** | `FactoryBuilder.Sequencer`<br>`FactoryBuilder.Host` | ISA-88/PackML 13-상태 머신, RBAC 권한 관리(`UserRoleAuthManager`), 100Hz 오실로스코프(`HighSpeedTraceBuffer`), 인메모리 Roslyn C# 스크립트, 자동 FAT 인증 러너(`ScenarioQualificationRunner`) |
| **L1 Native HAL Kernel** | `src/hal-native/` | Rust C-ABI(`factory_hal.dll`) 기반 Lock-Free Atomic DI/DO 비트마스크, 16축 슬롯, 커널 레벨 즉시 출력 차단 E-Stop 래치 |

---

## 빠른 실행 가이드 (Quick Start)

### 1. 전체 빌드 및 Studio / Touch HMI 서버 실행
```powershell
.\scripts\start-studio.ps1
```
- **엔지니어링 Studio IDE (`v1.3.0`)**: http://127.0.0.1:5180
- **현장 오퍼레이터 터치 HMI**: http://127.0.0.1:5180/hmi.html (엔지니어 PIN: `1234`, 관리자 PIN: `9999`)

### 2. End-to-End 자동 검증 스위트 실행 (34종 전수 시나리오)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
검증 항목 (`34/34 PASS`):
- `Test 1 ~ 16`: L1 Rust HAL, C# 코드생성, L2 인터락, 3-유닛 병렬 Lot, 안전 도어/실린더 복구, 디버거, Roslyn 컴파일러, Modbus/MELSEC/SECS-GEM, 이차전지 템플릿, 자동 FAT 인증(`6/6 PASS`)
- `Test 17 ~ 22`: Siemens S7, LS XGT FENet, OPC-UA 노드 트리, RBAC 권한 제어, 시맨틱/Unified Diff, 100Hz 오실로스코프 & 스텝 병목 프로파일러
- `Test 23 ~ 28`: Ajinextek AXL P/Invoke, ACS Motion SPiiPlus, EtherCAT Master CiA-402 & TwinCAT ADS, 서브픽셀 ZNCC 비전 매칭, 4-Point Hand-Eye 캘리브레이션, NG 24-bit BMP 아카이버
- `Test 29 ~ 34`: **네이티브 SQLite3 WAL 히스토리안 영속성**, **SPC $C_p/C_{pk}/P_{pk}$ 정밀도**, **Nelson 관리도 이상 규칙(`Rule 3` 드리프트·`OOS`)**, **FDC 토크 과부하 EWMA/Z-Score**, **베어링 진동 드리프트 예지보전 알람(`#4001` + `S5F1`)**, **전체 Lot SQLite 자동 집계 및 CSV 추출**

### 3. 폐쇄망(Fab) 반입용 독립 배포 패키지 생성 (`v1.3.0`)
```powershell
.\scripts\package-fab-release.ps1
```
