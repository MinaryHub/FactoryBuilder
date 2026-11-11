# FactoryBuilder Architecture & Master Plan

본 문서는 FactoryBuilder 모노레포의 아키텍처 기준 문서입니다.

## 4-Layer Hybrid Architecture
- **L4 (`src/studio-app`)**: 웹 기술 기반 비주얼 엔지니어링 IDE 및 오퍼레이터 HMI / 디지털 트윈 모니터
- **L3 (`FactoryBuilder.Codegen` & `schemas/`)**: 선언형 설비 메타모델(JSON DSL), 정적 검증기, C# Partial Class(`*.g.cs`) 코드 생성기
- **L2 (`FactoryBuilder.Core`, `Sequencer`, `SimEngine`, `Host`)**: .NET 기반 PackML 설비 프레임워크, 고속 FSM 시퀀서, 3중 인터락 엔진, 무설정 가상 플랜트 시뮬레이터(SIL)
- **L1 (`src/hal-native`)**: Rust C-ABI 네이티브 공유 프로세스 이미지 버스(Lock-Free Atomic Process Image) 및 정주기 하드웨어 워치독 커널
