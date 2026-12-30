// Moves the data of the former SQLite files (data/*.db, data/modules/*.db, data/tenants/<n>/...) into SQL Server:
//   Ap4.Server.exe migrate-sqlite [--source <data folder>] [--check] [--replace]
// The files are only read. Ids stay the same. Everything is written in one transaction and compared row by row with the
// files before it is committed, so a failure leaves SQL Server as it was.
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace Ap4.Core;

public static class SqliteImport
{
    sealed record Source(string File, string Schema, IReadOnlyList<string> Migrations);
    sealed record Column(string Name, string Type, int MaxLength); // MaxLength: characters, -1 = no limit
    sealed record Table(string Name, List<Column> Columns, List<string> Key, bool Identity, long Rows, long Sequence);

    /// <summary>Written next to the SQLite files after a successful move.</summary>
    const string Moved = "sqlserver-moved.json";

    /// <summary>Do not start on an empty (or somebody else's) database while the data folder still holds SQLite files that were never moved.</summary>
    public static void StopIfNotMoved(DbServer server, string dataDir, bool needMark = true)
    {
        if (!File.Exists(Path.Combine(dataDir, "core.db"))) return;
        using var c = server.Connect();
        using var q = new SqlCommand("IF OBJECT_ID('core.users') IS NULL SELECT 0 ELSE EXEC('SELECT COUNT(*) FROM core.users')", c);
        if ((!needMark || File.Exists(Path.Combine(dataDir, Moved))) && Convert.ToInt64(q.ExecuteScalar(), CultureInfo.InvariantCulture) > 0) return;
        throw new Exception($"พบข้อมูลเดิม (SQLite) ใน {dataDir} ที่ยังไม่ได้ย้ายเข้า SQL Server จึงยังไม่เปิดระบบ\nให้รัน Ap4.Server.exe migrate-sqlite ก่อน (ดู docs/SQLSERVER.md) ถ้าไม่ใช้ข้อมูลชุดนี้แล้ว ให้ย้ายไฟล์ .db ออกจากโฟลเดอร์");
    }

    public static int Run(DbServer server, string dataDir, IReadOnlyList<IAppModule> modules, string[] args)
    {
        string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var source = Path.GetFullPath(Arg("--source") ?? dataDir);
        bool replace = args.Contains("--replace"), check = args.Contains("--check");
        var temp = Directory.CreateTempSubdirectory("ap4-migrate-").FullName;
        try
        {
            var known = Sources(source, modules).ToList();
            var files = known.Where(s => File.Exists(s.File)).ToList();
            if (!files.Any(s => s.Schema == "core")) throw new Exception($"ไม่พบ core.db ใน {source}");
            foreach (var other in Directory.EnumerateFiles(source, "*.db", SearchOption.AllDirectories).Where(f => !known.Any(s => string.Equals(s.File, f, StringComparison.OrdinalIgnoreCase))))
                Console.WriteLine($"ข้าม {Path.GetRelativePath(source, other)}: ไม่มีโมดูลที่ใช้ไฟล์นี้แล้ว ({CountAll(other)} แถว)");

            Console.WriteLine($"ต้นทาง:  {source}\nปลายทาง: SQL Server {server.Server} ฐานข้อมูล {server.Database}\n");
            server.Ready(10);
            foreach (var s in files) new Db(server, s.Schema).Migrate(s.Migrations); // creates missing tables only

            using var target = server.Connect();
            using var tx = target.BeginTransaction();
            var filled = files.Select(s => s.Schema).Distinct().SelectMany(s => Tables(target, tx, s)
                .Where(t => !(s.EndsWith("core", StringComparison.Ordinal) && t == "modules")) // filled by the program itself when it starts
                .Where(t => Scalar(target, tx, $"SELECT COUNT_BIG(*) FROM [{s}].[{t}]") > 0).Select(t => $"{s}.{t}")).ToList();
            if (filled.Count > 0 && !replace && !check)
                throw new Exception($"ปลายทางมีข้อมูลอยู่แล้ว ({string.Join(", ", filled.Take(8))}{(filled.Count > 8 ? " ..." : "")}) จึงยังไม่ได้ย้าย\nถ้าต้องการลบข้อมูลในปลายทางแล้วย้ายใหม่ทั้งหมด ให้เพิ่ม --replace");

            long total = 0;
            foreach (var s in files)
            {
                using var lite = Snapshot(s.File, temp);
                var version = (long)(LiteScalar(lite, "SELECT COALESCE(MAX(version), 0) FROM _migrations") ?? 0L);
                if (version > s.Migrations.Count) throw new Exception($"{s.File} มาจากโปรแกรมรุ่นใหม่กว่า (v{version})");
                Console.WriteLine($"{Path.GetRelativePath(source, s.File)} -> {s.Schema}");
                var tables = Plan(lite, target, tx, s.Schema);
                if (!check)
                {
                    foreach (var t in Tables(target, tx, s.Schema)) Exec(target, tx, $"ALTER TABLE [{s.Schema}].[{t}] NOCHECK CONSTRAINT ALL; DISABLE TRIGGER ALL ON [{s.Schema}].[{t}];");
                    foreach (var t in Tables(target, tx, s.Schema)) Exec(target, tx, $"DELETE FROM [{s.Schema}].[{t}]");
                    foreach (var t in tables) Copy(lite, target, tx, s.Schema, t);
                    // links between tables are checked again here: an orphan stops the move
                    foreach (var t in Tables(target, tx, s.Schema)) Exec(target, tx, $"ALTER TABLE [{s.Schema}].[{t}] WITH CHECK CHECK CONSTRAINT ALL; ENABLE TRIGGER ALL ON [{s.Schema}].[{t}];");
                }
                foreach (var t in tables)
                {
                    Compare(lite, target, tx, s.Schema, t);
                    Console.WriteLine($"  {t.Name,-18} {t.Rows,9:N0} แถว  ตรงกัน");
                    total += t.Rows;
                }
            }
            if (check) { tx.Rollback(); Console.WriteLine($"\nตรวจแล้ว ข้อมูลตรงกันทั้งหมด {total:N0} แถว (ไม่ได้เขียนอะไร)"); return 0; }
            tx.Commit();
            var note = Path.Combine(source, Moved);
            try { File.WriteAllText(note, new System.Text.Json.Nodes.JsonObject { ["moved_at"] = DateTime.Now.ToString("s"), ["server"] = server.Server, ["database"] = server.Database, ["rows"] = total }.ToJsonString()); }
            catch (Exception e) { Console.WriteLine($"ย้ายแล้ว แต่เขียนไฟล์ {note} ไม่ได้ ({e.Message}) โปรแกรมจะไม่ยอมเปิดจนกว่าจะมีไฟล์นี้"); }
            Console.WriteLine($"\nย้ายเสร็จ {total:N0} แถว ตรวจแล้วตรงกับไฟล์เดิมทุกแถว\nไฟล์รูป (สลิป รูปมิเตอร์) ยังอยู่ในโฟลเดอร์ data ตามเดิม ห้ามลบโฟลเดอร์นี้");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"\nย้ายไม่สำเร็จ ข้อมูลในปลายทางไม่เปลี่ยน: {e.Message}");
            return 1;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(temp, true); } catch (Exception e) { Console.Error.WriteLine($"ลบสำเนาชั่วคราวไม่ได้ กรุณาลบเอง: {temp} ({e.Message})"); }
        }
    }

    static IEnumerable<Source> Sources(string dir, IReadOnlyList<IAppModule> modules)
    {
        yield return new(Path.Combine(dir, "platform.db"), "platform", Platform.Migrations);
        var places = new List<(string dir, long id)> { (dir, 0) };
        if (Directory.Exists(Path.Combine(dir, "tenants")))
            places.AddRange(Directory.GetDirectories(Path.Combine(dir, "tenants")).Where(d => long.TryParse(Path.GetFileName(d), out _)).Select(d => (d, long.Parse(Path.GetFileName(d)))));
        foreach (var (d, id) in places)
        {
            yield return new(Path.Combine(d, "core.db"), DbServer.SchemaOf("core", id), CoreSchema.Migrations);
            foreach (var m in modules)
            {
                yield return new(Path.Combine(d, "modules", $"{m.Id}.db"), DbServer.SchemaOf(m.Id, id), m.Migrations);
                foreach (var (name, list) in m.ExtraDbs) yield return new(Path.Combine(d, $"{name}.db"), DbServer.SchemaOf(name, id), list);
            }
        }
    }

    // a consistent copy, also while the old program is still writing
    static SqliteConnection Snapshot(string file, string temp)
    {
        var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".db"), Pooling = false }.ToString());
        copy.Open();
        using var src = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        src.Open();
        src.BackupDatabase(copy);
        return copy;
    }

    static List<string> LiteTables(SqliteConnection c) => LiteList(c, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> '_migrations' ORDER BY name");
    static long CountAll(string file)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        return LiteTables(c).Sum(t => (long)LiteScalar(c, $"SELECT COUNT(*) FROM \"{t}\"")!);
    }

    static List<Table> Plan(SqliteConnection lite, SqlConnection target, SqlTransaction tx, string schema)
    {
        var there = Tables(target, tx, schema);
        var list = new List<Table>();
        foreach (var name in LiteTables(lite))
        {
            var rows = (long)LiteScalar(lite, $"SELECT COUNT(*) FROM \"{name}\"")!;
            if (!there.Contains(name)) { if (rows == 0) continue; throw new Exception($"ไม่มีตาราง {schema}.{name} ในปลายทาง"); }
            var cols = new List<Column>();
            var key = new List<string>();
            var identity = false;
            using (var cmd = new SqlCommand(@"SELECT c.name, t.name, c.max_length, c.is_identity, ISNULL(ic.key_ordinal, 0) FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
                LEFT JOIN sys.indexes i ON i.object_id = c.object_id AND i.is_primary_key = 1
                LEFT JOIN sys.index_columns ic ON ic.object_id = c.object_id AND ic.index_id = i.index_id AND ic.column_id = c.column_id
                WHERE c.object_id = OBJECT_ID(@t) ORDER BY ISNULL(ic.key_ordinal, 0), c.column_id", target, tx))
            {
                cmd.Parameters.AddWithValue("@t", $"[{schema}].[{name}]");
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    int len = r.GetInt16(2);
                    cols.Add(new(r.GetString(0), r.GetString(1), len == -1 ? -1 : len / 2));
                    if (r.GetBoolean(3)) identity = true;
                    if (Convert.ToInt32(r.GetValue(4)) > 0) key.Add(r.GetString(0));
                }
            }
            var has = LiteList(lite, $"SELECT name FROM pragma_table_info('{name}')");
            if (has.FirstOrDefault(h => !cols.Any(c => c.Name == h)) is { } extra) throw new Exception($"ไม่มีคอลัมน์ {schema}.{name}.{extra} ในปลายทาง");
            // ids of deleted rows must not come back where the old file kept count of them
            var seq = identity && LiteScalar(lite, "SELECT 1 FROM sqlite_master WHERE name = 'sqlite_sequence'") is not null
                ? (long)(LiteScalar(lite, $"SELECT seq FROM sqlite_sequence WHERE name = '{name}'") ?? 0L) : 0;
            list.Add(new(name, [.. cols.Where(c => has.Contains(c.Name))], key, identity, rows, seq));
        }
        return list;
    }

    // rows of the file, with the types of the target table
    static IEnumerable<object?[]> Rows(SqliteConnection lite, Table t)
    {
        using var cmd = lite.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", t.Columns.Select(c => $"\"{c.Name}\""))} FROM \"{t.Name}\" ORDER BY {string.Join(", ", t.Key.Select(k => $"\"{k}\""))}";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new object?[t.Columns.Count];
            for (var i = 0; i < row.Length; i++)
                try { row[i] = r.IsDBNull(i) ? null : Value(r.GetValue(i), t.Columns[i]); }
                catch (Exception e) { throw new Exception($"{t.Name}.{t.Columns[i].Name} ({string.Join(", ", t.Key.Select(k => $"{k} = {r[k]}"))}): {e.Message}"); }
            yield return row;
        }
    }

    static object Value(object v, Column c) => (c.Type, v) switch
    {
        ("bigint", long l) => l,
        ("bigint", double d) when d == Math.Floor(d) && Math.Abs(d) < 9e15 => (long)d,
        ("bigint", string s) when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => l,
        ("float", long l) => (double)l,
        ("float", double d) => d,
        ("float", string s) when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        ("nvarchar", string s) => c.MaxLength == -1 || s.Length <= c.MaxLength ? s : throw new Exception($"ข้อความยาว {s.Length} ตัวอักษร เกิน {c.MaxLength}"),
        ("nvarchar", long l) => l.ToString(CultureInfo.InvariantCulture),
        ("nvarchar", double d) => J.NumToString(d),
        ("varbinary", byte[] b) => b,
        _ => throw new Exception($"ค่าชนิด {v.GetType().Name} ลงคอลัมน์ {c.Type} ไม่ได้"),
    };

    static void Copy(SqliteConnection lite, SqlConnection target, SqlTransaction tx, string schema, Table t)
    {
        var data = new DataTable();
        foreach (var c in t.Columns) data.Columns.Add(c.Name, c.Type switch { "bigint" => typeof(long), "float" => typeof(double), "varbinary" => typeof(byte[]), _ => typeof(string) });
        using var bulk = new SqlBulkCopy(target, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock, tx) { DestinationTableName = $"[{schema}].[{t.Name}]", BulkCopyTimeout = 0 };
        foreach (var c in t.Columns) bulk.ColumnMappings.Add(c.Name, c.Name);
        foreach (var part in Rows(lite, t).Chunk(10_000))
        {
            data.Clear();
            foreach (var row in part) data.Rows.Add([.. row.Select(v => v ?? DBNull.Value)]);
            bulk.WriteToServer(data);
        }
        if (!t.Identity) return;
        var last = Scalar(target, tx, $"SELECT ISNULL(MAX(id), 0) FROM [{schema}].[{t.Name}]");
        if (Math.Max(last, t.Sequence) > 0) Exec(target, tx, $"DBCC CHECKIDENT ('[{schema}].[{t.Name}]', RESEED, {Math.Max(last, t.Sequence)}) WITH NO_INFOMSGS");
    }

    static void Compare(SqliteConnection lite, SqlConnection target, SqlTransaction tx, string schema, Table t)
    {
        using var cmd = new SqlCommand($"SELECT {string.Join(", ", t.Columns.Select(c => $"[{c.Name}]"))} FROM [{schema}].[{t.Name}] ORDER BY {string.Join(", ", t.Key.Select(k => $"[{k}]"))}", target, tx) { CommandTimeout = 0 };
        using var r = cmd.ExecuteReader();
        long n = 0;
        foreach (var row in Rows(lite, t))
        {
            n++;
            if (!r.Read()) throw new Exception($"{schema}.{t.Name}: ปลายทางมี {n - 1:N0} แถว แต่ต้นทางมี {t.Rows:N0} แถว");
            for (var i = 0; i < row.Length; i++)
            {
                var got = r.IsDBNull(i) ? null : r.GetValue(i);
                if (!(row[i] is byte[] a && got is byte[] b ? a.AsSpan().SequenceEqual(b) : Equals(row[i], got)))
                    throw new Exception($"{schema}.{t.Name}.{t.Columns[i].Name} แถวที่ {n:N0} ไม่ตรงกับต้นทาง");
            }
        }
        if (r.Read()) throw new Exception($"{schema}.{t.Name}: ปลายทางมีแถวมากกว่าต้นทาง ({t.Rows:N0} แถว)");
    }

    // ---------- small helpers ----------
    static List<string> Tables(SqlConnection c, SqlTransaction tx, string schema)
    {
        using var cmd = new SqlCommand("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID(@s) AND name <> '_migrations' ORDER BY name", c, tx);
        cmd.Parameters.AddWithValue("@s", schema);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }
    static void Exec(SqlConnection c, SqlTransaction tx, string sql) { using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = 0 }; cmd.ExecuteNonQuery(); }
    static long Scalar(SqlConnection c, SqlTransaction tx, string sql) { using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = 0 }; return Convert.ToInt64(cmd.ExecuteScalar()); }
    static object? LiteScalar(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar() is { } v and not DBNull ? v : null; }
    static List<string> LiteList(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }
}
