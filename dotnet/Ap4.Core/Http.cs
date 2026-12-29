// Express-like routing on top of ASP.NET Core endpoints.
//   var r = new ApiRouter(app, "/api/m/rental", Guards.Auth);
//   r.Get("/cars/{id}", req => ...);                 // return any object -> JSON (null -> { ok: true })
//   r.Put("/settings", Guards.Admin, req => ...);    // extra guards per route
// Any exception becomes 400 { error: message }; throw new HttpError(404, "...") for another status.
// A handler may also return an IResult (files, redirects) which is executed as-is.
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Ap4.Core;

public sealed class HttpError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>One request, as the handlers see it.</summary>
public sealed class Req
{
    public HttpContext Http { get; }
    /// <summary>Parsed JSON body (empty object when there is none) — like req.body || {}.</summary>
    public JsonObject Body { get; private set; } = new();
    /// <summary>The logged-in user (set by Guards.Auth), columns of the users table.</summary>
    public Row? User { get; set; }

    private Req(HttpContext http) { Http = http; }

    public static async Task<Req> Create(HttpContext http)
    {
        var req = new Req(http);
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)
            && (http.Request.ContentType ?? "").Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            using var sr = new StreamReader(http.Request.Body);
            var text = await sr.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(text))
            {
                JsonNode? node;
                try { node = JsonNode.Parse(text); } catch { throw new HttpError(400, "JSON ไม่ถูกต้อง"); }
                if (node is JsonObject o) req.Body = o;
            }
        }
        return req;
    }

    public string Method => Http.Request.Method;
    /// <summary>Route value, e.g. {id} -> req.Param("id").</summary>
    public string Param(string name) => Http.Request.RouteValues.TryGetValue(name, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" : "";
    /// <summary>Number(req.params.x) (NaN -> 0).</summary>
    public long ParamLong(string name) { var d = J.Number(Param(name)); return J.IsNum(d) ? (long)d : 0; }
    public double ParamNum(string name) => J.Number(Param(name));
    /// <summary>req.query.x ('' when missing).</summary>
    public string Query(string name) => Http.Request.Query.TryGetValue(name, out var v) ? v.ToString() : "";
    public bool HasQuery(string name) => Http.Request.Query.ContainsKey(name);
    public string Header(string name) => Http.Request.Headers.TryGetValue(name, out var v) ? v.ToString() : "";
    /// <summary>req.protocol://req.get('host')</summary>
    public string Origin => $"{Http.Request.Scheme}://{Http.Request.Host}";
    public string Username => User?.Str("username") ?? "";
}

/// <summary>A guard returns null to continue, or a result to stop the request.</summary>
public delegate Task<IResult?> Guard(Req req);

public sealed class ApiRouter
{
    private readonly IEndpointRouteBuilder _app;
    private readonly string _prefix;
    private readonly Guard[] _guards;

    public ApiRouter(IEndpointRouteBuilder app, string prefix, params Guard[] guards)
    {
        _app = app; _prefix = prefix.TrimEnd('/'); _guards = guards;
    }

    public string Prefix => _prefix;
    public ApiRouter Sub(string prefix, params Guard[] guards) => new(_app, _prefix + prefix, [.. _guards, .. guards]);

    public void Get(string path, Func<Req, object?> fn) => Map("GET", path, [], r => Task.FromResult(fn(r)));
    public void Get(string path, Func<Req, Task<object?>> fn) => Map("GET", path, [], fn);
    public void Get(string path, Guard g, Func<Req, object?> fn) => Map("GET", path, [g], r => Task.FromResult(fn(r)));
    public void Get(string path, Guard g, Func<Req, Task<object?>> fn) => Map("GET", path, [g], fn);
    public void Post(string path, Func<Req, object?> fn) => Map("POST", path, [], r => Task.FromResult(fn(r)));
    public void Post(string path, Func<Req, Task<object?>> fn) => Map("POST", path, [], fn);
    public void Post(string path, Guard g, Func<Req, object?> fn) => Map("POST", path, [g], r => Task.FromResult(fn(r)));
    public void Post(string path, Guard g, Func<Req, Task<object?>> fn) => Map("POST", path, [g], fn);
    public void Put(string path, Func<Req, object?> fn) => Map("PUT", path, [], r => Task.FromResult(fn(r)));
    public void Put(string path, Func<Req, Task<object?>> fn) => Map("PUT", path, [], fn);
    public void Put(string path, Guard g, Func<Req, object?> fn) => Map("PUT", path, [g], r => Task.FromResult(fn(r)));
    public void Put(string path, Guard g, Func<Req, Task<object?>> fn) => Map("PUT", path, [g], fn);
    public void Delete(string path, Func<Req, object?> fn) => Map("DELETE", path, [], r => Task.FromResult(fn(r)));
    public void Delete(string path, Func<Req, Task<object?>> fn) => Map("DELETE", path, [], fn);
    public void Delete(string path, Guard g, Func<Req, object?> fn) => Map("DELETE", path, [g], r => Task.FromResult(fn(r)));
    public void Delete(string path, Guard g, Func<Req, Task<object?>> fn) => Map("DELETE", path, [g], fn);

    private void Map(string method, string path, Guard[] extra, Func<Req, Task<object?>> fn)
    {
        var guards = _guards.Concat(extra).ToArray();
        _app.MapMethods(_prefix + (path == "/" ? "" : path), [method], async (HttpContext http) =>
        {
            IResult result;
            try
            {
                var req = await Req.Create(http);
                IResult? stop = null;
                foreach (var g in guards) { stop = await g(req); if (stop is not null) break; }
                if (stop is not null) result = stop;
                else
                {
                    // a lambda that only does `return null;` binds to the Task overload and returns a null Task
                    var task = fn(req);
                    var r = task is null ? null : await task;
                    result = r is IResult ir ? ir : Json(r ?? new { ok = true });
                }
            }
            catch (HttpError e) { result = Json(new { error = e.Message }, e.Status); }
            catch (Exception e) { result = Json(new { error = e.Message }, 400); }
            await result.ExecuteAsync(http);
        });
    }

    public static IResult Json(object? value, int status = 200) => Results.Json(value, J.Options, "application/json; charset=utf-8", status);
}

/// <summary>Shared guards.</summary>
public static class Guards
{
    /// <summary>Login required; sets req.User. 401 when not logged in. Checked against the business that serves the request (TenantHost.Handle).</summary>
    public static readonly Guard Auth = req => req.Http.Items[Core.Auth.ItemKey] is Core.Auth a
        ? a.RequireAuth(req) : Task.FromResult<IResult?>(ApiRouter.Json(new { error = "ต้องเข้าสู่ระบบ" }, 401));
    /// <summary>Admin only (use after Auth). 403 otherwise.</summary>
    public static readonly Guard Admin = req => Task.FromResult<IResult?>(req.User?.Str("role") == "admin" ? null : ApiRouter.Json(new { error = "เฉพาะผู้ดูแลระบบ" }, 403));
}
