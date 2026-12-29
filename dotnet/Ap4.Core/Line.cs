// LINE Messaging API (an Official Account bot) shared by all modules.
//
// How a customer gets linked: staff create a 6-digit code for the customer (valid 7 days); the
// customer adds the bot as a friend and sends the code; the webhook (POST /line/webhook) matches it
// and stores the customer's LINE userId. Modules then call core.Line.Push(customerId, messages).
// Needs a public https URL for the webhook (and for links inside messages), see docs/LINE.md.
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Builder;

namespace Ap4.Core;

public sealed record PushMeta(string module = "", string @ref = "", string kind = "", string summary = "", string user = "");

/// <summary>A picture someone sent to the bot (in its own chat, or in a group the bot is in).</summary>
public sealed record LineImage(string MessageId, string UserId, string DisplayName, bool InGroup);

/// <summary>Options for <see cref="Line.DocMessage"/> (a Flex invoice / receipt / reminder card).</summary>
public sealed class DocOptions
{
    public string Company { get; init; } = "";
    public string Title { get; init; } = "";
    public string Color { get; init; } = "#1d4ed8";
    /// <summary>[label, value, color?] — null entries are skipped.</summary>
    public List<string?[]?> Rows { get; init; } = [];
    public string AmountLabel { get; init; } = "";
    public double Amount { get; init; }
    public (string bank, string no, string name)? Account { get; init; }
    public string Footnote { get; init; } = "";
    public (string label, string url)? Button { get; init; }
    public string Alt { get; init; } = "";
}

public sealed class Line
{
    static readonly string ApiBase = Environment.GetEnvironmentVariable("LINE_API_BASE") is { Length: > 0 } b ? b : "https://api.line.me";
    // message content (pictures) is served from another host than the rest of the API
    static readonly string DataBase = new[] { "LINE_DATA_API_BASE", "LINE_API_BASE" }.Select(Environment.GetEnvironmentVariable).FirstOrDefault(x => !string.IsNullOrEmpty(x)) ?? "https://api-data.line.me";
    const int CodeDays = 7;
    static readonly string[] Keys = ["channel_secret", "channel_access_token", "public_url", "bot_basic_id", "bot_name"];
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly Db _db;
    private readonly string _path;               // "" or /t/<code>: which business a public link or webhook belongs to
    private readonly Func<string>? _defaultUrl;  // used while this business has no public_url of its own
    public Line(Db db, string path = "", Func<string>? defaultUrl = null) { _db = db; _path = path; _defaultUrl = defaultUrl; }
    string BaseUrl() => J.Str(Settings()["public_url"]).TrimEnd('/') is { Length: > 0 } own ? own : (_defaultUrl?.Invoke() ?? "").TrimEnd('/');

    // modules that want pictures sent to the bot; a handler returns the reply for the sender (null = no reply)
    private readonly List<Func<LineImage, Task<string?>>> _imageHandlers = [];
    public void OnImage(Func<LineImage, Task<string?>> handler) => _imageHandlers.Add(handler);

    /// <summary>The picture of an image message. LINE keeps it only for a limited time, so save it.</summary>
    public async Task<byte[]> Content(string messageId)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, $"{DataBase}/v2/bot/message/{Uri.EscapeDataString(messageId)}/content");
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", J.Str(Settings()["channel_access_token"]));
        using var res = await Http.SendAsync(msg);
        if (res.StatusCode != System.Net.HttpStatusCode.OK) throw new Exception($"ดึงรูปจาก LINE ไม่ได้ ({(int)res.StatusCode})");
        return await res.Content.ReadAsByteArrayAsync();
    }

    async Task<string> DisplayName(JsonNode ev, string userId)
    {
        var source = ev["source"];
        var id = Uri.EscapeDataString(userId);
        var path = J.Str(source?["type"]) switch
        {
            "group" => $"/v2/bot/group/{Uri.EscapeDataString(J.Str(source?["groupId"]))}/member/{id}",
            "room" => $"/v2/bot/room/{Uri.EscapeDataString(J.Str(source?["roomId"]))}/member/{id}",
            _ => $"/v2/bot/profile/{id}",
        };
        try { return J.Str((await Call(path))["displayName"]); } catch { return ""; /* the name is optional */ }
    }

    /// <summary>Customers linked to a LINE account (one account can belong to several).</summary>
    public List<Row> CustomersOf(string lineUserId) => lineUserId == "" ? [] : _db.All(@"SELECT c.id, c.name FROM customer_line l
        JOIN customers c ON c.id = l.customer_id WHERE l.active = 1 AND l.line_user_id = ? ORDER BY c.id", lineUserId);

    /// <summary>Link by staff (without a code). Never replaces a link the customer already has.</summary>
    public bool LinkByStaff(long customerId, string lineUserId, string displayName, string user)
    {
        var n = _db.Run(@"INSERT INTO customer_line (customer_id, line_user_id, display_name, active, linked_at) VALUES (?, ?, ?, 1, datetime('now'))
                          ON CONFLICT(customer_id) DO NOTHING", customerId, lineUserId, displayName).Changes;
        if (n > 0) Log(customerId, lineUserId, "", "", "link", $"ผูกบัญชี {displayName} (โดยเจ้าหน้าที่ จากหน้าสลิป)", createdBy: user);
        return n > 0;
    }

    JsonObject Settings() => J.ParseObject(_db.Get("SELECT value FROM settings WHERE key = 'line'")?.Str("value"));
    void Save(JsonObject v) => _db.Run("INSERT INTO settings (key, value) VALUES ('line', ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value", v.ToJsonString());
    public bool IsConfigured() { var s = Settings(); return J.Truthy(s["channel_secret"]) && J.Truthy(s["channel_access_token"]); }

    async Task<JsonObject> Call(string path, string method = "GET", JsonNode? body = null, string? token = null)
    {
        var s = Settings();
        using var msg = new HttpRequestMessage(new HttpMethod(method), ApiBase + path);
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? J.Str(s["channel_access_token"]));
        if (body is not null) msg.Content = new StringContent(body.ToJsonString(J.Options), Encoding.UTF8, "application/json");
        using var res = await Http.SendAsync(msg);
        var text = await res.Content.ReadAsStringAsync();
        JsonObject data;
        try { data = string.IsNullOrEmpty(text) ? new JsonObject() : JsonNode.Parse(text) as JsonObject ?? new JsonObject(); }
        catch { data = new JsonObject { ["message"] = text }; }
        if (!res.IsSuccessStatusCode)
        {
            var detail = string.Join("; ", (data["details"] as JsonArray ?? []).Select(d => $"{J.Str(d?["property"])} {J.Str(d?["message"])}".Trim()));
            var m = J.Str(data["message"]);
            throw new Exception($"LINE {(int)res.StatusCode}: {(m != "" ? m : res.ReasonPhrase)}{(detail != "" ? $" ({detail})" : "")}");
        }
        return data;
    }

    void Log(long? customerId, string? lineUserId, string module, string @ref, string kind, string summary, string status = "ok", string error = "", string createdBy = "")
        => _db.Run(@"INSERT INTO line_messages (customer_id, line_user_id, module, ref, kind, summary, status, error, created_by)
                     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)", customerId, lineUserId, module, @ref, kind,
            summary.Length > 500 ? summary[..500] : summary, status, error.Length > 1000 ? error[..1000] : error, createdBy);

    public Row? LinkOf(long customerId) => _db.Get("SELECT * FROM customer_line WHERE customer_id = ? AND active = 1", customerId);
    public Dictionary<long, Row> LinksOf(IEnumerable<long?> ids)
    {
        var uniq = ids.Where(i => i is not null and not 0).Select(i => i!.Value).Distinct().ToList();
        if (uniq.Count == 0) return [];
        return _db.All($"SELECT * FROM customer_line WHERE active = 1 AND customer_id IN ({Db.Marks(uniq.Count)})", [.. uniq.Cast<object?>()])
            .ToDictionary(r => r.Long("customer_id"));
    }
    public Dictionary<long, Row> LinksOf(IEnumerable<long> ids) => LinksOf(ids.Select(i => (long?)i));

    /// <summary>When a message of this kind last reached the customer (UTC "yyyy-MM-dd HH:mm:ss"), or null.</summary>
    public string? LastSent(long customerId, string kind) =>
        _db.Get("SELECT created_at FROM line_messages WHERE customer_id = ? AND kind = ? AND status = 'ok' ORDER BY id DESC LIMIT 1", customerId, kind)?.Str("created_at");

    /// <summary>https base URL used for links inside messages; null when not set.</summary>
    public string? PublicUrl(string path = "")
    {
        var b = BaseUrl();
        return b == "" ? null : path == "" ? b : b + _path + path;
    }

    /// <summary>Push messages (JSON array of LINE message objects) to a linked customer.</summary>
    public async Task Push(long customerId, JsonArray messages, PushMeta meta)
    {
        if (!IsConfigured()) throw new Exception("ยังไม่ได้ตั้งค่า LINE (เมนู ตั้งค่าระบบ › LINE)");
        var link = LinkOf(customerId) ?? throw new Exception("ลูกค้ายังไม่ได้ผูกบัญชีไลน์");
        var userId = link.Str("line_user_id");
        try
        {
            await Call("/v2/bot/message/push", "POST", new JsonObject { ["to"] = userId, ["messages"] = messages.DeepClone() });
            Log(customerId, userId, meta.module, meta.@ref, meta.kind, meta.summary, createdBy: meta.user);
        }
        catch (Exception e)
        {
            Log(customerId, userId, meta.module, meta.@ref, meta.kind, meta.summary, "error", e.Message, meta.user);
            throw;
        }
    }

    // ---------- Flex "document" card ----------
    // LINE rejects empty text components, so every optional piece is only added when it has content.
    static string Clip(string? s, int n) { s ??= ""; return s.Length > n ? s[..(n - 1)] + "…" : s; }
    public static string Baht(double n) => J.Money(n, 2, 2);
    static string Or(string s, string dflt) => s == "" ? dflt : s;

    public static JsonObject DocMessage(DocOptions o)
    {
        JsonObject Text(string text, string size, params (string k, JsonNode? v)[] extra)
        {
            var t = new JsonObject { ["type"] = "text", ["text"] = text, ["size"] = size };
            foreach (var (k, v) in extra) t[k] = v;
            return t;
        }
        var rows = new JsonArray();
        foreach (var r in o.Rows)
        {
            if (r is null) continue;
            var label = r.ElementAtOrDefault(0) ?? ""; var value = r.ElementAtOrDefault(1) ?? ""; var color = r.ElementAtOrDefault(2);
            rows.Add(new JsonObject
            {
                ["type"] = "box", ["layout"] = "horizontal", ["spacing"] = "md", ["contents"] = new JsonArray(
                    Text(Or(Clip(label, 30), "-"), "sm", ("color", "#888888"), ("flex", 3), ("wrap", true)),
                    Text(Or(Clip(value, 80), "-"), "sm", ("color", string.IsNullOrEmpty(color) ? "#111111" : color), ("flex", 5), ("wrap", true), ("align", "end"))),
            });
        }
        var body = new JsonArray();
        if (o.Company != "") body.Add(Text(Clip(o.Company, 60), "xs", ("color", "#888888"), ("wrap", true)));
        body.Add(Text(Or(Clip(o.Title, 40), "-"), "xl", ("weight", "bold"), ("color", o.Color)));
        body.Add(new JsonObject { ["type"] = "separator", ["margin"] = "md" });
        body.Add(new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["margin"] = "md", ["spacing"] = "sm", ["contents"] = rows });
        body.Add(new JsonObject { ["type"] = "separator", ["margin"] = "md" });
        body.Add(new JsonObject
        {
            ["type"] = "box", ["layout"] = "horizontal", ["margin"] = "md", ["contents"] = new JsonArray(
                Text(Or(o.AmountLabel, "ยอดรวม"), "md", ("weight", "bold"), ("flex", 4)),
                Text($"{Baht(o.Amount)} บาท", "md", ("weight", "bold"), ("color", o.Color), ("align", "end"), ("flex", 5))),
        });
        if (o.Account is { } acc && (acc.bank != "" || acc.no != ""))
        {
            var box = new JsonArray(
                Text("ชำระโดยโอนเข้าบัญชี", "xs", ("color", "#888888")),
                Text(string.Join(" ", new[] { acc.bank, acc.no }.Where(x => x != "")), "sm", ("weight", "bold"), ("wrap", true)));
            if (acc.name != "") box.Add(Text($"ชื่อบัญชี {acc.name}", "xs", ("wrap", true)));
            body.Add(new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["margin"] = "lg", ["backgroundColor"] = "#F4F6F9", ["paddingAll"] = "10px", ["cornerRadius"] = "6px", ["contents"] = box });
        }
        if (o.Footnote != "") body.Add(Text(Clip(o.Footnote, 200), "xs", ("color", "#888888"), ("margin", "md"), ("wrap", true)));
        var bubble = new JsonObject { ["type"] = "bubble", ["body"] = new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["contents"] = body } };
        if (o.Button is { } btn && btn.url != "")
            bubble["footer"] = new JsonObject
            {
                ["type"] = "box", ["layout"] = "vertical", ["contents"] = new JsonArray(new JsonObject
                {
                    ["type"] = "button", ["style"] = "primary", ["color"] = o.Color,
                    ["action"] = new JsonObject { ["type"] = "uri", ["label"] = Clip(btn.label, 40), ["uri"] = btn.url },
                }),
            };
        return new JsonObject { ["type"] = "flex", ["altText"] = Clip(Or(o.Alt, o.Title), 400), ["contents"] = bubble };
    }

    // ---------- webhook ----------
    async Task Reply(string? token, string text)
    {
        try { await Call("/v2/bot/message/reply", "POST", new JsonObject { ["replyToken"] = token, ["messages"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }); }
        catch (Exception e) { Console.Error.WriteLine($"[line] reply failed: {e.Message}"); }
    }

    async Task HandleEvent(JsonNode ev)
    {
        var userId = J.Str(ev["source"]?["userId"]);
        if (userId == "") return;
        var type = J.Str(ev["type"]);
        var replyToken = J.Str(ev["replyToken"]);
        if (type == "unfollow") { _db.Run("UPDATE customer_line SET active = 0 WHERE line_user_id = ?", userId); return; }
        if (type == "follow")
        {
            _db.Run("UPDATE customer_line SET active = 1 WHERE line_user_id = ?", userId);
            var linked = _db.ScalarLong("SELECT COUNT(*) AS n FROM customer_line WHERE line_user_id = ?", userId);
            await Reply(replyToken, linked > 0
                ? "ยินดีต้อนรับกลับค่ะ ระบบจะส่งใบแจ้งหนี้/ใบเสร็จมาที่แชทนี้"
                : "สวัสดีค่ะ กรุณาพิมพ์ \"รหัสผูกบัญชี 6 หลัก\" ที่ได้รับจากเจ้าหน้าที่ เพื่อรับใบแจ้งหนี้และใบเสร็จทางไลน์");
            return;
        }
        if (type == "message" && J.Str(ev["message"]?["type"]) == "image" && J.Str(ev["message"]?["contentProvider"]?["type"]) != "external")
        {
            if (_imageHandlers.Count == 0) return;
            var group = J.Str(ev["source"]?["type"]) != "user";
            var img = new LineImage(J.Str(ev["message"]?["id"]), userId, await DisplayName(ev, userId), group);
            foreach (var h in _imageHandlers)
                if (await h(img) is { Length: > 0 } answer && !group) await Reply(replyToken, answer);
            return;
        }
        if (type == "message" && J.Str(ev["message"]?["type"]) == "text")
        {
            var m = Regex.Match(Regex.Replace(J.Str(ev["message"]?["text"]), @"\s+", ""), @"(?<!\d)(\d{6})(?!\d)");
            if (!m.Success) return;
            var code = _db.Get("SELECT * FROM line_link_codes WHERE code = ?", m.Groups[1].Value);
            if (code is null || code.Long("expires_at") < J.NowMs()) { await Reply(replyToken, "รหัสไม่ถูกต้องหรือหมดอายุแล้ว กรุณาขอรหัสใหม่จากเจ้าหน้าที่ค่ะ"); return; }
            var cust = _db.Get("SELECT name FROM customers WHERE id = ?", code.Long("customer_id"));
            var name = "";
            try { name = J.Str((await Call($"/v2/bot/profile/{Uri.EscapeDataString(userId)}"))["displayName"]); } catch { /* profile is optional */ }
            _db.Run(@"INSERT INTO customer_line (customer_id, line_user_id, display_name, active, linked_at) VALUES (?, ?, ?, 1, datetime('now'))
                      ON CONFLICT(customer_id) DO UPDATE SET line_user_id = excluded.line_user_id, display_name = excluded.display_name, active = 1, linked_at = excluded.linked_at",
                code.Long("customer_id"), userId, name);
            _db.Run("DELETE FROM line_link_codes WHERE code = ?", code.Str("code"));
            Log(code.Long("customer_id"), userId, "", "", "link", $"ผูกบัญชี {name}");
            await Reply(replyToken, $"ผูกบัญชีกับคุณ{cust?.Str("name")} เรียบร้อยแล้วค่ะ ต่อไปจะได้รับใบแจ้งหนี้และใบเสร็จทางแชทนี้");
        }
    }

    /// <summary>POST /line/webhook — public; verified by HMAC-SHA256 signature over the exact request bytes.</summary>
    public async Task Webhook(HttpContext http)
    {
        var s = Settings();
        using var ms = new MemoryStream();
        await http.Request.Body.CopyToAsync(ms);
        var body = ms.ToArray();
        var sig = http.Request.Headers["x-line-signature"].ToString();
        var secret = J.Str(s["channel_secret"]);
        var expected = secret == "" ? "" : Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));
        var a = Encoding.UTF8.GetBytes(sig); var b = Encoding.UTF8.GetBytes(expected);
        if (expected == "" || a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
        {
            await ApiRouter.Json(new { error = "invalid signature" }, 401).ExecuteAsync(http);
            return;
        }
        await ApiRouter.Json(new { ok = true }).ExecuteAsync(http); // answer LINE right away, then process
        await http.Response.CompleteAsync();
        JsonObject payload;
        try { payload = JsonNode.Parse(body) as JsonObject ?? new JsonObject(); } catch { return; }
        foreach (var ev in payload["events"] as JsonArray ?? [])
        {
            if (ev is null) continue;
            try { await HandleEvent(ev); } catch (Exception e) { Console.Error.WriteLine($"[line] event failed: {e}"); }
        }
    }

    // ---------- admin / staff API (/api/line, login required) ----------
    object Status(Req req)
    {
        var s = Settings();
        var pub = BaseUrl();
        var basic = J.Str(s["bot_basic_id"]);
        var b = pub != "" ? pub.TrimEnd('/') : req.Origin;
        return new
        {
            configured = IsConfigured(), public_url = pub, https = pub.StartsWith("https://"),
            webhook_url = $"{b}{_path}/line/webhook", bot_name = J.Str(s["bot_name"]), bot_basic_id = basic,
            add_friend_url = basic != "" ? $"https://line.me/R/ti/p/{Uri.EscapeDataString(basic)}" : "",
            linked = _db.ScalarLong("SELECT COUNT(*) AS n FROM customer_line WHERE active = 1"),
        };
    }

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/line/webhook", Webhook);
        var r = new ApiRouter(app, "/api/line", Guards.Auth);
        r.Get("/status", req => Status(req));
        r.Get("/settings", Guards.Admin, _ =>
        {
            var s = Settings();
            return new { public_url = J.Str(s["public_url"]), has_secret = J.Truthy(s["channel_secret"]), has_token = J.Truthy(s["channel_access_token"]) };
        });
        r.Put("/settings", Guards.Admin, async req =>
        {
            var b = req.Body;
            var s = Settings();
            // blank secret/token fields mean "keep the saved one"
            foreach (var k in new[] { "channel_secret", "channel_access_token" })
                if (J.ToPlain(b[k]) is string v && v.Trim() != "") s[k] = v.Trim();
            if (J.Has(b, "public_url"))
            {
                var u = J.Str(b["public_url"]).Trim().TrimEnd('/');
                if (u != "" && !Regex.IsMatch(u, @"^https?://[^\s/]+")) throw new Exception("URL สาธารณะไม่ถูกต้อง");
                s["public_url"] = u;
            }
            var token = J.Str(s["channel_access_token"]);
            if (token != "")
            {
                var info = await Call("/v2/bot/info", token: token); // also validates the token
                s["bot_basic_id"] = J.Str(info["basicId"]); s["bot_name"] = J.Str(info["displayName"]);
            }
            var save = new JsonObject();
            foreach (var k in Keys) if (s[k] is not null) save[k] = s[k]!.DeepClone();
            Save(save);
            return Status(req);
        });
        r.Get("/links", req => LinksOf(req.Query("ids").Split(',').Select(x => { var d = J.Number(x); return J.IsNum(d) ? (long?)d : null; })));
        r.Post("/customers/{id}/link-code", req =>
        {
            var id = req.ParamLong("id");
            var cust = _db.Get("SELECT id, name FROM customers WHERE id = ?", id) ?? throw new Exception("ไม่พบลูกค้า");
            _db.Run("DELETE FROM line_link_codes WHERE customer_id = ? OR expires_at < ?", id, J.NowMs());
            string code;
            do { code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6"); }
            while (_db.Get("SELECT 1 FROM line_link_codes WHERE code = ?", code) is not null);
            var expires = J.NowMs() + CodeDays * 86_400_000L;
            _db.Run("INSERT INTO line_link_codes (code, customer_id, expires_at) VALUES (?, ?, ?)", code, id, expires);
            var s = Settings();
            var basic = J.Str(s["bot_basic_id"]);
            return new
            {
                code, expires_at = expires, customer = cust.Str("name"),
                add_friend_url = basic != "" ? $"https://line.me/R/ti/p/{Uri.EscapeDataString(basic)}" : "",
                bot_basic_id = basic, bot_name = J.Str(s["bot_name"]),
            };
        });
        r.Delete("/customers/{id}/link", req => { _db.Run("DELETE FROM customer_line WHERE customer_id = ?", req.ParamLong("id")); return null; });
        r.Post("/customers/{id}/test", async req =>
        {
            await Push(req.ParamLong("id"), new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ทดสอบข้อความจากระบบ ✅ บัญชีไลน์นี้ผูกไว้สำหรับรับใบแจ้งหนี้และใบเสร็จ" }),
                new PushMeta(kind: "test", summary: "ข้อความทดสอบ", user: req.Username));
            return null;
        });
        r.Get("/linked", _ => _db.All(@"SELECT c.id, c.name, c.nickname, l.display_name, l.linked_at FROM customer_line l
            JOIN customers c ON c.id = l.customer_id WHERE l.active = 1 ORDER BY c.name"));
        // test page: a typed text, or a sample document card, to one linked customer (admin)
        r.Post("/send-test", Guards.Admin, async req =>
        {
            var b = req.Body;
            var id = (long)J.NumOr0(b["customer_id"]);
            if (id <= 0) throw new Exception("เลือกลูกค้าที่ผูกไลน์แล้ว");
            JsonObject msg;
            string summary;
            if (J.Str(b["kind"]) == "doc")
            {
                var s = Settings();
                msg = DocMessage(new DocOptions
                {
                    Company = J.Str(s["bot_name"]), Title = "ตัวอย่างใบแจ้งหนี้ (ทดสอบ)", Rows = [["เลขที่", "TEST-0001"], ["รายการ", "ค่าเช่า (ตัวอย่าง)"]],
                    AmountLabel = "ยอดชำระ", Amount = 1234.5, Footnote = "ข้อความทดสอบจากระบบ ไม่ต้องชำระเงิน", Alt = "ตัวอย่างใบแจ้งหนี้ (ทดสอบ)",
                    Button = PublicUrl() is { Length: > 0 } u ? ("เปิดระบบ", u) : null,
                });
                summary = "ทดสอบ: การ์ดเอกสารตัวอย่าง";
            }
            else
            {
                var text = J.Str(b["text"]).Trim();
                if (text == "") throw new Exception("พิมพ์ข้อความก่อน");
                if (text.Length > 5000) throw new Exception("ข้อความยาวเกิน 5,000 ตัวอักษร");
                msg = new JsonObject { ["type"] = "text", ["text"] = text };
                summary = "ทดสอบ: " + (text.Length > 60 ? text[..59] + "…" : text);
            }
            await Push(id, new JsonArray(msg), new PushMeta(kind: "test", summary: summary, user: req.Username));
            return null;
        });
        r.Get("/messages", req =>
        {
            var lim = J.NumOr0(req.Query("limit"));
            return _db.All(@"SELECT m.*, c.name AS customer_name FROM line_messages m LEFT JOIN customers c ON c.id = m.customer_id
                             ORDER BY m.id DESC LIMIT ?", (long)Math.Min(lim > 0 ? lim : 200, 1000));
        });
    }
}
