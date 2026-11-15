using FactoryLayoutBuilder.Web;

// FactoryLayoutBuilder 3D 단독 실행 Host (:5190).
// FactoryBuilder.Host 에 통합된 경우(/layout3d)에는 이 Host를 띄울 필요가 없다.
// 개발용, 또는 3D를 별도 PC에서 돌리는 FB_LAYOUT3D=remote:<url> 구성에서 사용한다.
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(opts =>
{
    opts.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();
app.UseCors();
app.UseWebSockets();

var layoutBuilderRoot = FindLayoutBuilderRoot(AppContext.BaseDirectory) ?? Directory.GetCurrentDirectory();
var repoRoot = Directory.GetParent(layoutBuilderRoot)?.FullName ?? layoutBuilderRoot;

app.MapLayoutBuilder("", new LayoutBuilderOptions
{
    PublicDir = Environment.GetEnvironmentVariable("FB_LAYOUT3D_STATIC_DIR") is { Length: > 0 } s ? s : Path.Combine(layoutBuilderRoot, "public"),
    LayoutsDir = LayoutBuilderOptions.ResolveLayoutsDir(repoRoot),
    LegacyLayoutsDir = Path.Combine(layoutBuilderRoot, "layouts"),
    FactoryBuilderBaseUrl = Environment.GetEnvironmentVariable("FLB_FB_URL") ?? "http://127.0.0.1:5180"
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
