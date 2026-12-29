// SQLite access in the same shape as the old Node code (node:sqlite): positional ? parameters,
// rows as dictionaries keyed by column name (serialised to JSON as-is), migrations as an append-only list.
// One connection per database file, guarded by a lock (SQLite connections are not thread-safe).
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Ap4.Core;

/// <summary>One result row. Values are long (INTEGER), double (REAL), string (TEXT), byte[] or null.</summary>
public sealed class Row : Dictionary<string, object?>
{
    public Row() : base(StringComparer.Ordinal) { }
    public Row(IDictionary<string, object?> src) : base(src, StringComparer.Ordinal) { }

    public object? Val(string k) => TryGetValue(k, out var v) ? v : null;
    public long Long(string k) => Val(k) switch { null => 0, long l => l, double d => (long)d, string s when long.TryParse(s, out var x) => x, var v => Convert.ToInt64(v) };
    public long? LongN(string k) => Val(k) is null ? null : Long(k);
    public double Dbl(string k) => Val(k) switch { null => 0, long l => l, double d => d, string s when double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) => x, var v => Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) };
    public double? DblN(string k) => Val(k) is null ? null : Dbl(k);
    /// <summary>JS String(v ?? '')</summary>
    public string Str(string k) => Val(k) switch { null => "", string s => s, double d => J.NumToString(d), var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "" };
    public bool Truthy(string k) => J.Truthy(Val(k));
    public Row With(string k, object? v) { this[k] = v; return this; }
    public Row Clone() => new(this);
}

public readonly record struct RunResult(long Changes, long LastInsertRowid);

public sealed class Db : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly object _gate = new();
    private int _txDepth;
    public string File { get; }

    public Db(string file)
    {
        File = file;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        _conn.Open();
        Exec("PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;");
    }

    public void Dispose() { lock (_gate) _conn.Dispose(); }

    // "? ... ?" -> "$p1 ... $p2" (skips quoted literals and identifiers)
    private static string Rewrite(string sql, out int count)
    {
        var sb = new StringBuilder(sql.Length + 16);
        count = 0;
        char quote = '\0';
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (c is '\'' or '"' or '`') { quote = c; sb.Append(c); continue; }
            if (c == '[') { quote = ']'; sb.Append(c); continue; }
            if (c == '?' && (i + 1 >= sql.Length || !char.IsDigit(sql[i + 1]))) { count++; sb.Append("$p").Append(count); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static object ToDbValue(object? v) => v switch
    {
        null => DBNull.Value,
        bool b => b ? 1L : 0L,
        int i => (long)i,
        long l => l,
        double d => double.IsFinite(d) ? d : throw new ArgumentException("ค่าตัวเลขไม่ถูกต้อง"),
        float f => (double)f,
        decimal m => (double)m,
        string s => s,
        byte[] bytes => bytes,
        JsonValue jv => J.ToPlain(jv) is { } p ? ToDbValue(p) : DBNull.Value,
        JsonNode jn => jn.ToJsonString(),
        Enum e => Convert.ToInt64(e),
        _ => v.ToString() ?? "",
    };

    private SqliteCommand Cmd(string sql, object?[] args)
    {
        var text = Rewrite(sql, out var n);
        if (n != args.Length) throw new ArgumentException($"SQL expects {n} parameters but got {args.Length}: {sql}");
        var cmd = _conn.CreateCommand();
        cmd.CommandText = text;
        for (int i = 0; i < n; i++) cmd.Parameters.AddWithValue("$p" + (i + 1), ToDbValue(args[i]));
        return cmd;
    }

    private static Row ReadRow(SqliteDataReader r)
    {
        var row = new Row();
        for (int i = 0; i < r.FieldCount; i++)
        {
            var v = r.GetValue(i);
            row[r.GetName(i)] = v is DBNull ? null : v;
        }
        return row;
    }

    public List<Row> All(string sql, params object?[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            using var r = cmd.ExecuteReader();
            var list = new List<Row>();
            while (r.Read()) list.Add(ReadRow(r));
            return list;
        }
    }

    public Row? Get(string sql, params object?[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadRow(r) : null;
        }
    }

    /// <summary>First column of the first row (null when no row).</summary>
    public object? Scalar(string sql, params object?[] args)
    {
        var row = Get(sql, args);
        return row is null || row.Count == 0 ? null : row.First().Value;
    }
    public long ScalarLong(string sql, params object?[] args) => Scalar(sql, args) switch { null => 0, long l => l, double d => (long)d, var v => Convert.ToInt64(v) };

    public RunResult Run(string sql, params object?[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            var changes = cmd.ExecuteNonQuery();
            using var last = _conn.CreateCommand();
            last.CommandText = "SELECT last_insert_rowid()";
            return new RunResult(changes, (long)(last.ExecuteScalar() ?? 0L));
        }
    }

    /// <summary>Runs one or more statements without parameters.</summary>
    public void Exec(string sql)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Runs fn in a transaction (nested calls join the outer one). Do not await inside.</summary>
    public T Tx<T>(Func<T> fn)
    {
        lock (_gate)
        {
            if (_txDepth > 0) { _txDepth++; try { return fn(); } finally { _txDepth--; } }
            Exec("BEGIN");
            _txDepth = 1;
            try
            {
                var r = fn();
                _txDepth = 0;
                Exec("COMMIT");
                return r;
            }
            catch
            {
                _txDepth = 0;
                Exec("ROLLBACK");
                throw;
            }
        }
    }
    public void Tx(Action fn) => Tx<object?>(() => { fn(); return null; });

    /// <summary>migrations: index+1 is the version. Never edit an applied one, append instead.</summary>
    public void Migrate(IReadOnlyList<string> migrations)
    {
        Exec("CREATE TABLE IF NOT EXISTS _migrations (version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL)");
        var done = All("SELECT version FROM _migrations").Select(r => r.Long("version")).ToHashSet();
        for (int i = 0; i < migrations.Count; i++)
        {
            var v = i + 1;
            if (done.Contains(v)) continue;
            Tx(() =>
            {
                Exec(migrations[i]);
                Run("INSERT INTO _migrations (version, applied_at) VALUES (?, datetime('now'))", v);
            });
        }
    }

    /// <summary>"?,?,?" for an IN (...) list.</summary>
    public static string Marks(int n) => string.Join(",", Enumerable.Repeat("?", n));
}
