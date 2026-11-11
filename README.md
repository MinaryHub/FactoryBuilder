# FactoryBuilder v1.0.0

**공장자동화(FA) 표준 장비 제어 프레임워크 · 3D 기구학 디지털 트윈(SIL) · 양방향 비주얼 시퀀스 IDE · Roslyn 실시간 C# 컴파일러 · 다중 프로토콜(PLC/모션/SECS-GEM) · 자동 FAT 인증 및 폐쇄망(Fab) 배포 솔루션**

---

## 아키텍처 구성 (v1.0 Complete: Phase 1 ~ Phase 4)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE & 3D Digital Twin** | `src/studio-app/public/` | • **3D 퍼스펙티브 기구학 디지털 트윈 (`twin3d.js`)**: 마우스 회전(Orbit)/줌 지원 3D 갠트리·Z축 안전 평면·회전 θ척·공압 클램프 실시간 렌더링 및 `3D / 2D` 뷰 즉시 전환<br>• **다중 도메인 템플릿 스위처**: 반도체 다이 본더(`semi-pick-and-place`) ↔ 이차전지 인라인 컨베이어 셀(`inline-conveyor-cell`) 무중단 전환<br>• **자동 FAT 인증 러너 UI**: 6대 핵심 안전·결함 주입·Lot 완주 시나리오 원클릭 검증 및 Markdown 성적서 다운로드<br>• **양방향 FSM 에디터 & 내장 Roslyn C# 코드 에디터 & 스텝 디버거 & SECS/GEM SML 관제** |
| **L3 DSL & Codegen** | `schemas/project-dsl/`<br>`FactoryBuilder.Codegen` | 설비 메타모델 JSON 스키마(`v1.2.0`), 정적 무결성 검증기, 타입 안전 C# Partial Class(`*.g.cs`) 5종 자동 생성기 |
| **L2 Equipment Framework, Roslyn & FAT Runner** | `FactoryBuilder.Core`<br>`FactoryBuilder.Sequencer`<br>`FactoryBuilder.SimEngine`<br>`FactoryBuilder.Host` | ISA-88/PackML 13-상태 머신, 다중 유닛 병렬 핸드셰이크 버스, **인메모리 Roslyn C# 동적 컴파일러(`Collectible AssemblyLoadContext`)**, **자동 가상 시운전 검증기(`ScenarioQualificationRunner`)**, 3중 안전 인터락, 영구 JSONL 감사 저장소 |
| **L2 Field Drivers** | `FactoryBuilder.Drivers` | • **SECS/GEM (`SecsGemHsmsFieldDriver`)**: SEMI E37 10B HSMS 헤더 + SECS-II 인코딩 및 `S1F13`/`S5F1`/`S6F11` 자동 발행<br>• **MELSEC MC-3E (`MelsecMc3EFieldDriver`)**: 미쓰비시 QnA-3E 바이너리(`0x5000`) `0x0401`/`0x1401` 배치 읽기/쓰기<br>• **Modbus TCP (`ModbusTcpFieldDriver`)**: MBAP 헤더 + `FC02`/`FC0F` 원격 I/O 동기화<br>• **Motion SDK (`MotionBoardSdkFieldDriver`)**: 상용 모션 보드(`AXL.dll`/TwinCAT) PDO 브릿지 |
| **L1 Native HAL Kernel** | `src/hal-native/` | Rust C-ABI(`factory_hal.dll`) 기반 Lock-Free Atomic DI/DO 비트마스크, 16축 슬롯, 커널 레벨 즉시 출력 차단 E-Stop 래치 |
| **Fab Release Pipeline** | `scripts/package-fab-release.ps1` | 폐쇄망(Air-Gapped Fab) 반입용 독립 실행 패키지(`dist/FactoryBuilder-v1.0.0-win-x64.zip`) 및 SHA-256 보안 매니페스트(`BUILD_MANIFEST.json`) 자동 생성 |

---

## 빠른 실행 가이드 (Quick Start)

### 1. 전체 빌드 및 Studio 서버 실행
PowerShell에서 아래 스크립트를 실행한 뒤 브라우저에서 http://127.0.0.1:5180 에 접속합니다.

```powershell
.\scripts\start-studio.ps1
```

### 2. End-to-End 자동 검증 스위트 실행 (16종 핵심 시나리오)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
검증 항목 (16/16):
1. Rust L1 네이티브 HAL DLL 로드 및 E-Stop 즉시 출력 차단 검증
2. 다중 유닛 프로젝트 JSON 정적 검증 및 C# Partial Class 5종 코드 생성 검증
3. `Axis_Z` 하강 상태(`42mm > 안전높이 5mm`)에서 `Axis_X` 이동 시 충돌 방지 인터락 차단(`#1010`)
4. 반도체 다이 본더 3-유닛 병렬 핸드셰이크 + 실시간 Roslyn C# 비전 보정 스크립트 기반 5사이클 Lot 완주
5. 운전 중 안전 도어 개방 시 L1 워치독 즉시 E-Stop 및 `PackML Aborted` 전이(`#1002`)
6. 스테이지 클램프 타임아웃 `Held` 일시정지(`#2001`) 후 `Unhold` 복구 완주
7. 브레이크포인트 정지 중 타임아웃 미발생 보장 및 `StepNext` 1스텝 전진 검증
8. 글로벌 `Single-Step` 디버그 모드 전 유닛 검증
9. 영구 감사 이력(`AuditHistoryStore` JSONL) 프로세스 재시작 보존 및 CSV 추출 검증
10. **Roslyn 인메모리 컴파일러**: 문법 오류 시 정확한 라인 매핑(`L3:CS0103`) 진단 및 `Collectible ALC` 언로드 검증
11. **Modbus TCP 바이너리 코덱**: MBAP 헤더 및 `FC02`/`FC0F` 패킷 직렬화·파싱 검증
12. **Mitsubishi MELSEC MC-3E 바이너리 코덱**: `0x5000` 서브헤더 및 `D100..D102` 워드 배치 쓰기 검증
13. **SECS/GEM HSMS 드라이버**: `S1F13` 통신 수립, 상태 전이 `S6F11`, 알람 발생 `S5F1` 자동 발행 검증
14. **다중 도메인 확장 (`SecondaryBattery`)**: 이차전지 인라인 컨베이어 & 직교 로봇 셀(`inline-conveyor-cell`) 5셀 연속 조립 완주 검증
15. **자동 FAT 품질 인증 (`Semiconductor`)**: `ScenarioQualificationRunner` 6대 시나리오 전수 통과 및 Markdown 성적서 생성 검증
16. **자동 FAT 품질 인증 (`SecondaryBattery`)**: `ScenarioQualificationRunner` 이차전지 템플릿 6대 시나리오 전수 통과 검증

### 3. 폐쇄망(Fab) 반입용 독립 배포 패키지 생성
```powershell
.\scripts\package-fab-release.ps1
```
생성 산출물:
- `dist/FactoryBuilder-v1.0.0-win-x64.zip` (`Start-FactoryBuilder.bat`, `bin/`, `schemas/`, `templates/`, `src/studio-app/public/`)
- `dist/FactoryBuilder-v1.0.0-win-x64/BUILD_MANIFEST.json` (전 바이너리 및 템플릿 SHA-256 해시 명세)
