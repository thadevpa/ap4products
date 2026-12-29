// AP4 web server (ASP.NET Core). Serves the API and the web pages (core/public, modules/<id>/public).
//
//   Ap4.Server.exe                                  run the server (PORT, default 3000)
//   Ap4.Server.exe import-rental <file.xlsx> [--force]   import the rental Excel workbook
//
// Settings (environment variables or appsettings.json):
//   PORT      port to listen on (default 3000, all network interfaces)
//   DATA_DIR  folder with core.db, modules/*.db, platform.db and tenants/ (default: "data" in the app folder)
//   AP4_ROOT  folder that contains core/public and modules/*/public (found automatically)
// Can run as a Windows service (sc.exe create ...), see docs/DEPLOY.md.
using System.Globalization;
using System.Reflection;
using Ap4.Core;
using Microsoft.Extensions.FileProviders;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var appRoot = FindAppRoot();

// all IAppModule implementations in Ap4.*.dll next to the app
var moduleTypes = Directory.GetFiles(AppContext.BaseDirectory, "Ap4.*.dll")
    .Select(f => { try { return Assembly.LoadFrom(f); } catch { return null; } })
    .Where(a => a is not null)
    .SelectMany(a => { try { return a!.GetTypes(); } catch (ReflectionTypeLoadException e) { return e.Types.OfType<Type>(); } })
    .Where(t => typeof(IAppModule).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
    .ToList();

if (args.Length > 0 && args[0] == "import-rental")
{
    var t = moduleTypes.Select(m => m.Assembly.GetType("Ap4.Rental.RentalImport")).FirstOrDefault(x => x is not null)
        ?? throw new Exception("rental module not found");
    var run = t.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
    return await (Task<int>)run.Invoke(null, [args.Skip(1).ToArray()])!;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Host.UseWindowsService(o => o.ServiceName = "AP4");
var port = builder.Configuration["PORT"] is { Length: > 0 } p ? p : "3000";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 20 * 1024 * 1024);
builder.Services.Configure<Microsoft.AspNetCore.Builder.IISServerOptions>(o => o.MaxRequestBodySize = 20 * 1024 * 1024); // when hosted in IIS (PORT is then ignored)
var dataDir = Path.GetFullPath(builder.Configuration["DATA_DIR"] is { Length: > 0 } d ? d : Path.Combine(appRoot, "data"));

var app = builder.Build();

// the owner's business and every subscriber, each with its own databases and routes
var platform = new Platform(app.Services, dataDir, moduleTypes);

// unexpected errors -> 500 JSON (handled errors in routes are already 400 JSON)
app.Use(async (http, next) =>
{
    try { await next(); }
    catch (Exception e) when (!http.Response.HasStarted)
    {
        Console.Error.WriteLine(e);
        await ApiRouter.Json(new { error = e.Message is { Length: > 0 } m ? m : "เกิดข้อผิดพลาด" }, 500).ExecuteAsync(http);
    }
});
// HTTPS_REDIRECT=true (set by docs/setup-iis.ps1 once IIS has an https binding): send plain http to https.
// Off by default, so http://localhost and a Cloudflare tunnel (which reaches the app over http) keep working.
if (string.Equals(builder.Configuration["HTTPS_REDIRECT"], "true", StringComparison.OrdinalIgnoreCase))
{
    var httpsPort = builder.Configuration["HTTPS_PORT"] is { Length: > 0 } hp && hp != "443" ? ":" + hp : "";
    app.Use((http, next) =>
    {
        var path = http.Request.Path.Value ?? "";
        if (http.Request.IsHttps || path.StartsWith("/.well-known/", StringComparison.Ordinal)) return next();
        var method = http.Request.Method;
        http.Response.StatusCode = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) ? 301 : 308;
        http.Response.Headers.Location = $"https://{http.Request.Host.Host}{httpsPort}{http.Request.PathBase}{path}{http.Request.QueryString}";
        return Task.CompletedTask;
    });
}
app.Use((http, next) => Auth.CsrfGuard(http, () => next()));

app.Use((http, next) => platform.Resolve(http, () => next()));

var pub = new PhysicalFileProvider(Path.Combine(appRoot, "core", "public"));
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = pub });
app.UseStaticFiles(new StaticFileOptions { FileProvider = pub, OnPrepareResponse = ModuleHost.NoCache });
foreach (var mod in platform.Owner.Modules.All)
    if (Path.Combine(appRoot, "modules", mod.Id, "public") is var dir && Directory.Exists(dir))
        app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(dir), RequestPath = $"/m/{mod.Id}", OnPrepareResponse = ModuleHost.NoCache });
app.Run(platform.Serve);

app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"AP4 running at http://localhost:{port} (data: {dataDir})"));
app.Run();
return 0;

// The folder holding core/public and modules/*/public: AP4_ROOT, else the repository when running from a
// build folder inside it (dotnet run), else the app folder (published build).
static string FindAppRoot()
{
    if (Environment.GetEnvironmentVariable("AP4_ROOT") is { Length: > 0 } env) return Path.GetFullPath(env);
    for (var dir = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)); dir is not null; dir = dir.Parent)
        if (Directory.Exists(Path.Combine(dir.FullName, "core", "public")) && Directory.Exists(Path.Combine(dir.FullName, "dotnet"))) return dir.FullName;
    return AppContext.BaseDirectory;
}
