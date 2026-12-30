// SQL Server access: positional ? parameters, rows as dictionaries keyed by column name (serialised to JSON as-is),
// migrations as an append-only list. One Db = one schema (see DbServer); table names in the SQL are written without it.
// Calls on one Db run one at a time (as with the former SQLite files), so "read, decide, write" inside Tx is safe in this process.
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Ap4.Core;

/// <summary>One result row. Values are long (BIGINT), double (FLOAT), string (NVARCHAR), byte[] or null.</summary>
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

public sealed class Db
{
    private readonly DbServer _server;
    private readonly string _schema; // quoted
    private readonly object _gate = new();
    private int _txDepth;
    private SqlConnection? _txConn;
    private SqlTransaction? _tx;
    public string Schema { get; }

    public Db(DbServer server, string schema)
    {
        if (!Regex.IsMatch(schema, "^[a-z0-9_-]+$")) throw new ArgumentException($"invalid schema {schema}");
        _server = server; Schema = schema; _schema = $"[{schema}]";
    }

    /// <summary>Time stamps as stored in the database. SQL can use them as @utcnow and @localnow.</summary>
    public static string UtcNow() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public static string LocalNow() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>A UNIQUE rule refused the row.</summary>
    public static bool IsDuplicate(Exception e) => e is SqlException { Number: 2601 or 2627 };

    // "? ... ?" -> "@p1 ... @p2", and the schema in front of table names (the word after FROM, JOIN, INTO, UPDATE, TABLE, REFERENCES,
    // and in CREATE INDEX/TRIGGER ... ON). Literals, [quoted names] and comments are left alone.
    private string Rewrite(string sql, out int count)
    {
        var sb = new StringBuilder(sql.Length + 64);
        count = 0;
        bool table = false, ddlOn = false; // the next word is a table name / is the ON of CREATE INDEX or TRIGGER still to come
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { while (i < sql.Length && sql[i] != '\n') i++; continue; }
            if (c is '\'' or '"' or '[')
            {
                char end = c == '[' ? ']' : c;
                int j = i + 1;
                while (j < sql.Length && (sql[j] != end || (j + 1 < sql.Length && sql[j + 1] == end))) j += sql[j] == end ? 2 : 1;
                j = Math.Min(j, sql.Length - 1);
                // Thai text needs N'...': without it SQL Server reads ????
                if (c == '\'' && !(i > 0 && sql[i - 1] is 'N' or 'n') && sql.AsSpan(i, j - i).ContainsAnyExceptInRange('\0', '\x7f')) sb.Append('N');
                sb.Append(sql, i, j + 1 - i);
                i = j + 1; table = false;
                continue;
            }
            if (c == '?') { count++; sb.Append("@p").Append(count); i++; table = false; continue; }
            if (char.IsLetter(c) || c is '_' or '@' or '#')
            {
                int j = i + 1;
                while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] is '_' or '@' or '#')) j++;
                var word = sql[i..j];
                var up = word.ToUpperInvariant();
                bool member = (i > 0 && sql[i - 1] == '.') || (j < sql.Length && sql[j] == '.');
                if (table && !member && c is not ('@' or '#') && up is not ("INSERTED" or "DELETED" or "SELECT")) sb.Append(_schema).Append(".[").Append(word).Append(']');
                else sb.Append(word);
                table = !member && (up is "FROM" or "JOIN" or "INTO" or "UPDATE" or "TABLE" or "REFERENCES" or "TRIGGER" || (up == "ON" && ddlOn));
                if (up is "INDEX" or "TRIGGER") ddlOn = true; else if (up == "ON") ddlOn = false;
                i = j;
                continue;
            }
            if (!char.IsWhiteSpace(c)) table = false;
            sb.Append(c); i++;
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

    private static SqlParameter Param(string name, object? value)
    {
        var v = ToDbValue(value);
        return v switch
        {
            string s => new(name, SqlDbType.NVarChar, s.Length <= 4000 ? 4000 : -1) { Value = s }, // one plan for all lengths
            DBNull => new(name, SqlDbType.NVarChar, 4000) { Value = v },
            _ => new(name, v),
        };
    }

    // runs fn with a command on the transaction's connection, or on one from the pool
    private T Use<T>(string sql, object?[] args, Func<SqlCommand, T> fn)
    {
        var text = Rewrite(sql, out var n);
        if (n != args.Length) throw new ArgumentException($"SQL expects {n} parameters but got {args.Length}: {sql}");
        lock (_gate)
        {
            var conn = _txConn ?? _server.Connect();
            try
            {
                using var cmd = new SqlCommand(text, conn, _tx) { CommandTimeout = 120 };
                for (int i = 0; i < n; i++) cmd.Parameters.Add(Param("@p" + (i + 1), args[i]));
                if (text.Contains("@utcnow", StringComparison.Ordinal)) cmd.Parameters.Add(Param("@utcnow", UtcNow()));
                if (text.Contains("@localnow", StringComparison.Ordinal)) cmd.Parameters.Add(Param("@localnow", LocalNow()));
                return fn(cmd);
            }
            finally { if (conn != _txConn) conn.Dispose(); }
        }
    }

    private static Row ReadRow(SqlDataReader r)
    {
        var row = new Row();
        for (int i = 0; i < r.FieldCount; i++)
            row[r.GetName(i)] = r.GetValue(i) switch
            {
                DBNull => null,
                int n => (long)n, // COUNT(*), SELECT 1
                decimal m => (double)m,
                bool b => b ? 1L : 0L,
                var v => v,
            };
        return row;
    }

    public List<Row> All(string sql, params object?[] args) => Use(sql, args, cmd =>
    {
        using var r = cmd.ExecuteReader();
        var list = new List<Row>();
        while (r.Read()) list.Add(ReadRow(r));
        return list;
    });

    public Row? Get(string sql, params object?[] args) => Use(sql, args, cmd =>
    {
        using var r = cmd.ExecuteReader(CommandBehavior.SingleRow);
        return r.Read() ? ReadRow(r) : null;
    });

    /// <summary>First column of the first row (null when no row).</summary>
    public object? Scalar(string sql, params object?[] args)
    {
        var row = Get(sql, args);
        return row is null || row.Count == 0 ? null : row.First().Value;
    }
    public long ScalarLong(string sql, params object?[] args) => Scalar(sql, args) switch { null => 0, long l => l, double d => (long)d, var v => Convert.ToInt64(v) };

    /// <summary>One INSERT, UPDATE or DELETE. LastInsertRowid is the new IDENTITY value (0 when there is none).</summary>
    public RunResult Run(string sql, params object?[] args) => Use(sql + ";\nSELECT CAST(@@ROWCOUNT AS BIGINT), CAST(SCOPE_IDENTITY() AS BIGINT);", args, cmd =>
    {
        using var r = cmd.ExecuteReader();
        r.Read();
        var res = new RunResult(r.GetInt64(0), r.IsDBNull(1) ? 0 : r.GetInt64(1));
        while (r.NextResult()) { }
        return res;
    });

    /// <summary>INSERT, unless a row with the same unique value exists already (Changes = 0).</summary>
    public RunResult InsertIgnore(string table, params (string col, object? val)[] row)
    {
        try { return Run($"INSERT INTO {table} ({Cols(row)}) VALUES ({Marks(row.Length)})", [.. row.Select(c => c.val)]); }
        catch (SqlException e) when (IsDuplicate(e)) { return new(0, 0); } // only the statement is undone, not the transaction
    }

    /// <summary>Updates the row with this key, or inserts it.</summary>
    public void Upsert(string table, (string col, object? val)[] key, params (string col, object? val)[] values) => Tx(() =>
    {
        var n = Run($"UPDATE {table} SET {string.Join(", ", values.Select(c => $"[{c.col}] = ?"))} WHERE {string.Join(" AND ", key.Select(c => $"[{c.col}] = ?"))}",
            [.. values.Select(c => c.val), .. key.Select(c => c.val)]).Changes;
        if (n == 0) Run($"INSERT INTO {table} ({Cols([.. key, .. values])}) VALUES ({Marks(key.Length + values.Length)})", [.. key.Select(c => c.val), .. values.Select(c => c.val)]);
    });
    private static string Cols((string col, object? val)[] row) => string.Join(", ", row.Select(c => $"[{c.col}]"));

    /// <summary>Saves a value in this schema's settings table.</summary>
    public void PutSetting(string key, string value) => Upsert("settings", [("key", key)], ("value", value));

    /// <summary>Runs one or more statements without parameters. A line "GO" starts a new batch.</summary>
    public void Exec(string sql)
    {
        foreach (var batch in Regex.Split(sql, @"^\s*GO\s*$", RegexOptions.Multiline))
            if (batch.Trim() != "") Use(batch, [], cmd => cmd.ExecuteNonQuery());
    }

    /// <summary>Runs fn in a transaction (nested calls join the outer one). Do not await inside.</summary>
    public T Tx<T>(Func<T> fn)
    {
        lock (_gate)
        {
            if (_txDepth > 0) { _txDepth++; try { return fn(); } finally { _txDepth--; } }
            using var conn = _server.Connect();
            using var tx = conn.BeginTransaction();
            (_txConn, _tx, _txDepth) = (conn, tx, 1);
            try
            {
                var r = fn();
                tx.Commit();
                return r;
            }
            catch
            {
                try { tx.Rollback(); } catch { /* the connection is gone: the server has undone it */ }
                throw;
            }
            finally { (_txConn, _tx, _txDepth) = (null, null, 0); }
        }
    }
    public void Tx(Action fn) => Tx<object?>(() => { fn(); return null; });

    // Text compares exactly, character by character (Thai included), as the program does. Name another collation in the column to differ.
    const string TextCollation = "Latin1_General_100_BIN2";
    static readonly Regex TextType = new(@"\bNVARCHAR\s*\(\s*(?:\d+|MAX)\s*\)(?!\s*COLLATE)", RegexOptions.IgnoreCase);

    /// <summary>Creates the schema and applies the migrations: index+1 is the version. Never edit an applied one, append instead.</summary>
    public void Migrate(IReadOnlyList<string> migrations)
    {
        Tx(() =>
        {
            Exec("EXEC sp_getapplock @Resource = 'ap4_migrate', @LockMode = 'Exclusive', @LockTimeout = 60000;"); // two processes may start together (IIS recycle)
            Exec($"IF SCHEMA_ID('{Schema}') IS NULL EXEC('CREATE SCHEMA {_schema}');");
            Exec($"IF OBJECT_ID('{_schema}._migrations') IS NULL CREATE TABLE _migrations (version BIGINT NOT NULL PRIMARY KEY, applied_at NVARCHAR(40) NOT NULL);");
            var done = All("SELECT version FROM _migrations").Select(r => r.Long("version")).ToHashSet();
            for (int i = 0; i < migrations.Count; i++)
            {
                if (done.Contains(i + 1)) continue;
                Exec(TextType.Replace(migrations[i], m => $"{m.Value} COLLATE {TextCollation}"));
                Run("INSERT INTO _migrations (version, applied_at) VALUES (?, @utcnow)", i + 1);
            }
        });
    }

    /// <summary>"?,?,?" for an IN (...) list (SQL Server takes at most 2,100 parameters: use Chunk).</summary>
    public static string Marks(int n) => string.Join(",", Enumerable.Repeat("?", n));
    public static IEnumerable<object?[]> Chunk<T>(IEnumerable<T> values) => values.Cast<object?>().Chunk(1000);
}
