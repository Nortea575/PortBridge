using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using NpgsqlTypes;

namespace PortBridge.Database;

internal sealed partial class DatabaseSession : IAsyncDisposable
{
    private DbConnection? connection;
    private bool transaction;
    private bool transactionFailed;
    private string engine = "";
    private int remainingBytes;

    private object Status() => new { connected = connection?.State == ConnectionState.Open, transaction };

    public async Task<object> RunAsync(string action, JsonElement data, CancellationToken token)
    {
        remainingBytes = 7 * 1024 * 1024;
        if (action == "db.status")
        {
            await RefreshTransactionAsync();
            return Status();
        }
        if (action == "db.connect")
        {
            if (connection != null)
                throw new InvalidOperationException("切换数据库前请先断开当前连接。");
            engine = data.Text("engine");
            var database = data.Text("database");
            var candidate = Connections.Create(engine, database, data);
            try
            {
                await candidate.OpenAsync(token);
                token.ThrowIfCancellationRequested();
                var version = candidate.ServerVersion;
                connection = candidate;
                return new { engine, database, version, transaction = false, connected = true };
            }
            catch
            {
                await candidate.DisposeAsync();
                throw;
            }
        }
        if (action == "db.disconnect")
        {
            if (transaction && connection?.State == ConnectionState.Open)
                throw new InvalidOperationException("请先提交或回滚当前事务。");
            await DisposeAsync();
            return Status();
        }
        if (connection?.State != ConnectionState.Open)
            throw new InvalidOperationException("请先连接数据库。");

        using var interruption = connection is SqliteConnection sqlite
            ? token.Register(() => SQLitePCL.raw.sqlite3_interrupt(sqlite.Handle)) : default;
        token.ThrowIfCancellationRequested();
        switch (action)
        {
            case "db.begin":
            case "db.commit":
            case "db.rollback":
                if (action == "db.begin" && transaction) throw new InvalidOperationException("事务已开启。");
                if (action != "db.begin" && !transaction) throw new InvalidOperationException("当前没有事务。");
                if (action == "db.commit" && transactionFailed)
                    throw new InvalidOperationException("事务已中止，请回滚。");
                var sql = action switch
                {
                    "db.begin" => engine == "mysql" ? "START TRANSACTION" : "BEGIN TRANSACTION",
                    "db.commit" => "COMMIT",
                    _ => "ROLLBACK"
                };
                await using (var control = Command(sql))
                    await control.ExecuteNonQueryAsync(token);
                transaction = action == "db.begin";
                transactionFailed = false;
                if (engine == "sqlserver") await RefreshTransactionAsync();
                return Status();
            case "db.tables":
                await using (var command = Command(Catalog.Tables(engine)))
                await using (var reader = await command.ExecuteReaderAsync(token))
                {
                    var tables = new List<object>();
                    while (await reader.ReadAsync(token))
                    {
                        var schema = reader.GetString(0);
                        var name = reader.GetString(1);
                        Reserve(Encoding.UTF8.GetByteCount(schema) + Encoding.UTF8.GetByteCount(name) + 40);
                        tables.Add(new { schema, name, type = reader.GetString(2) });
                    }
                    return new { tables };
                }
            case "db.execute":
                return await ExecuteAsync(data, token);
            case "db.rows":
            case "db.insert":
            case "db.update":
            case "db.delete":
                return await TableAsync(action, data, token);
            default:
                throw new ArgumentException("未知的数据库操作。");
        }
    }

    private DbCommand Command(string sql)
    {
        var command = connection!.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        return command;
    }

    private static void Bind(DbCommand command, string name, string? value, bool inferType = false)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        // PostgreSQL resolves an unknown literal using its destination column, including NULL and enums.
        if (inferType && parameter is NpgsqlParameter pg)
            pg.NpgsqlDbType = NpgsqlDbType.Unknown;
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private async Task<object> ExecuteAsync(JsonElement data, CancellationToken token)
    {
        var limit = data.Number("limit", 1000, 200);
        var sql = data.Text("sql");
        var before = transaction;
        await using var command = Command(sql);
        if (command is NpgsqlCommand pg) pg.AllResultTypesAreUnknown = true;
        var sets = new List<object>();
        int affected;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            do
            {
                if (reader.FieldCount == 0) continue;
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
                Reserve(columns.Sum(name => Encoding.UTF8.GetByteCount(name) + 4) + 48);
                var (rows, truncated) = await ReadRowsAsync(reader, limit, token);
                sets.Add(new { columns, rows, truncated });
            }
            while (await reader.NextResultAsync(token));
            token.ThrowIfCancellationRequested();
            affected = reader.RecordsAffected;
        }
        finally
        {
            // Keywords only trigger a status check. The database decides whether a transaction is active.
            if (before || engine == "sqlite" || sql.Contains("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                sql.Contains("START", StringComparison.OrdinalIgnoreCase) ||
                sql.Contains("AUTOCOMMIT", StringComparison.OrdinalIgnoreCase))
                await RefreshTransactionAsync();
        }
        string? warning = (before, transaction) switch
        {
            (true, false) => "事务已由数据库提交或回滚，继续写入前请确认数据状态。",
            (false, true) => "SQL 已开启事务，请使用提交或回滚按钮结束事务。",
            _ => null
        };
        return new { sets, affected, transaction, warning };
    }

    private async Task RefreshTransactionAsync()
    {
        transactionFailed = false;
        if (connection?.State != ConnectionState.Open)
        {
            transaction = false;
            return;
        }
        if (connection is SqliteConnection sqlite)
        {
            transaction = SQLitePCL.raw.sqlite3_get_autocommit(sqlite.Handle) == 0;
            return;
        }
        if (engine == "sqlserver" || (engine == "mysql" && connection.ServerVersion.Contains("MariaDB")))
        {
            await using var state = Command(engine == "sqlserver" ? "SELECT XACT_STATE()" : "SELECT @@session.in_transaction");
            var value = Convert.ToInt32(await state.ExecuteScalarAsync());
            transaction = value != 0;
            transactionFailed = value == -1;
            return;
        }

        // MySQL removes savepoints on implicit commit. PostgreSQL rejects SAVEPOINT outside a transaction.
        var name = $"pb_{Guid.NewGuid():N}";
        await using var probe = Command($"SAVEPOINT {name}");
        try
        {
            await probe.ExecuteNonQueryAsync();
            probe.CommandText = $"RELEASE SAVEPOINT {name}";
            await probe.ExecuteNonQueryAsync();
            transaction = true;
        }
        catch (MySqlException e) when (e.Number == 1305)
        {
            transaction = false;
        }
        catch (PostgresException e) when (e.SqlState == "25P01")
        {
            transaction = false;
        }
        catch (PostgresException e) when (e.SqlState == "25P02")
        {
            transactionFailed = transaction = true;
        }
    }

    private async Task<(List<string?[]> Rows, bool More)> ReadRowsAsync(DbDataReader reader, int limit,
        CancellationToken token)
    {
        var rows = new List<string?[]>();
        while (await reader.ReadAsync(token))
        {
            if (rows.Count == limit) return (rows, true);
            var row = new string?[reader.FieldCount];
            Reserve(row.Length * 5 + 2);
            for (var i = 0; i < row.Length; i++)
            {
                // GetValue converts DECIMAL to System.Decimal, which cannot preserve 38-digit values.
                var value = reader switch
                {
                    MySqlDataReader mysql when mysql.GetFieldType(i) == typeof(decimal) && !mysql.IsDBNull(i)
                        => mysql.GetMySqlDecimal(i).ToString(),
                    SqlDataReader sql when sql.GetDataTypeName(i) is "decimal" or "numeric" && !sql.IsDBNull(i)
                        => sql.GetSqlDecimal(i).ToString(),
                    _ => reader.GetValue(i)
                };
                var text = value switch
                {
                    DBNull => null,
                    byte[] bytes => BinaryText(bytes),
                    DateTime dt => dt.ToString(engine == "mysql" ? "yyyy-MM-dd HH:mm:ss.ffffff" : "O", CultureInfo.InvariantCulture),
                    DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
                    DateOnly date => date.ToString("O", CultureInfo.InvariantCulture),
                    TimeOnly time => time.ToString("O", CultureInfo.InvariantCulture),
                    TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
                    Array array => JsonSerializer.Serialize(array),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture)
                };
                if (text != null) Reserve(Encoding.UTF8.GetByteCount(text));
                row[i] = text;
            }
            rows.Add(row);
        }
        return (rows, false);
    }

    private string BinaryText(byte[] bytes)
    {
        if (bytes.Length > remainingBytes / 2)
            throw new InvalidOperationException("二进制数据过大，请使用 SQL 选择部分字段。");
        return "0x" + Convert.ToHexString(bytes);
    }

    private void Reserve(int bytes)
    {
        remainingBytes -= bytes;
        if (remainingBytes < 0)
            throw new InvalidOperationException("结果超过大小限制。请减少行数或选择部分字段，已执行的语句可能已生效。");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (transaction && connection?.State == ConnectionState.Open)
            {
                await using var rollback = Command("ROLLBACK");
                await rollback.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            transaction = transactionFailed = false;
            if (connection != null) await connection.DisposeAsync();
            connection = null;
        }
    }
}
