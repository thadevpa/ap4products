// Outstanding rent per contract, worked out from the contract type and the payments in the month sheets.
//   rent (เช่าปกติ):  rent is due for each day from start_date for `days` days (or to end_date), then for each renewal
//                    in data.renewals [{start_date?, days, rate?, note?}] (start defaults to the day after the previous period)
//   own  (เช่าได้รถ): rent is due each day from start_date; once `own_total` (default rate x days) is paid, the car is the tenant's
// Payments are the amounts in the income rows of the contract's car between start_date and today; when some of those
// rows belong to the contract's tenant, only theirs count. Days marked - ศ ฟ ฟรี are not charged.
using System.Globalization;
using System.Text.Json.Nodes;
using Ap4.Core;

namespace Ap4.Rental;

public static class ContractBalance
{
    static readonly HashSet<string> FreeMarks = ["-", "ศ", "ฟ", "ฟรี"];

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
    public static JsonObject Compute(Db db, Row c, DateOnly today)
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
        if (tenant is not null && cells.Any(x => x.LongN("customer_id") == tenant)) cells = cells.Where(x => x.LongN("customer_id") == tenant).ToList();
        double paid = 0; string? lastPaid = null;
        var freeDays = new HashSet<DateOnly>();
        foreach (var x in cells)
        {
            DateOnly day;
            try { day = new DateOnly((int)x.Long("year"), (int)x.Long("month"), (int)x.Long("day")); } catch { continue; }
            if (day < start.Value || day > today) continue;
            if (x.DblN("amount") is double a) { paid += a; var iso = Iso(day); if (lastPaid is null || string.CompareOrdinal(iso, lastPaid) > 0) lastPaid = iso; }
            else if (FreeMarks.Contains(J.Str(x.Val("mark")).Trim())) freeDays.Add(day);
        }
        double due = 0; long elapsed = 0, free = 0;
        foreach (var p in periods)
        {
            var pe = p.End is DateOnly e && e < upto ? e : upto;
            if (pe < p.Start) continue;
            var days = pe.DayNumber - p.Start.DayNumber + 1;
            var f = freeDays.Count(x => x >= p.Start && x <= pe);
            elapsed += days; free += f;
            due += p.Rate * (days - f);
        }
        var charged = Math.Max(0, elapsed - free);
        due = J.Round2(due);
        var outstanding = J.Round2(due - paid);
        o["rate"] = Nv(rate);
        o["start_date"] = Iso(start.Value);
        o["last_date"] = last is DateOnly ld ? Iso(ld) : null;
        o["periods"] = periods.Count;
        o["total_days"] = totalDays;
        o["elapsed_days"] = elapsed;
        o["free_days"] = free;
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
