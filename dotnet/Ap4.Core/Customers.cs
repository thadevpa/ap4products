// Customer service. Modules never touch core.db directly; they get this through ctx.Core.Customers.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ap4.Core;

public sealed record CustomerUsage(string module, string label, long count);

public sealed class Customers
{
    public static readonly string[] Fields = ["name", "nickname", "phone", "id_card", "address", "note", "rent_type"];
    public static readonly string[] RentTypes = ["รายวัน", "รายเดือน"]; // ประเภทการเช่า ('' = ไม่ระบุ)
    static readonly Regex Ws = new(@"\s+");
    static readonly Regex KeyRx = new("^[a-z0-9_-]+$");

    public static string Clean(object? s) => Ws.Replace(J.Str(s), " ").Trim();
    /// <summary>normalise one field value (rent_type only accepts the known types)</summary>
    public static string Value(string f, object? v) { var s = Clean(v); return f == "rent_type" ? (RentTypes.Contains(s) ? s : "") : s; }

    private readonly Db _db;
    private readonly List<Func<long, IEnumerable<CustomerUsage>>> _usage = [];

    public Customers(Db db) { _db = db; }

    public Row? Get(long id) => _db.Get("SELECT * FROM customers WHERE id = ?", id);

    public Dictionary<long, Row> GetMany(IEnumerable<long?> ids)
    {
        var uniq = ids.Where(i => i is > 0 or < 0).Select(i => i!.Value).Distinct().ToList();
        if (uniq.Count == 0) return [];
        return Db.Chunk(uniq).SelectMany(part => _db.All($"SELECT * FROM customers WHERE id IN ({Db.Marks(part.Length)})", part))
            .ToDictionary(r => r.Long("id"));
    }
    public Dictionary<long, Row> GetMany(IEnumerable<long> ids) => GetMany(ids.Select(i => (long?)i));

    public List<Row> Search(string q = "", int limit = 50, string rentType = "", string group = "")
    {
        var like = $"%{Clean(q).Replace("[", "[[]")}%";
        var t = rentType == "none" ? "" : Value("rent_type", rentType);
        var where = new List<string> { "(LOWER(name) LIKE LOWER(?) OR LOWER(nickname) LIKE LOWER(?) OR LOWER(phone) LIKE LOWER(?))" };
        var args = new List<object?> { like, like, like };
        if (rentType != "") { where.Add("rent_type = ?"); args.Add(t); }
        if (group == "none") where.Add("groups = ''");
        else if (group != "") { where.Add("groups LIKE ?"); args.Add($"%,{group},%"); }
        args.Add(limit);
        return _db.All($"SELECT * FROM customers WHERE {string.Join(" AND ", where)} ORDER BY name, id OFFSET 0 ROWS FETCH NEXT ? ROWS ONLY", [.. args]);
    }

    /// <summary>data: field -> value (missing fields become '').</summary>
    public Row Create(IReadOnlyDictionary<string, object?> data)
    {
        var d = Fields.ToDictionary(f => f, f => Value(f, data.GetValueOrDefault(f)));
        if (d["name"] == "") throw new Exception("ต้องระบุชื่อลูกค้า");
        var r = _db.Run($"INSERT INTO customers ({string.Join(",", Fields)}) VALUES ({Db.Marks(Fields.Length)})", [.. Fields.Select(f => (object?)d[f])]);
        return Get(r.LastInsertRowid)!;
    }
    public Row Create(JsonObject body) => Create(body.ToDictionary(kv => kv.Key, kv => (object?)kv.Value));

    public Row? FindOrCreateByName(string? name)
    {
        var n = Clean(name);
        if (n == "") return null;
        return _db.Get("SELECT TOP 1 * FROM customers WHERE name = ? ORDER BY id", n) ?? Create(new Dictionary<string, object?> { ["name"] = n });
    }

    /// <summary>Updates only the fields given with non-empty values; used by modules to keep customer details current.</summary>
    public Row? Update(long id, IReadOnlyDictionary<string, object?> data)
    {
        if (Get(id) is null) return null;
        var keys = Fields.Where(f => data.ContainsKey(f) && Clean(data[f]) != "").ToList();
        if (keys.Count > 0)
            _db.Run($"UPDATE customers SET {string.Join(", ", keys.Select(k => $"{k} = ?"))}, updated_at = @utcnow WHERE id = ?",
                [.. keys.Select(k => (object?)Value(k, data[k])), id]);
        return Get(id);
    }

    /// <summary>Tag a customer as belonging to a module's group (e.g. 'rental'); safe to call repeatedly.</summary>
    public void AddGroup(long? id, string key)
    {
        if (id is null or 0 || !KeyRx.IsMatch(key)) return;
        _db.Run("UPDATE customers SET groups = CASE WHEN groups = '' THEN CONCAT(',', ?, ',') ELSE CONCAT(groups, ?, ',') END WHERE id = ? AND groups NOT LIKE ?",
            key, key, id, $"%,{key},%");
    }

    public void RegisterUsage(Func<long, IEnumerable<CustomerUsage>> fn) => _usage.Add(fn);
    public List<CustomerUsage> Usage(long id) => _usage.SelectMany(fn => fn(id) ?? []).Where(u => u.count > 0).ToList();

    // replace all groups from the customer form: ['rental', 'rooms'] -> ',rental,rooms,'
    void SetGroups(long id, JsonArray list)
    {
        var keys = list.Select(n => J.Str(n)).Where(k => KeyRx.IsMatch(k)).Distinct().ToList();
        _db.Run("UPDATE customers SET groups = ? WHERE id = ?", keys.Count > 0 ? $",{string.Join(",", keys)}," : "", id);
    }

    public void Map(ApiRouter r)
    {
        r.Get("/", req =>
        {
            var lim = J.NumOr0(req.Query("limit"));
            return Search(req.Query("q"), lim > 0 ? (int)lim : 500, req.Query("type"), req.Query("group"));
        });
        r.Get("/{id}", req =>
        {
            var c = Get(req.ParamLong("id")) ?? throw new HttpError(404, "ไม่พบลูกค้า");
            return c.Clone().With("usage", Usage(c.Long("id")));
        });
        r.Post("/", req =>
        {
            var c = Create(req.Body);
            if (req.Body["groups"] is JsonArray g) SetGroups(c.Long("id"), g);
            return Get(c.Long("id"));
        });
        r.Put("/{id}", req =>
        {
            var c = Get(req.ParamLong("id")) ?? throw new HttpError(404, "ไม่พบลูกค้า");
            var d = Fields.ToDictionary(f => f, f => J.Has(req.Body, f) ? Value(f, req.Body[f]) : c.Str(f));
            if (d["name"] == "") throw new HttpError(400, "ต้องระบุชื่อลูกค้า");
            _db.Run($"UPDATE customers SET {string.Join(", ", Fields.Select(f => $"{f} = ?"))}, updated_at = @utcnow WHERE id = ?",
                [.. Fields.Select(f => (object?)d[f]), c.Long("id")]);
            if (req.Body["groups"] is JsonArray g) SetGroups(c.Long("id"), g);
            return Get(c.Long("id"));
        });
        r.Delete("/{id}", req =>
        {
            var id = req.ParamLong("id");
            var used = Usage(id);
            if (used.Count > 0) throw new HttpError(400, "ลูกค้านี้ถูกใช้งานอยู่: " + string.Join(", ", used.Select(u => $"{u.label} ({u.count})")));
            _db.Run("DELETE FROM customers WHERE id = ?", id);
            return null;
        });
    }
}
