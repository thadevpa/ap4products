# Porting a Node module to .NET (internal notes)

The frontend (`core/public`, `modules/<id>/public`) is unchanged and talks to the same API, so every
endpoint must keep its **path, method, JSON shape (snake_case keys, same value types), Thai error
messages and status codes** exactly as in the Node code. The SQLite files are shared with the old
server, so **migrations are copied verbatim in the same order** (existing databases already have them).

## Building blocks (Ap4.Core — do not edit; ask if something is missing)
- `Db` — `All(sql, args...)` -> `List<Row>`, `Get` -> `Row?`, `Run` -> `RunResult(Changes, LastInsertRowid)`,
  `Scalar`, `ScalarLong`, `Exec(multiSql)`, `Tx(() => ...)` (nested Tx joins the outer one; never `await` inside),
  `Migrate(list)`, `Db.Marks(n)` -> `"?,?,?"`. Positional `?` params like node:sqlite. bool -> 1/0.
- `Row` (Dictionary<string, object?>): values are long / double / string / null. Helpers `Long`, `LongN`,
  `Dbl`, `DblN`, `Str` (= `String(v ?? '')`), `Truthy`, `With(k, v)`, `Clone()`. Serialised to JSON as-is.
- `J` — JS semantics: `Str`, `Trim`, `Number` (NaN possible), `NumOr0` (`Number(x) || 0`), `NumNoComma`,
  `MoneyOrNull`, `Truthy`, `Has(obj, key)` (`key in body`), `ToPlain(node)`, `Num(double)` (whole -> long),
  `Round2`, `JsRound`, `Money(n, minFrac, maxFrac)` (toLocaleString en-US), `NowMs`, `TodayIso`, `IsIsoDate`,
  `ParseObject`/`ParseArray` (JSON text columns), `ToNode`, `Serialize`, `Options`.
- `ApiRouter` — `r.Get/Post/Put/Delete(path, [guard], req => object?)` (sync or async). Path params use
  `{id}` instead of `:id`. Return any object (anonymous types, Row, List<Row>, JsonNode) -> JSON;
  `null` -> `{ ok: true }`; an `IResult` (e.g. `Results.File(...)`) is executed as-is.
  Any exception -> 400 `{ error: message }`; `throw new HttpError(404, "...")` for other statuses.
- `Req` — `Body` (JsonObject, never null), `Param(name)`, `ParamLong(name)` (= `Number(req.params.x)`),
  `ParamNum`, `Query(name)` ('' if missing), `HasQuery`, `Header`, `Origin`, `User` (Row), `Username`.
- `Guards.Admin` / `ctx.RequireAdmin` — admin-only routes (ctx.Router already requires login).
- `ctx.Core.Customers` — `Get(id)`, `GetMany(ids)` -> Dictionary<long, Row>, `Search(q, limit, rentType, group)`,
  `Create(dict)`, `FindOrCreateByName(name)`, `Update(id, dict)` (non-empty fields only), `AddGroup(id, key)`,
  `RegisterUsage(id => IEnumerable<CustomerUsage(module, label, count)>)`.
- `ctx.Core.Line` — `IsConfigured()`, `LinkOf(customerId)`, `LinksOf(ids)` -> Dictionary<long, Row>,
  `PublicUrl(path)` (null when unset), `Line.DocMessage(new DocOptions {...})` (static) -> JsonObject,
  `await Push(customerId, JsonArray messages, new PushMeta(module, @ref, kind, summary, user))`.
- `ctx.Core.Ai` — `IsConfigured()`, `await ReadMeter(dataUrl, kind, prev)` -> JsonObject.
- `ctx.Db`, `ctx.DataDir`, `ctx.PublicRouter` (/p/<id>, no login).

## Rules
- A module is `public sealed class XxxModule : IAppModule` (Id, Name, Icon, Version, Description, Menu,
  CustomerGroup, Migrations, Setup(ctx)). Split code into files the way the JS was split.
- Everything culture-invariant (the server may run with a Thai locale: never call ToString() on dates/numbers
  without `CultureInfo.InvariantCulture`; dates as `yyyy-MM-dd`). JS `new Date()` = local time.
- Keep JSON number shapes: whole numbers should serialise as `3500`, not `3500.0` (double 3500 already does).
  JSON `null` vs missing matters: keep keys the JS returned even when null.
- JSON columns stored as text (items, payment, data, extras) — parse with `J.ParseArray/ParseObject`, store with `ToJsonString()`.
  Keep the stored text format compatible with what the JS wrote (JSON.stringify, no spaces).
- Build only your project so builds don't collide: `dotnet build Ap4.<Name> -p:BuildProjectReferences=false -nologo -v q`
  (run from `D:\Company\ap4\dotnet`). Don't edit Ap4.Core or Ap4.Server, and don't start servers.
