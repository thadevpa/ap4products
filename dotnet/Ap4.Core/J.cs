// JSON + JavaScript-style coercion helpers, so ported code keeps the old Node behaviour
// (String(v ?? ''), Number(v), truthiness, `key in body`).
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Ap4.Core;

public static class J
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Serializer options for every API response: names exactly as written (snake_case keys), Thai not escaped.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = null,
        DictionaryKeyPolicy = null,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static string Serialize(object? v) => JsonSerializer.Serialize(v, Options);
    public static JsonNode? ToNode(object? v) => v is JsonNode n ? n.DeepClone() : JsonSerializer.SerializeToNode(v, Options);
    public static JsonObject ParseObject(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return new JsonObject();
        try { return JsonNode.Parse(s) as JsonObject ?? new JsonObject(); } catch { return new JsonObject(); }
    }
    public static JsonArray ParseArray(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return new JsonArray();
        try { return JsonNode.Parse(s) as JsonArray ?? new JsonArray(); } catch { return new JsonArray(); }
    }

    /// <summary>JsonValue -> string / double / bool / null.</summary>
    public static object? ToPlain(JsonNode? n)
    {
        if (n is not JsonValue v) return n;
        // parsed values wrap a JsonElement; values set from code (node["k"] = "x") wrap the CLR value
        if (!v.TryGetValue<JsonElement>(out var el)) el = JsonDocument.Parse(v.ToJsonString()).RootElement;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
    static object? Plain(object? v) => v is JsonNode n ? ToPlain(n) : v;

    /// <summary>`key in obj`</summary>
    public static bool Has(JsonObject? o, string key) => o is not null && o.ContainsKey(key);
    public static JsonNode? Get(JsonObject? o, string key) => o is not null && o.TryGetPropertyValue(key, out var n) ? n : null;

    /// <summary>JS number -> string (1250 -> "1250", 0.5 -> "0.5").</summary>
    public static string NumToString(double d) => double.IsNaN(d) ? "NaN" : d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(Inv) : d.ToString("R", Inv);

    /// <summary>JS String(v ?? '')</summary>
    public static string Str(object? v) => Plain(v) switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        double d => NumToString(d),
        long l => l.ToString(Inv),
        int i => i.ToString(Inv),
        JsonNode n => n.ToJsonString(),
        var o => Convert.ToString(o, Inv) ?? "",
    };
    /// <summary>String(v ?? '').trim()</summary>
    public static string Trim(object? v) => Str(v).Trim();

    /// <summary>JS Number(v): null/'' -> 0, 'abc' -> NaN, true -> 1.</summary>
    public static double Number(object? v)
    {
        switch (Plain(v))
        {
            case null: return 0;
            case bool b: return b ? 1 : 0;
            case double d: return d;
            case long l: return l;
            case int i: return i;
            case string s:
                s = s.Trim();
                if (s.Length == 0) return 0;
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(s[2..], NumberStyles.HexNumber, Inv, out var hx)) return hx;
                return double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, Inv, out var x) ? x : double.NaN;
            default: return double.NaN;
        }
    }
    /// <summary>Number(v) || 0</summary>
    public static double NumOr0(object? v) { var d = Number(v); return double.IsNaN(d) ? 0 : d; }
    /// <summary>Number(String(v).replace(/,/g, '')) (NaN possible)</summary>
    public static double NumNoComma(object? v) => Number(Str(v).Replace(",", ""));
    /// <summary>v === '' || v == null ? null : (Number(String(v).replace(/,/g,'')) || 0)</summary>
    public static double? MoneyOrNull(object? v)
    {
        var p = Plain(v);
        if (p is null || p is string { Length: 0 }) return null;
        var d = NumNoComma(p);
        return double.IsNaN(d) ? 0 : d;
    }
    public static bool IsNum(double d) => !double.IsNaN(d) && !double.IsInfinity(d);

    /// <summary>JS truthiness.</summary>
    public static bool Truthy(object? v) => Plain(v) switch
    {
        null => false,
        bool b => b,
        double d => d != 0 && !double.IsNaN(d),
        long l => l != 0,
        int i => i != 0,
        string s => s.Length > 0,
        _ => true,
    };

    /// <summary>Number -> boxed long when whole, else double (keeps JSON like the JS version: 3 not 3.0).</summary>
    public static object Num(double d) => d == Math.Floor(d) && Math.Abs(d) < 9e15 ? (object)(long)d : d;

    /// <summary>Math.round(n * 100) / 100 (JS rounding: halves go up).</summary>
    public static double Round2(double n) => Math.Floor(n * 100 + 0.5) / 100;
    public static double JsRound(double n) => Math.Floor(n + 0.5);

    /// <summary>JS (n).toLocaleString('en-US', { minimumFractionDigits: min, maximumFractionDigits: max })</summary>
    public static string Money(double n, int minFrac = 0, int maxFrac = 2)
    {
        var r = Math.Round(n, maxFrac, MidpointRounding.AwayFromZero);
        var fmt = "#,0" + (maxFrac > 0 ? "." + new string('0', minFrac) + new string('#', maxFrac - minFrac) : "");
        return r.ToString(fmt, Inv);
    }

    /// <summary>Current time in ms since epoch (Date.now()).</summary>
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Local date as YYYY-MM-DD.</summary>
    public static string TodayIso() => DateTime.Now.ToString("yyyy-MM-dd", Inv);
    public static bool IsIsoDate(string? s) => s is not null && System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{4}-\d{2}-\d{2}$");
}
