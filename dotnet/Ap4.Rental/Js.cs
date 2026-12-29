// Small JavaScript-semantics helpers used by the rental port (on top of Ap4.Core.J).
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rental;

internal static class Js
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Options for JSON text stored in the database (close to JSON.stringify: no spaces, Thai and &lt;&gt;&amp; not escaped).</summary>
    public static readonly JsonSerializerOptions Store = new(J.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>JSON.stringify(node)</summary>
    public static string Stringify(JsonNode? n) => n is null ? "null" : n.ToJsonString(Store);
    public static string Stringify(object? v) => v is JsonNode n ? Stringify(n) : JsonSerializer.Serialize(v, Store);

    /// <summary>Any value -> a JsonNode backed by a parsed JsonElement (safe to pass to the J.* helpers).</summary>
    public static JsonNode? Node(object? v) => JsonNode.Parse(Stringify(v));

    /// <summary>JSON.parse(text) (throws on invalid JSON, like the JS code).</summary>
    public static JsonNode? Parse(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException e) { throw new Exception(e.Message); }
    }

    /// <summary>A JS number bound as an SQLite parameter: NaN -> NULL (what SQLite does with NaN), whole -> integer.</summary>
    public static object? Bind(double d) => double.IsNaN(d) ? null : J.Num(d);

    /// <summary>A JS number in a JSON response: NaN/Infinity -> null (JSON.stringify), whole -> integer.</summary>
    public static object? Out(double d) => double.IsNaN(d) || double.IsInfinity(d) ? null : J.Num(d);

    /// <summary>A number as a JsonNode (whole -> integer, NaN/Infinity -> null).</summary>
    public static JsonNode? NumNode(double d) => double.IsNaN(d) || double.IsInfinity(d) ? null
        : d == Math.Floor(d) && Math.Abs(d) < 9e15 ? JsonValue.Create((long)d) : JsonValue.Create(d);

    /// <summary>Number(obj[k]) where a missing key (undefined) gives NaN.</summary>
    public static double NumProp(JsonNode? obj, string k) =>
        obj is JsonObject o && o.TryGetPropertyValue(k, out var v) ? J.Number(v) : double.NaN;

    /// <summary>JS truthiness of a number.</summary>
    public static bool Truthy(double d) => d != 0 && !double.IsNaN(d);

    /// <summary>/^\d{4}-\d{2}-\d{2}$/ (ASCII digits, no trailing newline).</summary>
    public static readonly Regex IsoRx = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z");
    /// <summary>typeof s === 'string' &amp;&amp; /^\d{4}-\d{2}-\d{2}$/.test(s)</summary>
    public static bool IsDateStr(JsonNode? n) => J.ToPlain(n) is string s && IsoRx.IsMatch(s);
    public static bool IsDateStr(object? v) => (v is JsonNode n ? J.ToPlain(n) : v) is string s && IsoRx.IsMatch(s);
    /// <summary>/^\d{4}-\d{2}-\d{2}$/.test(v) (value coerced with String(v)).</summary>
    public static bool IsDateCoerced(object? v) => IsoRx.IsMatch(v is null ? "null" : J.Str(v));

    /// <summary>Local today as YYYY-MM-DD.</summary>
    public static string Today() => DateTime.Now.ToString("yyyy-MM-dd", Inv);

    /// <summary>s.padStart(n, '0') with n = ToLength(Number(x)).</summary>
    public static string PadStart(string s, double n, char c = '0')
    {
        var len = double.IsNaN(n) || n <= 0 ? 0 : n > 1000 ? 1000 : (int)Math.Floor(n);
        return s.Length >= len ? s : s.PadLeft(len, c);
    }

    /// <summary>new Date(y, m, 0).getDate()</summary>
    public static int DaysIn(double y, double m)
    {
        var d = new DateTime((int)Math.Truncate(y), 1, 1).AddMonths((int)Math.Truncate(m));
        return d.AddDays(-1).Day;
    }

    /// <summary>Whole-number id for lookups (customers.get(Number(x))): non-whole/NaN -> null.</summary>
    public static long? WholeId(double d) => double.IsNaN(d) || double.IsInfinity(d) || d != Math.Floor(d) ? null : (long)d;

    /// <summary>JS property key of a value (String(v)).</summary>
    public static string Key(object? v) => v is null ? "null" : J.Str(v);

    /// <summary>Is k a canonical array index (JS orders these keys first, ascending)?</summary>
    public static bool IsIndexKey(string k)
    {
        if (k.Length == 0 || k.Length > 10) return false;
        if (k == "0") return true;
        if (k[0] is < '1' or > '9') return false;
        foreach (var ch in k) if (ch is < '0' or > '9') return false;
        return ulong.Parse(k, Inv) < 4294967295UL;
    }

    /// <summary>Order of Object.keys() for keys inserted in this order.</summary>
    public static IEnumerable<string> KeyOrder(IEnumerable<string> keys)
    {
        var list = keys.ToList();
        return list.Where(IsIndexKey).OrderBy(k => ulong.Parse(k, Inv)).Concat(list.Where(k => !IsIndexKey(k)));
    }
}

/// <summary>A plain JS object used as a map: keeps insertion order, serialised with JS key order.</summary>
internal sealed class JsMap<T>
{
    readonly Dictionary<string, T> _map = new(StringComparer.Ordinal);
    readonly List<string> _order = [];

    public bool TryGet(string k, out T v) => _map.TryGetValue(k, out v!);
    public T this[string k]
    {
        get => _map[k];
        set { if (!_map.ContainsKey(k)) _order.Add(k); _map[k] = value; }
    }
    public T GetOrAdd(string k, Func<T> make)
    {
        if (!_map.TryGetValue(k, out var v)) { v = make(); this[k] = v; }
        return v;
    }
    public IEnumerable<string> Keys => Js.KeyOrder(_order);
    public Dictionary<string, object?> ToJson(Func<T, object?> f)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var k in Keys) d[k] = f(_map[k]);
        return d;
    }
}
