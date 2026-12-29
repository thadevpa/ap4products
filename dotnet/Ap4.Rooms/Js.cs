// Small JavaScript-semantics helpers used by the rooms routes (the top of routes.js:
// pad, iso, today, isDate, daysIn, round2, num/numOrNull, text, short, thai, fmtNum) plus JSON node access.
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rooms;

internal static class Js
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Like JSON.stringify for text stored in the database (no spaces, non-ASCII kept as-is).</summary>
    static readonly JsonSerializerOptions StoreOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static string Stringify(JsonNode n) => n.ToJsonString(StoreOptions);

    /// <summary>Invariant-culture string interpolation.</summary>
    public static string F(FormattableString f) => f.ToString(Inv);

    /// <summary>JsonNode -> string / double / bool / null (objects and arrays are returned as nodes).
    /// Works for parsed nodes and for nodes created with JsonValue.Create.</summary>
    public static object? P(JsonNode? n)
    {
        if (n is not JsonValue v) return n;
        switch (v.GetValueKind())
        {
            case JsonValueKind.String:
                return v.TryGetValue<string>(out var s) ? s : JsonSerializer.Deserialize<string>(v.ToJsonString());
            case JsonValueKind.Number:
                if (v.TryGetValue<double>(out var d)) return d;
                return double.Parse(v.ToJsonString(), NumberStyles.Float, Inv);
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            default: return null;
        }
    }

    /// <summary>obj[key] as a plain value (missing -> null).</summary>
    public static JsonNode? G(JsonNode? o, string key) => o is JsonObject jo && jo.TryGetPropertyValue(key, out var n) ? n : null;

    /// <summary>The string value when the node is a JSON string (for `=== 'x'` / includes / typeof checks), else null.</summary>
    public static string? StrictStr(JsonNode? n) => P(n) as string;

    public static bool Truthy(JsonNode? n) => J.Truthy(P(n));
    public static double Num(JsonNode? n) => J.Number(P(n));
    /// <summary>Number(o[key]) with undefined (missing key) -> NaN.</summary>
    public static double NumU(JsonNode? o, string key) => o is JsonObject jo && jo.ContainsKey(key) ? J.Number(P(jo[key])) : double.NaN;
    /// <summary>String(v ?? '')</summary>
    public static string Str(JsonNode? n) => J.Str(P(n));
    /// <summary>text(v) = String(v ?? '').trim()</summary>
    public static string Text(JsonNode? n) => J.Str(P(n)).Trim();
    /// <summary>x || 0 for a number.</summary>
    public static double Or0(double d) => J.Truthy(d) ? d : 0;

    /// <summary>numOrNull: '' / null -> null; Number(String(v).replace(/,/g, '')); NaN -> null.</summary>
    public static double? NumOrNull(JsonNode? n) => NumOrNullPlain(P(n));
    public static double? NumOrNullPlain(object? p)
    {
        if (p is JsonNode node) p = P(node);
        if (p is null || p is string { Length: 0 }) return null;
        var d = J.Number(J.Str(p).Replace(",", ""));
        return double.IsNaN(d) ? null : d;
    }

    /// <summary>A number as a JSON node, like JSON.stringify does it (NaN/Infinity -> null, -0 -> 0).</summary>
    public static JsonNode? NumNode(double d) => double.IsFinite(d) ? JsonValue.Create(d == 0 ? 0.0 : d) : null;

    /// <summary>A plain value (string / double / long / bool / node) as a JSON node.</summary>
    public static JsonNode? Node(object? v) => v switch
    {
        null => null,
        JsonNode n => n.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        long l => NumNode(l),
        int i => NumNode(i),
        double d => NumNode(d),
        _ => JsonValue.Create(Convert.ToString(v, Inv)),
    };

    /// <summary>A computed number for a JSON response (NaN/Infinity -> null like JSON.stringify, whole -> long).</summary>
    public static object? Out(double d) => double.IsFinite(d) ? J.Num(d) : null;

    /// <summary>Number(req.params.x) as an SQL argument (NaN binds as NULL).</summary>
    public static object? Arg(double d) => double.IsNaN(d) ? null : J.Num(d);

    /// <summary>a === b for a DB number and a JS number.</summary>
    public static bool Eq(object? a, double b) => a switch { long l => l == b, double d => d == b, int i => i == b, _ => false };

    // ---------- dates / formatting ----------
    static readonly Regex DateRx = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant);
    public static bool IsDate(object? v) => (v is JsonNode n ? P(n) : v) is string s && DateRx.IsMatch(s);
    public static string Pad2(long n) => n.ToString(Inv).PadLeft(2, '0');
    public static string Iso(DateTime d) => d.ToString("yyyy-MM-dd", Inv);
    public static string Today() => J.TodayIso();
    public static int DaysIn(long y, long m) => DateTime.DaysInMonth((int)y, (int)m);
    /// <summary>Math.round(Number(n) * 100) / 100</summary>
    public static double Round2(double n) => J.Round2(n);
    /// <summary>Math.round</summary>
    public static double Round(double n) => J.JsRound(n);
    /// <summary>JS string comparison (UTF-16 code units).</summary>
    public static int Cmp(string a, string b) => string.CompareOrdinal(a, b);

    /// <summary>Date.parse('YYYY-MM-DD') / 864e5 (UTC midnight, in days); NaN when not a valid date.
    /// Like V8, any day 1..31 is accepted and overflows into the next month.</summary>
    public static double DayNum(string? s)
    {
        if (s is null) return double.NaN;
        var m = DateRx.Match(s);
        if (!m.Success) return double.NaN;
        int y = int.Parse(s[..4], Inv), mo = int.Parse(s.Substring(5, 2), Inv), d = int.Parse(s.Substring(8, 2), Inv);
        if (y < 1 || mo < 1 || mo > 12 || d < 1 || d > 31) return double.NaN;
        return (new DateTime(y, mo, 1, 0, 0, 0, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalDays + d - 1;
    }
    /// <summary>Math.round((Date.parse(a) - Date.parse(b)) / 864e5)</summary>
    public static double DaysBetween(string? a, string? b) => Round(DayNum(a) - DayNum(b));

    public static readonly string[] MONTHS = ["มกราคม", "กุมภาพันธ์", "มีนาคม", "เมษายน", "พฤษภาคม", "มิถุนายน", "กรกฎาคม", "สิงหาคม", "กันยายน", "ตุลาคม", "พฤศจิกายน", "ธันวาคม"];
    public static readonly string[] ABBR = ["ม.ค.", "ก.พ.", "มี.ค.", "เม.ย.", "พ.ค.", "มิ.ย.", "ก.ค.", "ส.ค.", "ก.ย.", "ต.ค.", "พ.ย.", "ธ.ค."];
    /// <summary>arr[i] with JS out-of-range -> "undefined" (as it would print in a template string).</summary>
    public static string At(string[] arr, long i) => i >= 0 && i < arr.Length ? arr[i] : "undefined";

    /// <summary>short('2024-05-03') -> '3 พ.ค. 67'</summary>
    public static string Short(string s)
    {
        var p = s.Split('-').Select(x => J.Number(x)).ToArray();
        double y = p[0], m = p.Length > 1 ? p[1] : double.NaN, d = p.Length > 2 ? p[2] : double.NaN;
        var yy = J.NumToString((y + 543) % 100).PadLeft(2, '0');
        return $"{J.NumToString(d)} {(J.IsNum(m) && m == Math.Floor(m) ? At(ABBR, (long)m - 1) : "undefined")} {yy}";
    }
    /// <summary>thai('2024-05-03') -> '3 พ.ค. 2567' ('' when not a date)</summary>
    public static string Thai(object? v)
    {
        if (!IsDate(v)) return "";
        var s = (string)(v is JsonNode n ? P(n) : v)!;
        long y = long.Parse(s[..4], Inv), m = long.Parse(s.Substring(5, 2), Inv), d = long.Parse(s.Substring(8, 2), Inv);
        return F($"{d} {At(ABBR, m - 1)} {y + 543}");
    }
    /// <summary>Number(n).toLocaleString('en-US', { maximumFractionDigits: 2 })</summary>
    public static string FmtNum(double n) => J.Money(n, 0, 2);

    // ---------- misc ----------
    /// <summary>Number.prototype.toString(36) for a non-negative integer.</summary>
    public static string Base36(long v)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (v == 0) return "0";
        var sb = new StringBuilder();
        while (v > 0) { sb.Insert(0, digits[(int)(v % 36)]); v /= 36; }
        return sb.ToString();
    }

    /// <summary>Buffer.from(s, 'base64') for a string of [A-Za-z0-9+/=]: decoding stops at the first '=',
    /// a trailing partial group yields its whole bytes (Node is lenient, Convert.FromBase64String is not).</summary>
    public static byte[] Base64Loose(string s)
    {
        var eq = s.IndexOf('=');
        if (eq >= 0) s = s[..eq];
        var outBytes = new List<byte>(s.Length * 3 / 4 + 3);
        int acc = 0, bits = 0;
        foreach (var c in s)
        {
            int v = c switch
            {
                >= 'A' and <= 'Z' => c - 'A',
                >= 'a' and <= 'z' => c - 'a' + 26,
                >= '0' and <= '9' => c - '0' + 52,
                '+' or '-' => 62,
                '/' or '_' => 63,
                _ => -1,
            };
            if (v < 0) continue;
            acc = (acc << 6) | v; bits += 6;
            if (bits >= 8) { bits -= 8; outBytes.Add((byte)((acc >> bits) & 0xFF)); }
        }
        return [.. outBytes];
    }

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
