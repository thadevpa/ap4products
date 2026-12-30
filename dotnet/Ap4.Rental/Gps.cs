// GPS of the rental cars: copies the positions and the driving history of the customer's own account on the tracker
// provider's web site (axis888.com) into our own database (schema gps), and serves the map and history pages.
//   - read only: nothing is ever sent to the cars, only the login, the device list and the history are requested
//   - the site has no documented API; these are the calls its own pages make, so a change of the site can stop this
//   - the login is typed by an admin on the GPS page and kept in the rental settings ('gps'); it is never sent to a browser
//   - times are the local (Thai) time of the site, stored as seconds since 1970 of that clock
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rental;

/// <summary>Reads the JavaScript object literals the site returns ({id:1,name:"x"}: keys without quotes).</summary>
static class JsLiteral
{
    public static JsonNode? Parse(string s)
    {
        var i = 0;
        var v = Value(s, ref i, 0);
        Skip(s, ref i);
        return i == s.Length ? v : throw Bad(i);
    }
    static FormatException Bad(int i) => new($"unexpected text at {i}");
    static void Skip(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

    static JsonNode? Value(string s, ref int i, int depth)
    {
        Skip(s, ref i);
        if (i >= s.Length || depth > 20) throw Bad(i);
        var c = s[i];
        if (c is '"' or '\'') return Text(s, ref i);
        if (c == '[')
        {
            var a = new JsonArray();
            i++;
            while (true)
            {
                Skip(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return a; }
                a.Add(Value(s, ref i, depth + 1));
                Skip(s, ref i);
                if (i < s.Length && s[i] == ',') i++;
                else if (i >= s.Length || s[i] != ']') throw Bad(i);
            }
        }
        if (c == '{')
        {
            var o = new JsonObject();
            i++;
            while (true)
            {
                Skip(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                if (i >= s.Length) throw Bad(i);
                var key = s[i] is '"' or '\'' ? Text(s, ref i) : Word(s, ref i);
                Skip(s, ref i);
                if (key == "" || i >= s.Length || s[i] != ':') throw Bad(i);
                i++;
                o[key] = Value(s, ref i, depth + 1);
                Skip(s, ref i);
                if (i < s.Length && s[i] == ',') i++;
                else if (i >= s.Length || s[i] != '}') throw Bad(i);
            }
        }
        var w = Word(s, ref i);
        return w switch
        {
            "null" or "undefined" => null,
            "true" => true,
            "false" => false,
            _ when double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => throw Bad(i),
        };
    }
    static string Word(string s, ref int i)
    {
        var from = i;
        while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '$' or '-' or '+' or '.')) i++;
        return s[from..i];
    }
    static string Text(string s, ref int i)
    {
        var quote = s[i++];
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            var c = s[i++];
            if (c == quote) return sb.ToString();
            if (c != '\\' || i >= s.Length) { sb.Append(c); continue; }
            c = s[i++];
            if (c == 'u' && i + 4 <= s.Length && ushort.TryParse(s.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var u)) { sb.Append((char)u); i += 4; }
            else sb.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => c });
        }
        throw Bad(i);
    }
}

/// <summary>The site refused the user name or password: do not try again until they are changed.</summary>
sealed class GpsLoginException(string message) : Exception(message);

/// <summary>One logged-in session on the provider's site.</summary>
sealed class GpsSite(string user, string pass) : IDisposable
{
    static readonly string Base = (Environment.GetEnvironmentVariable("GPS_BASE") is { Length: > 0 } b ? b : "http://www.axis888.com").TrimEnd('/');
    const string TimeZone = "SE Asia Standard Time";
    readonly HttpClient _http = new(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true }) { Timeout = TimeSpan.FromSeconds(40) };
    long _userId;

    public void Dispose() => _http.Dispose();

    public async Task Login()
    {
        var url = Base + "/Login.aspx?language=th-TH";
        var page = await Read(await _http.GetAsync(url));
        var form = new Dictionary<string, string>();
        foreach (Match m in Regex.Matches(page, "<input[^>]*type=\"hidden\"[^>]*>"))
            if (Attr(m.Value, "name") is { Length: > 0 } name) form[name] = Attr(m.Value, "value");
        if (!form.ContainsKey("__VIEWSTATE") || !page.Contains("txtAccountPassword")) throw new Exception("หน้าล็อกอินของเว็บ GPS เปลี่ยนไป ต้องปรับโปรแกรมเชื่อมต่อ");
        form["txtUserName"] = user; form["txtAccountPassword"] = pass; form["btnLoginAccount"] = "";
        var res = await _http.PostAsync(url, new FormUrlEncodedContent(form));
        var at = res.RequestMessage?.RequestUri?.ToString() ?? "";
        var body = await Read(res);
        var ok = Regex.Match(at + "\n" + body, @"Monitor\.aspx\?id=(\d+)", RegexOptions.IgnoreCase);
        if (!ok.Success)
        {
            // the page defines loginFaild() etc. and calls one of them after a refused login
            if (Regex.IsMatch(body, @"(?<!function\s+)\bloginFaild\d*\s*\(\s*\)")) throw new GpsLoginException("เว็บ GPS ไม่รับชื่อผู้ใช้หรือรหัสผ่านนี้");
            throw new Exception("ล็อกอินเว็บ GPS ไม่สำเร็จ เว็บตอบกลับในรูปแบบที่ไม่รู้จัก");
        }
        _userId = long.Parse(ok.Groups[1].Value, CultureInfo.InvariantCulture);
    }
    static string Attr(string tag, string name) => WebUtility.HtmlDecode(Regex.Match(tag, $"\\b{name}=\"([^\"]*)\"").Groups[1].Value);
    static async Task<string> Read(HttpResponseMessage res)
    {
        using (res)
        {
            if (!res.IsSuccessStatusCode) throw new Exception($"เว็บ GPS ตอบกลับ {(int)res.StatusCode}");
            return await res.Content.ReadAsStringAsync();
        }
    }

    async Task<JsonObject> Call(string method, string args)
    {
        var text = await Read(await _http.PostAsync($"{Base}/Ajax/DevicesAjax.asmx/{method}", new StringContent(args, Encoding.UTF8, "application/json")));
        try
        {
            var d = J.Str((JsonNode.Parse(text) as JsonObject)?["d"]);
            return d == "" ? new JsonObject() : JsLiteral.Parse(d) as JsonObject ?? new JsonObject();
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw new Exception("อ่านข้อมูลจากเว็บ GPS ไม่ได้ รูปแบบข้อมูลอาจเปลี่ยนไป"); }
    }
    static List<JsonObject> Devices(JsonObject o) => [.. (o["devices"] as JsonArray ?? []).OfType<JsonObject>()];

    public async Task<List<JsonObject>> Positions() => Devices(await Call("GetDevicesByUserID", $"{{UserID:{_userId},isFirst:true,TimeZones:'{TimeZone}',DeviceID:0}}"));

    /// <summary>One page of history from start on; next = where to go on, null at the end.</summary>
    public async Task<(List<JsonObject> points, string? next)> History(long device, string start, string end)
    {
        var o = await Call("GetDevicesHistory", $"{{DeviceID:{device},Start:'{start}',End:'{end}',TimeZone:'{TimeZone}',ShowLBS:0}}");
        var list = Devices(o);
        var last = J.Str(o["lastDeviceUtcDate"]);
        return (list, list.Count == 0 || string.CompareOrdinal(last, start) <= 0 ? null : last);
    }
}

public sealed class Gps
{
    const string SettingsKey = "gps";
    const int FirstDays = 30;         // history copied when a car is first seen
    const int RecheckDays = 3;        // once a day: trackers send late what they recorded without a signal
    const double MovingKmh = 3;       // slower is GPS noise
    const long StopSeconds = 5 * 60;  // standing longer than this ends a trip
    static readonly TimeSpan Every = TimeSpan.FromSeconds(double.TryParse(Environment.GetEnvironmentVariable("GPS_POLL_SECONDS"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 60);
    static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(Every.TotalSeconds < 10 ? 5 : 1000); // between requests: go easy on the site
    static readonly long NewAfter = Every.TotalSeconds < 10 ? 1 : 5 * 60; // copy new history once there is this much of it

    internal static readonly string[] Migrations =
    [
        """
        CREATE TABLE devices (
             id BIGINT NOT NULL PRIMARY KEY,          -- device id of the provider
             name NVARCHAR(MAX) NOT NULL DEFAULT '', model NVARCHAR(MAX) NOT NULL DEFAULT '',
             car_id BIGINT,                          -- rental cars.id
             car_manual BIGINT NOT NULL DEFAULT 0,   -- 1 = chosen by staff (also "none")
             lat FLOAT, lng FLOAT, speed FLOAT, course FLOAT, odo FLOAT, ign BIGINT, volt FLOAT,
             t BIGINT,                               -- time of the position
             stop_min BIGINT,                        -- minutes standing, by the provider
             listed BIGINT NOT NULL DEFAULT 1,       -- 0 = no longer in the account
             synced BIGINT,                          -- history copied up to here
             rechecked NVARCHAR(MAX) NOT NULL DEFAULT '',      -- date of the last re-read of the latest days
             back_at BIGINT, back_to BIGINT         -- older history still to copy: from back_at up to back_to
           );
           CREATE TABLE points (
             device_id BIGINT NOT NULL, t BIGINT NOT NULL,
             lat FLOAT NOT NULL, lng FLOAT NOT NULL, speed FLOAT NOT NULL, course FLOAT, odo FLOAT, ign BIGINT, volt FLOAT,
             PRIMARY KEY (device_id, t)
           );
           CREATE TABLE days (                        -- made from points
             device_id BIGINT NOT NULL, date NVARCHAR(40) NOT NULL,
             km FLOAT NOT NULL, move_min BIGINT NOT NULL, max_speed FLOAT NOT NULL, trips BIGINT NOT NULL,
             first_t BIGINT, last_t BIGINT, points BIGINT NOT NULL,
             PRIMARY KEY (device_id, date)
           );
        """,
    ];

    sealed record Point(long T, double Lat, double Lng, double Speed, double Course, double Odo, long? Ign, double? Volt);
    sealed record Trip(long Start, long End, double Km, double MaxSpeed, int From, int To);

    readonly Db _rental, _db;
    readonly ModuleContext _ctx;
    readonly SemaphoreSlim _busy = new(1, 1); // one conversation with the site at a time
    GpsSite? _site;
    string _siteKey = "";
    string _error = "", _okAt = "";
    bool _refused;
    volatile int _wake;
    const int MaxRefused = 5;                 // then wait 10 minutes: every business reaches the site from this server's address
    int _badLogins; DateTime _tryAgain;

    Gps(ModuleContext ctx)
    {
        _ctx = ctx; _rental = ctx.Db;
        _db = ctx.OpenDb("gps");
        _db.Migrate(Migrations);
    }

    public static void Setup(ModuleContext ctx)
    {
        var g = new Gps(ctx);
        g.Map(ctx.Router.Sub("/gps"));
        if (BackgroundJobs.Enabled) _ = Task.Run(g.Loop);
    }

    // ---------- helpers ----------
    static long ToT(DateTime d) => (long)(DateTime.SpecifyKind(d, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;
    static DateTime FromT(long t) => DateTime.UnixEpoch.AddSeconds(t);
    static string Text(long t) => FromT(t).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    static string DateOf(long t) => FromT(t).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    static long? ParseT(string s) => DateTime.TryParseExact(s, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year >= 2010 ? ToT(d) : null;
    /// <summary>Now on the site's clock (Thailand has no summer time), whatever the time zone of the server.</summary>
    static long Now() => ToT(DateTime.UtcNow.AddHours(7));

    JsonObject Settings() => J.ParseObject(_rental.Get("SELECT value FROM settings WHERE [key] = ?", SettingsKey)?.Str("value"));
    bool Ready(JsonObject s) => J.Truthy(J.Get(s, "enabled")) && J.Str(J.Get(s, "user")) != "" && J.Str(J.Get(s, "pass")) != "";

    /// <summary>"1-13.9-0" -> ignition on, 13.9 V (older trackers only send the first part).</summary>
    static (long? ign, double? volt) Context(string s)
    {
        var p = s.Split('-');
        long? ign = p[0] is "0" or "1" ? long.Parse(p[0], CultureInfo.InvariantCulture) : null;
        double? volt = p.Length > 1 && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
        return (ign, volt);
    }
    static Point? ToPoint(JsonObject o, string contextKey)
    {
        double lat = J.Number(o["latitude"]), lng = J.Number(o["longitude"]);
        if (ParseT(J.Str(o["deviceUtcDate"])) is not long t || !J.IsNum(lat) || !J.IsNum(lng) || (Math.Abs(lat) < 0.01 && Math.Abs(lng) < 0.01)) return null;
        var (ign, volt) = Context(J.Str(o[contextKey]));
        return new(t, lat, lng, J.NumOr0(o["speed"]), J.NumOr0(o["course"]), J.NumOr0(o["distance"]), ign, volt);
    }

    // ---------- copying ----------
    async Task<GpsSite> Site(JsonObject s, bool fresh = false)
    {
        string user = J.Str(J.Get(s, "user")), pass = J.Str(J.Get(s, "pass")), key = user + "\n" + pass;
        if (_site is not null && _siteKey == key && !fresh) return _site;
        _site?.Dispose();
        _site = null;
        var site = new GpsSite(user, pass);
        try { await site.Login(); } catch { site.Dispose(); throw; }
        (_site, _siteKey) = (site, key);
        return site;
    }

    async Task<int> Positions(JsonObject s, bool fresh = false)
    {
        var known = _site is not null && !fresh;
        var list = await (await Site(s, fresh)).Positions();
        if (list.Count == 0 && known) list = await (await Site(s, true)).Positions(); // the session has ended
        if (list.Count == 0) throw new Exception("ล็อกอินได้ แต่ไม่พบรถในบัญชี GPS นี้");
        SavePositions(list);
        return list.Count;
    }

    static readonly Regex PlateRe = new(@"(\d?[ก-ฮ]{1,3})[\s-]*(\d{1,4})(?!\d)");
    static string Plate(string s) { var m = PlateRe.Match(s); return m.Success ? m.Groups[1].Value + m.Groups[2].Value : ""; }

    void SavePositions(List<JsonObject> list)
    {
        var cars = _rental.All("SELECT id, name, plate FROM cars WHERE active = 1");
        long? CarOf(string name)
        {
            var p = Plate(name);
            if (p == "") return null;
            var hit = cars.Where(c => Plate(c.Str("plate")) == p || Plate(c.Str("name")) == p).ToList();
            return hit.Count == 1 ? hit[0].Long("id") : null;
        }
        var start = Now() - FirstDays * 86400L;
        _db.Tx(() =>
        {
            _db.Run("UPDATE devices SET listed = 0 WHERE listed = 1");
            foreach (var o in list)
            {
                var id = (long)J.NumOr0(o["id"]);
                if (id <= 0) continue;
                var name = J.Str(o["name"]).Trim();
                _db.InsertIgnore("devices", ("id", id), ("synced", start));
                _db.Run("UPDATE devices SET listed = 1, name = ?, model = ?, car_id = CASE WHEN car_manual = 1 THEN car_id ELSE ? END WHERE id = ?", name, J.Str(o["modelName"]), CarOf(name), id);
                if (ToPoint(o, "dataContext") is { } p)
                    _db.Run("UPDATE devices SET lat = ?, lng = ?, speed = ?, course = ?, odo = ?, ign = ?, volt = ?, t = ?, stop_min = ? WHERE id = ?",
                        p.Lat, p.Lng, p.Speed, p.Course, p.Odo, p.Ign, p.Volt, p.T, (long)J.NumOr0(o["stopTimeMinute"]), id);
            }
        });
    }

    /// <summary>Copies [from, to] of one car, page by page. Returns the time of the last point.</summary>
    async Task<long?> Copy(JsonObject s, long device, long from, long to)
    {
        long? last = null;
        string start = Text(from), end = Text(to);
        for (var page = 0; page < 200; page++)
        {
            var (points, next) = await (await Site(s)).History(device, start, end);
            var good = points.Select(o => ToPoint(o, "ct")).OfType<Point>().Where(p => p.T <= to + 60).ToList();
            if (good.Count > 0) { SavePoints(device, good); last = Math.Max(last ?? 0, good.Max(p => p.T)); }
            await Task.Delay(Pause);
            if (next is null) break;
            start = next;
        }
        return last;
    }

    void SavePoints(long device, List<Point> list) => _db.Tx(() =>
    {
        var dates = new HashSet<string>();
        // many rows per statement: a page of history holds hundreds of points
        var have = _db.All("SELECT t FROM points WHERE device_id = ? AND t BETWEEN ? AND ?", device, list.Min(p => p.T), list.Max(p => p.T)).Select(r => r.Long("t")).ToHashSet();
        foreach (var part in list.Where(p => have.Add(p.T)).Chunk(200))
        {
            _db.Run($"INSERT INTO points (device_id, t, lat, lng, speed, course, odo, ign, volt) VALUES {string.Join(",", Enumerable.Repeat("(?,?,?,?,?,?,?,?,?)", part.Length))}",
                [.. part.SelectMany(p => new object?[] { device, p.T, p.Lat, p.Lng, p.Speed, p.Course, p.Odo, p.Ign, p.Volt })]);
            foreach (var p in part) dates.Add(DateOf(p.T));
        }
        // the first kilometres of a day count from the last point before it, so the day after a changed one is redone too
        foreach (var d in dates.SelectMany(d => new[] { d, DateOf(ParseT(d)!.Value + 86400) }).ToHashSet()) SaveDay(device, d);
    });

    (Point? before, List<Point> points) DayPoints(long device, string date)
    {
        var from = ParseT(date)!.Value;
        static Point P(Row r) => new(r.Long("t"), r.Dbl("lat"), r.Dbl("lng"), r.Dbl("speed"), r.Dbl("course"), r.Dbl("odo"), r.LongN("ign"), r.DblN("volt"));
        var before = _db.Get("SELECT TOP 1 * FROM points WHERE device_id = ? AND t < ? ORDER BY t DESC", device, from);
        return (before is null ? null : P(before), [.. _db.All("SELECT * FROM points WHERE device_id = ? AND t >= ? AND t < ? ORDER BY t", device, from, from + 86400).Select(P)]);
    }

    /// <summary>Kilometres between two points by the tracker's own odometer; 0 when it was reset or jumped.</summary>
    static double Km(Point? a, Point b)
    {
        if (a is null) return 0;
        var d = b.Odo - a.Odo;
        return d > 0 && d <= 5 + (b.T - a.T) / 3600.0 * 200 ? d : 0;
    }

    /// <summary>Trips of a day: from the first moving point until the car stands for StopSeconds.</summary>
    static List<Trip> Trips(List<Point> p)
    {
        var list = new List<Trip>();
        int start = -1, last = -1;
        void Close()
        {
            if (start < 0) return;
            // the point before the first moving one is where it left; the one after the last is where it stopped
            var a = start > 0 && p[start].T - p[start - 1].T <= StopSeconds && (list.Count == 0 || list[^1].To < start) ? start - 1 : start;
            var b = last + 1 < p.Count && p[last + 1].T - p[last].T <= StopSeconds ? last + 1 : last;
            double km = 0, max = 0;
            for (var i = a; i <= b; i++) { if (i > a) km += Km(p[i - 1], p[i]); max = Math.Max(max, p[i].Speed); }
            if (b > a && km >= 0.1) list.Add(new(p[a].T, p[b].T, km, max, a, b));
            start = -1;
        }
        for (var i = 0; i < p.Count; i++)
        {
            if (p[i].Speed < MovingKmh) continue;
            if (start >= 0 && p[i].T - p[last].T > StopSeconds) Close();
            if (start < 0) start = i;
            last = i;
        }
        Close();
        return list;
    }

    void SaveDay(long device, string date)
    {
        var (before, p) = DayPoints(device, date);
        if (p.Count == 0) return;
        double km = Km(before, p[0]);
        for (var i = 1; i < p.Count; i++) km += Km(p[i - 1], p[i]);
        var trips = Trips(p);
        _db.Upsert("days", [("device_id", device), ("date", date)],
            ("km", Math.Round(km, 2)), ("move_min", trips.Sum(t => t.End - t.Start) / 60), ("max_speed", p.Max(x => x.Speed)), ("trips", trips.Count),
            ("first_t", trips.Count > 0 ? trips[0].Start : null), ("last_t", trips.Count > 0 ? trips[^1].End : null), ("points", p.Count));
    }

    /// <summary>Copies new history of every car, then older history while there is time left.</summary>
    async Task History(JsonObject s, DateTime until)
    {
        var today = DateOf(Now());
        foreach (var d in _db.All("SELECT * FROM devices WHERE listed = 1 ORDER BY synced"))
        {
            if (DateTime.UtcNow > until) return;
            long id = d.Long("id"), from = d.LongN("synced") ?? Now() - FirstDays * 86400L, now = Now();
            if (from > now - 2 * 86400 && d.Str("rechecked") != today)
            {
                from = Math.Min(from, now - RecheckDays * 86400L);
                _db.Run("UPDATE devices SET rechecked = ? WHERE id = ?", today, id);
            }
            else if ((d.LongN("t") ?? 0) < from + NewAfter) continue; // nothing new
            // day by day, so a stop in between loses little
            while (from < now && DateTime.UtcNow <= until)
            {
                var to = Math.Min(from + 86400, now);
                var last = await Copy(s, id, from, to);
                from = to < now ? to : Math.Max(from, last ?? from);
                _db.Run("UPDATE devices SET synced = ? WHERE id = ? AND COALESCE(synced, 0) < ?", from, id, from);
                if (to >= now) break;
            }
        }
        while (DateTime.UtcNow <= until && _db.Get("SELECT TOP 1 id, back_at, back_to FROM devices WHERE listed = 1 AND back_at IS NOT NULL ORDER BY back_to - back_at DESC") is { } b)
        {
            // newest day first
            long to = b.Long("back_to"), from = Math.Max(b.Long("back_at"), to - 86400);
            if (to > b.Long("back_at")) await Copy(s, b.Long("id"), from, to);
            _db.Run(from <= b.Long("back_at") ? "UPDATE devices SET back_at = NULL, back_to = NULL WHERE id = ? AND back_to = ?" : "UPDATE devices SET back_to = " + from.ToString(CultureInfo.InvariantCulture) + " WHERE id = ? AND back_to = ?", b.Val("id"), to);
        }
    }

    async Task Loop()
    {
        while (true)
        {
            var next = DateTime.UtcNow + Every;
            try
            {
                var s = Settings();
                if (_ctx.IsEnabled() && Ready(s) && !_refused)
                {
                    await _busy.WaitAsync();
                    try
                    {
                        await Positions(s);
                        await History(s, next);
                        (_error, _okAt) = ("", Text(Now()));
                    }
                    finally { _busy.Release(); }
                }
            }
            catch (GpsLoginException e) { _refused = true; _error = e.Message; }
            catch (Exception e)
            {
                _error = Friendly(e);
                Console.Error.WriteLine($"[gps] {e.Message}");
                _site?.Dispose(); _site = null;
                next = DateTime.UtcNow + Every * 3;
            }
            _wake = 0;
            while (DateTime.UtcNow < next && _wake == 0) await Task.Delay(500);
        }
    }
    static string Friendly(Exception e) => e is HttpRequestException or TaskCanceledException ? "ติดต่อเว็บ GPS ไม่ได้ ระบบจะลองใหม่เอง" : e.Message;

    // ---------- API ----------
    object SettingsJson()
    {
        var s = Settings();
        return new { user = J.Str(J.Get(s, "user")), has_pass = J.Str(J.Get(s, "pass")) != "", enabled = J.Truthy(J.Get(s, "enabled")) };
    }

    void Map(ApiRouter r)
    {
        Dictionary<long, string> CarNames() => _rental.All("SELECT id, name FROM cars").ToDictionary(c => c.Long("id"), c => c.Str("name"));
        Row Device(long id) => _db.Get("SELECT * FROM devices WHERE id = ?", id) ?? throw new HttpError(404, "ไม่พบอุปกรณ์ GPS");
        static string DateArg(string s) => ParseT(s) is not null && s.Length == 10 ? s : throw new Exception("วันที่ไม่ถูกต้อง");

        r.Get("", _ =>
        {
            var s = Settings();
            var names = CarNames();
            var now = Now();
            var today = _db.All("SELECT device_id, km FROM days WHERE date = ?", DateOf(now)).ToDictionary(x => x.Long("device_id"), x => x.Dbl("km"));
            var left = _db.All("SELECT synced, back_at, back_to FROM devices WHERE listed = 1").Sum(d =>
                Math.Max(0, (now - (d.LongN("synced") ?? now)) / 86400) + (d.LongN("back_at") is long a ? (d.Long("back_to") - a + 86399) / 86400 : 0));
            return new
            {
                configured = J.Str(J.Get(s, "user")) != "" && J.Str(J.Get(s, "pass")) != "", enabled = J.Truthy(J.Get(s, "enabled")), error = _error, ok_at = _okAt, history_days_left = left,
                devices = _db.All("SELECT * FROM devices WHERE listed = 1 ORDER BY name").Select(d =>
                {
                    var car = d.LongN("car_id");
                    if (car is long c && !names.ContainsKey(c)) car = null; // the car was deleted
                    return new
                    {
                        id = d.Long("id"), name = d.Str("name"), car_id = car, car_name = car is long n ? names[n] : "", car_manual = d.Truthy("car_manual"),
                        lat = d.DblN("lat"), lng = d.DblN("lng"), speed = d.DblN("speed"), course = d.DblN("course"), odo = d.DblN("odo"), ign = d.LongN("ign"), volt = d.DblN("volt"),
                        at = d.LongN("t") is long t ? Text(t) : null, age_min = d.LongN("t") is long a ? Math.Max(0, (now - a) / 60) : (long?)null, stop_min = d.LongN("stop_min"),
                        today_km = today.GetValueOrDefault(d.Long("id")),
                    };
                }).ToList(),
            };
        });

        r.Get("/settings", _ctx.RequireAdmin, _ => SettingsJson());
        // saves only a login that works, so the message is shown right away
        r.Put("/settings", _ctx.RequireAdmin, async Task<object?> (Req req) =>
        {
            var s = Settings();
            string user = J.Trim(J.Get(req.Body, "user")), pass = J.Str(J.Get(req.Body, "pass"));
            if (user == "") throw new Exception("กรอกชื่อผู้ใช้ของเว็บ GPS");
            if (pass == "")
            {
                if (user != J.Str(J.Get(s, "user")) || J.Str(J.Get(s, "pass")) == "") throw new Exception("กรอกรหัสผ่านของเว็บ GPS");
                pass = J.Str(J.Get(s, "pass"));
            }
            var o = new JsonObject { ["user"] = user, ["pass"] = pass, ["enabled"] = J.Truthy(J.Get(req.Body, "enabled")) };
            void Save() => _rental.PutSetting(SettingsKey, o.ToJsonString());
            if (!J.Truthy(o["enabled"])) { Save(); _error = ""; return new { cars = 0 }; }
            if (!await _busy.WaitAsync(TimeSpan.FromSeconds(75))) throw new Exception("ระบบกำลังดึงข้อมูลอยู่ ลองอีกครั้งในอีกสักครู่");
            try
            {
                if (DateTime.UtcNow < _tryAgain) throw new Exception($"ใส่รหัสผิดหลายครั้ง กรุณารออีก {Math.Ceiling((_tryAgain - DateTime.UtcNow).TotalMinutes)} นาทีแล้วลองใหม่");
                int n;
                try { n = await Positions(o, fresh: true); _badLogins = 0; }
                catch (GpsLoginException) when (++_badLogins >= MaxRefused) { (_badLogins, _tryAgain) = (0, DateTime.UtcNow.AddMinutes(10)); throw; }
                catch (Exception e) { throw new Exception(Friendly(e)); }
                Save();
                (_refused, _error, _okAt) = (false, "", Text(Now()));
                return new { cars = n };
            }
            finally { _busy.Release(); _wake = 1; }
        });
        r.Delete("/settings", _ctx.RequireAdmin, _ =>
        {
            _rental.Run("DELETE FROM settings WHERE [key] = ?", SettingsKey); // the copied history stays
            _error = "";
            return null;
        });
        r.Post("/backfill", _ctx.RequireAdmin, req =>
        {
            var from = ParseT(DateArg(J.Str(J.Get(req.Body, "from"))))!.Value;
            var now = Now();
            if (from >= now) throw new Exception("เลือกวันที่ในอดีต");
            if (from < now - 366L * 86400) throw new Exception("ดึงย้อนหลังได้ไม่เกิน 1 ปี");
            var n = _db.Run(@"UPDATE devices SET back_at = ?, back_to = COALESCE((SELECT MIN(t) FROM points p WHERE p.device_id = devices.id), synced)
                WHERE listed = 1 AND COALESCE((SELECT MIN(t) FROM points p WHERE p.device_id = devices.id), synced) > ?", from, from).Changes;
            _wake = 1;
            return new { cars = n };
        });
        r.Put("/devices/{id}", req =>
        {
            var d = Device(req.ParamLong("id"));
            var v = J.Get(req.Body, "car_id");
            long? car = J.Truthy(v) ? _rental.Get("SELECT id FROM cars WHERE id = ?", Js.Bind(J.Number(v)))?.Long("id") ?? throw new Exception("ไม่พบรถ") : null;
            _db.Tx(() =>
            {
                if (car is not null) _db.Run("UPDATE devices SET car_id = NULL, car_manual = 1 WHERE car_id = ? AND listed = 1 AND id <> ?", car, d.Val("id"));
                _db.Run("UPDATE devices SET car_id = ?, car_manual = 1 WHERE id = ?", car, d.Val("id"));
            });
            return null;
        });

        // one day of one car: the route and its trips
        r.Get("/devices/{id}/day/{date}", req =>
        {
            var d = Device(req.ParamLong("id"));
            var date = DateArg(req.Param("date"));
            var (_, p) = DayPoints(d.Long("id"), date);
            static string Hm(long t) => FromT(t).ToString("HH:mm", CultureInfo.InvariantCulture);
            var trips = Trips(p);
            return new
            {
                name = d.Str("name"), date, day = _db.Get("SELECT * FROM days WHERE device_id = ? AND date = ?", d.Val("id"), date),
                points = p.Select(x => new object[] { Hm(x.T), x.Lat, x.Lng, x.Speed, x.Course }).ToList(),
                trips = trips.Select((t, i) => new
                {
                    start = Hm(t.Start), end = Hm(t.End), minutes = (t.End - t.Start) / 60, km = Math.Round(t.Km, 1), max_speed = t.MaxSpeed, from = t.From, to = t.To,
                    stop_after = i + 1 < trips.Count ? (trips[i + 1].Start - t.End) / 60 : (long?)null,
                }).ToList(),
            };
        });
        // kilometres per car and day of a month
        r.Get("/month/{year}/{month}", req =>
        {
            double y = req.ParamNum("year"), m = req.ParamNum("month");
            if (!(y >= 2010 && y <= 2200 && m >= 1 && m <= 12)) throw new Exception("ปี/เดือนไม่ถูกต้อง");
            var ym = $"{(int)y:0000}-{(int)m:00}";
            var names = CarNames();
            var days = _db.All("SELECT * FROM days WHERE date >= ? AND date <= ? ORDER BY date", ym + "-01", ym + "-31").ToLookup(x => x.Long("device_id"));
            return new
            {
                year = (int)y, month = (int)m, days = DateTime.DaysInMonth((int)y, (int)m),
                devices = _db.All("SELECT id, name, car_id FROM devices ORDER BY name").Where(d => days.Contains(d.Long("id"))).Select(d => new
                {
                    id = d.Long("id"), name = d.Str("name"), car_id = d.LongN("car_id"), car_name = d.LongN("car_id") is long c ? names.GetValueOrDefault(c, "") : "",
                    days = days[d.Long("id")].Select(x => new { day = int.Parse(x.Str("date")[8..], CultureInfo.InvariantCulture), km = x.Dbl("km"), move_min = x.Long("move_min"), max_speed = x.Dbl("max_speed"), trips = x.Long("trips") }).ToList(),
                }).ToList(),
            };
        });
    }
}
