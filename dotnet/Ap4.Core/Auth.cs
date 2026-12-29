// Login (session cookie "sid"), first-run setup, change password, user admin.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace Ap4.Core;

public sealed class Auth
{
    const int SessionDays = 30;
    private readonly Db _db;
    private readonly ConcurrentDictionary<string, (int count, long until)> _failures = new();

    /// <summary>HttpContext.Items key of the Auth that serves the request.</summary>
    public const string ItemKey = "ap4.auth";
    private readonly string _tokenPrefix;
    /// <summary>More data for /api/auth/status (subscription state), given the logged-in user.</summary>
    public Func<Row, object?>? Account { get; set; }

    /// <param name="tokenPrefix">Start of every session token of this business: it tells which business a cookie belongs to.</param>
    public Auth(Db db, string tokenPrefix = "") { _db = db; _tokenPrefix = tokenPrefix; }

    public static object? PublicUser(Row? u) => u is null ? null : new
    {
        id = u.Long("id"), username = u.Str("username"), display_name = u.Str("display_name"), role = u.Str("role"), active = u.Truthy("active"),
    };

    public Row? SessionUser(HttpContext http)
    {
        var token = http.Request.Cookies["sid"];
        if (string.IsNullOrEmpty(token)) return null;
        return _db.Get(@"SELECT u.* FROM sessions s JOIN users u ON u.id = s.user_id
                         WHERE s.token = ? AND s.expires_at > ? AND u.active = 1", token, J.NowMs());
    }

    /// <summary>Guard: login required (sets req.User).</summary>
    public Task<IResult?> RequireAuth(Req req)
    {
        var u = SessionUser(req.Http);
        if (u is null) return Task.FromResult<IResult?>(ApiRouter.Json(new { error = "ต้องเข้าสู่ระบบ" }, 401));
        req.User = u;
        return Task.FromResult<IResult?>(null);
    }

    /// <summary>Middleware for /api: mutating requests must come from our own fetch helper (CSRF guard on top of SameSite cookies).</summary>
    public static async Task CsrfGuard(HttpContext http, Func<Task> next)
    {
        var m = http.Request.Method;
        if (http.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m) && !HttpMethods.IsOptions(m)
            && http.Request.Headers["x-app"] != "1")
        {
            await ApiRouter.Json(new { error = "คำขอไม่ถูกต้อง" }, 403).ExecuteAsync(http);
            return;
        }
        await next();
    }

    void StartSession(HttpContext http, long userId)
    {
        var token = _tokenPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _db.Run("DELETE FROM sessions WHERE expires_at < ?", J.NowMs());
        _db.Run("INSERT INTO sessions (token, user_id, expires_at) VALUES (?, ?, ?)", token, userId, J.NowMs() + SessionDays * 86_400_000L);
        http.Response.Headers.Append("Set-Cookie", $"sid={token}; HttpOnly; SameSite=Lax; Path=/; Max-Age={SessionDays * 86400}{SecureFlag(http)}");
    }

    // over https the session cookie is never sent back over plain http
    static string SecureFlag(HttpContext http) => http.Request.IsHttps ? "; Secure" : "";

    long UserCount() => _db.ScalarLong("SELECT COUNT(*) AS n FROM users");

    public void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
    {
        var r = new ApiRouter(app, "/api/auth");
        r.Get("/status", req =>
        {
            var u = SessionUser(req.Http);
            return new { needsSetup = UserCount() == 0, user = PublicUser(u), account = u is null ? null : Account?.Invoke(u) };
        });

        // First run only: create the first admin account.
        r.Post("/setup", req =>
        {
            if (UserCount() > 0) throw new HttpError(400, "ระบบถูกตั้งค่าแล้ว");
            var username = J.Str(req.Body["username"]); var password = J.Str(req.Body["password"]); var display = J.Str(req.Body["display_name"]);
            if (username == "" || password == "" || password.Length < 6) throw new HttpError(400, "กรอกชื่อผู้ใช้และรหัสผ่านอย่างน้อย 6 ตัว");
            var res = _db.Run("INSERT INTO users (username, password_hash, display_name, role) VALUES (?, ?, ?, 'admin')",
                username.Trim(), Scrypt.HashPassword(password), display != "" ? display : username);
            StartSession(req.Http, res.LastInsertRowid);
            return null;
        });

        r.Post("/login", req =>
        {
            var ip = req.Http.Connection.RemoteIpAddress?.ToString() ?? "";
            _failures.TryGetValue(ip, out var f);
            if (f.until > J.NowMs()) throw new HttpError(429, "ลองผิดหลายครั้ง กรุณารอสักครู่");
            var u = _db.Get("SELECT * FROM users WHERE username = ? AND active = 1", J.Trim(req.Body["username"]));
            if (u is null || !Scrypt.VerifyPassword(J.Str(req.Body["password"]), u.Str("password_hash")))
            {
                var count = f.count + 1;
                _failures[ip] = (count, count >= 5 ? J.NowMs() + 60_000 : 0);
                throw new HttpError(401, "ชื่อผู้ใช้หรือรหัสผ่านไม่ถูกต้อง");
            }
            _failures.TryRemove(ip, out _);
            StartSession(req.Http, u.Long("id"));
            return new { user = PublicUser(u) };
        });

        r.Post("/logout", req =>
        {
            var token = req.Http.Request.Cookies["sid"];
            if (!string.IsNullOrEmpty(token)) _db.Run("DELETE FROM sessions WHERE token = ?", token);
            req.Http.Response.Headers.Append("Set-Cookie", $"sid=; HttpOnly; SameSite=Lax; Path=/; Max-Age=0{SecureFlag(req.Http)}");
            return null;
        });

        r.Post("/password", Guards.Auth, req =>
        {
            if (!Scrypt.VerifyPassword(J.Str(req.Body["current"]), req.User!.Str("password_hash"))) throw new HttpError(400, "รหัสผ่านเดิมไม่ถูกต้อง");
            var pw = J.Str(req.Body["next"]);
            if (pw.Length < 6) throw new HttpError(400, "รหัสผ่านใหม่อย่างน้อย 6 ตัว");
            _db.Run("UPDATE users SET password_hash = ? WHERE id = ?", Scrypt.HashPassword(pw), req.User.Long("id"));
            return null;
        });

        // ---- user admin ----
        var users = new ApiRouter(app, "/api/users", Guards.Auth, Guards.Admin);
        users.Get("/", _ => _db.All("SELECT * FROM users ORDER BY id").Select(PublicUser).ToList());
        users.Post("/", req =>
        {
            var username = J.Str(req.Body["username"]); var password = J.Str(req.Body["password"]); var display = J.Str(req.Body["display_name"]);
            if (username == "" || password.Length < 6) throw new HttpError(400, "กรอกชื่อผู้ใช้และรหัสผ่านอย่างน้อย 6 ตัว");
            try
            {
                var res = _db.Run("INSERT INTO users (username, password_hash, display_name, role) VALUES (?, ?, ?, ?)",
                    username.Trim(), Scrypt.HashPassword(password), display != "" ? display : username, J.Str(req.Body["role"]) == "admin" ? "admin" : "user");
                return PublicUser(_db.Get("SELECT * FROM users WHERE id = ?", res.LastInsertRowid));
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { throw new HttpError(400, "ชื่อผู้ใช้นี้มีอยู่แล้ว"); }
        });
        users.Put("/{id}", req =>
        {
            var id = req.ParamLong("id");
            var u = _db.Get("SELECT * FROM users WHERE id = ?", id) ?? throw new HttpError(404, "ไม่พบผู้ใช้");
            var b = req.Body;
            var role = J.Str(b["role"]);
            var activeGiven = J.Has(b, "active") && b["active"] is not null;
            var active = J.Truthy(b["active"]);
            if (id == req.User!.Long("id") && (role == "user" || (activeGiven && J.ToPlain(b["active"]) is false)))
                throw new HttpError(400, "ลดสิทธิ์หรือปิดบัญชีตัวเองไม่ได้");
            _db.Run("UPDATE users SET display_name = ?, role = ?, active = ? WHERE id = ?",
                b["display_name"] is null ? u.Str("display_name") : J.Str(b["display_name"]),
                role is "admin" or "user" ? role : u.Str("role"),
                activeGiven ? (active ? 1 : 0) : u.Long("active"), id);
            var password = J.Str(b["password"]);
            if (password != "")
            {
                if (password.Length < 6) throw new HttpError(400, "รหัสผ่านอย่างน้อย 6 ตัว");
                _db.Run("UPDATE users SET password_hash = ? WHERE id = ?", Scrypt.HashPassword(password), id);
                _db.Run("DELETE FROM sessions WHERE user_id = ?", id);
            }
            if (J.ToPlain(b["active"]) is false) _db.Run("DELETE FROM sessions WHERE user_id = ?", id);
            return PublicUser(_db.Get("SELECT * FROM users WHERE id = ?", id));
        });
    }
}
