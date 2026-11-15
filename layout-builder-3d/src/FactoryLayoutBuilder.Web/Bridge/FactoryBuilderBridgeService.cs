using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FactoryLayoutBuilder.Core.Models;
using FactoryLayoutBuilder.Core.Presets;
using FactoryLayoutBuilder.Core.Simulation;
using FactoryLayoutBuilder.Core.Sync;

namespace FactoryLayoutBuilder.Web.Bridge;

public sealed class BridgeRuntimeSettings
{
    public string FactoryBuilderBaseUrl { get; set; } = "http://127.0.0.1:5180";
    public bool AutoAdaptOnProjectChange { get; set; } = true;
    public bool ClosedLoopSensorFeedback { get; set; } = false;
    public bool AutoAbortOnCollision { get; set; } = true;
}

public sealed record ControllerSymbolCatalog(
    string EquipmentId,
    string EquipmentName,
    string Domain,
    IReadOnlyList<AxisCatalogItem> Axes,
    IReadOnlyList<string> Cylinders,
    IReadOnlyList<string> Vacuums,
    IReadOnlyList<string> DigitalInputs,
    IReadOnlyList<string> DigitalOutputs,
    IReadOnlyList<string> HandshakeSignals,
    IReadOnlyList<string> Interlocks);

public sealed record AxisCatalogItem(
    string Id,
    string Name,
    string Unit,
    double SoftLimitNeg,
    double SoftLimitPos,
    IReadOnlyList<TeachingCatalogPoint> Positions);

public sealed record TeachingCatalogPoint(string Id, double Target, string Description);

public sealed class FactoryBuilderBridgeService : IDisposable
{
    private readonly string _layoutsDir;
    private readonly HttpClient _http;
    private readonly KinematicVerificationEngine _engine;
    private readonly object _stateLock = new();

    private BridgeRuntimeSettings _settings = new();
    private ExternalControllerTelemetry _latestTelemetry = new();
    private LayoutVerificationFrame _latestFrame;
    private ControllerSymbolCatalog _catalog = new("Disconnected", "미연결", "Semiconductor", [], [], [], [], [], [], []);
    private string? _cachedProjectJson;
    private string _lastSeenProjectKey = "";
    private string? _authToken;
    private bool _userEditedDirtyLayout;

    private readonly Dictionary<string, bool> _lastSentSensorOutputs = new(StringComparer.OrdinalIgnoreCase);
    private bool _abortSentForCurrentCollision;

    private CancellationTokenSource? _cts;
    private Task? _wsTask;
    private Thread? _simLoopThread;

    private readonly Func<string?>? _serviceTokenProvider;
    private bool _warnedNoPin;

    public FactoryBuilderBridgeService(string layoutsDir, string factoryBuilderBaseUrl = "http://127.0.0.1:5180", Func<string?>? serviceTokenProvider = null)
    {
        _layoutsDir = layoutsDir;
        Directory.CreateDirectory(_layoutsDir);
        _serviceTokenProvider = serviceTokenProvider;
        _settings.FactoryBuilderBaseUrl = factoryBuilderBaseUrl.Trim().TrimEnd('/');

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var initial = EquipmentLayoutPresets.CreateSemiGantryBonder();
        _engine = new KinematicVerificationEngine(initial);
        _latestFrame = _engine.Step(null);
    }

    public KinematicVerificationEngine Engine => _engine;

    public BridgeRuntimeSettings GetSettings()
    {
        lock (_stateLock)
        {
            return new BridgeRuntimeSettings
            {
                FactoryBuilderBaseUrl = _settings.FactoryBuilderBaseUrl,
                AutoAdaptOnProjectChange = _settings.AutoAdaptOnProjectChange,
                ClosedLoopSensorFeedback = _settings.ClosedLoopSensorFeedback,
                AutoAbortOnCollision = _settings.AutoAbortOnCollision
            };
        }
    }

    public void UpdateSettings(BridgeRuntimeSettings next)
    {
        bool urlChanged;
        lock (_stateLock)
        {
            var cleanUrl = (next.FactoryBuilderBaseUrl ?? "http://127.0.0.1:5180").Trim().TrimEnd('/');
            urlChanged = !string.Equals(_settings.FactoryBuilderBaseUrl, cleanUrl, StringComparison.OrdinalIgnoreCase);
            _settings = new BridgeRuntimeSettings
            {
                FactoryBuilderBaseUrl = cleanUrl,
                AutoAdaptOnProjectChange = next.AutoAdaptOnProjectChange,
                ClosedLoopSensorFeedback = next.ClosedLoopSensorFeedback,
                AutoAbortOnCollision = next.AutoAbortOnCollision
            };
            if (!next.ClosedLoopSensorFeedback)
            {
                _lastSentSensorOutputs.Clear();
            }
        }

        if (urlChanged)
        {
            _authToken = null;
            _lastSeenProjectKey = "";
        }
    }

    public void SetLayoutFromUser(EquipmentLayoutDocument doc, bool markEdited = true)
    {
        lock (_stateLock)
        {
            _userEditedDirtyLayout = markEdited;
            _lastSentSensorOutputs.Clear();
        }
        _engine.SetLayout(doc, resetCounters: true);
    }

    public (ExternalControllerTelemetry Telemetry, LayoutVerificationFrame Frame, ControllerSymbolCatalog Catalog, BridgeRuntimeSettings Settings) GetLiveBundle()
    {
        lock (_stateLock)
        {
            return (_latestTelemetry, _latestFrame, _catalog, GetSettings());
        }
    }

    public void StartBackgroundLoops()
    {
        _cts = new CancellationTokenSource();
        _wsTask = Task.Run(() => RunTelemetryReceiverLoopAsync(_cts.Token));
        // 기구 검증 루프는 ThreadPool이 아닌 전용 저우선 스레드에서 돈다.
        // FactoryBuilder.Host에 통합되면 같은 프로세스의 10ms 제어 스캔(ThreadPool)과 경쟁하지 않게 하기 위함.
        var token = _cts.Token;
        _simLoopThread = new Thread(() => RunVerificationLoop(token))
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "LayoutBuilder.VerificationLoop"
        };
        _simLoopThread.Start();
    }

    private async Task RunTelemetryReceiverLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var baseUrl = GetSettings().FactoryBuilderBaseUrl;
            try
            {
                await EnsureAuthenticatedAsync(baseUrl, ct);
                var wsUrl = baseUrl.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
                                   .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
                            + "/ws/telemetry";

                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(wsUrl), ct);

                var buffer = new byte[64 * 1024];
                using var ms = new MemoryStream();

                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct);
                            break;
                        }
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (ms.Length > 0)
                    {
                        var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                        await ProcessIncomingTelemetryJsonAsync(baseUrl, json, ct);
                    }
                }
            }
            catch
            {
                // Fallback single HTTP status poll before retry
                try
                {
                    using var resp = await _http.GetAsync($"{baseUrl}/api/status", ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        var json = await resp.Content.ReadAsStringAsync(ct);
                        await ProcessIncomingTelemetryJsonAsync(baseUrl, json, ct);
                    }
                    else
                    {
                        MarkDisconnected();
                    }
                }
                catch
                {
                    MarkDisconnected();
                }

                try { await Task.Delay(900, ct); } catch { break; }
            }
        }
    }

    private void RunVerificationLoop(CancellationToken ct)
    {
        const double periodMs = 40.0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var nextMs = periodMs;
        while (!ct.IsCancellationRequested)
        {
            var waitMs = nextMs - sw.Elapsed.TotalMilliseconds;
            if (waitMs > 0) Thread.Sleep(TimeSpan.FromMilliseconds(waitMs));
            nextMs = Math.Max(nextMs + periodMs, sw.Elapsed.TotalMilliseconds); // 밀리면 따라잡지 않고 건너뜀
            if (ct.IsCancellationRequested) break;
            try
            {
                VerificationTick();
            }
            catch (Exception ex)
            {
                // 3D 검증 오류가 호스트(제어 프로세스)를 죽이지 않도록 루프 안에서 흡수
                Console.WriteLine($"[LayoutBuilder] 검증 루프 오류 (계속 진행): {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void VerificationTick()
    {
        {
            ExternalControllerTelemetry tel;
            BridgeRuntimeSettings cfg;
            lock (_stateLock)
            {
                tel = _latestTelemetry;
                cfg = _settings;
            }

            var frame = _engine.Step(tel);
            lock (_stateLock)
            {
                _latestFrame = frame;
            }

            if (tel.Connected)
            {
                // 1. Auto-Abort on 3D Mechanical Collision during Execute
                if (cfg.AutoAbortOnCollision && frame.Scorecard.CurrentlyColliding)
                {
                    if (!_abortSentForCurrentCollision &&
                        string.Equals(tel.PackMlState, "Execute", StringComparison.OrdinalIgnoreCase))
                    {
                        _abortSentForCurrentCollision = true;
                        _ = SendPackMlCommandAsync("Abort");
                    }
                }
                else if (!frame.Scorecard.CurrentlyColliding)
                {
                    _abortSentForCurrentCollision = false;
                }

                // 2. Closed-Loop Virtual 3D Sensor Feedback -> FactoryBuilder
                if (cfg.ClosedLoopSensorFeedback)
                {
                    foreach (var s in frame.Sensors)
                    {
                        if (string.IsNullOrWhiteSpace(s.FeedbackSymbol)) continue;
                        var key = $"{s.FeedbackKind}:{s.FeedbackSymbol}";
                        if (!_lastSentSensorOutputs.TryGetValue(key, out var prev) || prev != s.OutputValue)
                        {
                            _lastSentSensorOutputs[key] = s.OutputValue;
                            _ = PushSensorStateAsync(cfg.FactoryBuilderBaseUrl, s.FeedbackKind, s.FeedbackSymbol, s.OutputValue);
                        }
                    }
                }
            }
        }
    }

    private async Task ProcessIncomingTelemetryJsonAsync(string baseUrl, string json, CancellationToken ct)
    {
        var parsed = ParseTelemetrySnapshot(json);
        bool projectSwitched;
        bool shouldAutoAdapt;

        lock (_stateLock)
        {
            _latestTelemetry = parsed;
            projectSwitched = !string.IsNullOrWhiteSpace(parsed.ActiveProjectKey) &&
                              !string.Equals(_lastSeenProjectKey, parsed.ActiveProjectKey, StringComparison.OrdinalIgnoreCase);
            shouldAutoAdapt = _settings.AutoAdaptOnProjectChange && (!_userEditedDirtyLayout || string.IsNullOrEmpty(_lastSeenProjectKey));
            if (projectSwitched)
            {
                _lastSeenProjectKey = parsed.ActiveProjectKey;
            }
        }

        if (projectSwitched)
        {
            await PullProjectAndOptionallyAdaptAsync(baseUrl, shouldAutoAdapt, ct);
        }
    }

    public async Task<(bool Ok, string Message, EquipmentLayoutDocument Layout)> PullAndSynthesizeFromFactoryBuilderAsync(bool forceOverwriteCustom = true, CancellationToken ct = default)
    {
        var baseUrl = GetSettings().FactoryBuilderBaseUrl;
        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/api/project", ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"FactoryBuilder '/api/project' 응답 오류 ({(int)resp.StatusCode})", _engine.CurrentLayout);
            }

            var projJson = await resp.Content.ReadAsStringAsync(ct);
            var cat = ParseSymbolCatalog(projJson);

            // Check if a saved layout exists for this EquipmentId (unless user explicitly requested fresh synthesis)
            EquipmentLayoutDocument layout;
            var savedByEquipPath = Path.Combine(_layoutsDir, $"{SanitizeFileName(cat.EquipmentId)}.layout.json");
            if (!forceOverwriteCustom && File.Exists(savedByEquipPath))
            {
                layout = EquipmentLayoutDocument.LoadFromFile(savedByEquipPath);
            }
            else
            {
                layout = FactoryBuilderSyncEngine.SynthesizeFromProjectJson(projJson);
            }

            lock (_stateLock)
            {
                _cachedProjectJson = projJson;
                _catalog = cat;
                _userEditedDirtyLayout = false;
                _lastSentSensorOutputs.Clear();
            }

            _engine.SetLayout(layout, resetCounters: true);
            return (true, $"FactoryBuilder 설비 '{cat.EquipmentName} ({cat.EquipmentId})' 기준 3D 레이아웃 동기화 완료 ({layout.Nodes.Count}개 노드)", layout);
        }
        catch (Exception ex)
        {
            return (false, $"FactoryBuilder 연결 실패: {ex.Message}", _engine.CurrentLayout);
        }
    }

    private async Task PullProjectAndOptionallyAdaptAsync(string baseUrl, bool adaptLayout, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/api/project", ct);
            if (!resp.IsSuccessStatusCode) return;
            var projJson = await resp.Content.ReadAsStringAsync(ct);
            var cat = ParseSymbolCatalog(projJson);

            lock (_stateLock)
            {
                _cachedProjectJson = projJson;
                _catalog = cat;
            }

            if (adaptLayout)
            {
                var savedPath = Path.Combine(_layoutsDir, $"{SanitizeFileName(cat.EquipmentId)}.layout.json");
                var nextLayout = File.Exists(savedPath)
                    ? EquipmentLayoutDocument.LoadFromFile(savedPath)
                    : FactoryBuilderSyncEngine.SynthesizeFromProjectJson(projJson);
                _engine.SetLayout(nextLayout, resetCounters: true);
            }
        }
        catch
        {
            // Ignore transient reload error
        }
    }

    public async Task<(bool Ok, string Message, SyncSummaryReport? Report)> PushLayoutToFactoryBuilderAsync(
        bool deployAsNewProject,
        bool rebuildSequence,
        string? newSlug,
        string? newEquipmentId,
        string? newName)
    {
        var baseUrl = GetSettings().FactoryBuilderBaseUrl;
        await EnsureAuthenticatedAsync(baseUrl, CancellationToken.None);

        string? baseProjJson = null;
        if (!deployAsNewProject)
        {
            try
            {
                using var getResp = await _http.GetAsync($"{baseUrl}/api/project");
                if (getResp.IsSuccessStatusCode)
                {
                    baseProjJson = await getResp.Content.ReadAsStringAsync();
                }
            }
            catch
            {
                baseProjJson = _cachedProjectJson;
            }
        }

        var layout = _engine.CurrentLayout;
        var syncReport = FactoryBuilderSyncEngine.SynchronizeLayoutToProjectJson(
            layout,
            deployAsNewProject ? null : baseProjJson,
            rebuildSequenceForLayout: deployAsNewProject || rebuildSequence,
            overrideEquipmentId: newEquipmentId,
            overrideEquipmentName: newName);

        // Also persist the 3D layout under the target EquipmentId so future project switches auto-load it!
        var equipLayoutFile = Path.Combine(_layoutsDir, $"{SanitizeFileName(syncReport.TargetEquipmentId)}.layout.json");
        layout.TargetEquipmentId = syncReport.TargetEquipmentId;
        layout.SaveToFile(equipLayoutFile);

        try
        {
            if (deployAsNewProject)
            {
                using var projDoc = JsonDocument.Parse(syncReport.ProjectJson);
                var payload = JsonSerializer.Serialize(new
                {
                    slug = string.IsNullOrWhiteSpace(newSlug) ? syncReport.TargetEquipmentId.ToLowerInvariant() : newSlug,
                    equipmentId = syncReport.TargetEquipmentId,
                    name = string.IsNullOrWhiteSpace(newName) ? layout.Name : newName,
                    domain = layout.Domain,
                    overwrite = true,
                    project = projDoc.RootElement
                }, EquipmentLayoutDocument.JsonOptions);

                using var req = CreateAuthenticatedRequest(HttpMethod.Post, $"{baseUrl}/api/projects/save-as", payload);
                using var resp = await _http.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, $"FactoryBuilder 신규 설비 배포 실패: {body}", syncReport);
                }

                await PullProjectAndOptionallyAdaptAsync(baseUrl, adaptLayout: false, CancellationToken.None);
                return (true, $"FactoryBuilder에 신규 설비 프로젝트('{syncReport.TargetEquipmentId}') 생성 및 활성화 완료!", syncReport);
            }
            else
            {
                using var req = CreateAuthenticatedRequest(HttpMethod.Put, $"{baseUrl}/api/project", syncReport.ProjectJson);
                using var resp = await _http.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, $"FactoryBuilder 프로젝트 동기화 실패: {body}", syncReport);
                }

                await PullProjectAndOptionallyAdaptAsync(baseUrl, adaptLayout: false, CancellationToken.None);
                return (true, $"3D 레이아웃 치수·축·티칭 좌표가 FactoryBuilder('{syncReport.TargetEquipmentId}')에 핫리로드 반영되었습니다.", syncReport);
            }
        }
        catch (Exception ex)
        {
            return (false, $"FactoryBuilder 통신 오류: {ex.Message}", syncReport);
        }
    }

    public async Task<(bool Ok, string Message)> SendPackMlCommandAsync(string command)
    {
        var baseUrl = GetSettings().FactoryBuilderBaseUrl;
        var payload = JsonSerializer.Serialize(new { command }, EquipmentLayoutDocument.JsonOptions);
        return await PostSimpleJsonAsync($"{baseUrl}/api/command/packml", payload);
    }

    public async Task<(bool Ok, string Message)> SendManualCommandAsync(string kind, string target, string argument)
    {
        var baseUrl = GetSettings().FactoryBuilderBaseUrl;
        await EnsureAuthenticatedAsync(baseUrl, CancellationToken.None);
        var payload = JsonSerializer.Serialize(new { kind, target, argument }, EquipmentLayoutDocument.JsonOptions);
        return await PostSimpleJsonAsync($"{baseUrl}/api/command/manual", payload);
    }

    public async Task<(bool Ok, string Message)> SendSignalCommandAsync(string signalId, bool value)
    {
        var baseUrl = GetSettings().FactoryBuilderBaseUrl;
        var payload = JsonSerializer.Serialize(new { signalId, value }, EquipmentLayoutDocument.JsonOptions);
        return await PostSimpleJsonAsync($"{baseUrl}/api/command/signal", payload);
    }

    public async Task<(bool Ok, string Message)> SendFaultCommandAsync(string faultName, bool enabled)
    {
        var baseUrl = GetSettings().FactoryBuilderBaseUrl;
        await EnsureAuthenticatedAsync(baseUrl, CancellationToken.None);
        var payload = JsonSerializer.Serialize(new { faultName, enabled }, EquipmentLayoutDocument.JsonOptions);
        return await PostSimpleJsonAsync($"{baseUrl}/api/sim/fault", payload);
    }

    private async Task PushSensorStateAsync(string baseUrl, string feedbackKind, string symbol, bool value)
    {
        try
        {
            if (feedbackKind == "HandshakeSignal")
            {
                var payload = JsonSerializer.Serialize(new { signalId = symbol, value }, EquipmentLayoutDocument.JsonOptions);
                await PostSimpleJsonAsync($"{baseUrl}/api/command/signal", payload);
            }
            else if (feedbackKind == "IoForceDi")
            {
                await EnsureAuthenticatedAsync(baseUrl, CancellationToken.None);
                var payload = JsonSerializer.Serialize(new { ioId = symbol, forcedValue = value ? 1.0 : 0.0 }, EquipmentLayoutDocument.JsonOptions);
                await PostSimpleJsonAsync($"{baseUrl}/api/diagnostics/io-force", payload);
            }
        }
        catch
        {
            // Ignore transient feedback failure
        }
    }

    private async Task<(bool Ok, string Message)> PostSimpleJsonAsync(string url, string jsonPayload)
    {
        try
        {
            using var req = CreateAuthenticatedRequest(HttpMethod.Post, url, jsonPayload);
            using var resp = await _http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"HTTP {(int)resp.StatusCode}: {body}");
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                var accepted = !doc.RootElement.TryGetProperty("accepted", out var accEl) || accEl.GetBoolean();
                var msg = doc.RootElement.TryGetProperty("message", out var msgEl) ? (msgEl.GetString() ?? "OK") : "OK";
                return (accepted, msg);
            }
            catch
            {
                return (true, "OK");
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private HttpRequestMessage CreateAuthenticatedRequest(HttpMethod method, string url, string jsonContent)
    {
        var req = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(jsonContent, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(_authToken))
        {
            req.Headers.TryAddWithoutValidation("X-FB-Token", _authToken);
        }
        req.Headers.TryAddWithoutValidation("X-FB-Role", "Engineer");
        return req;
    }

    private async Task EnsureAuthenticatedAsync(string baseUrl, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_authToken)) return;

        // 통합 모드: FactoryBuilder가 프로세스 안에서 발급한 서비스 토큰을 그대로 쓴다 (PIN 불필요)
        if (_serviceTokenProvider?.Invoke() is { Length: > 0 } serviceToken)
        {
            _authToken = serviceToken;
            return;
        }

        // 단독/원격 모드: PIN은 환경변수로만 받는다. 기본 PIN으로 대체하지 않는다.
        var pin = Environment.GetEnvironmentVariable("FB_PIN_ENGINEER");
        if (string.IsNullOrWhiteSpace(pin))
        {
            if (!_warnedNoPin)
            {
                _warnedNoPin = true;
                Console.WriteLine("[LayoutBuilder] FB_PIN_ENGINEER 환경변수가 없어 FactoryBuilder에 로그인하지 않습니다 (서버 기본 권한으로 동작).");
            }
            return;
        }

        try
        {
            var payload = JsonSerializer.Serialize(new { role = "Engineer", pin });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{baseUrl}/api/auth/login", content, ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("token", out var tokEl))
                {
                    _authToken = tokEl.GetString();
                }
            }
        }
        catch
        {
            // Will retry on next cycle
        }
    }

    private void MarkDisconnected()
    {
        lock (_stateLock)
        {
            _latestTelemetry = new ExternalControllerTelemetry { Connected = false, PackMlState = "Disconnected" };
        }
    }

    public IReadOnlyList<object> ListSavedLayouts()
    {
        var files = Directory.Exists(_layoutsDir)
            ? Directory.GetFiles(_layoutsDir, "*.layout.json")
            : [];
        var list = new List<object>();
        foreach (var file in files.OrderBy(f => f))
        {
            try
            {
                var doc = EquipmentLayoutDocument.LoadFromFile(file);
                list.Add(new
                {
                    fileId = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file)),
                    layoutId = doc.LayoutId,
                    name = doc.Name,
                    architectureType = doc.ArchitectureType,
                    targetEquipmentId = doc.TargetEquipmentId,
                    domain = doc.Domain,
                    nodeCount = doc.Nodes.Count
                });
            }
            catch
            {
                // Skip malformed file
            }
        }
        return list;
    }

    public string SaveCurrentLayout(string? customFileId = null)
    {
        var layout = _engine.CurrentLayout;
        var id = SanitizeFileName(string.IsNullOrWhiteSpace(customFileId) ? layout.LayoutId : customFileId);
        layout.LayoutId = id;
        var path = Path.Combine(_layoutsDir, $"{id}.layout.json");
        layout.SaveToFile(path);
        return path;
    }

    public EquipmentLayoutDocument? LoadSavedLayout(string fileId)
    {
        var id = SanitizeFileName(fileId);
        var path = Path.Combine(_layoutsDir, $"{id}.layout.json");
        if (!File.Exists(path)) return null;
        var doc = EquipmentLayoutDocument.LoadFromFile(path);
        SetLayoutFromUser(doc, markEdited: true);
        return doc;
    }

    private static ExternalControllerTelemetry ParseTelemetrySnapshot(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var tel = new ExternalControllerTelemetry
        {
            Connected = true,
            PackMlState = GetStr(r, "packMlState", "Idle"),
            EstopLatched = GetBool(r, "estopLatched"),
            ScanCount = r.TryGetProperty("scanCount", out var sc) && sc.TryGetInt64(out var scVal) ? scVal : 0,
            ProductionCount = r.TryGetProperty("productionCount", out var pc) && pc.TryGetInt32(out var pcVal) ? pcVal : 0,
            LastCycleTimeMs = GetDouble(r, "lastCycleTimeMs"),
            EstimatedUph = GetDouble(r, "estimatedUph"),
            ActiveProjectKey = GetStr(r, "activeProjectKey", ""),
            ActiveRecipeId = GetStr(r, "activeRecipeId", "")
        };

        if (r.TryGetProperty("axes", out var axesEl) && axesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in axesEl.EnumerateArray())
            {
                var id = GetStr(a, "id", "");
                if (!string.IsNullOrEmpty(id))
                {
                    tel.Axes[id] = new AxisLiveValue(
                        id,
                        GetDouble(a, "actualPos"),
                        GetDouble(a, "targetPos"),
                        GetDouble(a, "actualVel"),
                        GetBool(a, "isBusy"),
                        GetBool(a, "isInPos"));
                }
            }
        }

        if (r.TryGetProperty("cylinders", out var cylEl) && cylEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cylEl.EnumerateArray())
            {
                var id = GetStr(c, "id", "");
                if (!string.IsNullOrEmpty(id))
                {
                    tel.Cylinders[id] = new CylinderLiveValue(
                        id,
                        GetDouble(c, "strokeRatio"),
                        GetBool(c, "isFwdSensor"),
                        GetBool(c, "isBwdSensor"));
                }
            }
        }

        if (r.TryGetProperty("vacuums", out var vacEl) && vacEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in vacEl.EnumerateArray())
            {
                var id = GetStr(v, "id", "");
                if (!string.IsNullOrEmpty(id))
                {
                    tel.Vacuums[id] = new VacuumLiveValue(
                        id,
                        GetDouble(v, "pressureKpa"),
                        GetBool(v, "isVacSensor"));
                }
            }
        }

        if (r.TryGetProperty("handshakeSignals", out var hsEl) && hsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hsEl.EnumerateArray())
            {
                var id = GetStr(h, "id", "");
                if (!string.IsNullOrEmpty(id))
                {
                    tel.HandshakeSignals[id] = GetBool(h, "value");
                }
            }
        }

        if (r.TryGetProperty("ioStates", out var ioEl) && ioEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var io in ioEl.EnumerateArray())
            {
                var id = GetStr(io, "id", "");
                if (!string.IsNullOrEmpty(id))
                {
                    var val = io.TryGetProperty("value", out var vEl)
                        ? (vEl.ValueKind == JsonValueKind.True ? 1.0 : vEl.ValueKind == JsonValueKind.False ? 0.0 : GetDouble(io, "value"))
                        : 0.0;
                    tel.IoValues[id] = val;
                }
            }
        }

        if (r.TryGetProperty("units", out var uEl) && uEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in uEl.EnumerateArray())
            {
                tel.Units.Add(new UnitLiveValue(
                    GetStr(u, "unitId", ""),
                    GetStr(u, "unitName", ""),
                    GetStr(u, "activeStateId", ""),
                    GetStr(u, "activeStateName", ""),
                    u.TryGetProperty("completedCycles", out var cc) && cc.TryGetInt64(out var ccV) ? ccV : 0));
            }
        }

        if (r.TryGetProperty("activeAlarms", out var alEl) && alEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var al in alEl.EnumerateArray())
            {
                tel.ActiveAlarms.Add(new AlarmLiveValue(
                    al.TryGetProperty("code", out var cEl) && cEl.TryGetInt32(out var cv) ? cv : 0,
                    GetStr(al, "severity", "Heavy"),
                    GetStr(al, "source", ""),
                    GetStr(al, "message", "")));
            }
        }

        return tel;
    }

    private static ControllerSymbolCatalog ParseSymbolCatalog(string projectJson)
    {
        using var doc = JsonDocument.Parse(projectJson);
        var r = doc.RootElement;
        var eq = r.TryGetProperty("equipment", out var eqEl) ? eqEl : default;

        var axes = new List<AxisCatalogItem>();
        if (r.TryGetProperty("axes", out var axArr) && axArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ax in axArr.EnumerateArray())
            {
                var pts = new List<TeachingCatalogPoint>();
                if (ax.TryGetProperty("positions", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pArr.EnumerateArray())
                    {
                        pts.Add(new TeachingCatalogPoint(GetStr(p, "id", ""), GetDouble(p, "target"), GetStr(p, "description", "")));
                    }
                }
                axes.Add(new AxisCatalogItem(
                    GetStr(ax, "id", ""),
                    GetStr(ax, "name", ""),
                    GetStr(ax, "unit", "mm"),
                    GetDouble(ax, "softLimitNeg", -10),
                    GetDouble(ax, "softLimitPos", 450),
                    pts));
            }
        }

        var cyls = new List<string>();
        var vacs = new List<string>();
        if (r.TryGetProperty("devices", out var devArr) && devArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in devArr.EnumerateArray())
            {
                var id = GetStr(d, "id", "");
                var kind = GetStr(d, "kind", "");
                if (kind == "DoubleActingCylinder") cyls.Add(id);
                else if (kind == "VacuumPad") vacs.Add(id);
            }
        }

        var dis = new List<string>();
        var dos = new List<string>();
        if (r.TryGetProperty("ioPoints", out var ioArr) && ioArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var io in ioArr.EnumerateArray())
            {
                var id = GetStr(io, "id", "");
                var dir = GetStr(io, "direction", "DI");
                if (dir == "DI") dis.Add(id);
                else if (dir == "DO") dos.Add(id);
            }
        }

        var hss = new List<string>();
        if (r.TryGetProperty("handshakeSignals", out var hsArr) && hsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hsArr.EnumerateArray()) hss.Add(GetStr(h, "id", ""));
        }

        var intlk = new List<string>();
        if (r.TryGetProperty("interlocks", out var ilArr) && ilArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var i in ilArr.EnumerateArray()) intlk.Add(GetStr(i, "id", ""));
        }

        return new ControllerSymbolCatalog(
            GetStr(eq, "id", "Equip_01"),
            GetStr(eq, "name", "Standard Equipment"),
            GetStr(eq, "domain", "Semiconductor"),
            axes, cyls, vacs, dis, dos, hss, intlk);
    }

    private static string GetStr(JsonElement el, string prop, string fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static double GetDouble(JsonElement el, string prop, double fallback = 0.0) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetDouble(out var d)
            ? d
            : fallback;

    private static bool GetBool(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) &&
        (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d > 0.5));

    private static string SanitizeFileName(string raw)
    {
        var chars = raw.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length > 0 ? new string(chars) : "custom-layout";
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _http.Dispose();
    }
}
