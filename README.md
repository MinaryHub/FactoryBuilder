# FactoryBuilder v1.1.0 Enterprise

**공장자동화(FA) 표준 장비 제어 프레임워크 · 3D 기구학 디지털 트윈(SIL) · 현장 오퍼레이터 전용 터치 HMI(`/hmi.html`) · 양방향 비주얼 시퀀스 IDE · Roslyn 실시간 C# 컴파일러 · 100Hz 디지털 오실로스코프 · 글로벌/국산 PLC(S7·XGT·MC·Modbus)·OPC-UA·SECS/GEM 통합 솔루션**

---

## 아키텍처 구성 (v1.1 Enterprise: Phase 1 ~ Phase 5 완비)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE & Touch Operator HMI** | `src/studio-app/public/` | • **현장 오퍼레이터 전용 터치 HMI (`hmi.html` / `hmi.js`)**: 3색 타워 경광등, UPH·택트타임 KPI, 글러브 친화형 PackML 조작반, **보안 PIN(`1234`/`9999`) 기반 수동 조그 잠금 해제**<br>• **100Hz 고속 오실로스코프 & 스텝 병목 분석기**: 실시간 모션 위치·속도·진공 파형 캡처/홀드/CSV 추출 및 유닛 스텝별 소요 시간 파레토(Pareto) 차트<br>• **설정 버전 스냅샷 & 시맨틱 Diff**: 티칭·레시피·인터락·FSM 변경점 자동 구조 비교 및 원클릭 복원<br>• **3D 퍼스펙티브 기구학 디지털 트윈 (`twin3d.js`) & 도메인 템플릿 스위처 & 자동 FAT 인증 러너** |
| **L3 DSL, Codegen & Version Diff** | `schemas/project-dsl/`<br>`FactoryBuilder.Codegen`<br>`FactoryBuilder.Core` | 설비 메타모델 JSON 스키마(`v1.3.0`), 정적 무결성 검증기, C# Partial Class(`*.g.cs`) 5종 자동 생성기, 시맨틱/Unified Diff 엔진(`ProjectVersionDiffEngine`) |
| **L2 Equipment Framework, RBAC & DSO** | `FactoryBuilder.Core`<br>`FactoryBuilder.Sequencer`<br>`FactoryBuilder.SimEngine`<br>`FactoryBuilder.Host` | ISA-88/PackML 13-상태 머신, **역할 기반 권한 제어(`UserRoleAuthManager`: `Operator`/`Engineer`/`Admin`)**, **100Hz 파형 링버퍼(`HighSpeedTraceBuffer`)**, 인메모리 Roslyn C# 동적 컴파일러, 자동 FAT 러너(`ScenarioQualificationRunner`), 3중 안전 인터락, 영구 JSONL 감사 저장소 |
| **L2 Industrial Field Drivers (7종)** | `FactoryBuilder.Drivers` | • **SECS/GEM (`SecsGemHsms`)**: SEMI E37 10B HSMS + `S1F13`/`S5F1`/`S6F11` SML 자동 발행<br>• **OPC-UA (`OpcUa`)**: Binary TCP `MSGF` 프레임 및 실시간 설비 정보 모델(`ns=2;s=...`) 노드 브릿지<br>• **Siemens S7 (`SiemensS7`)**: ISO-on-TCP (TPKT + COTP + S7Comm `0x32` DB Read/Write)<br>• **LS Electric XGT (`LsXgtFenet`)**: `"LSIS-XGT"` 20B 전용 헤더 + `%DB` 연속 읽기/쓰기<br>• **Mitsubishi MELSEC (`MelsecMc3E`)**: QnA-3E 바이너리(`0x5000`) 배치 워드 동기화<br>• **Modbus TCP (`ModbusTcp`)** & **Motion SDK (`MotionBoardSdk`)** |
| **L1 Native HAL Kernel** | `src/hal-native/` | Rust C-ABI(`factory_hal.dll`) 기반 Lock-Free Atomic DI/DO 비트마스크, 16축 슬롯, 커널 레벨 즉시 출력 차단 E-Stop 래치 |
| **Fab Release Pipeline** | `scripts/package-fab-release.ps1` | 폐쇄망(Air-Gapped Fab) 반입용 독립 실행 패키지(`dist/FactoryBuilder-v1.1.0-win-x64.zip`) 및 SHA-256 보안 매니페스트(`BUILD_MANIFEST.json`) 자동 생성 |

---

## 빠른 실행 가이드 (Quick Start)

### 1. 전체 빌드 및 Studio / Touch HMI 서버 실행
```powershell
.\scripts\start-studio.ps1
```
- **엔지니어링 Studio IDE**: http://127.0.0.1:5180
- **현장 오퍼레이터 터치 HMI**: http://127.0.0.1:5180/hmi.html (기본 엔지니어 잠금해제 PIN: `1234`, 관리자 PIN: `9999`)

### 2. End-to-End 자동 검증 스위트 실행 (22종 전수 시나리오)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
검증 항목 (`22/22 PASS`):
- `Test 1 ~ 9`: Rust L1 HAL E-Stop, C# Partial Class 생성(5종), 3중 충돌 인터락 차단, 3-유닛 병렬 Lot 완주, 안전 도어 비상정지, 실린더 끼임 복구, 브레이크포인트/Single-Step 디버거, JSONL 감사 저장소
- `Test 10 ~ 13`: Roslyn 인메모리 컴파일러(`#line` 진단 & ALC 언로드), Modbus TCP, MELSEC 3E, SECS/GEM HSMS(`S1F13`/`S5F1`/`S6F11`)
- `Test 14 ~ 16`: 이차전지 컨베이어 셀 템플릿 완주 및 양대 도메인 자동 FAT 인증(`6/6 PASS`) 성적서 검증
- `Test 17 ~ 19`: **Siemens S7 ISO-on-TCP**, **LS Electric XGT FENet**, **OPC-UA 실시간 노드 트리 브릿지** 검증
- `Test 20 ~ 22`: **RBAC 권한/PIN 제어**, **프로젝트 스냅샷 & 시맨틱/Unified Diff**, **100Hz 오실로스코프 파형 버퍼 & 스텝 병목 프로파일러** 검증

### 3. 폐쇄망(Fab) 반입용 독립 배포 패키지 생성 (`v1.1.0`)
```powershell
.\scripts\package-fab-release.ps1
```
