// Long-term rental contracts. Form fields are stored as JSON in contracts.data;
// key columns are copied out for listing. Tenant/guarantor are linked to core customers.
using System.Text.Json.Nodes;
using Ap4.Core;

namespace Ap4.Rental;

public static class Contracts
{
    static readonly string[] LessorKeys = ["written_at", "lessor_name", "lessor_reg_no", "lessor_addr_no", "lessor_moo", "lessor_road", "lessor_subdistrict",
        "lessor_district", "lessor_province", "lessor_rep_name", "lessor_rep_id_card", "bank_account_name", "bank_account_no", "bank_name",
        "pay_before_time", "pay_every_days", "payoff_days", "proof_every_months", "tires_times", "battery12v_times", "insurance_times",
        "late_penalty_per_day", "late_max_days", "transfer_cost_note"];

    static readonly string[] Statuses = ["draft", "active", "closed", "cancelled"]; // cancelled: data.cancel_date, cancel_reason, cancel_note

    static string Addr(JsonObject d, string p)
    {
        string? Part(string k, string label) { var v = J.Get(d, p + k); return J.Truthy(v) ? label + J.Str(v) : null; }
        return string.Join(" ", new[]
        {
            Part("addr_no", "เลขที่ "), Part("moo", "หมู่ "), Part("road", "ถนน "),
            Part("subdistrict", "ต."), Part("district", "อ."), Part("province", "จ."),
        }.Where(x => !string.IsNullOrEmpty(x)));
    }

    public static void Setup(ModuleContext ctx)
    {
        var db = ctx.Db;
        var customers = ctx.Core.Customers;
        JsonNode? GetSetting(string k) { var r = db.Get("SELECT value FROM settings WHERE key = ?", k); return r is null ? null : Js.Parse(r.Str("value")); }
        void SetSetting(string k, JsonNode? v) => db.Run("INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value", k, Js.Stringify(v));

        Row? Load(double id)
        {
            var r = db.Get("SELECT * FROM contracts WHERE id = ?", Js.Bind(id));
            if (r is null) return null;
            return r.Clone().With("data", Js.Parse(J.Truthy(r.Val("data")) ? r.Str("data") : "{}"));
        }

        // Link (or create) a core customer for tenant/guarantor and fill in missing details.
        long? SyncCustomer(JsonObject d, string prefix, object? currentId)
        {
            var nv = J.Get(d, prefix + "name");
            var name = J.Truthy(nv) ? J.Trim(nv) : "";
            if (name == "") return null;
            var c = J.Truthy(currentId) ? customers.Get(Convert.ToInt64(currentId)) : null;
            if (c is null || c.Str("name") != name) c = customers.FindOrCreateByName(name)!;
            var id = c.Long("id");
            customers.Update(id, new Dictionary<string, object?>
            {
                ["id_card"] = J.Get(d, prefix + "id_card"), ["phone"] = J.Get(d, prefix + "phone"), ["address"] = Addr(d, prefix),
            });
            customers.AddGroup(id, "rental");
            return id;
        }

        Row? Save(double id, JsonObject body)
        {
            var dn = J.Get(body, "data");
            var d = dn as JsonObject ?? new JsonObject(); // property lookups on a non-object give undefined
            var dataText = J.Truthy(dn) ? Js.Stringify(dn) : "{}";
            var isUpdate = Js.Truthy(id);
            var prev = isUpdate ? Load(id) : null;
            if (isUpdate && prev is null) throw new Exception("ไม่พบสัญญา");
            var customerId = SyncCustomer(d, "tenant_", prev?.Val("customer_id"));
            var guarantorId = SyncCustomer(d, "guarantor_", prev?.Val("guarantor_id"));
            object? OrNull(string k) { var v = J.Get(d, k); return !J.Truthy(v) ? null : v is JsonValue ? J.ToPlain(v) : Js.Stringify(v); }
            var cn = J.Get(d, "contract_no");
            var rate = J.Get(d, "rate");
            var status = J.ToPlain(J.Get(body, "status"));
            var row = new Dictionary<string, object?>
            {
                ["contract_no"] = J.Truthy(cn) ? J.Trim(cn) : "",
                ["car_id"] = J.Truthy(J.Get(body, "car_id")) ? Js.Bind(J.Number(J.Get(body, "car_id"))) : null,
                ["customer_id"] = customerId, ["guarantor_id"] = guarantorId,
                ["start_date"] = OrNull("start_date"), ["end_date"] = OrNull("end_date"),
                ["rate"] = J.Truthy(rate) && Js.Truthy(J.NumNoComma(rate)) ? J.Num(J.NumNoComma(rate)) : null,
                ["status"] = status is string s && Statuses.Contains(s) ? s : (prev is not null && prev.Truthy("status") ? prev.Val("status") : "draft"),
                ["data"] = dataText,
            };
            // a renewed normal rental ends where its last renewal ends
            if (ContractBalance.RenewedEnd(d, row["start_date"], row["rate"]) is string renewedEnd) row["end_date"] = renewedEnd;
            var keys = row.Keys.ToList();
            if (isUpdate)
            {
                db.Run($"UPDATE contracts SET {string.Join(", ", keys.Select(k => $"{k} = ?"))}, updated_at = datetime('now') WHERE id = ?", [.. keys.Select(k => row[k]), Js.Bind(id)]);
                return Load(id);
            }
            var r = db.Run($"INSERT INTO contracts ({string.Join(",", keys)}) VALUES ({Db.Marks(keys.Count)})", [.. keys.Select(k => row[k])]);
            return Load(r.LastInsertRowid);
        }

        var r = ctx.Router.Sub("/contracts");
        r.Get("/", _ => db.All(@"SELECT c.id, c.contract_no, c.car_id, c.customer_id, c.start_date, c.end_date, c.rate, c.status, c.updated_at,
      json_extract(c.data, '$.tenant_name') AS tenant_name, json_extract(c.data, '$.plate') AS plate, cars.name AS car_name,
      CASE WHEN json_extract(c.data, '$.contract_kind') = 'rent' THEN 'rent' ELSE 'own' END AS kind
    FROM contracts c LEFT JOIN cars ON cars.id = c.car_id ORDER BY c.id DESC"));
        // outstanding rent: ?car_id= gives every contract of that car, otherwise the active contracts
        r.Get("/balances", req =>
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var carId = J.Number(req.Query("car_id"));
            var rows = req.Query("all") == "1" // arrears page: every non-draft contract, since ended/closed ones can still owe
                ? db.All("SELECT c.*, cars.name AS car_name FROM contracts c LEFT JOIN cars ON cars.id = c.car_id WHERE c.status <> 'draft' ORDER BY c.id DESC")
                : J.IsNum(carId) && req.Query("car_id") != ""
                ? db.All("SELECT c.*, cars.name AS car_name FROM contracts c LEFT JOIN cars ON cars.id = c.car_id WHERE c.car_id = ? ORDER BY c.id DESC", Js.Bind(carId))
                : db.All("SELECT c.*, cars.name AS car_name FROM contracts c LEFT JOIN cars ON cars.id = c.car_id WHERE c.status = 'active' OR (c.status = 'cancelled' AND c.car_id IS NOT NULL) ORDER BY c.id DESC");
            return rows.Select(row =>
            {
                var data = Js.Parse(J.Truthy(row.Val("data")) ? row.Str("data") : "{}") as JsonObject ?? new JsonObject();
                var b = ContractBalance.Compute(db, row.Clone().With("data", data), today);
                return new JsonObject
                {
                    ["id"] = row.Long("id"), ["contract_no"] = row.Str("contract_no"), ["status"] = row.Str("status"),
                    ["car_id"] = row.LongN("car_id"), ["car_name"] = row.Val("car_name") as string, ["customer_id"] = row.LongN("customer_id"),
                    ["tenant_name"] = J.Str(J.Get(data, "tenant_name")), ["tenant_phone"] = J.Str(J.Get(data, "tenant_phone")), ["end_date"] = row.Val("end_date") as string,
                    ["balance"] = b,
                };
            }).ToList();
        });
        r.Get("/defaults", _ => { var s = GetSetting("contract_defaults"); return J.Truthy(s) ? s : new JsonObject(); });
        r.Put("/defaults", req =>
        {
            var d = req.Body;
            var o = new JsonObject();
            foreach (var k in LessorKeys) if (J.Has(d, k)) o[k] = d[k]?.DeepClone();
            SetSetting("contract_defaults", o);
            return GetSetting("contract_defaults");
        });
        r.Get("/{id}", req =>
        {
            var c = Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบสัญญา");
            return c.With("balance", ContractBalance.Compute(db, c, DateOnly.FromDateTime(DateTime.Now)));
        });
        r.Post("/", req => Save(0, req.Body));
        r.Put("/{id}", req => Save(req.ParamNum("id"), req.Body));
        r.Delete("/{id}", req => { db.Run("DELETE FROM contracts WHERE id = ?", Js.Bind(req.ParamNum("id"))); return (object?)null; });

        customers.RegisterUsage(id => [new CustomerUsage("rental", "สัญญาเช่า",
            db.ScalarLong("SELECT COUNT(*) AS n FROM contracts WHERE customer_id = ? OR guarantor_id = ?", id, id))]);
    }
}
