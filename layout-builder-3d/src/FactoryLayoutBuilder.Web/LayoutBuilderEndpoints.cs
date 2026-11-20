using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FactoryLayoutBuilder.Core.Models;
using FactoryLayoutBuilder.Core.Presets;
using FactoryLayoutBuilder.Web.Bridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace FactoryLayoutBuilder.Web;

/// <summary>3D 레이아웃 빌더 모듈 설정. 단독 Host와 FactoryBuilder.Host가 각자 채워서 넘긴다.</summary>
public sealed class LayoutBuilderOptions
{
    /// <summary>3D 빌더 프런트엔드 정적 파일 폴더 (layout-builder-3d/public).</summary>
    public required string PublicDir { get; init; }

    /// <summary>레이아웃 JSON 저장 폴더. 기본은 {repoRoot}/data/layouts.</summary>
    public required string LayoutsDir { get; init; }

    /// <summary>예전 저장 폴더(layout-builder-3d/layouts). 새 폴더가 비어 있으면 처음 한 번 복사한다.</summary>
    public string? LegacyLayoutsDir { get; init; }

    /// <summary>연동할 FactoryBuilder 주소. 통합 모드에서는 자기 자신(루프백)이다.</summary>
    public string FactoryBuilderBaseUrl { get; init; } = "http://127.0.0.1:5180";

    /// <summary>
    /// 통합 모드에서 FactoryBuilder가 프로세스 안에서 발급한 서비스 토큰. 있으면 PIN 로그인을 하지 않는다.
    /// </summary>
    public Func<string?>? ServiceTokenProvider { get; init; }

    /// <summary>
    /// 설정을 바꾸거나 설비를 움직이는 요청(FB 반영·수동 조작·신호·고장 주입·연동 설정·레이아웃 저장)을 허락할지.
    /// 통합 모드에서는 이 모듈이 서비스 토큰(엔지니어)으로 FB를 호출하므로, 호출자의 권한을 여기서 먼저 확인해야
    /// 원격 익명 사용자가 3D 빌더를 거쳐 권한을 우회하지 못한다. null이면(단독 실행) 모두 허락한다.
    /// </summary>
    public Func<HttpContext, bool>? AuthorizePrivileged { get; init; }

    /// <summary>레이아웃 저장 폴더 기본값: FB_LAYOUTS_DIR 환경변수 → {repoRoot}/data/layouts.</summary>
    public static string ResolveLayoutsDir(string repoRoot) =>
        Environment.GetEnvironmentVariable("FB_LAYOUTS_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(repoRoot, "data", "layouts");
}

public static class LayoutBuilderEndpoints
{
    // 실시간 스트림은 들여쓰기 없는 JSON으로 보낸다 (REST 응답 형식은 기존과 동일하게 유지)
    private static readonly JsonSerializerOptions LiveJsonOptions = new(EquipmentLayoutDocument.JsonOptions) { WriteIndented = false };

    /// <summary>
    /// 3D 레이아웃 빌더의 정적 파일 · REST API · 실시간 WebSocket을 <paramref name="prefix"/> 아래에 연결하고
    /// 브리지 백그라운드 루프를 시작한다. 단독 실행은 prefix "", FactoryBuilder 통합은 "/layout3d".
    /// </summary>
    public static FactoryBuilderBridgeService MapLayoutBuilder(this WebApplication app, string prefix, LayoutBuilderOptions options)
    {
        prefix = (prefix ?? "").TrimEnd('/');
        MigrateLegacyLayouts(options.LegacyLayoutsDir, options.LayoutsDir);

        var bridge = new FactoryBuilderBridgeService(options.LayoutsDir, options.FactoryBuilderBaseUrl, options.ServiceTokenProvider);
        bridge.StartBackgroundLoops();
        app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(bridge.Dispose);

        if (prefix.Length > 0)
        {
            // 프런트엔드는 상대 경로를 쓰므로 반드시 '/layout3d/' 처럼 끝에 슬래시가 있어야 한다.
            // 엔드포인트로 매핑하면 라우팅이 끝 슬래시를 무시해 '/layout3d/'까지 잡히고 정적 파일 처리가 건너뛰어지므로,
            // 경로가 정확히 일치할 때만 미들웨어에서 리다이렉트한다.
            app.Use(async (ctx, next) =>
            {
                if (string.Equals(ctx.Request.Path.Value, prefix, StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.Redirect($"{prefix}/{ctx.Request.QueryString}");
                    return;
                }
                await next();
            });
        }

        if (Directory.Exists(options.PublicDir))
        {
            var provider = new PhysicalFileProvider(options.PublicDir);
            var requestPath = new PathString(prefix);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider, RequestPath = requestPath });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = provider, RequestPath = requestPath });
        }
        else
        {
            Console.WriteLine($"[LayoutBuilder] 경고: 정적 파일 폴더가 없습니다: {options.PublicDir}");
        }

        var g = app.MapGroup(prefix);

        MapApi(g, bridge, options);
        return bridge;
    }

    private static void MapApi(RouteGroupBuilder g, FactoryBuilderBridgeService bridge, LayoutBuilderOptions options)
    {
        // 설정 변경·설비 조작 요청은 호출자 권한을 먼저 확인한다 (LayoutBuilderOptions.AuthorizePrivileged)
        Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> privileged = async (fctx, next) =>
        {
            if (options.AuthorizePrivileged is { } authorize && !authorize(fctx.HttpContext))
            {
                return Results.Json(new { accepted = false, message = "[권한 제한] 이 작업은 엔지니어 권한이 필요합니다. Studio에서 권한을 Engineer로 바꾸고 PIN을 입력하세요." }, statusCode: 403);
            }
            return await next(fctx);
        };

        g.MapGet("/api/state", () =>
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

        g.MapGet("/api/layout", () =>
            Results.Json(bridge.Engine.CurrentLayout, EquipmentLayoutDocument.JsonOptions));

        g.MapPut("/api/layout", async (HttpRequest req) =>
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
        }).AddEndpointFilter(privileged);

        g.MapPost("/api/layouts/preset", (PresetLoadDto dto) =>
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

        g.MapPost("/api/layouts/save", (LayoutSaveDto dto) =>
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
        }).AddEndpointFilter(privileged);

        g.MapPost("/api/layouts/open", (LayoutOpenDto dto) =>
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

        g.MapPost("/api/bridge/settings", (BridgeRuntimeSettings dto) =>
        {
            bridge.UpdateSettings(dto);
            return Results.Json(new
            {
                accepted = true,
                settings = bridge.GetSettings(),
                message = "FactoryBuilder 브리지 연동 설정이 업데이트되었습니다."
            }, EquipmentLayoutDocument.JsonOptions);
        }).AddEndpointFilter(privileged);

        g.MapPost("/api/bridge/pull-project", async (PullProjectDto? dto) =>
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

        g.MapPost("/api/bridge/sync-to-fb", async (SyncToFbDto dto) =>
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
        }).AddEndpointFilter(privileged);

        g.MapPost("/api/verification/reset", () =>
        {
            bridge.Engine.ResetVerificationState();
            return Results.Json(new { accepted = true, message = "충돌·자재·인터락 검증 스코어카드가 초기화되었습니다." }, EquipmentLayoutDocument.JsonOptions);
        });

        g.MapPost("/api/verification/respawn", () =>
        {
            bridge.Engine.RespawnWorkpiece();
            return Results.Json(new { accepted = true, message = "공급 스테이션에 테스트 자재가 리스폰되었습니다." }, EquipmentLayoutDocument.JsonOptions);
        });

        g.MapPost("/api/verification/preview-override", (PreviewOverrideDto dto) =>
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

        g.MapPost("/api/bridge/command/packml", async (PackMlCmdDto dto) =>
        {
            var (ok, msg) = await bridge.SendPackMlCommandAsync(dto.Command);
            return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
        });

        g.MapPost("/api/bridge/command/manual", async (ManualCmdDto dto) =>
        {
            bridge.Engine.ClearLocalPreviewOverrides();
            var (ok, msg) = await bridge.SendManualCommandAsync(dto.Kind, dto.Target, dto.Argument);
            return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
        }).AddEndpointFilter(privileged);

        g.MapPost("/api/bridge/command/signal", async (SignalCmdDto dto) =>
        {
            var (ok, msg) = await bridge.SendSignalCommandAsync(dto.SignalId, dto.Value);
            return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
        }).AddEndpointFilter(privileged);

        g.MapPost("/api/bridge/command/fault", async (FaultCmdDto dto) =>
        {
            var (ok, msg) = await bridge.SendFaultCommandAsync(dto.FaultName, dto.Enabled);
            return Results.Json(new { accepted = ok, message = msg }, EquipmentLayoutDocument.JsonOptions);
        }).AddEndpointFilter(privileged);

        g.Map("/ws/live", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            object? lastCatalog = null;
            try
            {
                while (ws.State == WebSocketState.Open && await timer.WaitForNextTickAsync(ctx.RequestAborted))
                {
                    var (telemetry, frame, catalog, settings) = bridge.GetLiveBundle();
                    // 카탈로그(축·티칭·심볼 목록)는 프로젝트가 바뀔 때만 교체되므로 바뀐 경우에만 보낸다
                    var sendCatalog = !ReferenceEquals(catalog, lastCatalog);
                    lastCatalog = catalog;
                    var payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        layoutId = bridge.Engine.CurrentLayout.LayoutId,
                        layoutName = bridge.Engine.CurrentLayout.Name,
                        telemetry,
                        frame,
                        catalog = sendCatalog ? catalog : null,
                        settings
                    }, LiveJsonOptions);

                    await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ctx.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
                // 브라우저 탭 닫힘 / 서버 종료
            }
            catch (WebSocketException)
            {
                // 연결 끊김
            }
        });
    }

    /// <summary>새 저장 폴더가 비어 있고 예전 폴더에 레이아웃이 있으면 한 번 복사한다 (원본은 남겨 둔다).</summary>
    private static void MigrateLegacyLayouts(string? legacyDir, string newDir)
    {
        Directory.CreateDirectory(newDir);
        if (string.IsNullOrWhiteSpace(legacyDir) || !Directory.Exists(legacyDir)) return;
        if (Path.GetFullPath(legacyDir) == Path.GetFullPath(newDir)) return;
        if (Directory.EnumerateFiles(newDir, "*.json").Any()) return;

        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(legacyDir, "*.json"))
        {
            File.Copy(file, Path.Combine(newDir, Path.GetFileName(file)), overwrite: false);
            copied++;
        }
        if (copied > 0)
        {
            Console.WriteLine($"[LayoutBuilder] 기존 레이아웃 {copied}개를 {newDir} 로 복사했습니다 (원본 유지: {legacyDir}).");
        }
    }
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
