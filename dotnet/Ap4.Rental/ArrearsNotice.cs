// "แจ้งยอดค้าง" from the month sheet: right-click a day of an income row, check the amount, send a LINE card to the renter.
using System.Globalization;
using System.Text.Json.Nodes;
using Ap4.Core;

namespace Ap4.Rental;

public static class ArrearsNotice
{
    static string Thai(DateOnly d) => $"{d.Day}/{d.Month}/{d.Year + 543}";

    sealed record Info(Row Row, long? CustomerId, string Name, DateOnly Day, double Amount, long Days, Row? Contract, string Basis);

    public static void Setup(ModuleContext ctx)
    {
        var db = ctx.Db;
        var line = ctx.Core.Line;

        Info Load(double rowId, double dayNo)
        {
            var row = db.Get("SELECT r.*, c.name AS car_name FROM income_rows r LEFT JOIN cars c ON c.id = r.car_id WHERE r.id = ?", Js.Bind(rowId)) ?? throw new Exception("ไม่พบแถว");
            DateOnly day;
            try { day = new DateOnly((int)row.Long("year"), (int)row.Long("month"), (int)dayNo); } catch { throw new Exception("วันที่ไม่ถูกต้อง"); }
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (day > today) throw new Exception("วันที่นี้ยังมาไม่ถึง จึงยังไม่มียอดค้าง");
            var cid = row.LongN("customer_id");
            var name = cid is long id ? ctx.Core.Customers.Get(id)?.Str("name") ?? row.Str("renter_name") : row.Str("renter_name");

            // the renter's own contract for this car: rent due up to that day, less everything paid up to today
            var ct = cid is null || row.LongN("car_id") is null ? null : db.All("SELECT * FROM contracts WHERE car_id = ? AND customer_id = ? AND status <> 'draft' ORDER BY CASE WHEN status = 'active' THEN 0 ELSE 1 END, id DESC",
                row.Val("car_id"), cid).FirstOrDefault();
            if (ct is not null)
            {
                ct["data"] = J.ParseObject(ct.Str("data"));
                var atDay = ContractBalance.Compute(db, ct, day);
                if (!atDay.ContainsKey("missing"))
                {
                    var owed = Math.Max(0, J.Round2(J.NumOr0(atDay["due"]) - J.NumOr0(ContractBalance.Compute(db, ct, today)["paid"])));
                    return new(row, cid, name, day, owed, (long)Math.Ceiling(owed / J.NumOr0(atDay["rate"])), ct, "contract");
                }
            }
            // no (complete) contract: only the rent of that day is known
            var cell = db.Get("SELECT amount, mark FROM income_cells WHERE row_id = ? AND day = ?", row.Val("id"), day.Day);
            var left = cell?.Truthy("mark") == true ? 0 : Math.Max(0, J.Round2(row.Dbl("rate") - (cell?.Dbl("amount") ?? 0)));
            return new(row, cid, name, day, left, left > 0 ? 1 : 0, null, "day");
        }

        ctx.Router.Get("/arrears-notice", req =>
        {
            var i = Load(J.Number(req.Query("row_id")), J.Number(req.Query("day")));
            var link = i.CustomerId is long c ? line.LinkOf(c) : null;
            return new
            {
                customer_id = i.CustomerId, customer_name = i.Name, car_name = i.Row.Str("car_name"), date = i.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                amount = J.Num(i.Amount), days = i.Days, basis = i.Basis, contract_no = i.Contract?.Str("contract_no"),
                configured = line.IsConfigured(), linked = link is not null, line_name = link?.Str("display_name"),
                last_sent = i.CustomerId is long k ? line.LastSent(k, "arrears") : null,
            };
        });
        // { row_id, day, amount, note }: staff may correct the amount before sending
        ctx.Router.Post("/arrears-notice", async Task<object?> (Req req) =>
        {
            var b = req.Body;
            var i = Load(J.NumOr0(J.Get(b, "row_id")), J.NumOr0(J.Get(b, "day")));
            if (i.CustomerId is not long cid) throw new Exception("แถวนี้ยังไม่ได้ระบุผู้เช่า");
            var amount = J.Round2(J.NumNoComma(J.Get(b, "amount")));
            if (!J.IsNum(amount) || amount <= 0) throw new Exception("ยอดค้างต้องมากกว่า 0");
            var note = J.Trim(J.Get(b, "note"));
            var st = J.ParseObject(db.Get("SELECT value FROM settings WHERE [key] = 'receipt_settings'")?.Str("value"));
            string S(string k) => J.Trim(J.Get(st, k));
            var msg = Line.DocMessage(new DocOptions
            {
                Company = S("company_name"), Title = "แจ้งยอดค้างค่าเช่า", Color = "#D93025",
                Rows =
                [
                    ["ผู้เช่า", i.Name],
                    ["รถ", i.Row.Str("car_name")],
                    [i.Basis == "contract" ? "ค้างถึงวันที่" : "ค่าเช่าวันที่", Thai(i.Day)],
                    note != "" ? ["หมายเหตุ", note] : null,
                ],
                AmountLabel = "ยอดค้างชำระ", Amount = amount, Account = (S("pay_bank"), S("pay_account_no"), S("pay_account_name")),
                Footnote = "หากชำระแล้ว ขออภัยและขอบคุณค่ะ", Alt = $"แจ้งยอดค้างค่าเช่า {Line.Baht(amount)} บาท",
            });
            await line.Push(cid, new JsonArray(msg), new PushMeta("rental", $"row:{i.Row.Long("id")}", "arrears", $"แจ้งยอดค้าง {i.Row.Str("car_name")} ถึง {Thai(i.Day)} {Line.Baht(amount)} บาท", req.Username));
            return null;
        });
    }
}
