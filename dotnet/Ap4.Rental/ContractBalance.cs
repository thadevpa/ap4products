// Outstanding rent per contract, worked out from the contract type and the payments in the month sheets.
//   rent (เช่าปกติ):  rent is due for each day from start_date for `days` days (or to end_date), then for each renewal
//                    in data.renewals [{start_date?, days, rate?, note?}] (start defaults to the day after the previous period)
//   own  (เช่าได้รถ): rent is due each day from start_date; once `own_total` (default rate x days) is paid, the car is the tenant's
// Payments are the amounts in the income rows of the contract's car between start_date and today; when some of those
// rows belong to the contract's tenant, only theirs count. Days marked - (not rented), ศ (at the garage) or ฟ (free) are not
// charged, also when ศ / ฟ is on a row of the car without a customer.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rental;

public static class ContractBalance
{
    /// <summary>Why a marked day is not charged: "ฟ" free, "ศ" at the garage, "-" not rented; null = charged.
    /// Also as written out: ฟ. ฟรี ฟ(ฟรี) ศ. ศูนย์ จอดศูนย์ เข้าศูนย์ ...; not text that starts with an amount (500ฟ).</summary>
    public static string? FreeMark(string mark)
    {
        var t = Regex.Replace(mark, @"[\s.()*]", "");
        if (t is "-" or "–" or "—") return "-";
        if (t == "" || char.IsDigit(t[0])) return null;
        return t == "ฟ" || t.Contains("ฟรี") ? "ฟ" : t == "ศ" || t.Contains("ศูนย์") ? "ศ" : null;
    }

    static DateOnly? Date(object? v) => DateOnly.TryParseExact(J.Str(v), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    static long? PosInt(JsonObject d, string k) { var n = J.NumNoComma(J.Get(d, k)); return J.IsNum(n) && n >= 1 ? (long)Math.Floor(n) : null; }
    static double? PosMoney(JsonObject d, string k) { var n = J.NumNoComma(J.Get(d, k)); return J.IsNum(n) && n > 0 ? n : null; }

    static JsonNode? Nv(double v) => J.ToNode(J.Num(v));

    // rental periods: the contract itself, then each renewal (เช่าปกติ only) with its own days and rate
    public static List<(DateOnly Start, DateOnly? End, double Rate)> Periods(JsonObject d, string kind, DateOnly start, double rate, object? endDate)
    {
        var periods = new List<(DateOnly Start, DateOnly? End, double Rate)>();
        long? baseDays = PosInt(d, "days"); // rent: days rented; own: days of rent until the car is the tenant's
        DateOnly? baseEnd = baseDays is long n ? start.AddDays((int)n - 1) : kind == "rent" ? Date(endDate) : null;
        periods.Add((start, baseEnd, rate));
        if (kind == "rent" && baseEnd is not null && J.Get(d, "renewals") is JsonArray rens)
            foreach (var rn in rens.OfType<JsonObject>())
            {
                var prevEnd = periods[^1].End!.Value;
                var ps = Date(J.Str(J.Get(rn, "start_date"))) ?? prevEnd.AddDays(1);
                var pd = PosInt(rn, "days");
                if (pd is null) continue;
                periods.Add((ps, ps.AddDays((int)pd - 1), PosMoney(rn, "rate") ?? periods[^1].Rate));
            }
        return periods;
    }

    /// <summary>last day of a renewed normal rental, or null when it has no renewals</summary>
    public static string? RenewedEnd(JsonObject d, object? startDate, object? rate)
    {
        if (KindOf(d) != "rent" || Date(startDate) is not DateOnly s) return null;
        var p = Periods(d, "rent", s, J.NumOr0(rate), null);
        return p.Count > 1 && p[^1].End is DateOnly e ? Iso(e) : null;
    }

    public static string KindOf(JsonObject d) => J.Str(J.Get(d, "contract_kind")) == "rent" ? "rent" : "own";

    /// <summary>contract row with "data" already parsed into a JsonObject</summary>
    /// <param name="byMonth">adds "months" [{ month: "yyyy-MM", due, paid, left, days }]: rent of the month, money received in the month, and
    /// what is still owed of its rent when all payments settle the oldest rent first (the "left" amounts add up to "outstanding"),
    /// also as days of rent</param>
    public static JsonObject Compute(Db db, Row c, DateOnly today, bool byMonth = false)
    {
        var d = c.Val("data") as JsonObject ?? new JsonObject();
        var kind = KindOf(d);
        var o = new JsonObject { ["kind"] = kind };
        var start = Date(c.Val("start_date"));
        var rate = c.DblN("rate") ?? 0;
        var carId = c.LongN("car_id");
        var missing = new List<string>();
        if (carId is null) missing.Add("รถ");
        if (start is null) missing.Add("วันเริ่มเช่า");
        if (rate <= 0) missing.Add("ค่าเช่าวันละ");
        if (missing.Count > 0) { o["missing"] = string.Join(", ", missing); return o; }

        var periods = Periods(d, kind, start!.Value, rate, J.Str(J.Get(d, "end_date"))); // the form's end date: the column moves with renewals
        long? baseDays = PosInt(d, "days");
        DateOnly? last = periods[^1].End;
        long? totalDays = baseDays is null ? null : periods.Sum(p => (long)(p.End!.Value.DayNumber - p.Start.DayNumber + 1));
        var upto = last is DateOnly l && l < today ? l : today;
        // a cancelled contract stops charging rent after its cancel date; payments made later still count against what is owed
        DateOnly? cancelled = c.Str("status") == "cancelled" ? Date(J.Get(d, "cancel_date")) ?? upto : null;
        if (cancelled is DateOnly cd && cd < upto) upto = cd;
        var current = periods.LastOrDefault(p => p.Start <= today, periods[0]);
        rate = current.Rate;

        // payments and free days from the month sheets of this car
        var cells = db.All(@"SELECT r.year, r.month, r.customer_id, c.day, c.amount, c.mark
            FROM income_rows r JOIN income_cells c ON c.row_id = r.id
            WHERE r.car_id = ? AND (r.year * 100 + r.month) BETWEEN ? AND ?",
            carId, start.Value.Year * 100 + start.Value.Month, today.Year * 100 + today.Month);
        var tenant = c.LongN("customer_id");
        var unnamed = new List<Row>();
        if (tenant is not null && cells.Any(x => x.LongN("customer_id") == tenant)) 
        {
            unnamed = cells.Where(x => x.LongN("customer_id") is null).ToList();
            cells = cells.Where(x => x.LongN("customer_id") == tenant).ToList();
        }
        double paid = 0; string? lastPaid = null;
        var months = new SortedDictionary<int, (double Due, double Paid, int Days)>(); // year * 12 + month - 1
        void Add(DateOnly d, double dueOf, double paidOf) { var k = d.Year * 12 + d.Month - 1; var m = months.GetValueOrDefault(k); months[k] = (m.Due + dueOf, m.Paid + paidOf, m.Days + (dueOf > 0 ? 1 : 0)); }
        var freeDays = new Dictionary<DateOnly, string>();
        var paidDays = new HashSet<DateOnly>();
        static DateOnly? DayOf(Row x) { try { return new DateOnly((int)x.Long("year"), (int)x.Long("month"), (int)x.Long("day")); } catch { return null; } }
        foreach (var x in cells)
        {
            if (DayOf(x) is not DateOnly day) continue;
            if (day < start.Value || day > today) continue;
            if (x.DblN("amount") is double a) { paid += a; Add(day, 0, a); paidDays.Add(day); var iso = Iso(day); if (lastPaid is null || string.CompareOrdinal(iso, lastPaid) > 0) lastPaid = iso; }
            else if (FreeMark(x.Str("mark")) is { } why) freeDays.TryAdd(day, why);
        }
        foreach (var x in unnamed)
            if (x.Val("amount") is null && DayOf(x) is DateOnly day && !paidDays.Contains(day) && FreeMark(x.Str("mark")) is { } why && why != "-") freeDays.TryAdd(day, why);
        double due = 0; long elapsed = 0, free = 0;
        var skipped = new JsonObject { ["ฟ"] = 0, ["ศ"] = 0, ["-"] = 0 };
        foreach (var p in periods)
        {
            var pe = p.End is DateOnly e && e < upto ? e : upto;
            if (pe < p.Start) continue;
            var days = pe.DayNumber - p.Start.DayNumber + 1;
            var inPeriod = freeDays.Where(x => x.Key >= p.Start && x.Key <= pe).ToList();
            foreach (var g in inPeriod.GroupBy(x => x.Value)) skipped[g.Key] = (int)skipped[g.Key]! + g.Count();
            var f = inPeriod.Count;
            elapsed += days; free += f;
            due += p.Rate * (days - f);
            if (byMonth) for (var x = p.Start; x <= pe; x = x.AddDays(1)) Add(x, freeDays.ContainsKey(x) ? 0 : p.Rate, 0);
        }
        var charged = Math.Max(0, elapsed - free);
        due = J.Round2(due);
        var outstanding = J.Round2(due - paid);
        if (byMonth)
        {
            var list = new JsonArray();
            var rest = paid;
            foreach (var (k, m) in months)
            {
                var covered = Math.Min(rest, m.Due);
                rest -= covered;
                var left = J.Round2(m.Due - covered);
                // started days count; the small margin keeps rounding from adding one
                var days = left > 0 ? (long)Math.Ceiling(left / (m.Due / m.Days) - 1e-6) : 0;
                list.Add(new JsonObject { ["month"] = $"{k / 12:0000}-{k % 12 + 1:00}", ["due"] = Nv(J.Round2(m.Due)), ["paid"] = Nv(J.Round2(m.Paid)), ["left"] = Nv(left), ["days"] = days });
            }
            o["months"] = list;
        }
        o["rate"] = Nv(rate);
        o["start_date"] = Iso(start.Value);
        o["last_date"] = last is DateOnly ld ? Iso(ld) : null;
        o["periods"] = periods.Count;
        o["total_days"] = totalDays;
        o["elapsed_days"] = elapsed;
        o["free_days"] = free;
        o["skipped"] = skipped;
        o["charged_days"] = charged;
        o["due"] = Nv(due);
        o["paid"] = Nv(J.Round2(paid));
        o["outstanding"] = Nv(outstanding);
        o["outstanding_days"] = outstanding > 0 ? (long)Math.Ceiling(outstanding / rate) : 0;
        o["last_paid_date"] = lastPaid;
        o["ended"] = last is DateOnly le && le < today || cancelled is not null;
        if (cancelled is DateOnly cdt) o["cancel_date"] = Iso(cdt);
        if (kind == "rent")
            o["days_left"] = cancelled is not null ? 0 : last is DateOnly lr ? Math.Max(0, lr.DayNumber - today.DayNumber) : null;
        else
        {
            var target = PosMoney(d, "own_total") ?? (totalDays is long od ? rate * od : (double?)null);
            if (target is double t)
            {
                var remaining = Math.Max(0, J.Round2(t - paid));
                o["own_target"] = Nv(J.Round2(t));
                o["own_remaining"] = Nv(remaining);
                o["own_remaining_days"] = (long)Math.Ceiling(remaining / rate);
                o["own_pct"] = Nv(Math.Min(100, Math.Floor(paid / t * 1000) / 10));
                o["owned"] = remaining <= 0;
            }
        }
        return o;
    }
}
