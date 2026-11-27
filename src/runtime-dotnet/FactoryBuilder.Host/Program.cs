using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FactoryBuilder.Codegen;
using FactoryBuilder.Core.Analytics;
using FactoryBuilder.Core.Diagnostics;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Logistics;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.MotionAndRt;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Core.Production;
using FactoryBuilder.Core.Traceability;
using FactoryBuilder.Core.Vision;
using FactoryBuilder.Drivers.Protocols;
using FactoryBuilder.Sequencer;
using FactoryBuilder.Sequencer.Testing;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);
var corsOrigins = (Environment.GetEnvironmentVariable("FB_CORS_ORIGINS") ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (corsOrigins.Length > 0)
        {
            policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod();
        }
    });
});

var app = builder.Build();
if (corsOrigins.Length > 0) app.UseCors();
app.UseWebSockets();

var repoRoot = FindRepoRoot(AppContext.BaseDirectory) ?? Directory.GetCurrentDirectory();
var templatesRoot = Path.Combine(repoRoot, "templates");
var projectsRoot = Path.Combine(repoRoot, "projects");
var projectWorkspace = new ProjectWorkspaceManager(projectsRoot, templatesRoot);
var activeTemplateId = "semi-pick-and-place";
var activeProjectSource = "template";
var activeProjectKey = $"template:{activeTemplateId}";
var currentProjectPath = Path.Combine(templatesRoot, activeTemplateId, "project.json");
var auditDataDir = Path.Combine(repoRoot, "data");

// 재시작(정전 복구 포함) 시 마지막으로 쓰던 프로젝트로 다시 뜬다. 우선순위: FB_PROJECT 환경변수 → data/active-project.json → 기본 템플릿
var activeProjectStateFile = Path.Combine(auditDataDir, "active-project.json");
{
    string? bootKey = Environment.GetEnvironmentVariable("FB_PROJECT");
    if (string.IsNullOrWhiteSpace(bootKey) && File.Exists(activeProjectStateFile))
    {
        try { bootKey = JsonDocument.Parse(File.ReadAllText(activeProjectStateFile)).RootElement.GetProperty("projectKey").GetString(); }
        catch (Exception ex) { Console.WriteLine($"[FactoryBuilder] 경고: {activeProjectStateFile}를 읽지 못했습니다 ({ex.Message}). 기본 템플릿으로 시작합니다."); }
    }
    if (!string.IsNullOrWhiteSpace(bootKey))
    {
        if (projectWorkspace.TryResolvePath(bootKey, out var bootSource, out var bootSlug, out var bootPath) && File.Exists(bootPath))
        {
            activeProjectSource = bootSource;
            activeTemplateId = bootSlug;
            activeProjectKey = $"{bootSource}:{bootSlug}";
            currentProjectPath = bootPath;
            Console.WriteLine($"[FactoryBuilder] 시작 프로젝트: {activeProjectKey}");
        }
        else
        {
            Console.WriteLine($"[FactoryBuilder] 경고: 시작 프로젝트 '{bootKey}'를 찾지 못했습니다. 기본 템플릿으로 시작합니다.");
        }
    }
}

void PersistActiveProject()
{
    try
    {
        Directory.CreateDirectory(auditDataDir);
        File.WriteAllText(activeProjectStateFile, JsonSerializer.Serialize(new { projectKey = activeProjectKey, savedUtc = DateTime.UtcNow }));
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FactoryBuilder] 경고: 활성 프로젝트를 기록하지 못했습니다 ({ex.Message}).");
    }
}
var studioStaticDir = Path.Combine(repoRoot, "src", "studio-app", "public");
FatQualificationReport? latestFatReport = null;

if (Directory.Exists(studioStaticDir))
{
    var provider = new PhysicalFileProvider(studioStaticDir);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
}

var initialProject = EquipmentProject.LoadFromFile(currentProjectPath);
var halBus = NativeRustProcessImageBus.CreatePreferred();
using var controller = new EquipmentController(initialProject, halBus, auditDataDir, enableHistorianNetworkEndpoints: true);
var authManager = new UserRoleAuthManager();
var snapshotStore = new ProjectSnapshotStore(auditDataDir);
var bindCfg = ServerNetworkBindResolver.Resolve();

// 로그인 토큰이 없는 요청의 권한: 이 PC(루프백)에서 온 요청만 엔지니어로 신뢰하고, 네트워크에서 온 요청은 운전자(Operator)로 본다.
// 설비 PC 앞에서 Studio를 바로 쓰는 흐름은 그대로 두고, 같은 네트워크의 다른 PC가 로그인 없이 설정을 바꾸지 못하게 한다.
// FB_TRUST_LOOPBACK=0 이면 이 PC에서도 로그인(PIN)이 필요하다. 리버스 프록시 뒤에서는 프록시가 루프백이므로 0으로 둘 것.
var trustLoopback = Environment.GetEnvironmentVariable("FB_TRUST_LOOPBACK") != "0";
bool IsLocalRequest(HttpRequest req) =>
    req.HttpContext.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip);

UserRole ResolveCallerRole(HttpRequest req) =>
    authManager.ResolveRole(
        req.Headers["X-FB-Token"].FirstOrDefault(),
        req.Headers["X-FB-Role"].FirstOrDefault(),
        trustLoopback && IsLocalRequest(req) ? UserRole.Engineer : UserRole.Operator);

string ResolveActor(HttpRequest req)
{
    var role = ResolveCallerRole(req);
    var ip = req.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "local";
    return $"{role}@{ip}";
}


void EnsureBaselineSnapshot(EquipmentProject proj)
{
    if (snapshotStore.ListSnapshots(proj.Equipment.Id).Count == 0)
    {
        snapshotStore.CreateSnapshot(proj, "FactoryBaseline_v1.0", "System");
    }
}
EnsureBaselineSnapshot(initialProject);

// PIN 무차별 대입 방지: 접속 주소별로 5회 연속 실패하면 1분간 로그인을 막는다
var loginFailures = new System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, DateTime LockedUntil)>();

IResult? CheckRoleGuard(HttpRequest req, UserRole minimumRole, string operationName)
{
    var role = ResolveCallerRole(req);
    if (UserRoleAuthManager.IsPermitted(role, minimumRole)) return null;
    controller.AuditStore.Append("AuthDenied", operationName, $"Blocked '{operationName}' for role '{role}' (requires '{minimumRole}').", ResolveActor(req));
    return Results.Json(new
    {
        accepted = false,
        message = $"[권한 제한] 현재 '{role}' 권한에서는 '{operationName}' 작업을 수행할 수 없습니다. ({minimumRole} 이상 PIN 잠금 해제 필요)"
    }, EquipmentProject.JsonOptions, statusCode: 403);
}

using var loopCts = new CancellationTokenSource();
// 실제 스캔 간격·실행 시간 계측 (가공 없음). /api/diagnostics/scan-timing 으로 조회
var initialPeriodMs = Math.Clamp(controller.Context.Project.Equipment.SequenceScanCycleMs, 2, 100);
var scanProbe = new ScanTimingProbe(targetPeriodMs: initialPeriodMs);
// 실제 시간으로 도는 루프이므로 RT 진단 지터를 실측하고, BangDB 기록은 비동기 Channel 워커로 분리해 스캔 지터를 막는다
controller.RtMonitor.MeasureWallClock = true;
controller.AsyncPersistence = true;
var runtimeLoop = Task.Run(async () =>
{
    var currentPeriodMs = initialPeriodMs;
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(currentPeriodMs));
    var prevTickTs = System.Diagnostics.Stopwatch.GetTimestamp();
    while (await timer.WaitForNextTickAsync(loopCts.Token))
    {
        var tickStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var elapsedMs = Math.Clamp(System.Diagnostics.Stopwatch.GetElapsedTime(prevTickTs, tickStart).TotalMilliseconds, 1.0, 250.0);
        prevTickTs = tickStart;
        controller.StepCycle(elapsedMs);
        scanProbe.Record(tickStart, System.Diagnostics.Stopwatch.GetElapsedTime(tickStart).TotalMilliseconds);

        var desiredPeriodMs = Math.Clamp(controller.Context.Project.Equipment.SequenceScanCycleMs, 2, 100);
        if (desiredPeriodMs != currentPeriodMs)
        {
            currentPeriodMs = desiredPeriodMs;
            timer.Period = TimeSpan.FromMilliseconds(currentPeriodMs);
        }
    }
}, loopCts.Token);

app.MapGet("/api/diagnostics/scan-timing", () => Results.Json(scanProbe.GetReport(), EquipmentProject.JsonOptions));
app.MapPost("/api/diagnostics/scan-timing/reset", (HttpRequest req) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "ResetScanTiming") is { } denied) return denied;
    scanProbe.Reset();
    return Results.Json(new { accepted = true, message = "스캔 타이밍 계측을 초기화했습니다." });
});

// 무거운 진단 데이터(13개 드라이버·OPC-UA·래더·OEE·웨이퍼맵·감사 로그 등)는 2Hz(500ms) 주기로 캐시하고,
// 빠른 실시간 상태(스캔·축·I/O·유닛·알람)만 20Hz로 갱신해 WebSocket 락 경합과 GC 부하를 대폭 줄인다.
var heavyCacheSync = new Lock();
long heavyCacheTs = 0;
object? cachedDrivers = null, cachedSdks = null, cachedEcSlaves = null, cachedOpcUa = null, cachedCcLink = null,
    cachedDeviceNet = null, cachedProfinet = null, cachedFocas = null, cachedGemTraces = null, cachedStepTimings = null,
    cachedFdc = null, cachedActuatorTimings = null, cachedLadder = null, cachedWaferMap = null, cachedOee = null, cachedAudit = null;

var wsFrameSync = new Lock();
long wsFrameTs = 0;
byte[] wsCachedFrame = [];

object BuildTelemetrySnapshot(bool forceFreshHeavy = false)
{
    var ctx = controller.Context;
    var diMask = ctx.Bus.ReadDiMask();
    var doMask = ctx.Bus.ReadDoMask();
    var countUnit = controller.Units.FirstOrDefault(u => u.HasCycleCompleteNode);
    var lastTactMs = countUnit?.LastCycleTimeMs ?? 0.0;
    var uph = lastTactMs > 0 ? Math.Round(3_600_000.0 / lastTactMs, 1) : 0.0;

    object? driversSnap, sdksSnap, ecSnap, opcSnap, ccSnap, dnSnap, pnSnap, focasSnap, gemSnap,
        stepTimingsSnap, fdcSnap, actTimingsSnap, ladderSnap, waferSnap, oeeSnap, auditSnap;
    lock (heavyCacheSync)
    {
        var nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
        if (forceFreshHeavy || heavyCacheTs == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(heavyCacheTs, nowTs).TotalMilliseconds >= 500.0)
        {
            cachedDrivers = controller.Drivers.GetDriverSnapshots();
            cachedSdks = controller.Drivers.GetHardwareSdkDiagnostics();
            cachedEcSlaves = controller.Drivers.GetEtherCatSlaves();
            cachedOpcUa = controller.Drivers.GetOpcUaNodes();
            cachedCcLink = controller.Drivers.GetCCLinkStations();
            cachedDeviceNet = controller.Drivers.GetDeviceNetNodes();
            cachedProfinet = controller.Drivers.GetProfinetSlots();
            cachedFocas = controller.Drivers.GetFanucFocasTelemetry();
            cachedGemTraces = controller.Drivers.GetSecsGemTraces().Take(25).ToList();
            cachedStepTimings = controller.GetAllStepTimings();
            cachedFdc = controller.Analytics.GetHealthSnapshot();
            cachedActuatorTimings = controller.Commissioning.GetActuatorResponseStats();
            cachedLadder = controller.GetLadderRungs();
            cachedWaferMap = controller.WaferMap.GetSnapshot();
            cachedOee = controller.OeeTracker.GetSnapshot(ctx.Alarms.ActiveAlarms);
            cachedAudit = controller.AuditStore.RecentRecords.Take(35).ToList();
            heavyCacheTs = nowTs;
        }
        driversSnap = cachedDrivers; sdksSnap = cachedSdks; ecSnap = cachedEcSlaves; opcSnap = cachedOpcUa;
        ccSnap = cachedCcLink; dnSnap = cachedDeviceNet; pnSnap = cachedProfinet; focasSnap = cachedFocas;
        gemSnap = cachedGemTraces; stepTimingsSnap = cachedStepTimings; fdcSnap = cachedFdc;
        actTimingsSnap = cachedActuatorTimings; ladderSnap = cachedLadder; waferSnap = cachedWaferMap;
        oeeSnap = cachedOee; auditSnap = cachedAudit;
    }

    return new
    {
        timestampUtc = DateTime.UtcNow,
        activeTemplateId,
        activeProjectKey,
        activeProjectSource,
        halBackend = ctx.Bus.BackendName,
        simulationEnabled = controller.SimulationEnabled,
        realPlantMode = controller.RealPlantMode,
        realIoProblems = controller.RealIoProblems,
        scanCount = ctx.Bus.ScanCount,
        estopLatched = ctx.Bus.IsEStopLatched,
        packMlState = controller.PackMl.CurrentState.ToString(),
        singleStepMode = controller.SingleStepMode,
        traceFrozen = controller.TraceBuffer.IsFrozen,
        productionCount = controller.ProductionCount,
        lastCycleTimeMs = lastTactMs,
        estimatedUph = uph,
        activeRecipeId = ctx.Recipes.ActiveRecipe.Id,
        activeRecipeName = ctx.Recipes.ActiveRecipe.Name,
        recipeParams = ctx.Recipes.ActiveRecipe.Parameters,
        allRecipes = ctx.Recipes.AllRecipes.Select(r => new { r.Id, r.Name }),
        gemControlState = controller.Drivers.GetGemControlState().ToString(),
        e84CarrierId = controller.E84Port.CurrentCarrierId,
        e84CarrierPresent = controller.E84Port.CarrierPresent,
        rfidTag = controller.Genealogy.GetTagSnapshot(),
        r2rOffsetXUm = controller.R2RController.GetSnapshot().CurrentOffsetXUm,
        r2rOffsetYUm = controller.R2RController.GetSnapshot().CurrentOffsetYUm,
        blackboxIncidentCount = controller.Blackbox.GetIncidentSummaries().Count,
        handshakeSignals = ctx.GetSignalSnapshots(),
        diMask,
        doMask,
        ioStates = ctx.Project.IoPoints.Select(io => new
        {
            io.Id,
            io.Direction,
            io.Channel,
            io.Description,
            value = io.Direction switch
            {
                "DI" => ctx.Bus.ReadDi(io.Channel),
                "DO" => ctx.Bus.ReadDo(io.Channel),
                "AI" => Math.Abs(ctx.Bus.ReadAi(io.Channel)) >= 0.5,
                "AO" => Math.Abs(ctx.Bus.ReadAo(io.Channel)) >= 0.5,
                _ => false
            },
            analogValue = io.Direction switch
            {
                "AI" => (double?)Math.Round(ctx.Bus.ReadAi(io.Channel), 3),
                "AO" => (double?)Math.Round(ctx.Bus.ReadAo(io.Channel), 3),
                _ => null
            }
        }),
        axes = ctx.Project.Axes.Select(ax =>
        {
            var snap = ctx.Bus.ReadAxis(ax.AxisIndex);
            return new
            {
                ax.Id,
                ax.Name,
                ax.Unit,
                actualPos = Math.Round(snap.ActualPos, 3),
                targetPos = Math.Round(snap.TargetPos, 3),
                actualVel = Math.Round(snap.ActualVel, 1),
                isBusy = snap.IsBusy,
                isInPos = snap.IsInPosition,
                isHomed = snap.IsHomed
            };
        }),
        cylinders = controller.GetCylinderTelemetry(),
        vacuums = controller.GetVacuumTelemetry(),
        units = controller.Units.Select(u => new
        {
            u.UnitId,
            u.UnitName,
            u.ActiveStateId,
            u.ActiveStateName,
            u.StepElapsedMs,
            u.CompletedCycles,
            u.LastCycleTimeMs,
            u.HasCycleCompleteNode,
            u.IsStepPaused,
            breakpoints = u.Breakpoints
        }),
        drivers = driversSnap,
        hardwareSdks = sdksSnap,
        etherCatSlaves = ecSnap,
        opcUaNodes = opcSnap,
        ccLinkStations = ccSnap,
        deviceNetNodes = dnSnap,
        profinetSlots = pnSnap,
        focasCnc = focasSnap,
        secsGemTraces = gemSnap,
        stepTimings = stepTimingsSnap,
        visionLatest = controller.Vision.LatestRecord,
        visionStats = new
        {
            total = controller.Vision.TotalInspected,
            pass = controller.Vision.PassCount,
            ng = controller.Vision.NgCount
        },
        fdcHealth = fdcSnap,
        ioForces = controller.Commissioning.GetActiveForces(),
        actuatorTimings = actTimingsSnap,
        ladderRungs = ladderSnap,
        waferMap = waferSnap,
        oee = oeeSnap,
        faults = controller.Simulator.Faults,
        activeAlarms = ctx.Alarms.ActiveAlarms,
        recentLogs = controller.RecentLogs.Take(35),
        auditRecords = auditSnap
    };
}

byte[] GetSharedWebSocketTelemetryBytes()
{
    lock (wsFrameSync)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (wsCachedFrame.Length > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(wsFrameTs, now).TotalMilliseconds < 40.0)
        {
            return wsCachedFrame;
        }
        wsCachedFrame = JsonSerializer.SerializeToUtf8Bytes(BuildTelemetrySnapshot(forceFreshHeavy: false), EquipmentProject.JsonOptions);
        wsFrameTs = now;
        return wsCachedFrame;
    }
}

app.MapGet("/api/templates", () =>
{
    var entries = projectWorkspace.ListAll(activeProjectKey);
    var list = entries.Select(e => new
    {
        templateId = e.Source == "template" ? e.Slug : e.ProjectKey,
        projectKey = e.ProjectKey,
        slug = e.Slug,
        source = e.Source,
        equipmentId = e.EquipmentId,
        name = e.Name,
        domain = e.Domain,
        unitCount = e.UnitCount,
        isActive = e.IsActive
    }).ToList();

    return Results.Json(new
    {
        activeTemplateId = activeProjectSource == "template" ? activeTemplateId : activeProjectKey,
        activeProjectKey,
        activeProjectSource,
        templates = list
    }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/auth/whoami", (HttpRequest req) => Results.Json(new
{
    role = ResolveCallerRole(req).ToString(),
    local = IsLocalRequest(req),
    trustLoopback,
    defaultPins = authManager.UsingDefaultEngineerPin || authManager.UsingDefaultAdminPin
}, EquipmentProject.JsonOptions));

app.MapPost("/api/auth/login", (HttpRequest req, AuthLoginDto dto) =>
{
    var clientKey = req.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    if (loginFailures.TryGetValue(clientKey, out var fail) && fail.LockedUntil > DateTime.UtcNow)
    {
        var wait = (int)Math.Ceiling((fail.LockedUntil - DateTime.UtcNow).TotalSeconds);
        return Results.Json(new { accepted = false, message = $"PIN을 여러 번 틀려 잠시 잠겼습니다. {wait}초 뒤에 다시 시도하세요." }, EquipmentProject.JsonOptions, statusCode: 429);
    }

    var wantsPrivileged = Enum.TryParse<UserRole>(dto.Role, true, out var wanted) && wanted != UserRole.Operator;
    var defaultPinForRole = wanted == UserRole.Admin ? authManager.UsingDefaultAdminPin : authManager.UsingDefaultEngineerPin;
    if (wantsPrivileged && defaultPinForRole && !IsLocalRequest(req))
    {
        var refused = "이 서버는 아직 기본 PIN을 쓰고 있어 다른 PC에서는 엔지니어·관리자로 로그인할 수 없습니다. 서버에 FB_PIN_ENGINEER / FB_PIN_ADMIN 환경변수를 설정한 뒤 다시 시작하세요.";
        controller.AuditStore.Append("AuthRefusedDefaultPin", dto.Role, clientKey);
        return Results.Json(new { accepted = false, message = refused }, EquipmentProject.JsonOptions, statusCode: 403);
    }

    var ok = authManager.TryAuthenticate(dto.Role, dto.Pin, out var session, out var msg);
    if (!ok)
    {
        var count = (loginFailures.TryGetValue(clientKey, out var f) ? f.Count : 0) + 1;
        loginFailures[clientKey] = count >= 5 ? (0, DateTime.UtcNow.AddMinutes(1)) : (count, DateTime.MinValue);
    }
    else
    {
        loginFailures.TryRemove(clientKey, out _);
    }
    if (ok && session is not null)
    {
        controller.AuditStore.Append("AuthLogin", session.Role.ToString(), msg, $"{session.Role}@{clientKey}");
        return Results.Json(new
        {
            accepted = true,
            token = session.Token,
            role = session.Role.ToString(),
            displayName = session.DisplayName,
            expiresAtUtc = session.ExpiresAtUtc,
            message = msg
        }, EquipmentProject.JsonOptions);
    }

    controller.AuditStore.Append("AuthFailed", dto.Role, msg, $"Anonymous@{clientKey}");
    return Results.Json(new { accepted = false, message = msg }, EquipmentProject.JsonOptions, statusCode: 401);
});

app.MapPost("/api/auth/logout", (HttpRequest req) =>
{
    var actor = ResolveActor(req);
    var revoked = authManager.RevokeToken(req.Headers["X-FB-Token"].FirstOrDefault());
    if (revoked) controller.AuditStore.Append("AuthLogout", "Session", "권한 잠금(로그아웃)으로 세션 토큰을 폐기했습니다.", actor);
    return Results.Json(new { accepted = true, revoked, message = "운전자(Operator) 모드로 잠금 전환되었습니다." }, EquipmentProject.JsonOptions);
});

// 수동 조작(축 이동·실린더·진공·강제 출력)은 자동 운전 중에는 막는다. 시퀀스와 수동 명령이 같은 출력을 다투면
// 예측할 수 없는 동작이 된다. 일시정지(Held)·정지·비상정지 후 상태에서는 복구 작업을 위해 허용한다.
IResult? CheckManualAllowed(string operationName)
{
    var state = controller.PackMl.CurrentState;
    if (state is PackMlState.Stopped or PackMlState.Idle or PackMlState.Held or PackMlState.Complete or PackMlState.Aborted)
    {
        return null;
    }
    var msg = $"자동 운전 중({state})에는 수동 조작을 할 수 없습니다. [일시정지] 또는 [정지]를 누른 뒤 사용하세요.";
    controller.AuditStore.Append("ManualBlocked", operationName, msg);
    return Results.Json(new { accepted = false, message = msg }, EquipmentProject.JsonOptions, statusCode: 409);
}

// 설비가 움직이는 중이면 프로젝트 저장·전환·복원을 거부한다 (EquipmentController.CanReloadProject)
IResult? CheckReloadAllowed(string operationName)
{
    if (controller.CanReloadProject(out var reason)) return null;
    controller.AuditStore.Append("ReloadBlocked", operationName, reason);
    return Results.Json(new { accepted = false, message = reason }, EquipmentProject.JsonOptions, statusCode: 409);
}

IResult ActivateAndReloadProject(EquipmentProject loaded, string source, string slug, string targetPath, string auditAction, string successMessage)
{
    if (CheckReloadAllowed(auditAction) is { } busy) return busy;
    activeProjectSource = source;
    activeTemplateId = slug;
    activeProjectKey = $"{source}:{slug}";
    currentProjectPath = targetPath;
    latestFatReport = null;
    EnsureBaselineSnapshot(loaded);
    controller.ReloadProject(loaded);
    PersistActiveProject();
    controller.AuditStore.Append(auditAction, loaded.Equipment.Id, $"{successMessage} ({activeProjectKey})");
    return Results.Json(new
    {
        accepted = true,
        templateId = activeTemplateId,
        projectKey = activeProjectKey,
        source = activeProjectSource,
        slug = activeTemplateId,
        message = successMessage,
        project = loaded
    }, EquipmentProject.JsonOptions);
}

app.MapPost("/api/templates/load", (HttpRequest req, TemplateLoadDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "TemplateLoad") is { } denied) return denied;
    if (string.IsNullOrWhiteSpace(dto.TemplateId))
    {
        return Results.BadRequest(new { accepted = false, message = "TemplateId is required." });
    }
    if (!projectWorkspace.TryResolvePath(dto.TemplateId, out var source, out var slug, out var targetPath))
    {
        return Results.NotFound(new { accepted = false, message = $"프로젝트 또는 템플릿 '{dto.TemplateId}'을(를) 찾을 수 없습니다." });
    }

    var loaded = EquipmentProject.LoadFromFile(targetPath);
    var validation = ProjectValidatorAndCodegen.ValidateAndGenerate(loaded);
    if (!validation.IsValid)
    {
        return Results.BadRequest(new { accepted = false, message = "선택한 프로젝트가 정적 검증에 실패했습니다.", report = validation });
    }

    var label = source == "project" ? "사용자 프로젝트 열기 완료" : "도메인 템플릿 전환 완료";
    return ActivateAndReloadProject(loaded, source, slug, targetPath, "ProjectOpened", $"{label}: {loaded.Equipment.Name}");
});

app.MapGet("/api/projects", () =>
{
    var entries = projectWorkspace.ListAll(activeProjectKey);
    return Results.Json(new
    {
        activeKey = activeProjectKey,
        activeSource = activeProjectSource,
        activeSlug = activeTemplateId,
        relativePath = $"{(activeProjectSource == "project" ? "projects" : "templates")}/{activeTemplateId}/project.json",
        entries
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/projects/open", (HttpRequest req, ProjectOpenDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "OpenProject") is { } denied) return denied;
    if (CheckReloadAllowed("OpenProject") is { } busy) return busy;
    if (string.IsNullOrWhiteSpace(dto.ProjectKey))
    {
        return Results.BadRequest(new { accepted = false, message = "열어볼 프로젝트를 선택하십시오." });
    }
    if (!projectWorkspace.TryResolvePath(dto.ProjectKey, out var source, out var slug, out var targetPath))
    {
        return Results.NotFound(new { accepted = false, message = $"지정한 프로젝트('{dto.ProjectKey}') 파일을 찾을 수 없습니다." });
    }

    var loaded = EquipmentProject.LoadFromFile(targetPath);
    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(loaded);
    if (!report.IsValid)
    {
        var errMsg = string.Join(" | ", report.Issues.Where(i => i.Severity == "Error").Select(i => i.Message));
        return Results.BadRequest(new { accepted = false, message = $"정적 검증 실패: {errMsg}", report });
    }

    return ActivateAndReloadProject(loaded, source, slug, targetPath, "ProjectOpened", $"프로젝트 열기 및 핫리로드 완료: {loaded.Equipment.Name}");
});

app.MapPost("/api/projects/create", (HttpRequest req, ProjectCreateDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "CreateProject") is { } denied) return denied;
    if (CheckReloadAllowed("CreateProject") is { } busy) return busy;

    var eqId = ProjectWorkspaceManager.SanitizeEquipmentId(dto.EquipmentId, "NewEquip_Cell01");
    var slug = ProjectWorkspaceManager.SanitizeSlug(string.IsNullOrWhiteSpace(dto.Slug) ? eqId : dto.Slug, "new-equip-cell01");
    if (!dto.Overwrite && projectWorkspace.UserProjectExists(slug))
    {
        return Results.Conflict(new
        {
            accepted = false,
            message = $"이미 동일한 폴더명('projects/{slug}')의 프로젝트가 존재합니다. 다른 폴더명을 입력하거나 덮어쓰기를 선택하십시오."
        });
    }

    EquipmentProject created;
    var starter = string.IsNullOrWhiteSpace(dto.StarterMode) ? "clean" : dto.StarterMode.Trim();
    if (starter.Equals("clean", StringComparison.OrdinalIgnoreCase))
    {
        created = ProjectWorkspaceManager.BuildCleanStarterProject(
            eqId,
            dto.Name ?? "신규 자동화 설비 프로젝트",
            dto.Domain ?? "Semiconductor",
            dto.FastScanCycleMs ?? 2,
            dto.SequenceScanCycleMs ?? 10);
    }
    else if (starter.Equals("current", StringComparison.OrdinalIgnoreCase))
    {
        created = ProjectWorkspaceManager.CloneProject(controller.Context.Project, eqId, dto.Name, dto.Domain);
    }
    else if (projectWorkspace.TryResolvePath(starter, out _, out _, out var basePath))
    {
        var baseProj = EquipmentProject.LoadFromFile(basePath);
        created = ProjectWorkspaceManager.CloneProject(baseProj, eqId, dto.Name, dto.Domain);
    }
    else
    {
        return Results.BadRequest(new { accepted = false, message = $"기반 템플릿('{starter}')을 찾을 수 없습니다." });
    }

    if (dto.FastScanCycleMs.HasValue) created.Equipment.FastScanCycleMs = Math.Clamp(dto.FastScanCycleMs.Value, 1, 50);
    if (dto.SequenceScanCycleMs.HasValue) created.Equipment.SequenceScanCycleMs = Math.Clamp(dto.SequenceScanCycleMs.Value, 2, 200);

    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(created);
    if (!report.IsValid)
    {
        var errMsg = string.Join(" | ", report.Issues.Where(i => i.Severity == "Error").Select(i => i.Message));
        return Results.BadRequest(new { accepted = false, message = $"신규 프로젝트 정적 검증 실패: {errMsg}", report });
    }

    var targetPath = projectWorkspace.GetUserProjectFilePath(slug);
    created.SaveToFile(targetPath);
    return ActivateAndReloadProject(created, "project", slug, targetPath, "ProjectCreated", $"새 프로젝트 생성 및 로드 완료: projects/{slug}/project.json");
});

app.MapPost("/api/projects/save-as", (HttpRequest req, ProjectSaveAsDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "SaveProjectAs") is { } denied) return denied;
    if (CheckReloadAllowed("SaveProjectAs") is { } busy) return busy;

    var baseProj = dto.Project ?? controller.Context.Project;
    var eqId = ProjectWorkspaceManager.SanitizeEquipmentId(
        string.IsNullOrWhiteSpace(dto.EquipmentId) ? baseProj.Equipment.Id : dto.EquipmentId,
        baseProj.Equipment.Id);
    var slug = ProjectWorkspaceManager.SanitizeSlug(string.IsNullOrWhiteSpace(dto.Slug) ? eqId : dto.Slug, "saved-project-01");

    if (!dto.Overwrite && projectWorkspace.UserProjectExists(slug) &&
        !(activeProjectSource == "project" && string.Equals(activeTemplateId, slug, StringComparison.OrdinalIgnoreCase)))
    {
        return Results.Conflict(new
        {
            accepted = false,
            message = $"이미 'projects/{slug}' 프로젝트가 존재합니다. 덮어쓰기 옵션을 체크하거나 다른 파일 ID를 지정하십시오."
        });
    }

    var cloned = ProjectWorkspaceManager.CloneProject(baseProj, eqId, dto.Name, dto.Domain);
    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(cloned);
    if (!report.IsValid)
    {
        var errMsg = string.Join(" | ", report.Issues.Where(i => i.Severity == "Error").Select(i => i.Message));
        return Results.BadRequest(new { accepted = false, message = $"정적 검증 실패: {errMsg}", report });
    }

    var targetPath = projectWorkspace.GetUserProjectFilePath(slug);
    cloned.SaveToFile(targetPath);
    return ActivateAndReloadProject(cloned, "project", slug, targetPath, "ProjectSavedAs", $"다른 이름으로 저장 및 활성화 완료: projects/{slug}/project.json");
});

app.MapPost("/api/projects/import", (HttpRequest req, ProjectImportDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "ImportProject") is { } denied) return denied;
    if (CheckReloadAllowed("ImportProject") is { } busy) return busy;
    if (dto.Project is null)
    {
        return Results.BadRequest(new { accepted = false, message = "가져올 프로젝트 JSON 데이터가 비어 있습니다." });
    }

    dto.Project.Equipment.Id = ProjectWorkspaceManager.SanitizeEquipmentId(dto.Project.Equipment.Id, "ImportedEquip_01");
    var slug = ProjectWorkspaceManager.SanitizeSlug(
        string.IsNullOrWhiteSpace(dto.Slug) ? dto.Project.Equipment.Id : dto.Slug,
        "imported-project-01");

    if (!dto.Overwrite && projectWorkspace.UserProjectExists(slug))
    {
        slug = $"{slug}-{DateTime.UtcNow:HHmmss}";
    }

    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(dto.Project);
    if (!report.IsValid)
    {
        var errMsg = string.Join(" | ", report.Issues.Where(i => i.Severity == "Error").Select(i => i.Message));
        return Results.BadRequest(new { accepted = false, message = $"가져온 파일 정적 검증 실패: {errMsg}", report });
    }

    var targetPath = projectWorkspace.GetUserProjectFilePath(slug);
    dto.Project.SaveToFile(targetPath);
    return ActivateAndReloadProject(dto.Project, "project", slug, targetPath, "ProjectImported", $"로컬 프로젝트 파일 가져오기 및 로드 완료: projects/{slug}/project.json");
});

app.MapGet("/api/projects/export", (string? projectKey) =>
{
    EquipmentProject targetProj;
    if (!string.IsNullOrWhiteSpace(projectKey) && projectWorkspace.TryResolvePath(projectKey, out _, out _, out var pPath))
    {
        targetProj = EquipmentProject.LoadFromFile(pPath);
    }
    else
    {
        targetProj = controller.Context.Project;
    }

    var json = JsonSerializer.Serialize(targetProj, EquipmentProject.JsonOptions);
    var fileName = $"{ProjectWorkspaceManager.SanitizeEquipmentId(targetProj.Equipment.Id, "EquipmentProject")}.fbproj.json";
    return Results.File(Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", fileName);
});

app.MapDelete("/api/projects/{slug}", (HttpRequest req, string slug) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "DeleteProject") is { } denied) return denied;
    var safeSlug = ProjectWorkspaceManager.SanitizeSlug(slug, "");
    var deletingActive = activeProjectSource == "project" &&
                         string.Equals(activeTemplateId, safeSlug, StringComparison.OrdinalIgnoreCase);

    if (!projectWorkspace.DeleteUserProject(safeSlug, out var msg))
    {
        return Results.NotFound(new { accepted = false, message = msg });
    }

    controller.AuditStore.Append("ProjectDeleted", safeSlug, msg);

    if (deletingActive && projectWorkspace.TryResolvePath("template:semi-pick-and-place", out var fbSource, out var fbSlug, out var fbPath))
    {
        var fallbackProj = EquipmentProject.LoadFromFile(fbPath);
        return ActivateAndReloadProject(fallbackProj, fbSource, fbSlug, fbPath, "ProjectFallback", $"{msg} (기본 템플릿으로 자동 전환됨)");
    }

    return Results.Json(new { accepted = true, message = msg, activeKey = activeProjectKey }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/project", () => Results.Json(controller.Context.Project, EquipmentProject.JsonOptions));

app.MapPut("/api/project", async (HttpRequest req) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "SaveProject") is { } denied) return denied;
    if (CheckReloadAllowed("SaveProject") is { } busy) return busy;
    var updated = await JsonSerializer.DeserializeAsync<EquipmentProject>(req.Body, EquipmentProject.JsonOptions);
    if (updated is null) return Results.BadRequest(new { accepted = false, message = "Invalid project payload." });

    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(updated);
    if (!report.IsValid)
    {
        var errMsg = string.Join(" | ", report.Issues.Where(i => i.Severity == "Error").Select(i => i.Message));
        return Results.BadRequest(new { accepted = false, message = $"정적 검증 실패: {errMsg}", report });
    }

    updated.SaveToFile(currentProjectPath);
    controller.ReloadProject(updated);
    var relPath = $"{(activeProjectSource == "project" ? "projects" : "templates")}/{activeTemplateId}/project.json";
    return Results.Json(new
    {
        accepted = true,
        projectKey = activeProjectKey,
        relativePath = relPath,
        message = $"저장 및 핫리로드 완료 ({relPath})",
        report
    }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/snapshots", () =>
{
    var list = snapshotStore.ListSnapshots(controller.Context.Project.Equipment.Id);
    return Results.Json(list, EquipmentProject.JsonOptions);
});

app.MapPost("/api/snapshots", (HttpRequest req, SnapshotCreateDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "CreateSnapshot") is { } denied) return denied;
    var role = ResolveCallerRole(req);
    var meta = snapshotStore.CreateSnapshot(controller.Context.Project, dto.Label ?? "ManualCheckpoint", role.ToString());
    controller.AuditStore.Append("SnapshotCreated", meta.SnapshotId, $"Created project snapshot '{meta.Label}' by {role}.");
    return Results.Json(new { accepted = true, snapshot = meta }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/snapshots/diff", (SnapshotDiffDto dto) =>
{
    var equipId = controller.Context.Project.Equipment.Id;
    var loaded = snapshotStore.LoadSnapshot(equipId, dto.SnapshotId);
    if (loaded is null)
    {
        return Results.NotFound(new { accepted = false, message = $"Snapshot '{dto.SnapshotId}' not found." });
    }

    var targetProj = dto.CandidateProject ?? controller.Context.Project;
    var diff = ProjectVersionDiffEngine.Compare(
        loaded.Value.Project,
        targetProj,
        $"{loaded.Value.Meta.Label} ({loaded.Value.Meta.CreatedAtUtc:HH:mm:ss})",
        "Current Studio Buffer");
    return Results.Json(diff, EquipmentProject.JsonOptions);
});

app.MapPost("/api/snapshots/restore", (HttpRequest req, SnapshotRestoreDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "RestoreSnapshot") is { } denied) return denied;
    if (CheckReloadAllowed("RestoreSnapshot") is { } busy) return busy;
    var equipId = controller.Context.Project.Equipment.Id;
    var loaded = snapshotStore.LoadSnapshot(equipId, dto.SnapshotId);
    if (loaded is null)
    {
        return Results.NotFound(new { accepted = false, message = $"Snapshot '{dto.SnapshotId}' not found." });
    }

    var restored = loaded.Value.Project;
    restored.SaveToFile(currentProjectPath);
    controller.ReloadProject(restored);
    controller.AuditStore.Append("SnapshotRestored", loaded.Value.Meta.SnapshotId, $"Restored snapshot '{loaded.Value.Meta.Label}'.");
    return Results.Json(new { accepted = true, message = $"스냅샷 '{loaded.Value.Meta.Label}' 복원 완료!", project = restored }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/drivers/opcua/nodes", () => Results.Json(controller.Drivers.GetOpcUaNodes(), EquipmentProject.JsonOptions));

app.MapGet("/api/drivers/hardware-sdk", () => Results.Json(new
{
    sdks = controller.Drivers.GetHardwareSdkDiagnostics(),
    etherCatSlaves = controller.Drivers.GetEtherCatSlaves()
}, EquipmentProject.JsonOptions));

app.MapGet("/api/vision/state", () =>
{
    var eqId = controller.Context.Project.Equipment.Id;
    return Results.Json(new
    {
        calibration = controller.Vision.ActiveCalibration,
        latest = controller.Vision.LatestRecord,
        history = controller.Vision.GetRecentRecords(20),
        archivedNg = controller.Vision.ListArchivedNgRecords(eqId, 24),
        stats = new
        {
            total = controller.Vision.TotalInspected,
            pass = controller.Vision.PassCount,
            ng = controller.Vision.NgCount
        }
    }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/vision/latest.bmp", (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "no-store, no-cache";
    var bmp = controller.Vision.GetLatestBmpBytes();
    return bmp.Length > 0 ? Results.File(bmp, "image/bmp") : Results.NotFound();
});

app.MapGet("/api/vision/archive/{fileName}", (string fileName) =>
{
    var eqId = controller.Context.Project.Equipment.Id;
    var bmp = controller.Vision.ReadArchivedBmp(eqId, fileName);
    return bmp is not null ? Results.File(bmp, "image/bmp") : Results.NotFound();
});

app.MapPost("/api/vision/inspect", (HttpRequest req, VisionTriggerDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "VisionInspect") is { } denied) return denied;
    if (controller.RealPlantMode)
    {
        return Results.Json(new { accepted = false, message = "실장비 모드에서는 가상 비전 검사 시뮬레이션을 실행할 수 없습니다." }, EquipmentProject.JsonOptions, statusCode: 409);
    }
    var eqId = controller.Context.Project.Equipment.Id;
    var tol = controller.Context.Recipes.GetParam("VisionToleranceMm", 0.150);
    var rec = controller.Vision.RunInspection(
        eqId,
        dto.TriggerSource ?? "ManualStudioTrigger",
        toleranceMm: tol,
        shiftPxU: dto.ShiftPxU,
        shiftPxV: dto.ShiftPxV,
        angleDeg: dto.AngleDeg,
        injectSurfaceDefect: dto.InjectDefect,
        occludeFiducial: dto.OccludeFiducial,
        archiveAlways: dto.ArchiveAlways);

    controller.LogEvent("Vision", $"[{rec.InspectionId}] {rec.VerdictCode}: {rec.VerdictDetail} ({rec.ProcessingTimeMs:F2}ms)");
    if (!rec.Passed)
    {
        controller.AuditStore.Append("VisionNg", rec.InspectionId, $"{rec.VerdictCode}: {rec.VerdictDetail} (Saved: {rec.ArchivedBmpFileName ?? "N/A"})");
    }
    return Results.Json(new { accepted = true, record = rec }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/vision/calibrate", (HttpRequest req, VisionCalibrateDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "VisionCalibrate") is { } denied) return denied;
    if (dto.Points is null || dto.Points.Count < 3)
    {
        return Results.BadRequest(new { accepted = false, message = "최소 3개 이상의 비일직선(Non-collinear) 픽셀↔모션 좌표 쌍이 필요합니다." });
    }

    try
    {
        var eqId = controller.Context.Project.Equipment.Id;
        var solved = controller.Vision.Recalibrate(eqId, dto.Points);
        controller.AuditStore.Append(
            "VisionCalibrated",
            eqId,
            $"Solved {dto.Points.Count}-Point Hand-Eye Matrix: Scale=({solved.ScaleUmPerPxX:F2}, {solved.ScaleUmPerPxY:F2}) um/px, Rot={solved.CameraRotationDeg:F3} deg, RMS={solved.RmsErrorMm:F5} mm");
        controller.LogEvent("Vision", $"Hand-Eye Calibration updated (RMS={solved.RmsErrorMm:F5}mm, Rot={solved.CameraRotationDeg:F3}deg).");
        return Results.Json(new { accepted = true, calibration = solved }, EquipmentProject.JsonOptions);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { accepted = false, message = ex.Message });
    }
});

app.MapPost("/api/vision/calibrate/reset", (HttpRequest req) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "VisionCalibrateReset") is { } denied) return denied;
    var eqId = controller.Context.Project.Equipment.Id;
    var def = VisionCalibrationMatrix.CreateDefault(eqId);
    var solved = controller.Vision.Recalibrate(eqId, def.CalibrationPoints);
    controller.AuditStore.Append("VisionCalibrateReset", eqId, "Reset Hand-Eye calibration matrix to factory 4-point telecentric baseline.");
    return Results.Json(new { accepted = true, calibration = solved }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/analytics/dashboard", (string? param, int? window) =>
{
    var eqId = controller.Context.Project.Equipment.Id;
    var win = Math.Clamp(window ?? 60, 10, 250);
    var samples = controller.Analytics.Historian.QueryRecentSpcSamples(eqId, win);
    var spc = SpcCapabilityCalculator.AnalyzeParameter(samples, param ?? "vision_dx");
    var lots = controller.Analytics.Historian.QueryRecentLots(eqId, 20);
    var anomalies = controller.Analytics.Historian.QueryRecentAnomalies(eqId, 25);
    var (totalSpc, totalLots, totalFdc, dbBytes) = controller.Analytics.Historian.GetStorageDiagnostics();
    var bangRuntime = controller.Analytics.Historian.GetBangDbRuntimeDiagnostics();

    return Results.Json(new
    {
        engine = controller.Analytics.Historian.BackendEngine,
        dbSizeKb = Math.Round(dbBytes / 1024.0, 1),
        walSizeKb = Math.Round(bangRuntime.WalSizeBytes / 1024.0, 1),
        commitSeq = bangRuntime.CommitSeq,
        integrity = bangRuntime.IntegrityStatus,
        webConsoleUrl = bangRuntime.WebConsoleUrl,
        wireTcpAddr = bangRuntime.WireTcpAddress,
        totalSpcRows = totalSpc,
        totalLotRows = totalLots,
        totalFdcRows = totalFdc,
        spc,
        health = controller.Analytics.GetHealthSnapshot(),
        lots,
        anomalies
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/analytics/fdc-simulate", (HttpRequest req, FdcSimulateDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "FdcSimulate") is { } denied) return denied;
    var eqId = controller.Context.Project.Equipment.Id;
    var rcpId = controller.Context.Recipes.ActiveRecipe.Id;

    switch (dto.Mode)
    {
        case "torque_overload":
            controller.Analytics.InjectServoTorqueOverload = true;
            for (var i = 0; i < 4; i++)
            {
                var (_, anoms) = controller.Analytics.RecordCompletedCycle(eqId, rcpId, 100 + i, 1890.0 + i * 25, 0.014, -0.008, 0.05, 38.0, -81.5);
                foreach (var a in anoms.Where(x => x.Severity == "Critical"))
                {
                    controller.Context.Alarms.Raise(4001, $"FDC.{a.ParameterName}", $"{a.ParameterName}={a.ObservedValue} (Z={a.ZScore:F1})");
                }
            }
            controller.AuditStore.Append("FdcInject", "ServoTorqueOverload", "Injected servo motor ball-screw friction / torque overload drift.");
            break;

        case "vibration_drift":
            controller.Analytics.InjectBearingVibrationDrift = true;
            for (var i = 0; i < 4; i++)
            {
                var (_, anoms) = controller.Analytics.RecordCompletedCycle(eqId, rcpId, 200 + i, 1860.0, 0.042 + i * 0.015, 0.012, 0.14, 38.0, -80.8);
                foreach (var a in anoms.Where(x => x.Severity == "Critical"))
                {
                    controller.Context.Alarms.Raise(4001, $"FDC.{a.ParameterName}", $"{a.ParameterName}={a.ObservedValue} (Z={a.ZScore:F1})");
                }
            }
            controller.AuditStore.Append("FdcInject", "BearingVibrationDrift", "Injected BondHead bearing wear / high-frequency vibration drift.");
            break;

        case "clear_faults":
            controller.Analytics.InjectServoTorqueOverload = false;
            controller.Analytics.InjectBearingVibrationDrift = false;
            controller.Context.Alarms.AcknowledgeOne(4001);
            for (var i = 0; i < 4; i++)
            {
                controller.Analytics.RecordCompletedCycle(eqId, rcpId, 300 + i, 1815.0, 0.005 * (i % 2 == 0 ? 1 : -1), 0.002, 0.01, 38.0, -82.3);
            }
            controller.AuditStore.Append("FdcRecovered", eqId, "Cleared FDC degradation flags and restored nominal baseline.");
            break;

        default: // "normal_batch"
            var rng = new Random();
            for (var i = 0; i < 6; i++)
            {
                var dx = (rng.NextDouble() - 0.5) * 0.036;
                var vac = -82.2 + (rng.NextDouble() - 0.5) * 2.4;
                controller.Analytics.RecordCompletedCycle(eqId, rcpId, 400 + i, 1810.0 + rng.Next(-25, 25), dx, 0.003, 0.02, 38.0, vac);
            }
            break;
    }

    return Results.Json(new { accepted = true, health = controller.Analytics.GetHealthSnapshot() }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/analytics/spc/export.csv", () =>
{
    var eqId = controller.Context.Project.Equipment.Id;
    var csv = controller.Analytics.Historian.ExportSpcSamplesCsv(eqId, 500);
    return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"spc_historian_{eqId}.csv");
});

app.MapGet("/api/trace/oscilloscope", (int? samples) =>
{
    return Results.Json(new
    {
        frozen = controller.TraceBuffer.IsFrozen,
        samples = controller.TraceBuffer.GetSamples(samples ?? 240),
        stepTimings = controller.GetAllStepTimings()
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/trace/freeze", (TraceFreezeDto dto) =>
{
    if (dto.Clear) controller.TraceBuffer.Clear();
    controller.TraceBuffer.SetFrozen(dto.Frozen);
    return Results.Json(new { accepted = true, frozen = controller.TraceBuffer.IsFrozen }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/trace/export.csv", () =>
{
    var csv = controller.TraceBuffer.ExportCsv();
    return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", "motion_oscilloscope_100hz.csv");
});

app.MapPost("/api/scenarios/run", (HttpRequest req) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "RunFatSuite") is { } denied) return denied;
    var currentProj = controller.Context.Project;
    var codegen = ProjectValidatorAndCodegen.ValidateAndGenerate(currentProj);
    var fatReport = ScenarioQualificationRunner.RunFullSuite(currentProj, codegen.IsValid, codegen.GeneratedFiles.Count);
    latestFatReport = fatReport;
    controller.AuditStore.Append(
        "FATQualification",
        currentProj.Equipment.Id,
        $"FAT Automated Suite: {(fatReport.AllPassed ? "ALL PASS" : "FAIL")} ({fatReport.Results.Count(r => r.Passed)}/{fatReport.Results.Count}) in {fatReport.TotalDurationMs:F1}ms");
    controller.LogEvent("FAT", $"Automated FAT Qualification completed: {(fatReport.AllPassed ? "PASS" : "FAIL")} ({fatReport.TotalDurationMs:F1}ms)");
    return Results.Json(fatReport, EquipmentProject.JsonOptions);
});

app.MapGet("/api/scenarios/report.md", () =>
{
    if (latestFatReport is null)
    {
        var currentProj = controller.Context.Project;
        var codegen = ProjectValidatorAndCodegen.ValidateAndGenerate(currentProj);
        latestFatReport = ScenarioQualificationRunner.RunFullSuite(currentProj, codegen.IsValid, codegen.GeneratedFiles.Count);
    }
    var md = latestFatReport.ToMarkdownCertificate();
    var fileName = $"FAT_Certificate_{latestFatReport.EquipmentId}.md";
    return Results.File(Encoding.UTF8.GetBytes(md), "text/markdown; charset=utf-8", fileName);
});

app.MapPost("/api/codegen/preview", () =>
{
    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(controller.Context.Project);
    return Results.Json(report, EquipmentProject.JsonOptions);
});

app.MapPost("/api/script/compile", (HttpRequest req, ScriptCompileRequestDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "CompileScript") is { } denied) return denied;
    var report = controller.ScriptCompiler.VerifyOnly(dto.ScriptCode ?? "");
    return Results.Json(report, EquipmentProject.JsonOptions);
});

app.MapPost("/api/drivers/secsgem", (HttpRequest req, SecsGemTriggerDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "ConfigureSecsGem") is { } denied) return denied;
    var ok = controller.Drivers.TriggerManualGemMessage(
        dto.MessageKind,
        controller.Context.Recipes.ActiveRecipe.Id,
        controller.PackMl.CurrentState.ToString(),
        controller.ProductionCount,
        controller.Context.Recipes.AllRecipes);
    return Results.Json(new { accepted = ok, message = ok ? $"SECS/GEM {dto.MessageKind} transmitted." : "SECS/GEM driver unavailable." });
});

app.MapPost("/api/drivers/secsgem/control-state", (HttpRequest req, GemControlStateDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "SetGemControlState") is { } denied) return denied;
    if (!Enum.TryParse<GemControlState>(dto.State, ignoreCase: true, out var parsed))
    {
        return Results.BadRequest(new { accepted = false, message = $"Unknown GEM ControlState '{dto.State}'." });
    }
    var ok = controller.SetGemControlState(parsed);
    return Results.Json(new
    {
        accepted = ok,
        gemControlState = controller.Drivers.GetGemControlState().ToString(),
        message = ok ? $"GEM Control State 전환: {parsed}" : "SECS/GEM driver unavailable."
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/drivers/secsgem/rcmd", (HttpRequest req, GemHostRcmdDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "HostRcmd") is { } denied) return denied;
    var res = controller.ExecuteHostRemoteCommand(dto.Rcmd, dto.Parameters);
    return Results.Json(res, EquipmentProject.JsonOptions);
});

app.MapPost("/api/drivers/secsgem/s7-download", (HttpRequest req, GemRecipeDownloadDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "HostRecipeDownloadS7F3") is { } denied) return denied;
    var prms = dto.Parameters ?? new Dictionary<string, double>
    {
        ["TargetLotQuantity"] = 8,
        ["BondDwellMs"] = 110,
        ["VisionToleranceMm"] = 0.12
    };
    var res = controller.DownloadHostRecipeS7F3(dto.Ppid, dto.Name, prms, dto.SelectImmediately);
    return Results.Json(res, EquipmentProject.JsonOptions);
});

app.MapGet("/api/drivers/industrial", () => Results.Json(new
{
    ccLinkStations = controller.Drivers.GetCCLinkStations(),
    deviceNetNodes = controller.Drivers.GetDeviceNetNodes(),
    profinetSlots = controller.Drivers.GetProfinetSlots(),
    focasCnc = controller.Drivers.GetFanucFocasTelemetry()
}, EquipmentProject.JsonOptions));

app.MapGet("/api/production/wafermap", () =>
    Results.Json(controller.WaferMap.GetSnapshot(), EquipmentProject.JsonOptions));

app.MapPost("/api/production/wafermap/toggle-skip", (HttpRequest req, WaferDieSkipDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "WaferDieSkip") is { } denied) return denied;
    var ok = controller.WaferMap.ToggleDieSkip(dto.Row, dto.Col);
    if (ok)
    {
        controller.AuditStore.Append("WaferDieSkip", $"({dto.Row},{dto.Col})", $"Toggled die skip mask at Row={dto.Row}, Col={dto.Col}.", ResolveActor(req));
    }
    return Results.Json(new { accepted = ok, waferMap = controller.WaferMap.GetSnapshot() }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/production/wafermap/reset", (HttpRequest req) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "ResetWaferMap") is { } denied) return denied;
    var eq = controller.Context.Project.Equipment;
    controller.WaferMap.ResetMap(eq.Id, eq.Domain);
    controller.AuditStore.Append("WaferMapReset", eq.Id, "Initialized new SEMI E142 substrate map.", ResolveActor(req));
    return Results.Json(new { accepted = true, waferMap = controller.WaferMap.GetSnapshot() }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/production/wafermap/export.xml", () =>
{
    var eqId = controller.Context.Project.Equipment.Id;
    var rcpId = controller.Context.Recipes.ActiveRecipe.Id;
    var xml = controller.WaferMap.ExportSemiE142Xml(eqId, rcpId);
    var snap = controller.WaferMap.GetSnapshot();
    return Results.File(Encoding.UTF8.GetBytes(xml), "application/xml; charset=utf-8", $"SEMI_E142_{snap.SubstrateId}_{eqId}.xml");
});

app.MapGet("/api/production/oee", () =>
    Results.Json(controller.OeeTracker.GetSnapshot(controller.Context.Alarms.ActiveAlarms), EquipmentProject.JsonOptions));

app.MapPost("/api/production/oee/reset", (HttpRequest req) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "ResetOee") is { } denied) return denied;
    var zero = controller.RealPlantMode || Environment.GetEnvironmentVariable("FB_SEED_DEMO_DATA") != "1";
    controller.OeeTracker.ResetShiftCounters(zeroBaseline: zero);
    controller.AuditStore.Append("OeeShiftReset", controller.Context.Project.Equipment.Id, "Reset SEMI E10 shift OEE/MTBF/MTTR counters.", ResolveActor(req));
    return Results.Json(new { accepted = true, oee = controller.OeeTracker.GetSnapshot(controller.Context.Alarms.ActiveAlarms) }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/diagnostics/commissioning", () => Results.Json(new
{
    ioForces = controller.Commissioning.GetActiveForces(),
    actuatorTimings = controller.Commissioning.GetActuatorResponseStats(),
    ladderRungs = controller.GetLadderRungs()
}, EquipmentProject.JsonOptions));

app.MapPost("/api/diagnostics/io-force", (HttpRequest req, IoForceRequestDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "IoForceOverride") is { } denied) return denied;
    if (dto.ForcedValue is not null && CheckManualAllowed("IoForceOverride") is { } busy) return busy;
    var res = controller.Commissioning.SetForce(controller.Context, dto.IoId, dto.ForcedValue, realPlantMode: controller.RealPlantMode);
    if (res.Accepted)
    {
        controller.AuditStore.Append("IoForce", dto.IoId, res.Message, ResolveActor(req));
        controller.LogEvent("Commissioning", res.Message);
    }
    return Results.Json(new
    {
        accepted = res.Accepted,
        message = res.Message,
        ioForces = controller.Commissioning.GetActiveForces()
    }, EquipmentProject.JsonOptions, statusCode: res.Accepted ? 200 : 409);
});

app.MapPost("/api/diagnostics/io-force/clear", (HttpRequest req) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "IoForceClearAll") is { } denied) return denied;
    var cleared = controller.Commissioning.ClearAllForces(controller.Context);
    controller.AuditStore.Append("IoForceClearAll", controller.Context.Project.Equipment.Id, $"Cleared {cleared} active I/O force overrides.", ResolveActor(req));
    controller.LogEvent("Commissioning", $"Cleared all ({cleared}) I/O force overrides.");
    return Results.Json(new { accepted = true, clearedCount = cleared, ioForces = controller.Commissioning.GetActiveForces() }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/logistics/dashboard", () => Results.Json(new
{
    e84 = controller.E84Port.GetSnapshot(),
    fleet = controller.GetFleetDashboardSnapshot()
}, EquipmentProject.JsonOptions));

app.MapPost("/api/logistics/e84/handoff", (HttpRequest req, E84HandoffRequestDto dto) =>
{
    if (controller.RealPlantMode)
    {
        return Results.Json(new { accepted = false, message = "실장비 모드에서는 가상 E84 반송 시뮬레이션을 실행할 수 없습니다." }, EquipmentProject.JsonOptions, statusCode: 409);
    }
    if (!Enum.TryParse<E84TransferDirection>(dto.Direction, ignoreCase: true, out var dir) || dir == E84TransferDirection.None)
    {
        return Results.BadRequest(new { accepted = false, message = $"Invalid E84 direction '{dto.Direction}'." });
    }
    var (accepted, msg) = controller.E84Port.StartAutomatedHandoff(dir, dto.CarrierId);
    if (accepted)
    {
        controller.AuditStore.Append("E84Handoff", dir.ToString(), msg, ResolveActor(req));
        controller.LogEvent("E84", msg);
    }
    return Results.Json(new
    {
        accepted,
        message = msg,
        e84 = controller.E84Port.GetSnapshot()
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/logistics/e84/signal", (HttpRequest req, E84ManualSignalDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "E84Signal") is { } denied) return denied;
    var (accepted, msg) = controller.E84Port.SetManualSignal(dto.SignalName, dto.Value);
    return Results.Json(new
    {
        accepted,
        message = msg,
        e84 = controller.E84Port.GetSnapshot()
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/logistics/e84/config", (HttpRequest req, E84ConfigDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "E84Config") is { } denied) return denied;
    string msg = "E84 설정 업데이트 완료.";
    bool accepted = true;

    if (dto.LightCurtainTripped.HasValue)
    {
        (accepted, msg) = controller.E84Port.SetLightCurtain(dto.LightCurtainTripped.Value);
        controller.AuditStore.Append("E84SafetyCurtain", dto.LightCurtainTripped.Value.ToString(), msg);
    }
    if (dto.InjectTpTimeout.HasValue)
    {
        controller.E84Port.InjectTpTimeout = dto.InjectTpTimeout.Value;
        msg = dto.InjectTpTimeout.Value
            ? "E84 TP 타임아웃 결함 주입 활성화 (다음 반송 시 TP1 만료 알람 #5001 발생)"
            : "E84 TP 타임아웃 결함 주입 해제";
        controller.AuditStore.Append("E84TpFaultSim", dto.InjectTpTimeout.Value.ToString(), msg);
    }
    if (dto.AutoStartLotOnLoad.HasValue)
    {
        controller.E84Port.AutoStartLotOnLoad = dto.AutoStartLotOnLoad.Value;
        msg = $"캐리어 반입 완료 시 자동 Lot 기동(Auto-Lot Start): {(dto.AutoStartLotOnLoad.Value ? "ON" : "OFF")}";
    }
    if (dto.ResetError == true)
    {
        (accepted, msg) = controller.E84Port.ResetError(controller.Context.Bus.IsEStopLatched);
        if (accepted)
        {
            controller.Context.Alarms.AcknowledgeOne(5001);
            controller.Context.Alarms.AcknowledgeOne(5002);
        }
        controller.AuditStore.Append("E84Reset", "LP1", msg);
    }

    controller.LogEvent("E84", msg);
    return Results.Json(new
    {
        accepted,
        message = msg,
        e84 = controller.E84Port.GetSnapshot()
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/logistics/fleet/command", (HttpRequest req, FleetCommandDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "FleetCommand") is { } denied) return denied;
    var (accepted, msg) = controller.DispatchFleetCommand(dto.Command, dto.TargetCellId, dto.RecipeId);
    return Results.Json(new
    {
        accepted,
        message = msg,
        fleet = controller.GetFleetDashboardSnapshot()
    }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/traceability/dashboard", (string? query) =>
{
    var eqId = controller.Context.Project.Equipment.Id;
    return Results.Json(new
    {
        rfid = controller.Genealogy.GetTagSnapshot(),
        genealogyRows = controller.Analytics.Historian.QueryUnitGenealogy(eqId, query, 50),
        r2r = controller.R2RController.GetSnapshot(),
        blackboxIncidents = controller.Blackbox.GetIncidentSummaries(),
        blackboxRollingFrames = controller.Blackbox.RollingFrameCount
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/traceability/rfid/scan", (HttpRequest req, RfidScanRequestDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "RfidScan") is { } denied) return denied;
    var (tag, hostRes) = controller.ScanCarrierRfidAndVerify(dto.CarrierId, dto.InjectCrossSlot, dto.AutoHostProceed);
    var ok = hostRes?.Accepted ?? !tag.HasCrossSlotFault;
    return Results.Json(new
    {
        accepted = ok,
        message = hostRes?.Message ?? tag.LastHostAction,
        rfid = tag,
        hostResult = hostRes
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/traceability/s3f17", (HttpRequest req, HostCarrierActionDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "S3F17") is { } denied) return denied;
    var res = controller.ExecuteHostCarrierActionS3F17(dto.CarrierAction, dto.CarrierId, dto.SlotMap);
    return Results.Json(new
    {
        accepted = res.Accepted,
        caackCode = res.CaackCode,
        message = res.Message,
        rfid = controller.Genealogy.GetTagSnapshot()
    }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/traceability/genealogy/export.csv", () =>
{
    var eqId = controller.Context.Project.Equipment.Id;
    var csv = controller.Analytics.Historian.ExportUnitGenealogyCsv(eqId, 500);
    return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"unit_genealogy_edhr_{eqId}.csv");
});

app.MapPost("/api/traceability/r2r/config", (HttpRequest req, R2RConfigDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "R2rConfig") is { } denied) return denied;
    var r2r = controller.R2RController;
    if (dto.Enabled.HasValue) r2r.Enabled = dto.Enabled.Value;
    if (dto.InjectThermalDrift.HasValue) r2r.InjectThermalDrift = dto.InjectThermalDrift.Value;
    if (dto.LambdaGain.HasValue) r2r.LambdaGain = Math.Clamp(dto.LambdaGain.Value, 0.05, 0.95);
    if (dto.GuardbandLimitUm.HasValue) r2r.GuardbandLimitUm = Math.Clamp(dto.GuardbandLimitUm.Value, 40.0, 500.0);

    var msg = "R2R APC 제어기 설정이 반영되었습니다.";
    if (dto.ResetOffsets == true)
    {
        r2r.ResetOffsets();
        controller.Context.Alarms.AcknowledgeOne(6002);
        msg = "R2R 보정 오프셋 및 열변위 누적량이 0.0 um으로 초기화되었습니다.";
    }
    else if (dto.SimulateDriftCycles is > 0)
    {
        var count = Math.Clamp(dto.SimulateDriftCycles.Value, 1, 20);
        var rng = new Random();
        var eqId = controller.Context.Project.Equipment.Id;
        var rcpId = controller.Context.Recipes.ActiveRecipe.Id;
        for (var i = 0; i < count; i++)
        {
            var noiseX = (rng.NextDouble() - 0.5) * 0.008;
            var noiseY = (rng.NextDouble() - 0.5) * 0.006;
            var step = r2r.EvaluateAndStepCycle(noiseX, noiseY, 0.01);
            if (step.ExceededGuardband)
            {
                controller.Context.Alarms.Raise(6002, "APC.R2R", step.ClampDetail);
            }
            var genRec = controller.Genealogy.CreateUnitRecord(
                eqId, rcpId, 3, (i % 8) + 1, noiseX, noiseY, step.AppliedOffsetXUm, step.AppliedOffsetYUm, step.ResidualRadialUm, 1805.0, -82.1, 34.8, step.ResidualRadialUm <= 150.0);
            controller.Analytics.Historian.InsertUnitGenealogy(genRec);
        }
        msg = $"열변위/R2R 시뮬레이션 {count}사이클 실행 완료 (APC={(r2r.Enabled ? "ON" : "OFF")}, Drift={(r2r.InjectThermalDrift ? "ON" : "OFF")}).";
    }

    controller.LogEvent("R2R_APC", msg);
    return Results.Json(new
    {
        accepted = true,
        message = msg,
        r2r = r2r.GetSnapshot()
    }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/traceability/blackbox/capsule", (string? incidentId) =>
{
    var cap = controller.Blackbox.GetIncidentCapsule(incidentId);
    return Results.Json(new
    {
        found = cap is not null,
        capsule = cap,
        incidents = controller.Blackbox.GetIncidentSummaries()
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/traceability/blackbox/freeze", (HttpRequest req, BlackboxFreezeDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "BlackboxFreeze") is { } denied) return denied;
    var id = controller.ManualFreezeBlackbox(dto.Reason);
    var cap = controller.Blackbox.GetIncidentCapsule(id);
    return Results.Json(new
    {
        accepted = true,
        incidentId = id,
        message = $"블랙박스 포렌식 스냅샷 '{id}' 동결 완료 ({cap?.Summary.FrameCount ?? 0} 프레임).",
        capsule = cap,
        incidents = controller.Blackbox.GetIncidentSummaries()
    }, EquipmentProject.JsonOptions);
});

app.MapGet("/api/status", () => Results.Json(BuildTelemetrySnapshot(forceFreshHeavy: true), EquipmentProject.JsonOptions));

app.MapPost("/api/command/packml", (HttpRequest req, PackMlCommandDto dto) =>
{
    if (!Enum.TryParse<PackMlCommand>(dto.Command, ignoreCase: true, out var cmd))
    {
        return Results.BadRequest(new { accepted = false, message = $"Unknown PackML command: {dto.Command}" });
    }
    var res = controller.SendPackMlCommand(cmd);
    controller.AuditStore.Append("PackMlCommand", cmd.ToString(), res.Message, ResolveActor(req));
    return Results.Json(res, EquipmentProject.JsonOptions);
});

app.MapPost("/api/command/manual", (HttpRequest req, ManualCommandDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "ManualDeviceJog") is { } denied) return denied;
    if (CheckManualAllowed("ManualDeviceJog") is { } busy) return busy;
    var ctx = controller.Context;
    var res = dto.Kind switch
    {
        "AxisMoveNamed" => ctx.Axes.TryGetValue(dto.Target, out var ax)
            ? ax.MoveNamed(dto.Argument)
            : FactoryBuilder.Core.Devices.CommandResult.Rejected($"Axis '{dto.Target}' not found."),
        "AxisMoveAbs" => ctx.Axes.TryGetValue(dto.Target, out var axAbs) && double.TryParse(dto.Argument, out var pos)
            ? axAbs.MoveAbsolute(pos, axAbs.Spec.MaxVelocity * 0.5)
            : FactoryBuilder.Core.Devices.CommandResult.Rejected("Invalid axis or target position."),
        "Cylinder" => ctx.Cylinders.TryGetValue(dto.Target, out var cyl)
            ? (dto.Argument.Equals("Fwd", StringComparison.OrdinalIgnoreCase) ? cyl.ActuateFwd() : cyl.ActuateBwd())
            : FactoryBuilder.Core.Devices.CommandResult.Rejected($"Cylinder '{dto.Target}' not found."),
        "Vacuum" => ctx.Vacuums.TryGetValue(dto.Target, out var vac)
            ? (dto.Argument.Equals("Suction", StringComparison.OrdinalIgnoreCase) ? vac.SuctionOn() : vac.ReleaseWithBlow())
            : FactoryBuilder.Core.Devices.CommandResult.Rejected($"Vacuum '{dto.Target}' not found."),
        "AnalogOut" => double.TryParse(dto.Argument, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var aoVal)
            ? (ctx.WriteAnalogOutput(dto.Target, aoVal)
                ? FactoryBuilder.Core.Devices.CommandResult.Ok($"AO {dto.Target} = {aoVal:F2}")
                : FactoryBuilder.Core.Devices.CommandResult.Rejected($"아날로그 출력 '{dto.Target}' 쓰기 거부 (미정의 또는 비상정지 상태)."))
            : FactoryBuilder.Core.Devices.CommandResult.Rejected("올바른 아날로그 출력 숫자를 입력하세요."),
        _ => FactoryBuilder.Core.Devices.CommandResult.Rejected($"Unsupported manual command kind: {dto.Kind}")
    };
    var summary = $"{dto.Kind} {dto.Target}({dto.Argument}) -> {(res.Accepted ? "OK" : res.Message)}";
    controller.AuditStore.Append("ManualCommand", $"{dto.Kind}:{dto.Target}", summary, ResolveActor(req));
    controller.LogEvent("Manual", summary);
    return Results.Json(res, EquipmentProject.JsonOptions);
});

app.MapPost("/api/command/signal", (HttpRequest req, SignalToggleDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "ForceHandshakeSignal") is { } denied) return denied;
    var ok = controller.Context.WriteSignal(dto.SignalId, dto.Value);
    if (ok)
    {
        controller.AuditStore.Append("HandshakeSignal", dto.SignalId, $"Set to {dto.Value}", ResolveActor(req));
        controller.LogEvent("Signal", $"Handshake signal '{dto.SignalId}' manually set to {dto.Value}");
    }
    return Results.Json(new { accepted = ok, message = ok ? $"{dto.SignalId} = {dto.Value}" : "Signal not found." });
});

app.MapPost("/api/command/recipe", (HttpRequest req, RecipeSelectDto dto) =>
{
    if (!controller.CanSwitchRecipe(out var busyReason))
    {
        controller.AuditStore.Append("RecipeSwitchBlocked", dto.RecipeId, busyReason, ResolveActor(req));
        return Results.Json(new { accepted = false, message = busyReason }, EquipmentProject.JsonOptions, statusCode: 409);
    }
    var ok = controller.Context.Recipes.SelectRecipe(dto.RecipeId);
    if (ok)
    {
        controller.AuditStore.Append("RecipeSelected", dto.RecipeId, $"Switched active process recipe to '{dto.RecipeId}'.", ResolveActor(req));
        controller.LogEvent("Recipe", $"Switched active recipe to '{dto.RecipeId}'.");
    }
    return Results.Json(new { accepted = ok, message = ok ? $"Active recipe: {dto.RecipeId}" : "Recipe not found." });
});

app.MapPost("/api/debug/mode", (HttpRequest req, DebugModeDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "DebugMode") is { } denied) return denied;
    controller.SetSingleStepMode(dto.SingleStep);
    return Results.Json(new { accepted = true, singleStepMode = controller.SingleStepMode });
});

app.MapPost("/api/debug/step", (HttpRequest req, DebugStepDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "DebugStep") is { } denied) return denied;
    controller.StepNext(dto.UnitId);
    return Results.Json(new { accepted = true });
});

app.MapPost("/api/debug/breakpoint", (HttpRequest req, BreakpointDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "DebugBreakpoint") is { } denied) return denied;
    var added = controller.ToggleBreakpoint(dto.UnitId, dto.StateId);
    return Results.Json(new { accepted = true, breakpointActive = added });
});

app.MapGet("/api/audit/export.csv", () =>
{
    var csv = controller.AuditStore.ExportCsv();
    return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", "equipment_audit_history.csv");
});

app.MapPost("/api/sim/fault", (HttpRequest req, FaultToggleDto dto) =>
{
    if (controller.RealPlantMode)
    {
        return Results.Json(new { accepted = false, message = "실장비 모드에서는 가상 고장을 주입할 수 없습니다 (가상 설비가 꺼져 있습니다). 고장 시험은 가상 모드나 출하 전 자동 점검(FAT)에서 하세요." }, EquipmentProject.JsonOptions, statusCode: 409);
    }
    if (CheckRoleGuard(req, UserRole.Engineer, "FaultInjection") is { } denied) return denied;
    var f = controller.Simulator.Faults;
    switch (dto.FaultName)
    {
        case "emoPressed": f.EmoPressed = dto.Enabled; break;
        case "safetyDoorOpen": f.SafetyDoorOpen = dto.Enabled; break;
        case "stageClampSensorStuck": f.StageClampSensorStuck = dto.Enabled; break;
        case "nozzleVacuumLeak": f.NozzleVacuumLeak = dto.Enabled; break;
        case "forceVisionAlignNg": f.ForceVisionAlignNg = dto.Enabled; break;
        default: return Results.BadRequest(new { accepted = false, message = $"Unknown fault: {dto.FaultName}" });
    }
    controller.LogEvent("FaultSim", $"Fault '{dto.FaultName}' set to {dto.Enabled}");
    return Results.Json(new { accepted = true, faults = f });
});

app.Map("/ws/telemetry", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }

    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
    while (ws.State == WebSocketState.Open && await timer.WaitForNextTickAsync(context.RequestAborted))
    {
        var bytes = GetSharedWebSocketTelemetryBytes();
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, context.RequestAborted);
    }
});

app.MapGet("/api/rt-motion/dashboard", (double? startPos, double? targetPos, double? maxVel, double? maxAccel, double? maxJerk) =>
{
    var s0 = startPos ?? 0.0;
    var s1 = targetPos ?? 360.0;
    var v = maxVel ?? 1000.0;
    var a = maxAccel ?? 6000.0;
    var j = maxJerk ?? 60000.0;
    var scurve = SevenSegmentSCurvePlanner.GenerateProfile(s0, s1, v, a, j, 140);
    var rt = controller.RtMonitor.GetSnapshot(controller.Context.Project.Equipment.SequenceScanCycleMs);
    return Results.Json(new
    {
        rtKernel = rt,
        scurve,
        ubuntuDeploy = new
        {
            systemdServicePath = "deploy/ubuntu/factorybuilder.service",
            installerScriptPath = "deploy/ubuntu/install-ubuntu-server.sh",
            kioskScriptPath = "deploy/ubuntu/kiosk-hmi.sh",
            dockerfilePath = "Dockerfile",
            quickInstallCmd = "sudo bash deploy/ubuntu/install-ubuntu-server.sh --bind 0.0.0.0 --port 5180",
            dockerComposeCmd = "docker compose up -d --build"
        }
    }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/rt-motion/scurve", (HttpRequest req, SCurveComputeDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "RtScurve") is { } denied) return denied;
    var profile = SevenSegmentSCurvePlanner.GenerateProfile(
        dto.StartPos,
        dto.TargetPos,
        dto.MaxVelocity,
        dto.MaxAcceleration,
        dto.MaxJerk,
        140);
    return Results.Json(profile, EquipmentProject.JsonOptions);
});

app.MapPost("/api/rt-motion/watchdog", (HttpRequest req, RtWatchdogConfigDto dto) =>
{
    if (CheckRoleGuard(req, UserRole.Engineer, "RtWatchdog") is { } denied) return denied;
    if (dto.GuardbandLimitUs.HasValue)
    {
        controller.RtMonitor.GuardbandLimitUs = Math.Clamp(dto.GuardbandLimitUs.Value, 200.0, 20000.0);
    }
    if (dto.InjectJitterSpike.HasValue)
    {
        controller.RtMonitor.InjectJitterSpike = dto.InjectJitterSpike.Value;
        if (dto.InjectJitterSpike.Value)
        {
            var (_, exceeded, detail) = controller.RtMonitor.StepScanAndKickWatchdog(controller.Context.Project.Equipment.FastScanCycleMs);
            if (exceeded && detail is not null)
            {
                controller.Context.Alarms.Raise(7001, "HAL.RTWatchdog", detail);
            }
        }
    }
    if (dto.ResetStats == true)
    {
        controller.RtMonitor.ResetStats();
    }
    var snap = controller.RtMonitor.GetSnapshot(controller.Context.Project.Equipment.SequenceScanCycleMs);
    return Results.Json(new
    {
        accepted = true,
        message = snap.InjectJitterSpike
            ? $"실시간 스캔 지터 스파이크 주입됨 ({snap.LastJitterUs:F1} µs > {snap.GuardbandLimitUs:F0} µs, #7001 발생)"
            : "L1 실시간 커널 지터·워치독 모니터 설정 갱신 완료",
        rtKernel = snap
    }, EquipmentProject.JsonOptions);
});

app.Run(bindCfg.KestrelListenUrl);

await loopCts.CancelAsync();
try
{
    await runtimeLoop;
}
catch (OperationCanceledException)
{
    // 정상 종료: 취소된 PeriodicTimer가 던지는 예외. 잡지 않으면 종료 시 프로세스가 비정상 중단(abort)된다.
}

static string? FindRepoRoot(string startDir)
{
    var dir = new DirectoryInfo(startDir);
    while (dir is not null)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "templates")) &&
            Directory.Exists(Path.Combine(dir.FullName, "schemas")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    return null;
}

public sealed record PackMlCommandDto(string Command);
public sealed record ManualCommandDto(string Kind, string Target, string Argument);
public sealed record SignalToggleDto(string SignalId, bool Value);
public sealed record RecipeSelectDto(string RecipeId);
public sealed record DebugModeDto(bool SingleStep);
public sealed record DebugStepDto(string? UnitId);
public sealed record BreakpointDto(string UnitId, string StateId);
public sealed record FaultToggleDto(string FaultName, bool Enabled);
public sealed record ScriptCompileRequestDto(string ScriptCode);
public sealed record SecsGemTriggerDto(string MessageKind);
public sealed record TemplateLoadDto(string TemplateId);
public sealed record AuthLoginDto(string Role, string? Pin);
public sealed record SnapshotCreateDto(string? Label);
public sealed record SnapshotDiffDto(string SnapshotId, EquipmentProject? CandidateProject);
public sealed record SnapshotRestoreDto(string SnapshotId);
public sealed record TraceFreezeDto(bool Frozen, bool Clear = false);
public sealed record VisionTriggerDto(
    string? TriggerSource,
    double? ShiftPxU,
    double? ShiftPxV,
    double? AngleDeg,
    bool InjectDefect = false,
    bool OccludeFiducial = false,
    bool ArchiveAlways = false);
public sealed record VisionCalibrateDto(List<CalibrationPointPair> Points);
public sealed record FdcSimulateDto(string Mode);
public sealed record GemControlStateDto(string State);
public sealed record GemHostRcmdDto(string Rcmd, Dictionary<string, string>? Parameters);
public sealed record GemRecipeDownloadDto(string Ppid, string? Name, Dictionary<string, double>? Parameters, bool SelectImmediately = true);
public sealed record WaferDieSkipDto(int Row, int Col);
public sealed record IoForceRequestDto(string IoId, bool? ForcedValue);
public sealed record E84HandoffRequestDto(string Direction, string? CarrierId = null);
public sealed record E84ManualSignalDto(string SignalName, bool Value);
public sealed record E84ConfigDto(bool? LightCurtainTripped = null, bool? InjectTpTimeout = null, bool? AutoStartLotOnLoad = null, bool? ResetError = null);
public sealed record FleetCommandDto(string Command, string? TargetCellId = null, string? RecipeId = null);
public sealed record RfidScanRequestDto(string? CarrierId = null, bool InjectCrossSlot = false, bool AutoHostProceed = true);
public sealed record HostCarrierActionDto(string CarrierAction, string? CarrierId = null, List<int>? SlotMap = null);
public sealed record R2RConfigDto(
    bool? Enabled = null,
    bool? InjectThermalDrift = null,
    double? LambdaGain = null,
    double? GuardbandLimitUm = null,
    bool? ResetOffsets = null,
    int? SimulateDriftCycles = null);
public sealed record BlackboxFreezeDto(string? Reason = null);
public sealed record SCurveComputeDto(
    double StartPos = 0.0,
    double TargetPos = 360.0,
    double MaxVelocity = 1000.0,
    double MaxAcceleration = 6000.0,
    double MaxJerk = 60000.0);
public sealed record RtWatchdogConfigDto(
    bool? InjectJitterSpike = null,
    double? GuardbandLimitUs = null,
    bool? ResetStats = null);
public sealed record ProjectOpenDto(string ProjectKey);
public sealed record ProjectCreateDto(
    string? Slug = null,
    string? EquipmentId = null,
    string? Name = null,
    string? Domain = null,
    string? StarterMode = "clean",
    int? FastScanCycleMs = 2,
    int? SequenceScanCycleMs = 10,
    bool Overwrite = false);
public sealed record ProjectSaveAsDto(
    string? Slug = null,
    string? EquipmentId = null,
    string? Name = null,
    string? Domain = null,
    bool Overwrite = false,
    EquipmentProject? Project = null);
public sealed record ProjectImportDto(
    string? Slug = null,
    bool Overwrite = false,
    EquipmentProject? Project = null);
