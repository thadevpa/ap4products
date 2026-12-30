// One business (กิจการ) that uses the system: its own database schemas, login, customers, LINE, AI key and module instances,
// served by its own request pipeline. Nothing is shared between two businesses, so a module cannot mix up their data.
//   owner (AP4 itself)  schemas core, rental, rooms, gps       files in data/                Id 0
//   subscriber          schemas t<id>_core, t<id>_rental ...   files in data/tenants/<id>/
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Ap4.Core;

public sealed class TenantHost
{
    public long Id { get; }
    public Db CoreDb { get; }
    public Auth Auth { get; }
    public ModuleHost Modules { get; }
    public RequestDelegate Pipeline { get; }

    private readonly Line _line;
    static readonly object BuildLock = new();

    /// <param name="allowed">May this business use the module right now? null = all modules.</param>
    /// <param name="publicPath">Prefix of links that work without login, e.g. /t/shop1 ("" for the owner).</param>
    /// <param name="mapExtra">More routes for this business only.</param>
    public TenantHost(IServiceProvider services, DbServer server, long id, string dataDir, IEnumerable<Type> moduleTypes,
        Func<string, bool>? allowed = null, string publicPath = "", Func<string>? defaultPublicUrl = null, Action<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, TenantHost>? mapExtra = null)
    {
        Id = id;
        CoreDb = server.Open("core", id);
        CoreDb.Migrate(CoreSchema.Migrations);
        Auth = new Auth(CoreDb, id == 0 ? "" : $"t{id}.");
        var core = new CoreServices
        {
            Customers = new Customers(CoreDb),
            Line = new Line(CoreDb, publicPath, defaultPublicUrl),
            Ai = new Ai(CoreDb, useServerKey: id == 0), // the key on the server is the owner's
        };
        _line = core.Line;
        Modules = new ModuleHost(CoreDb, allowed);

        lock (BuildLock)
        {
            var app = new ApplicationBuilder(services);
            app.UseRouting();
            app.UseEndpoints(e =>
            {
                Auth.Map(e);
                core.Customers.Map(new ApiRouter(e, "/api/customers", Guards.Auth));
                core.Line.Map(e);
                core.Ai.Map(e);
                Modules.Load(e, moduleTypes.OrderBy(t => t.FullName).Select(t => (IAppModule)Activator.CreateInstance(t)!), core, dataDir, name => server.Open(name, id));
                Modules.MapAdmin(e);
                mapExtra?.Invoke(e, this);
            });
            app.Run(http => ApiRouter.Json(new { error = "ไม่พบ API" }, 404).ExecuteAsync(http));
            Pipeline = app.Build();
        }
    }

    public string PublicUrl() => _line.PublicUrl() ?? "";

    public Task Handle(HttpContext http)
    {
        http.Items[Auth.ItemKey] = Auth; // Guards.Auth checks the login of this business only
        return Pipeline(http);
    }
}
