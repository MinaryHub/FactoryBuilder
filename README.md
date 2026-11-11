# FactoryBuilder v1.2.0 — Hardware SDK & Precision Vision Edition

**공장자동화(FA) 표준 장비 제어 프레임워크 · 실물 모션/EtherCAT 네이티브 SDK 바인딩(`AXL.dll` / `ACSCL_x64.dll` / `EtherCatMaster`) · 서브픽셀 ZNCC 비전 얼라인 & 3-Point $(X,Y,\theta)$ Hand-Eye 캘리브레이터 · 3D 디지털 트윈(SIL) · 현장 오퍼레이터 터치 HMI(`/hmi.html`) · 100Hz 디지털 오실로스코프 · 글로벌/국산 PLC(S7·XGT·MC·Modbus)·OPC-UA·SECS/GEM 통합 솔루션**

---

## 아키텍처 구성 (`v1.2.0`: Phase 1 ~ Phase 6 완비)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE & Touch Operator HMI** | `src/studio-app/public/` | • **비전 얼라인 & 캘리브레이션 워크스테이션 (탭 8)**: 실시간 24-bit 어노테이션 BMP 카메라 뷰포트, 3-Point/N-Point $(X,Y,\theta)$ 최소자승 Hand-Eye 캘리브레이터, 불량(NG) 원장 이미지 아카이브 갤러리<br>• **하드웨어 SDK & EtherCAT 토폴로지 뷰어 (탭 4)**: `AXL.dll`/`ACSCL_x64.dll`/`TcAdsDll.dll` 바인딩 상태, CiA-402 서보 슬레이브 체인(`0x6040`/`0x6041`/`0x6064`), `WKC` 및 `DC Sync0` 지터 감시<br>• **현장 오퍼레이터 터치 HMI (`hmi.html`)**: 3색 경광등, UPH·택트 KPI, 실시간 비전 미니 모니터, PIN(`1234`/`9999`) 수동 조그 잠금 해제<br>• **100Hz 오실로스코프 & 스텝 병목 분석기 (탭 7)**, **시맨틱 설정 Diff (탭 3)**, **3D 퍼스펙티브 디지털 트윈 (`twin3d.js`)** |
| **L3 Machine Vision & Hand-Eye Calibration** | `FactoryBuilder.Core/Vision` | • **서브픽셀 Fiducial 검출기 (`FiducialVisionProcessor`)**: 2D ZNCC 정규화 상호상관 템플릿 매칭 + 2차 포물선 서브픽셀 보간 + Sobel 엣지 강도 + 다이 표면 칩핑/이물 블롭 검사<br>• **Hand-Eye 좌표계 변환 솔버 (`VisionCalibrationMatrix`)**: $(A^T A)^{-1} A^T b$ 최소자승 아핀 행렬 해산($\mu\text{m/px}$ 분해능, 카메라 장착 회전각, RMS 잔차) 및 `.calibration.json` 영속화<br>• **24-bit 어노테이션 BMP 아카이버 (`VisionPipelineService`)**: 외부 네이티브 이미지 라이브러리 의존성 없이 ROI·십자선·판정 테두리를 합성하여 `data/vision-archive/`에 자동 보관 |
| **L2 Hardware Vendor SDKs & Industrial Drivers (10종)** | `FactoryBuilder.Drivers` | • **Ajinextek AXL (`AjinAxl`)**: `AXL.dll` / `AXL64.dll` 동적 P/Invoke(`AxlOpen`, `AxmMoveStartPos`, `AxmStatusGetActPos`, `Axdi/Axdo`) + SIL 레지스터 에뮬레이터 폴백<br>• **ACS Motion SPiiPlus (`AcsMotion`)**: `ACSCL_x64.dll` 동적 바인딩(`acsc_ToPoint`, `acsc_GetFPosition`) 및 PEG 플라잉 비전 트리거 카운터<br>• **EtherCAT Master (`EtherCatMaster`)**: IEC 61158 LRW(`0x0C`) CoE CiA-402 주기 PDO + Beckhoff TwinCAT AMS/ADS(`0x0009`) 프레임 코덱<br>• **SECS/GEM (`SecsGemHsms`)**, **OPC-UA (`OpcUa`)**, **Siemens S7 (`SiemensS7`)**, **LS XGT (`LsXgtFenet`)**, **MELSEC 3E (`MelsecMc3E`)**, **Modbus TCP (`ModbusTcp`)** |
| **L2 Equipment Framework, RBAC & DSO** | `FactoryBuilder.Core`<br>`FactoryBuilder.Sequencer`<br>`FactoryBuilder.Host` | ISA-88/PackML 13-상태 머신, RBAC 권한 관리(`UserRoleAuthManager`), 100Hz 파형 링버퍼(`HighSpeedTraceBuffer`), 인메모리 Roslyn C# 동적 스크립트(`ctx.CaptureAndAlignFiducial`), 자동 FAT 러너(`ScenarioQualificationRunner`), JSONL 감사 저장소 |
| **L1 Native HAL Kernel** | `src/hal-native/` | Rust C-ABI(`factory_hal.dll`) 기반 Lock-Free Atomic DI/DO 비트마스크, 16축 슬롯, 커널 레벨 즉시 출력 차단 E-Stop 래치 |
| **Fab Release Pipeline** | `scripts/package-fab-release.ps1` | 폐쇄망(Air-Gapped Fab) 반입용 독립 실행 패키지(`dist/FactoryBuilder-v1.2.0-win-x64.zip`) 및 SHA-256 보안 매니페스트(`BUILD_MANIFEST.json`) 자동 생성 |

---

## 빠른 실행 가이드 (Quick Start)

### 1. 전체 빌드 및 Studio / Touch HMI 서버 실행
```powershell
.\scripts\start-studio.ps1
```
- **엔지니어링 Studio IDE (`v1.2.0`)**: http://127.0.0.1:5180
- **현장 오퍼레이터 터치 HMI**: http://127.0.0.1:5180/hmi.html (엔지니어 PIN: `1234`, 관리자 PIN: `9999`)

### 2. End-to-End 자동 검증 스위트 실행 (28종 전수 시나리오)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
검증 항목 (`28/28 PASS`):
- `Test 1 ~ 16`: L1 Rust HAL, C# 코드생성, L2 인터락, 3-유닛 병렬 Lot, 안전 도어/실린더 복구, 디버거, Roslyn 컴파일러, Modbus/MELSEC/SECS-GEM, 이차전지 템플릿, 자동 FAT 인증(`6/6 PASS`)
- `Test 17 ~ 22`: Siemens S7, LS XGT FENet, OPC-UA 노드 트리, RBAC 권한 제어, 시맨틱/Unified Diff, 100Hz 오실로스코프 & 스텝 병목 프로파일러
- `Test 23 ~ 28`: **Ajinextek AXL P/Invoke 어댑터**, **ACS Motion SPiiPlus 어댑터**, **EtherCAT Master CiA-402 & TwinCAT ADS 코덱**, **서브픽셀 ZNCC Fiducial 검출기**, **4-Point $(X,Y,\theta)$ Hand-Eye 캘리브레이션 솔버**, **시퀀스 비전 NG 정지(#3001) & 24-bit 어노테이션 BMP 자동 아카이버**

### 3. 폐쇄망(Fab) 반입용 독립 배포 패키지 생성 (`v1.2.0`)
```powershell
.\scripts\package-fab-release.ps1
```
