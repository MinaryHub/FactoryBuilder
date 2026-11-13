using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FactoryLayoutBuilder.Core.Models;
using FactoryLayoutBuilder.Core.Presets;
using FactoryLayoutBuilder.Host.Bridge;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(opts =>
{
    opts.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();
app.UseCors();
app.UseWebSockets();

var projectRoot = FindLayoutBuilderRoot(AppContext.BaseDirectory) ?? Directory.GetCurrentDirectory();
var publicDir = Path.Combine(projectRoot, "public");
var layoutsDir = Path.Combine(projectRoot, "layouts");

if (Directory.Exists(publicDir))
{
    var provider = new PhysicalFileProvider(publicDir);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
}

using var bridge = new FactoryBuilderBridgeService(layoutsDir);
bridge.StartBackgroundLoops();

app.MapGet("/api/state", () =>
{
    var (telemetry, frame, catalog, settings) = bridge.GetLiveBundle();
    return Results.Json(new
    {
        layout = bridge.Engine.CurrentLayout,
        telemetry,
        frame,
        catalog,
        settings,
        presets = EquipmentLayoutPresets.ListPresets(),
        savedLayouts = bridge.ListSavedLayouts()
    }, EquipmentLayoutDocument.JsonOptions);
});

app.MapGet("/api/layout", () =>
    Results.Json(bridge.Engine.CurrentLayout, EquipmentLayoutDocument.JsonOptions));

app.MapPut("/api/layout", async (HttpRequest req) =>
{
    var updated = await JsonSerializer.DeserializeAsync<EquipmentLayoutDocument>(req.Body, EquipmentLayoutDocument.JsonOptions);
    if (updated is null)
    {
        return Results.BadRequest(new { accepted = false, message = "유효하지 않은 3D 레이아웃 JSON입니다." });
    }
    bridge.SetLayoutFromUser(updated, markEdited: true);
    return Results.Json(new
    {
        accepted = true,
        message = $"3D 레이아웃 적용 완료 ({updated.Nodes.Count}개 노드)",
        layout = bridge.Engine.CurrentLayout
    }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/layouts/preset", (PresetLoadDto dto) =>
{
    var doc = EquipmentLayoutPresets.CreatePreset(dto.PresetId ?? "semi-gantry-bonder");
    bridge.SetLayoutFromUser(doc, markEdited: true);
    return Results.Json(new
    {
        accepted = true,
        message = $"프리셋 '{doc.Name}' 로드 완료",
        layout = doc
    }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/layouts/save", (LayoutSaveDto dto) =>
{
    if (dto.Layout is not null)
    {
        bridge.SetLayoutFromUser(dto.Layout, markEdited: true);
    }
    var savedPath = bridge.SaveCurrentLayout(dto.FileId);
    return Results.Json(new
    {
        accepted = true,
        message = $"3D 레이아웃 파일 저장 완료: {Path.GetFileName(savedPath)}",
        savedLayouts = bridge.ListSavedLayouts(),
        layout = bridge.Engine.CurrentLayout
    }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/layouts/open", (LayoutOpenDto dto) =>
{
    if (string.IsNullOrWhiteSpace(dto.FileId))
    {
        return Results.BadRequest(new { accepted = false, message = "열어볼 파일 ID를 지정하십시오." });
    }
    var doc = bridge.LoadSavedLayout(dto.FileId);
    if (doc is null)
    {
        return Results.NotFound(new { accepted = false, message = $"저장된 레이아웃 '{dto.FileId}'을(를) 찾을 수 없습니다." });
    }
    return Results.Json(new
    {
        accepted = true,
        message = $"저장된 레이아웃 '{doc.Name}' 열기 완료",
        layout = doc
    }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/bridge/settings", (BridgeRuntimeSettings dto) =>
{
    bridge.UpdateSettings(dto);
    return Results.Json(new
    {
        accepted = true,
        settings = bridge.GetSettings(),
        message = "FactoryBuilder 브리지 연동 설정이 업데이트되었습니다."
    }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/bridge/pull-project", async (PullProjectDto? dto) =>
{
    var (ok, msg, layout) = await bridge.PullAndSynthesizeFromFactoryBuilderAsync(dto?.ForceSynthesize ?? true);
    return Results.Json(new
    {
        accepted = ok,
        message = msg,
        layout,
        savedLayouts = bridge.ListSavedLayouts()
    }, EquipmentLayoutDocument.JsonOptions, statusCode: ok ? 200 : 502);
});

app.MapPost("/api/bridge/sync-to-fb", async (SyncToFbDto dto) =>
{
    if (dto.Layout is not null)
    {
        bridge.SetLayoutFromUser(dto.Layout, markEdited: true);
    }

    var (ok, msg, report) = await bridge.PushLayoutToFactoryBuilderAsync(
        dto.DeployAsNewProject,
        dto.RebuildSequence,
        dto.NewSlug,
        dto.NewEquipmentId,
        dto.NewName);

    return Results.Json(new
    {
        accepted = ok,
        message = msg,
        report,
        savedLayouts = bridge.ListSavedLayouts()
    }, EquipmentLayoutDocument.JsonOptions, statusCode: ok ? 200 : 400);
});

app.MapPost("/api/verification/reset", () =>
{
    bridge.Engine.ResetVerificationState();
    return Results.Json(new { accepted = true, message = "충돌·자재·인터락 검증 스코어카드가 초기화되었습니다." }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/verification/respawn", () =>
{
    bridge.Engine.RespawnWorkpiece();
    return Results.Json(new { accepted = true, message = "공급 스테이션에 테스트 자재가 리스폰되었습니다." }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/verification/preview-override", (PreviewOverrideDto dto) =>
{
    if (dto.ClearAll)
    {
        bridge.Engine.ClearLocalPreviewOverrides();
        return Results.Json(new { accepted = true, message = "로컬 수동 프리뷰 슬라이더 해제가 완료되었습니다." }, EquipmentLayoutDocument.JsonOptions);
    }
    if (!string.IsNullOrWhiteSpace(dto.SymbolId))
    {
        bridge.Engine.SetLocalPreviewOverride(dto.SymbolId, dto.Value);
    }
    return Results.Json(new { accepted = true }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/bridge/command/packml", async (PackMlCmdDto dto) =>
{
    var (ok, msg) = await bridge.SendPackMlCommandAsync(dto.Command);
    return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/bridge/command/manual", async (ManualCmdDto dto) =>
{
    bridge.Engine.ClearLocalPreviewOverrides();
    var (ok, msg) = await bridge.SendManualCommandAsync(dto.Kind, dto.Target, dto.Argument);
    return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/bridge/command/signal", async (SignalCmdDto dto) =>
{
    var (ok, msg) = await bridge.SendSignalCommandAsync(dto.SignalId, dto.Value);
    return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
});

app.MapPost("/api/bridge/command/fault", async (FaultCmdDto dto) =>
{
    var (ok, msg) = await bridge.SendFaultCommandAsync(dto.FaultName, dto.Enabled);
    return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
});

app.Map("/ws/live", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = 400;
        return;
    }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
    while (ws.State == WebSocketState.Open && await timer.WaitForNextTickAsync(ctx.RequestAborted))
    {
        var (telemetry, frame, catalog, settings) = bridge.GetLiveBundle();
        var payload = JsonSerializer.Serialize(new
        {
            layoutId = bridge.Engine.CurrentLayout.LayoutId,
            layoutName = bridge.Engine.CurrentLayout.Name,
            telemetry,
            frame,
            catalog,
            settings
        }, EquipmentLayoutDocument.JsonOptions);

        var bytes = Encoding.UTF8.GetBytes(payload);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ctx.RequestAborted);
    }
});

var listenUrl = Environment.GetEnvironmentVariable("FLB_URLS") ?? "http://127.0.0.1:5190";
Console.WriteLine($"[FactoryLayoutBuilder 3D HIL/SIL Verification Studio] Listening on {listenUrl}");
app.Run(listenUrl);

static string? FindLayoutBuilderRoot(string startDir)
{
    var dir = new DirectoryInfo(startDir);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "FactoryLayoutBuilder.sln")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    return null;
}

public sealed record PresetLoadDto(string? PresetId);
public sealed record LayoutSaveDto(string? FileId, EquipmentLayoutDocument? Layout);
public sealed record LayoutOpenDto(string? FileId);
public sealed record PullProjectDto(bool ForceSynthesize = true);
public sealed record SyncToFbDto(
    bool DeployAsNewProject,
    bool RebuildSequence,
    string? NewSlug,
    string? NewEquipmentId,
    string? NewName,
    EquipmentLayoutDocument? Layout);
public sealed record PreviewOverrideDto(string? SymbolId, double Value, bool ClearAll = false);
public sealed record PackMlCmdDto(string Command);
public sealed record ManualCmdDto(string Kind, string Target, string Argument);
public sealed record SignalCmdDto(string SignalId, bool Value);
public sealed record FaultCmdDto(string FaultName, bool Enabled);
