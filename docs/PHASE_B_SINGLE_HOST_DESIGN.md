# Phase B 설계안 — FactoryBuilder + 3D 레이아웃 빌더 단일 호스트 통합

- 상태: **A단계 구현 완료** (결정 0절, 측정 결과 9.1절)
- 작성일: 2026-11-15
- 관련: Phase A 커밋 `ea4c15c` (Studio 설계 › 3D 레이아웃 탭 내장 · 시작 가이드)

---

## 0. 결정 사항 (2026-11-15)

| # | 항목 | 결정 |
|---|---|---|
| 1 | 양산 IPC의 `FB_LAYOUT3D` 기본값 | ~~기본 `on`~~ → **측정 후 변경: 현장 배포물(설치 스크립트·systemd·Docker) 기본 `off`.** 개발 실행(`dotnet run`, `start-studio.ps1`)은 `on`. 대상 장비에서 `scripts/jitter-bench`로 수락 기준을 통과하면 `--layout3d on`으로 켠다. (9.1절) |
| 2 | 지터 수락 기준 | p99 증가 ≤ 0.5ms, 최대값 증가 ≤ 2ms |
| 3 | 단독 Host(:5190) | 유지 (개발용, `remote:` 모드용) |
| 4 | B단계 (프로세스 안 직접 호출) | **보류.** A단계 지터 측정 이후에 판단한다. 이에 따라 `IFactoryBuilderGateway` 추상화도 B단계로 미룬다 (쓰는 곳이 하나뿐인 인터페이스를 미리 만들지 않음). |
| 5 | 레이아웃 저장 위치 | `data/layouts`로 이동. 기존 파일은 처음 시작할 때 자동 복사한다. 단독 Host와 통합 Host가 같은 폴더를 쓴다. |

**설계 중 발견한 문제:** 9절에서 측정 도구로 쓰려던 RT 진단 화면의 지터 값은 실제 측정값이 아니다. `SCurveMotionAndLinuxRtEngine.StepScanAndKickWatchdog`는 목표 주기와의 차이가 450µs를 넘으면 14~39µs 사이의 합성값을 기록한다. 그래서 큰 지연일수록 화면에 나타나지 않는다. 측정에는 실제 스캔 간격을 그대로 기록하는 별도 계측(`/api/diagnostics/scan-timing`)을 추가해서 쓴다. RT 진단 화면 자체의 수정은 이 작업 범위 밖이며 별도로 다룬다.

## 1. 요약

3D 레이아웃 빌더(`FactoryLayoutBuilder.Host`, :5190)를 FactoryBuilder 호스트(`FactoryBuilder.Host`, :5180) 안의 **모듈**로 넣어 **프로세스 1개 · 포트 1개 · 배포물 1개**로 만든다. 3D 빌더는 `/layout3d/` 경로에서 서비스한다.

권장안은 **"단일 프로세스 + 끌 수 있는 모듈"** 이다 (6절, 선택지 A).

- 1단계에서는 3D 빌더가 FB를 부르는 방식(HTTP/WebSocket)을 그대로 두고, 대상만 자기 자신(루프백)으로 바꾼다. 변경량이 작고 위험이 낮다.
- 이 단계에서 FB 연동부를 인터페이스(`IFactoryBuilderGateway`) 뒤로 숨겨 둔다. 그러면 2단계(선택)에서 HTTP 대신 프로세스 안 직접 호출로 바꿀 수 있다.
- **10ms 제어 스캔과 같은 프로세스를 쓰게 되므로, 지터 측정 결과를 수락 기준으로 두고 환경변수로 모듈을 끌 수 있게 한다.**

## 2. 왜 필요한가 — 현재 문제

| # | 문제 | 영향 |
|---|---|---|
| 1 | **3D 빌더가 배포물에 아예 없다.** `Dockerfile`, `docker-compose.yml`, `deploy/ubuntu/*`, `scripts/package-*.ps1` 어디에도 3D 빌더가 포함되지 않는다. | 현장 설치본에서는 Phase A에서 만든 "설계 › 3D 레이아웃" 탭이 항상 "연결할 수 없음"으로 뜬다. |
| 2 | 프로세스 2개를 따로 띄워야 한다 (README도 두 번 `dotnet run`). | 실행 순서, 포트, 방화벽 관리가 두 배이고, 하나만 죽는 상황이 생긴다. |
| 3 | 3D 빌더가 FB에 **엔지니어 PIN으로 로그인**한다. 환경변수가 없으면 `"1234"`로 대체한다 (`FactoryBuilderBridgeService.EnsureAuthenticatedAsync`). | 1번 작업(PIN 노출 제거)과 정책이 어긋난다. |
| 4 | 레이아웃 저장 폴더를 `.sln` 파일 위치로 찾는다 (`FindLayoutBuilderRoot`). | 게시(publish)된 빌드에는 `.sln`이 없어서 실행 폴더 기준으로 떨어진다. 저장 위치를 예측할 수 없다. |
| 5 | Studio가 3D 빌더 주소를 `:5190`으로 추정한다. | 포트를 바꾸거나 원격 배치하면 깨진다. |

## 3. 현재 구조

```
브라우저 ─┬─ :5180  FactoryBuilder.Host ── Studio / HMI 정적 파일, /api/*, /ws/telemetry
          │            └ 10ms 제어 스캔 (PeriodicTimer, ThreadPool)  ← controller.StepCycle
          │
          └─ :5190  FactoryLayoutBuilder.Host ── 3D 빌더 정적 파일, /api/state·layout·bridge/*, /ws/live
                       └ FactoryBuilderBridgeService
                           ├ ws  → :5180/ws/telemetry   (끊기면 900ms마다 /api/status 폴링)
                           ├ http→ :5180/api/project, projects/save-as, command/*, diagnostics/io-force, sim/fault, auth/login
                           └ 40ms 기구 검증 루프 (KinematicVerificationEngine)
```

- `FactoryLayoutBuilder.Core`는 `FactoryBuilder.*` 어셈블리를 **참조하지 않는다.** JSON 계약으로만 연결되므로 통합해도 의존성이 꼬이지 않는다.
- 두 앱의 API 경로는 겹치지 않는다. 다만 **정적 파일 이름이 겹친다** (`index.html`, `app.js`, `styles.css`, `packml-guard.js`). 그래서 경로 접두사(`/layout3d/`)가 반드시 필요하다.
- 3D 빌더 프런트엔드는 절대 경로를 쓴다. `app.js`에서 26곳(`'/api/...'`, `/ws/live`), `index.html`의 `<script>`·`<link>` 경로도 마찬가지다.

## 4. 목표 / 비목표

**목표**
- 한 번 실행하면 Studio, HMI, 3D 빌더가 모두 같은 주소·포트에서 열린다.
- 3D 빌더가 Docker, systemd, 오프라인 패키지에 포함된다.
- 3D 빌더가 PIN 없이 FB에 인증한다.
- 제어 스캔 지터에 측정 가능한 악영향이 없거나, 있으면 모듈을 끌 수 있다.

**비목표 (이번 범위 밖)**
- iframe 없이 Studio 안에 3D를 직접 그리는 것 (프런트엔드 재작성)
- HMI 통합 (HMI는 이미 같은 호스트 `/hmi.html`에서 나간다)
- 3D 빌더 기능 변경

## 5. 핵심 제약 — 제어 스캔과 같은 프로세스

`FactoryBuilder.Host/Program.cs`의 제어 루프는 **ThreadPool 위의 `PeriodicTimer(10ms)`** 로 `controller.StepCycle`을 돈다. 3D 빌더를 같은 프로세스에 넣으면 다음을 공유하게 된다.

- **GC**: 40ms 검증 루프와 20Hz × 접속자 수만큼의 JSON 직렬화(프레임 + 카탈로그 전체)가 할당을 늘린다. 그만큼 GC 정지가 스캔 주기에 끼어들 가능성이 커진다.
- **ThreadPool**: 비동기 루프와 WebSocket 송신이 같은 풀을 쓴다.

같은 프로세스로 합치는 선택지는 모두 **지터 측정을 수락 기준으로 둔다** (9절). 측정에는 실제 스캔 간격을 기록하는 `/api/diagnostics/scan-timing`을 새로 추가해서 쓴다 (기존 RT 진단 화면의 지터 값은 450µs 초과분을 합성값으로 바꾸므로 측정에 쓸 수 없다. 0절 참고).

## 6. 선택지

| | A. 단일 프로세스 · 루프백 HTTP **(권장, 1단계)** | B. 단일 프로세스 · 프로세스 안 직접 호출 (2단계) | C. 프로세스 2개 유지 + 단일 포트 프록시 |
|---|---|---|---|
| 방식 | FB 호스트가 3D 빌더 라이브러리를 `/layout3d`에 연결한다. 브리지는 `http://127.0.0.1:{FB_PORT}`로 자기 자신을 호출한다. | A에 더해, 브리지가 HTTP 대신 `EquipmentController`·명령 서비스를 직접 호출한다. | :5180이 `/layout3d/*` 요청을 :5190으로 중계한다 (HTTP + WebSocket). |
| 변경량 | 작음 (라우팅 접두사, 프런트 상대경로, 배포물) | 큼. FB `Program.cs`(1,427줄)에 인라인으로 있는 명령 처리 람다를 서비스로 뽑아내야 한다. | 중간. 오프라인 NuGet 환경이라 YARP 추가가 부담이고, 직접 구현하면 WS 중계 코드가 필요하다. |
| 프로세스 격리 | 없음 (GC·스레드 공유) | 없음 | **유지** |
| 배포 단위 | 1 | 1 | 2 (systemd 유닛·컨테이너 2개) |
| 오버헤드 | 루프백 JSON 직렬화 (20Hz 수준이라 작음) | 최소 | 프록시 홉 1회 |
| 문제 #1~#5 해결 | 전부 | 전부 | #1·#2(포트)·#5만. 프로세스는 여전히 2개 |

**권장: A로 시작하고, 게이트웨이 인터페이스를 미리 넣어 B로 갈 길을 열어 둔다.**
C는 격리라는 장점이 있지만, 핵심 문제(배포 단위 2개)가 그대로 남는다. 격리가 정말 필요한 현장(무인 양산 IPC)은 C 대신 **모듈 끄기(`FB_LAYOUT3D=off`) 또는 원격 모드**로 대응한다 (7.6절).

## 7. 상세 설계 (선택지 A)

### 7.1 프로젝트 구조

```
layout-builder-3d/src/
  FactoryLayoutBuilder.Core/        (변경 없음: 모델·프리셋·시뮬레이션·동기화)
  FactoryLayoutBuilder.Web/         ★ 신규 클래스 라이브러리 (FrameworkReference: Microsoft.AspNetCore.App)
    Bridge/FactoryBuilderBridgeService.cs   ← Host에서 이동
    LayoutBuilderEndpoints.cs               ★ MapLayoutBuilder(...) 확장 메서드 (현재 Host의 엔드포인트 전부)
    LayoutBuilderHostedService.cs           ★ 백그라운드 루프 수명 관리
  FactoryLayoutBuilder.Host/        (단독 실행용, 약 20줄로 축소: MapLayoutBuilder(prefix: ""))
```

`FactoryBuilder.Host.csproj`가 `FactoryLayoutBuilder.Web`을 프로젝트 참조로 가져온다. 외부 NuGet 패키지는 추가하지 않는다 (현재 3D 빌더는 프레임워크 외 의존성이 없다).

### 7.2 라우팅

```csharp
// FactoryBuilder.Host/Program.cs
var layout3d = LayoutBuilderOptions.FromEnvironment(repoRoot, fbPort);   // 7.6
if (layout3d.Mode == Layout3dMode.On)
{
    app.MapLayoutBuilder("/layout3d", layout3d);   // 정적 파일 + /layout3d/api/* + /layout3d/ws/live
}
```

- 정적 파일: `UseDefaultFiles`/`UseStaticFiles`에 `RequestPath = "/layout3d"`를 준다. Studio 정적 파일 미들웨어보다 **먼저** 등록한다.
- API·WS: `app.MapGroup("/layout3d")` 아래에 기존 경로를 그대로 둔다.
- 단독 Host는 접두사 `""`로 같은 확장 메서드를 쓴다. 기존 :5190 동작은 그대로 유지된다.

### 7.3 프런트엔드

- `layout-builder-3d/public/app.js`, `index.html`의 절대 경로를 모두 **상대 경로**로 바꾼다 (`'/api/state'` → `'api/state'`, `<script src="app.js">`).
- WebSocket 주소는 `new URL('ws/live', location.href)`로 계산해서 접두사 유무와 관계없이 동작하게 한다.
- Studio의 iframe 주소는 `/layout3d/?embed=1`(같은 출처)로 바꾼다. 하드코딩된 `:5190` 추정을 없애고, 주소는 `/api/status`의 `layout3d` 필드에서 받는다 (7.6절).

### 7.4 FB 연동 게이트웨이

```csharp
public interface IFactoryBuilderGateway
{
    IAsyncEnumerable<string> StreamTelemetryJsonAsync(CancellationToken ct); // 현재 /ws/telemetry
    Task<string?> GetProjectJsonAsync(CancellationToken ct);                  // /api/project
    Task<CommandResult> SaveProjectAsAsync(SaveAsRequest req, CancellationToken ct);
    Task<CommandResult> SendPackMlAsync(string command, CancellationToken ct);
    Task<CommandResult> SendManualAsync(string kind, string target, string arg, CancellationToken ct);
    Task<CommandResult> SendSignalAsync(string signalId, bool value, CancellationToken ct);
    Task<CommandResult> ForceIoAsync(IoForceRequest req, CancellationToken ct);
    Task<CommandResult> SetFaultAsync(string faultName, bool enabled, CancellationToken ct);
}
```

- **A단계:** `HttpFactoryBuilderGateway` 하나만 둔다 (기존 코드를 옮긴 것). 통합 모드에서는 대상이 루프백이다.
- **B단계:** `InProcessFactoryBuilderGateway`를 추가한다. 이를 위해 FB `Program.cs`의 `/api/command/*`, `/api/projects/save-as`, `/api/diagnostics/io-force`, `/api/sim/fault` 처리 로직을 `ControllerCommandService`로 뽑아낸다. HTTP 엔드포인트와 게이트웨이가 같은 서비스를 쓰게 되어 동작이 갈라지지 않는다.

### 7.5 인증

- **통합 모드:** FB가 프로세스 안에서 서비스 세션을 발급하고 토큰을 옵션으로 넘긴다. `UserRoleAuthManager`에 `CreateServiceSession(name, role)`을 추가한다. PIN을 쓰지 않는다.
- **단독/원격 모드:** 지금처럼 PIN으로 로그인하되, **`"1234"` 대체값을 제거**한다. `FB_PIN_ENGINEER`가 없으면 시작할 때 경고를 남기고 읽기 전용으로 동작한다.

### 7.6 실행 모드와 격리

환경변수 `FB_LAYOUT3D`:

| 값 | 동작 | 용도 |
|---|---|---|
| `on` (기본) | 같은 프로세스에서 `/layout3d` 제공 | 엔지니어링 PC, 시운전 |
| `off` | 라우트와 백그라운드 루프를 만들지 않는다. Studio 3D 탭에는 "이 설비에서는 비활성" 안내를 띄운다. | 무인 양산 IPC (지터 우선) |
| `remote:<url>` | 로컬 모듈 없이, Studio iframe이 외부 3D 빌더(단독 Host)를 가리킨다. | 3D를 별도 PC에서 돌릴 때 |

- `/api/status` 응답에 `layout3d: { mode, url }`을 추가한다. Studio는 이 값으로 iframe 주소와 비활성 안내를 정한다.
- 격리 조치 (`on` 모드):
  - 40ms 검증 루프를 ThreadPool이 아닌 **전용 스레드**(`ThreadPriority.BelowNormal`)로 옮긴다.
  - `/ws/live` 송신은 접속자별 최신 프레임만 보낸다 (밀리면 건너뜀). 카탈로그는 바뀔 때만 보낸다. 직렬화량을 줄이기 위함이다.
  - 백그라운드 루프의 예외는 모듈 안에서 잡고 로그만 남긴다. 3D 모듈 오류가 호스트를 죽이지 않게 한다.

### 7.7 데이터 경로

- 레이아웃 저장 폴더를 `FB_LAYOUTS_DIR`로 지정한다. 기본값은 `{repoRoot}/data/layouts`다. Docker의 `./data` 볼륨에 포함되므로 컨테이너를 다시 만들어도 남는다.
- 마이그레이션: 처음 시작할 때 `layout-builder-3d/layouts/*.json`이 있고 새 폴더가 비어 있으면 복사한다.
- 정적 파일 폴더는 Studio와 같은 방식으로 `{repoRoot}/layout-builder-3d/public`에서 찾는다. `FB_LAYOUT3D_STATIC_DIR`로 바꿀 수 있다.

### 7.8 배포물

| 파일 | 변경 |
|---|---|
| `Dockerfile` | `layout-builder-3d/src` 빌드 컨텍스트 추가, `layout-builder-3d/public` 복사 |
| `docker-compose.yml` | 변경 없음 (포트 5180 하나) |
| `deploy/ubuntu/factorybuilder.service` | `Environment=FB_LAYOUT3D=…` 줄 추가 (설치 스크립트가 선택) |
| `deploy/ubuntu/install-ubuntu-server.sh` | `--layout3d on|off` 옵션 |
| `scripts/package-*.ps1` | 3D 빌더 정적 파일 포함 |
| `scripts/start-studio.ps1`, README | 별도 실행 절차 삭제, `/layout3d` 안내 |

## 8. 작업 계획 (PR 단위)

| PR | 내용 | 동작 변화 | 추정 |
|---|---|---|---|
| 1 | 3D 프런트엔드 상대경로화, `FB_LAYOUTS_DIR`/정적 폴더 옵션 | 없음 (단독 :5190 그대로) | 0.5일 |
| 2 | `FactoryLayoutBuilder.Web` 추출, 단독 Host 축소 (게이트웨이 추상화는 B단계로 보류) | 없음 | 1일 |
| 3 | FB Host에 `/layout3d` 연결, `FB_LAYOUT3D` 모드, `/api/status.layout3d`, Studio iframe 같은 출처화, 서비스 세션 인증 | **통합 동작 시작** | 1일 |
| 4 | 배포물 (Docker, 설치 스크립트, 패키징, README) | 현장 설치본에 3D 포함 | 0.5일 |
| 5 | 지터 측정, 격리 튜닝 (전용 스레드, 송신 최적화) | 수락 기준 판정 | 0.5~1일 |
| (B) 6+ | `ControllerCommandService` 추출, `InProcessFactoryBuilderGateway` | 루프백 제거 | 2~3일 |

추정은 현재 코드를 읽고 잡은 값이다. PR 5의 측정 결과에 따라 튜닝 범위가 달라질 수 있다.

## 9. 검증 계획

- **기존 테스트:** `FactoryBuilder.Tests`(56개), `FactoryLayoutBuilder.Tests` 전부 통과.
- **통합 스모크 (신규):** FB Host 하나만 띄운 상태에서 다음을 확인한다.
  - `GET /layout3d/` → 200
  - `GET /layout3d/api/state` → 레이아웃 + 텔레메트리
  - `/layout3d/ws/live` 프레임 수신
  - `pull-project` / `sync-to-fb` / PackML 명령 왕복
- **모드:**
  - `off`: `/layout3d/*` 404, Studio 안내 표시
  - `remote:<url>`: iframe 주소 확인
- **지터 수락 기준 (팀 확정 필요):** 같은 PC에서 다음 두 조건의 10ms 스캔 지터를 비교한다.
  - (a) `FB_LAYOUT3D=off`
  - (b) `on` + 3D 탭 2개 접속 + 시퀀스 연속 운전
  - 측정: `/api/diagnostics/scan-timing`(실제 스캔 간격 기록, 0절 참고), 각 30분
  - 제안 기준: **p99 증가 ≤ 0.5ms, 최대값 증가 ≤ 2ms**
  - 기준을 넘으면 7.6절 격리 조치를 추가로 튜닝하고, 그래도 넘으면 양산 IPC 기본값을 `off`로 둔다.

### 9.1 측정 결과 (A단계 구현 후, 2026-11-15)

**환경:** macOS 개발 PC(RT 커널 아님), Release 게시본, 시나리오당 3분, 시퀀스 연속 운전, Studio 텔레메트리 WS 1개 접속. on 시나리오는 3D 실시간 WS 2개를 추가로 접속. 계측: `/api/diagnostics/scan-timing`. 도구: `scripts/jitter-bench/run-scenario.sh`.

| 시나리오 | p50 | p99 | p99.9 | 최대 | StepCycle 최대 |
|---|---|---|---|---|---|
| off (1차) | 0.78ms | 7.23ms | 13.3ms | 124ms | 134ms |
| off (2차) | 0.89ms | 5.15ms | 10.4ms | 277ms | 287ms |
| on + 3D 2개 (1차) | 0.95ms | 4.35ms | 14.6ms | 278ms | 288ms |
| on + 3D 2개 (2차) | 0.96ms | 4.54ms | 13.9ms | 697ms | 707ms |

- **p99: 기준 충족.** on에서 증가가 없다 (off보다 낮게 나왔지만 노이즈 범위).
- **최대값: 기준 미달.** 다만 off 상태에서도 최대 124~277ms가 발생하고, 최대 지연은 모두 `StepCycle` 실행 **안에서** 생긴다 (StepCycle 최대 ≈ 지터 최대 + 10ms). GC 정지 등 프로세스 내부 정지로 추정되며, 3D 모듈의 할당이 이를 악화시킬 가능성을 배제할 수 없다. RT 커널이 아닌 이 PC에서는 운영체제 노이즈가 커서 최대값으로 판정할 수 없다.
- **판정:** 9절 규칙(튜닝 후에도 기준 초과 → 양산 IPC 기본값 off)에 따라 현장 배포물 기본값을 `off`로 했다. **대상 Linux RT 장비에서 30분 측정을 다시 해야 최종 판정이 가능하다.**

**적용한 격리·튜닝 (PR 5):**
- 40ms 기구 검증 루프 → 전용 스레드 (`BelowNormal`), 루프 예외는 모듈 안에서 흡수
- `/layout3d/ws/live`: 들여쓰기 없는 JSON, 카탈로그는 바뀔 때만 전송 → 3D 화면 1개당 약 700KB/s → **약 360KB/s**

**측정 중 발견한 별도 문제 (이번 범위 밖, 후속 과제):**
- 위 표의 StepCycle 최대 실행 시간 자체(모듈 off에서도 100~290ms)가 10ms 제어 주기를 크게 넘는다. 3D 통합과 무관하게 원인 조사가 필요하다 (GC 설정, 히스토리안 기록 등).
- Studio 텔레메트리 WS(`/ws/telemetry`)는 접속 1개당 약 1.7MB/s(프레임 약 90KB × 20Hz)로, 3D 스트림보다 크다.
- (수정함) 종료 시 제어 루프의 취소 예외를 잡지 않아 프로세스가 abort로 끝나던 문제.

## 10. 위험과 대응

| 위험 | 가능성 | 대응 |
|---|---|---|
| 3D 시뮬레이션·직렬화로 제어 스캔 지터 증가 | 중 | 9절 수락 기준, 전용 스레드, 송신 최적화, `FB_LAYOUT3D=off` |
| 3D 모듈 예외로 호스트 전체 다운 | 낮음 | 모듈 경계에서 예외 포착, 헬스 로그 |
| 정적 파일 경로 충돌 (`app.js` 등) | 높음 (설계로 해소) | `/layout3d` 접두사와 미들웨어 순서 |
| 단독 실행 사용자 혼란 | 낮음 | 단독 Host 유지, README에 두 방식 명시 |
| 기존 저장 레이아웃 유실 | 낮음 | 최초 1회 자동 복사, 원본 유지 |

## 11. 결정이 필요한 사항

1. **양산 IPC의 `FB_LAYOUT3D` 기본값:** `on`으로 둘지, `off`로 둘지 (권장: 설치 스크립트 기본 `on`, 무인 양산 라인 설치 시 `off` 선택 안내)
2. **지터 수락 기준값:** 9절 제안값(p99 +0.5ms / 최대 +2ms)을 쓸지
3. **단독 Host(:5190) 유지 여부:** 권장은 유지 (개발용, 원격 모드용)
4. **B단계(프로세스 안 직접 호출) 진행 여부와 시점:** 권장은 A 완료와 지터 측정 이후에 판단
5. **레이아웃 저장 위치를 `data/layouts`로 옮기는 것에 대한 동의**
