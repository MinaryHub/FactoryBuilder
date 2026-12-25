using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using FactoryBuilder.Core.Devices;
using FactoryBuilder.Core.Safety;
using FactoryBuilder.Core.Vision;
using FactoryBuilder.SimEngine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace FactoryBuilder.Sequencer.Scripting;

public sealed record ScriptResult(bool Succeeded, int? AlarmCode, string Message)
{
    public static ScriptResult Ok(string message = "OK") => new(true, null, message);
    public static ScriptResult Alarm(int alarmCode, string message) => new(false, alarmCode, message);
}

public sealed class ScriptExecutionContext
{
    private readonly EquipmentRuntimeContext _ctx;
    private readonly VirtualPlantSimulator? _sim;
    private readonly Action<string>? _logger;
    private readonly VisionPipelineService? _vision;

    public ScriptExecutionContext(
        EquipmentRuntimeContext ctx,
        VirtualPlantSimulator? sim,
        Action<string>? logger = null,
        VisionPipelineService? vision = null)
    {
        _ctx = ctx;
        _sim = sim;
        _logger = logger;
        _vision = vision;
    }

    public IReadOnlyDictionary<string, ServoAxisDevice> Axes => _ctx.Axes;
    public IReadOnlyDictionary<string, DoubleActingCylinderDevice> Cylinders => _ctx.Cylinders;
    public IReadOnlyDictionary<string, VacuumPadDevice> Vacuums => _ctx.Vacuums;
    public bool IsVisionNgInjected => _sim?.Faults.ForceVisionAlignNg == true;

    /// <summary>실장비 모드인가 (true면 모의 비전을 쓸 수 없다).</summary>
    public bool IsRealPlant => _ctx.RealPlantMode;

    public VisionInspectionRecord CaptureAndAlignFiducial(double toleranceMm = 0.150)
    {
        if (_ctx.RealPlantMode) throw new InvalidOperationException(RealVisionUnavailable);
        var ng = IsVisionNgInjected;
        if (_vision is not null)
        {
            return _vision.RunInspection(
                _ctx.Project.Equipment.Id,
                "SeqAutoAlign",
                toleranceMm: toleranceMm,
                shiftPxU: ng ? 24.5 : null,
                shiftPxV: ng ? -18.0 : null,
                angleDeg: ng ? 2.15 : null,
                injectSurfaceDefect: ng);
        }

        // Fallback if invoked in minimal unit test without VisionPipelineService
        var dx = ng ? 0.305 : 0.018;
        return new VisionInspectionRecord(
            "VIS-FALLBACK", DateTime.UtcNow, _ctx.Project.Equipment.Id, "SeqAutoAlign",
            Passed: !ng && dx <= toleranceMm,
            ng ? "NG_OFFSET_OUT_OF_TOL" : "OK_ALIGNED",
            $"Fallback dx={dx:F3}mm",
            76, 90, 0.98, 164, 90, 0.98, 120, 90, 0.0, dx, 0.0, 0.0, dx, toleranceMm, 0, 85.0, 0.5, null);
    }

    public const string RealVisionUnavailable =
        "실장비 모드에는 연결된 카메라가 없어 비전 정렬을 할 수 없습니다. 스마트 카메라의 판정 신호(DI)를 읽도록 스텝을 바꾸세요.";

    /// <summary>이번 제품의 양품/불량 판정을 남긴다. 완료 수량을 셀 때 양품·불량으로 나뉜다.</summary>
    public void JudgePart(bool good) => _ctx.EnqueuePartJudgement(good);

    /// <summary>아날로그 입력·출력의 현재 값 (환산된 공학값).</summary>
    public double ReadAnalog(string symbol) => _ctx.ReadIoAnalog(symbol);

    public bool WriteAnalog(string symbol, double value) => _ctx.WriteAnalogOutput(symbol, value);

    public double GetRecipe(string key, double fallback = 0.0) => _ctx.Recipes.GetParam(key, fallback);
    public bool ReadDi(string symbol) => _ctx.ReadIoBit(symbol);

    public bool WriteDo(string symbol, bool value)
    {
        return _ctx.WriteDigitalOutput(symbol, value).Accepted;
    }

    public bool ReadSignal(string signalId) => _ctx.ReadSignal(signalId);
    public bool WriteSignal(string signalId, bool value) => _ctx.WriteSignal(signalId, value);
    public void Log(string message) => _logger?.Invoke(message);
}

public interface ICompiledStepScript
{
    ScriptResult Execute(ScriptExecutionContext ctx);
}

public sealed record ScriptDiagnosticItem(
    string Severity,
    string Code,
    int Line,
    int Column,
    string Message);

public sealed record ScriptCompileReport(
    bool Succeeded,
    double CompileTimeMs,
    IReadOnlyList<ScriptDiagnosticItem> Diagnostics);

public sealed class RoslynScriptCompiler : IDisposable
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> PlatformReferences = new(BuildMetadataReferences);

    private sealed record Built(byte[]? Image, ScriptCompileReport Report);

    // 컴파일은 1초 가까이 걸린다. 결과를 프로세스 전체가 함께 써서 같은 스크립트를 두 번 컴파일하지 않는다.
    private const int MaxSharedBuilds = 200;
    private static readonly ConcurrentDictionary<string, Lazy<Built>> SharedBuilds = new();

    private readonly ConcurrentDictionary<string, (ICompiledStepScript? Script, ScriptCompileReport Report)> _cache = new();
    private AssemblyLoadContext _loadContext = new("FactoryBuilderDynamicScripts", isCollectible: true);
    private readonly Lock _sync = new();

    /// <summary>미리 컴파일만 해 둔다. 제어 스캔을 붙잡지 않도록, 제어기 잠금을 잡기 전에 부른다.</summary>
    public static void Precompile(IEnumerable<string> scriptBodies)
    {
        foreach (var body in scriptBodies) _ = GetBuild(HashOf(body), body);
    }

    /// <summary>바로 실행할 수 있게 준비한다. 스캔 중에 처음 컴파일하면 그동안 비상정지·인터락 검사까지 멈춘다.</summary>
    public void Prepare(IEnumerable<string> scriptBodies)
    {
        foreach (var body in scriptBodies) _ = GetOrCompile(body);
    }

    /// <summary>스캔에서 불러도 컴파일하지 않고 바로 답할 수 있는가 (컴파일 오류로 끝난 것도 포함한다).</summary>
    public bool IsPrepared(string scriptBody) => _cache.ContainsKey(HashOf(scriptBody));

    public ScriptCompileReport VerifyOnly(string scriptBody) => Build(scriptBody).Report;

    public (ICompiledStepScript? Script, ScriptCompileReport Report) GetOrCompile(string scriptBody)
    {
        var hash = HashOf(scriptBody);
        if (_cache.TryGetValue(hash, out var cached)) return cached;

        lock (_sync)
        {
            if (_cache.TryGetValue(hash, out cached)) return cached;

            var built = GetBuild(hash, scriptBody);
            if (built.Image is null) return _cache[hash] = (null, built.Report);

            using var peStream = new MemoryStream(built.Image);
            var asm = _loadContext.LoadFromStream(peStream);
            var scriptType = asm.GetType("FactoryBuilder.DynamicScriptHost.UserStepScriptImpl")
                             ?? throw new InvalidOperationException("Generated script type not found.");
            var instance = (ICompiledStepScript)Activator.CreateInstance(scriptType)!;
            // 첫 실행 때 기계어로 바꾸느라 늦어지지 않게 미리 해 둔다
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(scriptType.GetMethod(nameof(ICompiledStepScript.Execute))!.MethodHandle);
            return _cache[hash] = (instance, built.Report);
        }
    }

    private static string HashOf(string scriptBody) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scriptBody)));

    private static Built GetBuild(string hash, string scriptBody)
    {
        if (SharedBuilds.Count >= MaxSharedBuilds && !SharedBuilds.ContainsKey(hash)) SharedBuilds.Clear();
        return SharedBuilds.GetOrAdd(hash, _ => new Lazy<Built>(() => Build(scriptBody))).Value;
    }

    private static Built Build(string scriptBody)
    {
        var sw = Stopwatch.StartNew();
        double Elapsed() => Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        var compilation = CreateCompilation(scriptBody);
        var forbidden = FindForbiddenApiUsage(compilation);
        if (forbidden.Count > 0) return new Built(null, new ScriptCompileReport(false, Elapsed(), forbidden));

        using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream);
        var report = new ScriptCompileReport(emitResult.Success, Elapsed(), ExtractDiagnostics(emitResult.Diagnostics));
        return new Built(emitResult.Success ? peStream.ToArray() : null, report);
    }

    public void ResetAndUnloadCache()
    {
        lock (_sync)
        {
            _cache.Clear();
            var oldCtx = _loadContext;
            _loadContext = new AssemblyLoadContext("FactoryBuilderDynamicScripts", isCollectible: true);
            oldCtx.Unload();
        }
    }

    public void Dispose()
    {
        _cache.Clear();
        _loadContext.Unload();
    }

    private static CSharpCompilation CreateCompilation(string scriptBody)
    {
        var wrappedSource = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using FactoryBuilder.Core.Devices;
            using FactoryBuilder.Core.Vision;
            using FactoryBuilder.Sequencer.Scripting;

            namespace FactoryBuilder.DynamicScriptHost;

            public sealed class UserStepScriptImpl : ICompiledStepScript
            {
                public ScriptResult Execute(ScriptExecutionContext ctx)
                {
            #line 1 "UserStepScript.cs"
            {{scriptBody}}
            #line default
                }
            }
            """;

        var syntaxTree = CSharpSyntaxTree.ParseText(
            wrappedSource,
            new CSharpParseOptions(LanguageVersion.Latest));

        return CSharpCompilation.Create(
            assemblyName: $"FB_StepScript_{Guid.NewGuid():N}",
            syntaxTrees: [syntaxTree],
            references: PlatformReferences.Value,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release));
    }

    // 스텝 스크립트는 설비 제어 프로세스 안에서 그대로 실행된다(.NET에는 프로세스 내 격리 수단이 없다).
    // 그래서 설비 제어에 필요 없는 위험 API(파일·네트워크·프로세스·리플렉션·네이티브 호출·스레드)는 컴파일 단계에서 막는다.
    // 완전한 샌드박스는 아니며, 스크립트 무한 루프는 막지 못한다 — 엔지니어 권한으로만 저장할 수 있다.
    private static readonly string[] ForbiddenNamespacePrefixes =
    [
        "System.IO", "System.Net", "System.Diagnostics", "System.Reflection", "System.Runtime",
        "System.Threading", "System.Security", "System.Web", "Microsoft", "System.Resources", "System.Data"
    ];
    private static readonly HashSet<string> ForbiddenTypes = new(StringComparer.Ordinal)
    {
        "System.Environment", "System.AppDomain", "System.Activator", "System.GC", "System.Type", "System.Console"
    };

    private static List<ScriptDiagnosticItem> FindForbiddenApiUsage(CSharpCompilation compilation)
    {
        var found = new List<ScriptDiagnosticItem>();
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var userBody = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.Text == "Execute")?.Body;
        if (userBody is null) return found;

        void Add(SyntaxNode node, string what)
        {
            var span = node.GetLocation().GetMappedLineSpan();
            if (found.Any(f => f.Message.Contains(what, StringComparison.Ordinal))) return;
            found.Add(new ScriptDiagnosticItem("Error", "FB_SCRIPT_FORBIDDEN",
                span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
                $"스텝 스크립트에서는 '{what}'를 사용할 수 없습니다 (파일·네트워크·프로세스·리플렉션 등 설비 제어에 필요 없는 API는 안전을 위해 막혀 있습니다)."));
        }

        foreach (var node in userBody.DescendantNodesAndSelf())
        {
            if (node is Microsoft.CodeAnalysis.CSharp.Syntax.UnsafeStatementSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.FixedStatementSyntax)
            {
                Add(node, "unsafe");
                continue;
            }
            if (node is not (Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax)) continue;

            var symbol = model.GetSymbolInfo(node).Symbol ?? model.GetTypeInfo(node).Type;
            if (symbol is null) continue;
            var type = symbol as ITypeSymbol ?? symbol.ContainingType;
            var ns = (type?.ContainingNamespace ?? symbol.ContainingNamespace)?.ToDisplayString() ?? "";
            var typeName = type?.ToDisplayString() ?? "";
            if (ForbiddenTypes.Contains(typeName))
            {
                Add(node, typeName);
            }
            else if (ForbiddenNamespacePrefixes.Any(p => ns == p || ns.StartsWith(p + ".", StringComparison.Ordinal)))
            {
                Add(node, string.IsNullOrEmpty(typeName) ? ns : typeName);
            }
            else if (symbol is IMethodSymbol { Name: "GetType" } )
            {
                Add(node, "GetType()");
            }
        }
        return found;
    }

    private static List<ScriptDiagnosticItem> ExtractDiagnostics(IEnumerable<Diagnostic> diagnostics)
    {
        return diagnostics
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Select(d =>
            {
                var span = d.Location.GetMappedLineSpan();
                var line = span.StartLinePosition.Line + 1;
                var col = span.StartLinePosition.Character + 1;
                return new ScriptDiagnosticItem(
                    d.Severity.ToString(),
                    d.Id,
                    line,
                    col,
                    d.GetMessage());
            })
            .ToList();
    }

    private static IReadOnlyList<MetadataReference> BuildMetadataReferences()
    {
        var refs = new List<MetadataReference>();
        var trustedPaths = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string)?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];

        var neededPrefixes = new[]
        {
            "System.Private.CoreLib",
            "System.Runtime",
            "System.Console",
            "System.Collections",
            "System.Linq",
            "netstandard"
        };

        foreach (var path in trustedPaths)
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            if (neededPrefixes.Any(p => fileName.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        refs.Add(MetadataReference.CreateFromFile(typeof(EquipmentRuntimeContext).Assembly.Location));
        refs.Add(MetadataReference.CreateFromFile(typeof(RoslynScriptCompiler).Assembly.Location));
        return refs;
    }
}
