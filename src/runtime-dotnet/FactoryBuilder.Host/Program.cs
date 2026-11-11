using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FactoryBuilder.Codegen;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Sequencer;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();
app.UseCors();
app.UseWebSockets();

// Resolve workspace root & sample project path
var repoRoot = FindRepoRoot(AppContext.BaseDirectory) ?? Directory.GetCurrentDirectory();
var projectPath = Path.Combine(repoRoot, "templates", "semi-pick-and-place", "project.json");
var studioStaticDir = Path.Combine(repoRoot, "src", "studio-app", "public");

if (Directory.Exists(studioStaticDir))
{
    var provider = new PhysicalFileProvider(studioStaticDir);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
}

var initialProject = EquipmentProject.LoadFromFile(projectPath);
var halBus = NativeRustProcessImageBus.CreatePreferred();
using var controller = new EquipmentController(initialProject, halBus);

// Deterministic cyclic runtime background loop (10ms tick)
using var loopCts = new CancellationTokenSource();
var runtimeLoop = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
    while (await timer.WaitForNextTickAsync(loopCts.Token))
    {
        controller.StepCycle(10.0);
    }
}, loopCts.Token);

object BuildTelemetrySnapshot()
{
    var ctx = controller.Context;
    var diMask = ctx.Bus.ReadDiMask();
    var doMask = ctx.Bus.ReadDoMask();

    return new
    {
        timestampUtc = DateTime.UtcNow,
        halBackend = ctx.Bus.BackendName,
        scanCount = ctx.Bus.ScanCount,
        estopLatched = ctx.Bus.IsEStopLatched,
        packMlState = controller.PackMl.CurrentState.ToString(),
        activeRecipeId = ctx.Recipes.ActiveRecipe.Id,
        activeRecipeName = ctx.Recipes.ActiveRecipe.Name,
        recipeParams = ctx.Recipes.ActiveRecipe.Parameters,
        diMask,
        doMask,
        ioStates = ctx.Project.IoPoints.Select(io => new
        {
            io.Id,
            io.Direction,
            io.Channel,
            io.Description,
            value = io.Direction == "DI" ? ctx.Bus.ReadDi(io.Channel) : ctx.Bus.ReadDo(io.Channel)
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
        cylinders = controller.Simulator.GetCylinderTelemetry(),
        vacuums = controller.Simulator.GetVacuumTelemetry(),
        units = controller.Units.Select(u => new
        {
            u.UnitId,
            u.ActiveStateId,
            u.ActiveStateName,
            u.StepElapsedMs,
            u.CompletedCycles,
            u.LastCycleTimeMs
        }),
        faults = controller.Simulator.Faults,
        activeAlarms = ctx.Alarms.ActiveAlarms,
        recentLogs = controller.RecentLogs.Take(25)
    };
}

app.MapGet("/api/project", () => Results.Json(controller.Context.Project, EquipmentProject.JsonOptions));

app.MapPut("/api/project", async (HttpRequest req) =>
{
    var updated = await JsonSerializer.DeserializeAsync<EquipmentProject>(req.Body, EquipmentProject.JsonOptions);
    if (updated is null) return Results.BadRequest(new { accepted = false, message = "Invalid project payload." });

    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(updated);
    if (!report.IsValid)
    {
        return Results.BadRequest(new { accepted = false, message = "Static validation failed.", report });
    }

    updated.SaveToFile(projectPath);
    controller.ReloadProject(updated);
    return Results.Json(new { accepted = true, message = "Project validated, saved, and hot-reloaded.", report }, EquipmentProject.JsonOptions);
});

app.MapPost("/api/codegen/preview", () =>
{
    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(controller.Context.Project);
    return Results.Json(report, EquipmentProject.JsonOptions);
});

app.MapGet("/api/status", () => Results.Json(BuildTelemetrySnapshot(), EquipmentProject.JsonOptions));

app.MapPost("/api/command/packml", (PackMlCommandDto dto) =>
{
    if (!Enum.TryParse<PackMlCommand>(dto.Command, ignoreCase: true, out var cmd))
    {
        return Results.BadRequest(new { accepted = false, message = $"Unknown PackML command: {dto.Command}" });
    }
    var res = controller.SendPackMlCommand(cmd);
    return Results.Json(res, EquipmentProject.JsonOptions);
});

app.MapPost("/api/command/manual", (ManualCommandDto dto) =>
{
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
        _ => FactoryBuilder.Core.Devices.CommandResult.Rejected($"Unsupported manual command kind: {dto.Kind}")
    };
    controller.LogEvent("Manual", $"{dto.Kind} {dto.Target}({dto.Argument}) -> {(res.Accepted ? "OK" : res.Message)}");
    return Results.Json(res, EquipmentProject.JsonOptions);
});

app.MapPost("/api/command/recipe", (RecipeSelectDto dto) =>
{
    var ok = controller.Context.Recipes.SelectRecipe(dto.RecipeId);
    if (ok) controller.LogEvent("Recipe", $"Switched active recipe to '{dto.RecipeId}'.");
    return Results.Json(new { accepted = ok, message = ok ? $"Active recipe: {dto.RecipeId}" : "Recipe not found." });
});

app.MapPost("/api/sim/fault", (FaultToggleDto dto) =>
{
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
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50)); // 20Hz live telemetry stream
    while (ws.State == WebSocketState.Open && await timer.WaitForNextTickAsync(context.RequestAborted))
    {
        var json = JsonSerializer.Serialize(BuildTelemetrySnapshot(), EquipmentProject.JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, context.RequestAborted);
    }
});

var port = Environment.GetEnvironmentVariable("FB_PORT") ?? "5180";
app.Run($"http://127.0.0.1:{port}");

await loopCts.CancelAsync();
await runtimeLoop;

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
public sealed record RecipeSelectDto(string RecipeId);
public sealed record FaultToggleDto(string FaultName, bool Enabled);
