// Plug-in modules. Each module is a class implementing IAppModule (see Ap4.Rental, Ap4.Rooms):
//   - one instance per business (TenantHost): keep no static state
//   - its own database schema: <id> (subscribers: t<n>_<id>), created from Migrations (append-only, index+1 = version)
//   - API routes on ctx.Router (mounted at /api/m/<id>, login required, 404 while the module is disabled)
//   - ctx.PublicRouter at /p/<id> WITHOUT login (only for share links guarded by a secret token)
//   - static pages served from modules/<id>/public at /m/<id>/
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;

namespace Ap4.Core;

public sealed record MenuItem(string label, string path);

/// <summary>An optional part of a module that an admin switches on or off (หน้า โมดูล). Off until switched on; MenuPath is hidden while off.</summary>
public sealed record Feature(string Key, string Name, string Description, string MenuPath = "");

public interface IAppModule
{
    IReadOnlyList<Feature> Features => [];
    string Id { get; }
    string Name { get; }
    string Icon { get; }
    string Version { get; }
    string Description { get; }
    IReadOnlyList<MenuItem> Menu { get; }
    /// <summary>Label of the customer group this module tags customers with (key = Id); "" for none.</summary>
    string CustomerGroup { get; }
    IReadOnlyList<string> Migrations { get; }
    /// <summary>Further databases the module opens with ctx.OpenDb: name -> migrations.</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> ExtraDbs => new Dictionary<string, IReadOnlyList<string>>();
    void Setup(ModuleContext ctx);
}

public sealed class CoreServices
{
    public required Customers Customers { get; init; }
    public required Line Line { get; init; }
    public required Ai Ai { get; init; }
}

public sealed class ModuleContext
{
    public required string Id { get; init; }
    public required Db Db { get; init; }
    /// <summary>/api/m/&lt;id&gt; — login required.</summary>
    public required ApiRouter Router { get; init; }
    /// <summary>/p/&lt;id&gt; — no login.</summary>
    public required ApiRouter PublicRouter { get; init; }
    public required CoreServices Core { get; init; }
    /// <summary>Folder for files of this business (pictures).</summary>
    public required string DataDir { get; init; }
    /// <summary>Another database of this business (see IAppModule.ExtraDbs); the module migrates it itself.</summary>
    public required Func<string, Db> OpenDb { get; init; }
    /// <summary>False while an admin has switched the module off (routes check this themselves; background work must ask).</summary>
    public required Func<bool> IsEnabled { get; init; }
    /// <summary>Is this feature of the module (see IAppModule.Features) switched on?</summary>
    public required Func<string, bool> FeatureOn { get; init; }
    public Guard RequireAdmin => Guards.Admin;
}

public sealed class ModuleHost
{
    // pages and scripts must be revalidated (cheap 304), or a browser mixes an updated page with stale cached modules
    public static void NoCache(Microsoft.AspNetCore.StaticFiles.StaticFileResponseContext ctx) => ctx.Context.Response.Headers.CacheControl = "no-cache";

    private readonly Db _coreDb;
    private readonly List<(IAppModule mod, Db db)> _loaded = [];

    private readonly Func<string, bool> _allowed; // may this business use the module (subscription)?

    public ModuleHost(Db coreDb, Func<string, bool>? allowed = null) { _coreDb = coreDb; _allowed = allowed ?? (_ => true); }

    public IEnumerable<IAppModule> All => _loaded.Select(x => x.mod);

    public bool IsEnabled(string id) => _allowed(id) && (_coreDb.Get("SELECT enabled FROM modules WHERE id = ?", id)?.Truthy("enabled") ?? false);

    public bool FeatureOn(string id, string key) => _coreDb.Get("SELECT value FROM settings WHERE [key] = ?", $"feature:{id}:{key}")?.Str("value") == "1";

    public void Load(IEndpointRouteBuilder app, IEnumerable<IAppModule> modules, CoreServices core, string dataDir, Func<string, Db> openDb)
    {
        var all = modules.ToList();
        foreach (var mod in all)
        {
            try
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(mod.Id, "^[a-z0-9_-]+$")) throw new Exception("invalid module id");
                if (mod.Id is "core" or "platform" || all.Any(x => x.ExtraDbs.ContainsKey(mod.Id))) throw new Exception("module id is taken");
                if (_coreDb.Get("SELECT id FROM modules WHERE id = ?", mod.Id) is null) _coreDb.InsertIgnore("modules", ("id", mod.Id));
                var db = openDb(mod.Id);
                db.Migrate(mod.Migrations);

                Guard gate = _ => Task.FromResult<IResult?>(IsEnabled(mod.Id) ? null : ApiRouter.Json(new { error = "โมดูลถูกปิดใช้งาน" }, 404));
                var router = new ApiRouter(app, $"/api/m/{mod.Id}", Guards.Auth, gate);
                var pub = new ApiRouter(app, $"/p/{mod.Id}", gate);
                mod.Setup(new ModuleContext { Id = mod.Id, Db = db, Router = router, PublicRouter = pub, Core = core, DataDir = dataDir, OpenDb = openDb, IsEnabled = () => IsEnabled(mod.Id), FeatureOn = key => FeatureOn(mod.Id, key) });
                _loaded.Add((mod, db));
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[module] failed to load {mod.Id} ({dataDir}): {e}");
            }
        }
    }

    public void MapAdmin(IEndpointRouteBuilder app)
    {
        var r = new ApiRouter(app, "/api/modules", Guards.Auth);
        r.Get("/", _ => _loaded.Where(x => _allowed(x.mod.Id)).Select(x => new
        {
            id = x.mod.Id, name = x.mod.Name, icon = x.mod.Icon, version = x.mod.Version, description = x.mod.Description,
            menu = x.mod.Menu.Where(i => !x.mod.Features.Any(f => f.MenuPath == i.path && !FeatureOn(x.mod.Id, f.Key))).ToList(),
            features = x.mod.Features.Select(f => new { key = f.Key, name = f.Name, description = f.Description, enabled = FeatureOn(x.mod.Id, f.Key) }).ToList(),
            customer_group = x.mod.CustomerGroup, enabled = IsEnabled(x.mod.Id),
        }).ToList());
        r.Put("/{id}", Guards.Admin, req =>
        {
            var id = req.Param("id");
            if (!_allowed(id) || !_loaded.Any(x => x.mod.Id == id)) throw new HttpError(404, "ไม่พบโมดูล");
            _coreDb.Run("UPDATE modules SET enabled = ? WHERE id = ?", J.Truthy(req.Body["enabled"]) ? 1 : 0, id);
            return null;
        });
        r.Put("/{id}/features/{key}", Guards.Admin, req =>
        {
            string id = req.Param("id"), key = req.Param("key");
            if (!_allowed(id) || !_loaded.Any(x => x.mod.Id == id && x.mod.Features.Any(f => f.Key == key))) throw new HttpError(404, "ไม่พบฟีเจอร์");
            _coreDb.PutSetting($"feature:{id}:{key}", J.Truthy(req.Body["enabled"]) ? "1" : "0");
            return null;
        });
    }
}
