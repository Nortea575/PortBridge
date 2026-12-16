using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using System.Text.Json;

namespace PortBridge.Database;

internal static class Connections
{
    public static DbConnection Create(string engine, string database, JsonElement data)
    {
        if (engine == "sqlite")
        {
            if (!Path.IsPathFullyQualified(database) || database.StartsWith(@"\\") || database.StartsWith("//"))
                throw new ArgumentException("请选择本机 SQLite 文件的完整路径。");
            if (data.Flag("create"))
                File.Open(database, FileMode.CreateNew, FileAccess.Write).Dispose();

            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database,
                Mode = SqliteOpenMode.ReadWrite,
                ForeignKeys = true,
                Pooling = false
            }.ConnectionString);
        }

        var host = data.Text("host").Trim();
        var port = data.Number("port", 65535);
        var integrated = engine == "sqlserver" && data.Flag("windowsAuth");
        var user = integrated ? "" : data.Text("user");
        data.TryGetPropertyValue("password", out var password);
        var tls = data.TryGetPropertyValue("tls", out var mode) ? mode : "verify";
        if (tls is not ("verify" or "require" or "off"))
            throw new ArgumentException("未知的 TLS 选项。");

        return engine switch
        {
            "mysql" => new MySqlConnection(new MySqlConnectionStringBuilder
            {
                Server = host, Port = (uint)port, Database = database, UserID = user, Password = password,
                SslMode = tls switch
                {
                    "verify" => MySqlSslMode.VerifyFull, "require" => MySqlSslMode.Required, _ => MySqlSslMode.Disabled
                },
                Pooling = false, ConnectionTimeout = 15, UseAffectedRows = false, AllowUserVariables = true,
                TreatTinyAsBoolean = false
            }.ConnectionString),
            "postgres" => new NpgsqlConnection(new NpgsqlConnectionStringBuilder
            {
                Host = host, Port = port, Database = database, Username = user, Password = password,
                SslMode = tls switch
                {
                    "verify" => SslMode.VerifyFull, "require" => SslMode.Require, _ => SslMode.Disable
                },
                Pooling = false, Timeout = 15
            }.ConnectionString),
            "sqlserver" => new SqlConnection(new SqlConnectionStringBuilder
            {
                DataSource = integrated && host.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase)
                    ? host : $"tcp:{host},{port}",
                InitialCatalog = database, IntegratedSecurity = integrated, UserID = user,
                Password = integrated ? "" : password, ConnectTimeout = 15, Pooling = false,
                Encrypt = tls == "off" ? SqlConnectionEncryptOption.Optional : SqlConnectionEncryptOption.Mandatory,
                TrustServerCertificate = tls != "verify"
            }.ConnectionString),
            _ => throw new ArgumentException("不支持的数据库类型。")
        };
    }
}
