// The SQL Server database that holds everything. Each former database file is a schema of its own:
//   owner (AP4 itself)  core, rental, rooms, gps          price list, businesses, bills: platform
//   subscriber <n>      t<n>_core, t<n>_rental, t<n>_rooms, t<n>_gps
// Uploaded pictures stay in the data folder.
//
// Login (never in the source code), first one found:
//   1. ConnectionStrings:Ap4 in appsettings.json, or the environment variable ConnectionStrings__Ap4
//   2. <data folder>/sqlserver.json  { "server", "database", "user", "password", "trust_certificate" }   user "" = Windows login
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Ap4.Core;

/// <summary>Work that runs by itself (subscription bills, GPS). Off (BACKGROUND_JOBS=false) when a second program uses the live database.</summary>
public static class BackgroundJobs { public static bool Enabled = true; }

public sealed class DbServer
{
    private readonly string _connection;
    public string Database { get; }
    public string Server { get; }

    public DbServer(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString) { ApplicationName = "AP4", MultipleActiveResultSets = false };
        if (b.InitialCatalog == "") throw new Exception("การเชื่อมต่อ SQL Server ยังไม่ได้ระบุชื่อฐานข้อมูล (database)");
        _connection = b.ConnectionString;
        Database = b.InitialCatalog; Server = b.DataSource;
    }

    public static DbServer FromConfig(string? connectionString, string dataDir)
    {
        if (!string.IsNullOrWhiteSpace(connectionString)) return new DbServer(connectionString);
        var file = Path.Combine(dataDir, "sqlserver.json");
        if (!File.Exists(file)) throw new Exception($"ยังไม่ได้ตั้งค่า SQL Server: สร้างไฟล์ {file} (ดูตัวอย่างใน docs/SQLSERVER.md)");
        JsonObject o;
        try { o = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new Exception(); }
        catch { throw new Exception($"อ่านไฟล์ {file} ไม่ได้: รูปแบบ JSON ไม่ถูกต้อง (ถ้ารหัสผ่านมี \\ ให้พิมพ์เป็น \\\\ และถ้ามี \" ให้พิมพ์เป็น \\\")"); }
        string user = J.Trim(o["user"]), password = J.Str(o["password"]);
        if (J.Trim(o["server"]) == "") throw new Exception($"ยังไม่ได้กรอก server ในไฟล์ {file}");
        if (user != "" && password == "") throw new Exception($"ยังไม่ได้กรอกรหัสผ่านของ SQL Server ในไฟล์ {file}");
        var b = new SqlConnectionStringBuilder
        {
            DataSource = J.Trim(o["server"]), InitialCatalog = J.Trim(o["database"]) is { Length: > 0 } d ? d : "AP4",
            Encrypt = SqlConnectionEncryptOption.Mandatory, TrustServerCertificate = J.Truthy(o["trust_certificate"]), ConnectTimeout = 15,
        };
        if (user == "") b.IntegratedSecurity = true; else { b.UserID = user; b.Password = password; }
        return new DbServer(b.ConnectionString);
    }

    /// <summary>An open connection from the pool.</summary>
    internal SqlConnection Connect()
    {
        var c = new SqlConnection(_connection);
        try { c.Open(); return c; } catch { c.Dispose(); throw; }
    }

    /// <summary>name: core, platform, gps or a module id. tenant 0 = the owner.</summary>
    public static string SchemaOf(string name, long tenant = 0) => tenant == 0 ? name : $"t{tenant}_{name}";
    public Db Open(string name, long tenant = 0) => new(this, SchemaOf(name, tenant));

    /// <summary>Waits until the server answers (after a restart of the machine it may start later than the web site) and creates the database when it is missing.</summary>
    public void Ready(int waitSeconds = 60, bool create = true)
    {
        var until = DateTime.UtcNow.AddSeconds(waitSeconds);
        while (true)
        {
            try { using var c = Connect(); return; }
            catch (SqlException e) when (e.Number == 4060 && !create) { throw new Exception($"ไม่พบฐานข้อมูล {Database} บน {Server} หรือผู้ใช้นี้ไม่มีสิทธิ์เปิด", e); }
            catch (SqlException e) when (e.Number == 4060) { Create(); return; }
            catch (SqlException e) when (e.Number == 18456) { throw new Exception($"SQL Server {Server} ไม่รับชื่อผู้ใช้หรือรหัสผ่านนี้", e); }
            catch (SqlException e) when (e.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            { throw new Exception($"ใบรับรองของ SQL Server {Server} ไม่ผ่านการตรวจสอบ: {e.Message}", e); }
            catch (SqlException e) when (DateTime.UtcNow >= until) { throw new Exception($"เชื่อมต่อ SQL Server {Server} ไม่ได้: {e.Message}", e); }
            catch (SqlException) { Thread.Sleep(2000); }
        }
    }

    private void Create()
    {
        var name = "[" + Database.Replace("]", "]]") + "]";
        try
        {
            using var c = new SqlConnection(new SqlConnectionStringBuilder(_connection) { InitialCatalog = "master", Pooling = false }.ConnectionString);
            c.Open();
            foreach (var sql in new[] { $"CREATE DATABASE {name}", $"ALTER DATABASE {name} SET READ_COMMITTED_SNAPSHOT ON" })
            {
                using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
                cmd.ExecuteNonQuery();
            }
        }
        catch (SqlException e)
        {
            throw new Exception($"เปิดฐานข้อมูล {Database} บน {Server} ไม่ได้ และสร้างใหม่ไม่ได้: {e.Message} (ให้ผู้ดูแล SQL Server สร้างฐานข้อมูลนี้และให้ผู้ใช้เป็น db_owner)", e);
        }
        SqlConnection.ClearAllPools();
    }
}
