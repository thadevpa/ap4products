// LINE Flex Message for a receipt / invoice / overdue reminder.
// https://developers.line.biz/en/docs/messaging-api/flex-message-elements/
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rental;

public static class ReceiptLine
{
    static readonly string[] Abbr = ["ม.ค.", "ก.พ.", "มี.ค.", "เม.ย.", "พ.ค.", "มิ.ย.", "ก.ค.", "ส.ค.", "ก.ย.", "ต.ค.", "พ.ย.", "ธ.ค."];
    static readonly Regex DateRx = new(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})\z");

    static string Thai(object? s)
    {
        var m = DateRx.Match(J.Truthy(s) ? J.Str(s) : "");
        if (!m.Success) return "";
        var mi = int.Parse(m.Groups[2].Value) - 1;
        var mon = mi >= 0 && mi < 12 ? Abbr[mi] : "undefined";
        return $"{int.Parse(m.Groups[3].Value)} {mon} {int.Parse(m.Groups[1].Value) + 543}";
    }
    static string Baht(object? n) => J.Money(J.Truthy(n) ? J.Number(n) : 0, 2, 2);
    static string Clip(object? s, int n) { var t = J.Truthy(s) ? J.Str(s) : ""; return t.Length > n ? t[..(n - 1)] + "…" : t; }
    static long DaysLate(object? due)
    {
        if (!J.Truthy(due)) return 0;
        var m = DateRx.Match(J.Str(due));
        if (!m.Success) return 0; // Date.parse -> NaN: behaves like 0 everywhere it is used
        if (!DateTime.TryParseExact(m.Value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)) return 0;
        var days = (long)Math.Round((DateTime.Today - d).TotalDays);
        return Math.Max(days, 0);
    }

    static JsonObject Row(string label, string value, string? color = null, bool bold = false) => new()
    {
        ["type"] = "box", ["layout"] = "horizontal", ["spacing"] = "md", ["contents"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = label, ["size"] = "sm", ["color"] = "#888888", ["flex"] = 3, ["wrap"] = true },
            new JsonObject
            {
                ["type"] = "text", ["text"] = value != "" ? value : "-", ["size"] = "sm", ["color"] = color ?? "#111111",
                ["weight"] = bold ? "bold" : "regular", ["flex"] = 5, ["wrap"] = true, ["align"] = "end",
            }),
    };

    /// <summary>
    /// kind 'receipt': the document itself (title follows the paid flag: ใบเสร็จรับเงิน / ใบแจ้งหนี้)
    /// kind 'reminder': overdue payment notice
    /// rec: a loaded receipt (items / payment parsed), st: receipt settings.
    /// </summary>
    public static JsonObject Message(Row rec, JsonObject st, string kind, string url)
    {
        var payment = rec.Val("payment") as JsonObject;
        var paid = J.Truthy(payment?["paid"]);
        var reminder = kind == "reminder";
        var late = DaysLate(rec.Val("due_date"));
        var title = reminder ? "แจ้งเตือนค้างชำระ" : !paid ? "ใบแจ้งหนี้" : rec.Truthy("vat_mode") ? "ใบกำกับภาษี/ใบเสร็จรับเงิน" : "ใบเสร็จรับเงิน";
        var color = reminder ? "#D93025" : paid ? "#1E8E3E" : "#1A73E8";
        var first = (rec.Val("items") as JsonArray)?.FirstOrDefault() is JsonObject it ? it["description"] : null;
        var firstItem = J.Truthy(first) ? J.Str(first) : "";
        var split = firstItem.Split('\n');
        var itemName = split[0];
        var itemPeriod = split.Length > 1 ? split[1] : null;

        var body = new JsonArray();
        // LINE rejects empty text components, so optional lines are added only when they have content
        if (J.Truthy(st["company_name"])) body.Add(new JsonObject { ["type"] = "text", ["text"] = Clip(st["company_name"], 60), ["size"] = "xs", ["color"] = "#888888", ["wrap"] = true });
        body.Add(new JsonObject { ["type"] = "text", ["text"] = title, ["size"] = "xl", ["weight"] = "bold", ["color"] = color });
        body.Add(new JsonObject { ["type"] = "separator", ["margin"] = "md" });
        var rows = new JsonArray(
            Row("เลขที่", rec.Str("doc_no")),
            Row("ลูกค้า", Clip(rec.Val("customer_name"), 40)),
            Row("รายการ", Clip(string.Join(" ", new[] { itemName, itemPeriod }.Where(x => !string.IsNullOrEmpty(x))), 60)),
            paid && !reminder ? Row("ชำระเมื่อ", Thai(payment?["date"])) : Row("ครบกำหนด", Thai(rec.Val("due_date")), late != 0 ? "#D93025" : null));
        if (reminder && late != 0) rows.Add(Row("เกินกำหนด", $"{late} วัน", "#D93025", true));
        if (rec.Truthy("vat_mode"))
        {
            rows.Add(Row("ก่อน VAT", Baht(J.Round2(rec.Dbl("total") - rec.Dbl("vat")))));
            rows.Add(Row("VAT 7%", Baht(rec.Val("vat"))));
        }
        body.Add(new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["margin"] = "md", ["spacing"] = "sm", ["contents"] = rows });
        body.Add(new JsonObject { ["type"] = "separator", ["margin"] = "md" });
        body.Add(new JsonObject
        {
            ["type"] = "box", ["layout"] = "horizontal", ["margin"] = "md", ["contents"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = paid && !reminder ? "ยอดชำระ" : "ยอดที่ต้องชำระ", ["size"] = "md", ["weight"] = "bold", ["flex"] = 4 },
                new JsonObject { ["type"] = "text", ["text"] = $"{Baht(rec.Val("total"))} บาท", ["size"] = "md", ["weight"] = "bold", ["color"] = color, ["align"] = "end", ["flex"] = 5 }),
        });
        if (!paid && (J.Truthy(st["pay_account_no"]) || J.Truthy(st["pay_bank"])))
        {
            var acc = string.Join(" ", new[] { st["pay_bank"], st["pay_account_no"] }.Where(x => J.Truthy(x)).Select(x => J.Str(x)));
            var box = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = "ชำระโดยโอนเข้าบัญชี", ["size"] = "xs", ["color"] = "#888888" },
                new JsonObject { ["type"] = "text", ["text"] = acc != "" ? acc : "-", ["size"] = "sm", ["weight"] = "bold", ["wrap"] = true });
            if (J.Truthy(st["pay_account_name"])) box.Add(new JsonObject { ["type"] = "text", ["text"] = $"ชื่อบัญชี {J.Str(st["pay_account_name"])}", ["size"] = "xs", ["wrap"] = true });
            body.Add(new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["margin"] = "lg", ["backgroundColor"] = "#F4F6F9", ["paddingAll"] = "10px", ["cornerRadius"] = "6px", ["contents"] = box });
        }
        if (reminder) body.Add(new JsonObject { ["type"] = "text", ["text"] = "หากชำระแล้ว ขออภัยและขอบคุณค่ะ", ["size"] = "xs", ["color"] = "#888888", ["margin"] = "md", ["wrap"] = true });

        var alt = reminder
            ? $"แจ้งเตือนค้างชำระ {rec.Str("doc_no")} ยอด {Baht(rec.Val("total"))} บาท (ครบกำหนด {Thai(rec.Val("due_date"))})"
            : $"{title} {rec.Str("doc_no")} ยอด {Baht(rec.Val("total"))} บาท";
        var label = reminder ? "ดูใบแจ้งหนี้" : $"เปิดดู{title} (PDF)";
        if (label.Length > 40) label = label[..40];
        return new JsonObject
        {
            ["type"] = "flex", ["altText"] = Clip(alt, 400),
            ["contents"] = new JsonObject
            {
                ["type"] = "bubble",
                ["body"] = new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["contents"] = body },
                ["footer"] = new JsonObject
                {
                    ["type"] = "box", ["layout"] = "vertical", ["contents"] = new JsonArray(
                        new JsonObject { ["type"] = "button", ["style"] = "primary", ["color"] = color, ["action"] = new JsonObject { ["type"] = "uri", ["label"] = label, ["uri"] = url } }),
                },
            },
        };
    }
}
