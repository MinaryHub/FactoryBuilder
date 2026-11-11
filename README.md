# FactoryBuilder

**공장자동화(FA) 표준 장비 제어 프레임워크 · 시각적 시퀀스 IDE · 프로세스 이미지 기반 디지털 트윈(SIL) 통합 솔루션**

---

## 아키텍처 구성 (Phase 1 Vertical Slice MVP)

| 계층 | 디렉토리 / 프로젝트 | 역할 및 핵심 구현 |
| :--- | :--- | :--- |
| **L4 Studio IDE & Twin UI** | `src/studio-app/public/` | 시각적 FSM/SFC 노드 에디터, 기구학 디지털 트윈 뷰어, 서보 티칭/매뉴얼 패널, 결함 주입(Fault Injection) 콘솔, 생성 코드 뷰어 |
| **L3 DSL & Codegen** | `schemas/project-dsl/`<br>`FactoryBuilder.Codegen` | 설비 메타모델 JSON 스키마(`v1.0.0`), 정적 무결성 검증기, 타입 안전 C# Partial Class(`*.g.cs`) 생성기 |
| **L2 Equipment Framework** | `FactoryBuilder.Core`<br>`FactoryBuilder.Sequencer`<br>`FactoryBuilder.SimEngine`<br>`FactoryBuilder.Host` | ISA-88/PackML 13-상태 머신, 3중 안전 인터락 엔진, 복합 표준 장치(`ServoAxis`, `DoubleActingCylinder`, `VacuumPad`), 무설정 루프백 시뮬레이터, WebSocket 20Hz 런타임 서버 |
| **L1 Native HAL Kernel** | `src/hal-native/` | Rust C-ABI(`factory_hal.dll`) 기반 Lock-Free Atomic DI/DO 비트마스크, 16축 피드백/명령 슬롯, 커널 레벨 즉시 출력 차단 E-Stop 래치 |

---

## 빠른 실행 가이드 (Quick Start)

### 1. 전체 빌드 및 Studio 서버 실행
PowerShell에서 아래 스크립트를 실행한 뒤 브라우저에서 `http://127.0.0.1:5180`에 접속합니다.

```powershell
.\scripts\start-studio.ps1
```

### 2. End-to-End 자동 검증 스위트 실행 (6종 핵심 시나리오)
```powershell
dotnet run --project src/runtime-dotnet/FactoryBuilder.Tests --no-build
```
검증 항목:
1. Rust L1 네이티브 HAL DLL 로드 및 E-Stop 발생 시 전 채널 DO 즉시 차단 검증
2. 선언형 프로젝트 JSON 정적 검증 및 C# Partial Class 3종 코드 생성 검증
3. **충돌 방지 인터락 검증**: `Axis_Z` 하강 상태(`42mm > 안전높이 5mm`)에서 `Axis_X` 수평 이동 시 L2 게이트키퍼 차단(#1010)
4. **가상 커미셔닝(SIL) 완주**: 픽업 → 하부 비전 얼라인(C# 커스텀 훅) → 본딩 합착 5사이클 연속 운전 및 `PackML Complete` 전이 검증
5. **중대 결함 주입**: 운전 중 안전 도어 개방 시 L1 워치독 즉시 E-Stop 및 `PackML Aborted` 전이(#1002)
6. **공압 타임아웃 복구**: 스테이지 클램프 센서 고장 시 `Held` 일시정지(#2001) → 원인 해소 후 `Unhold` 재개 완주 검증
