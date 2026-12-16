using System.Diagnostics;
using System.Text;
using System.Text.Json;

if (args.Length != 1) throw new ArgumentException("Pass the published PortBridge.Database.exe path.");
var directory = Directory.CreateTempSubdirectory("PortBridge-db-");
try
{
    Run();
}
finally
{
    directory.Delete(recursive: true);
}

void Run()
{
    var database = Path.Combine(directory.FullName, "临时;test.db");
    var open = new { engine = "sqlite", database };
    var create = new { engine = "sqlite", database, create = true };
    var assertions = 0;
    void Check(bool condition, string message)
    {
        assertions++;
        if (!condition) throw new Exception(message);
    }

    using (var client = new Client(args[0]))
    {
        client.Reject("connect", open);
        Check(!File.Exists(database), "Opening a missing SQLite database created a file.");
        Check(client.Call("connect", create).GetProperty("connected").GetBoolean(), "Not connected.");
        client.Reject("connect", create);
        client.Reject("commit");
        client.Reject("rollback");

        client.Call("execute", new { sql = """
            CREATE TABLE customers (tenant TEXT, id INTEGER, note TEXT, PRIMARY KEY (tenant,id));
            CREATE TABLE defaults (id INTEGER PRIMARY KEY, amount REAL DEFAULT 1.25,
                observed TEXT DEFAULT '2026-12-15 12:34:56', double_amount REAL AS (amount * 2));
            CREATE VIEW amounts AS SELECT * FROM defaults;
            CREATE TABLE no_key (value TEXT);
            CREATE TABLE blobs (id BLOB PRIMARY KEY);
            INSERT INTO blobs VALUES(X'00A1');
            CREATE TABLE "a""b" ("key" TEXT PRIMARY KEY, "col""x" TEXT);
            """ });
        var tables = client.Call("tables").GetProperty("tables");
        Check(tables.GetArrayLength() == 6, "Unexpected table count.");
        Check(tables.EnumerateArray().Any(x => x.GetProperty("type").GetString() == "view"), "Missing view.");

        const string schema = "main", table = "customers";
        const string note = "'; DROP TABLE customers; --\r\n测试🚀";
        var key = new { tenant = "tenant-a", id = "9007199254740993" };
        var values = new { key.tenant, key.id, note };
        client.Reject("insert", new { schema, table, values });
        client.Call("insert", new { schema, table, values, confirm = true });
        client.Call("insert", new { schema, table, values = new { tenant = "tenant-b", id = "1" }, confirm = true });
        var page = client.Rows(table);
        Check(page.GetProperty("editable").GetBoolean(), "Composite primary key must be editable.");
        Check(page.GetProperty("columns").EnumerateArray().Count(c => c.GetProperty("primaryKey").GetBoolean()) == 2,
            "Incomplete primary key metadata.");
        Check(page.GetProperty("more").GetBoolean(), "Missing next page.");
        Check(page.GetProperty("rows")[0][1].GetString() == key.id, "Large integer lost precision.");
        Check(page.GetProperty("rows")[0][2].GetString() == note, "String parameter was altered.");
        Check(client.Rows(table, 2).GetProperty("rows")[0][2].ValueKind == JsonValueKind.Null, "NULL lost.");
        client.Reject("rows", new { schema, table, page = 0, pageSize = 1 });
        client.Reject("rows", new { schema, table, page = 1, pageSize = 201 });
        client.Reject("rows", new { schema, table = "customers;DROP TABLE customers", page = 1, pageSize = 2 });
        client.Reject("update", new { schema, table, key, values = new { id = "1" }, confirm = true });
        client.Reject("update", new { schema, table, key, values = new { }, confirm = true });
        client.Reject("delete", new { schema, table, key = new { key.id }, confirm = true });
        client.Reject("delete", new { schema, table, key, confirm = false });

        client.Call("insert", new { schema, table = "a\"b", confirm = true,
            values = new Dictionary<string, string> { ["key"] = "x", ["col\"x"] = note } });
        Check(client.Rows("a\"b").GetProperty("rows")[0][1].GetString() == note, "Identifier quoting failed.");
        client.Call("insert", new { schema, table = "defaults", values = new { }, confirm = true });
        var defaults = client.Rows("defaults");
        Check(defaults.GetProperty("columns")[0].GetProperty("generated").GetBoolean(), "Auto row id missing.");
        Check(defaults.GetProperty("columns")[3].GetProperty("generated").GetBoolean(), "Computed flag missing.");
        Check(defaults.GetProperty("rows")[0][3].GetString() == "2.5", "Default values were lost.");
        client.Reject("insert", new { schema, table = "defaults", values = new { double_amount = "2" }, confirm = true });
        foreach (var name in new[] { "no_key", "amounts", "blobs" })
        {
            Check(!client.Rows(name).GetProperty("editable").GetBoolean(), $"Unsafe edits on {name}.");
            client.Reject("insert", new { schema, table = name, values = new { }, confirm = true });
        }
        Check(client.Rows("blobs").GetProperty("rows")[0][0].GetString() == "0x00A1", "Incorrect binary data.");

        Check(client.Call("begin").GetProperty("transaction").GetBoolean(), "Transaction not started.");
        client.Reject("begin");
        client.Reject("disconnect");
        client.Call("update", new { schema, table, key, values = new { note = (string?)null }, confirm = true });
        Check(client.Rows(table).GetProperty("rows")[0][2].ValueKind == JsonValueKind.Null, "Update not visible.");
        client.Call("rollback");
        Check(client.Rows(table).GetProperty("rows")[0][2].GetString() == note, "Update not rolled back.");
        client.Call("begin");
        client.Call("update", new { schema, table, key, values = new { note = "committed" }, confirm = true });
        Check(!client.Call("commit").GetProperty("transaction").GetBoolean(), "Commit left transaction active.");

        foreach (var sql in new[] { "COMMIT", "ROLLBACK" })
        {
            var started = client.Call("execute", new { sql = "BEGIN TRANSACTION" });
            Check(started.GetProperty("transaction").GetBoolean() && started.GetProperty("warning").GetString() != null,
                "SQL BEGIN was not reflected in the session.");
            var ended = client.Call("execute", new { sql });
            Check(!ended.GetProperty("transaction").GetBoolean() && ended.GetProperty("warning").GetString() != null,
                "SQL ending a transaction must notify the client.");
            Check(!client.Call("status").GetProperty("transaction").GetBoolean(), "Incorrect status after SQL.");
        }
        client.Call("begin");
        client.Call("execute", new { sql = "ROLLBACK" });
        client.Reject("commit");

        var sets = client.Call("execute", new { sql = "SELECT id FROM customers; SELECT NULL, '✓';", limit = 1 })
            .GetProperty("sets");
        Check(sets.GetArrayLength() == 2 && sets[0].GetProperty("truncated").GetBoolean(), "Wrong SQL result sets.");
        Check(sets[1].GetProperty("rows")[0][1].GetString() == "✓", "Encoding error.");
        client.Reject("execute", new { sql = "SELECT * FROM missing_table" });
        client.Reject("execute", new { sql = "SELECT zeroblob(5000000)" });
        var slow = client.Send("execute", new {
            sql = "WITH RECURSIVE c(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM c WHERE n<1000000000) SELECT sum(n) FROM c"
        });
        Thread.Sleep(200);
        var cancel = client.Send("cancel");
        var responses = new[] { client.Read(), client.Read() }.ToDictionary(x => x.GetProperty("id").GetString()!);
        Check(responses[cancel].GetProperty("result").GetProperty("cancelled").GetBoolean(), "Cancel failed.");
        Check(!responses[slow].GetProperty("ok").GetBoolean(), "Cancelled query returned success.");
        client.Call("begin");
        var deleted = client.Call("delete", new { schema, table, key, confirm = true });
        Check(deleted.GetProperty("affected").GetInt32() == 1, "Delete must target one row.");
    }

    using (var client = new Client(args[0]))
    {
        client.Reject("connect", create);
        client.Call("connect", open);
        Check(client.Rows("customers").GetProperty("rows")[0][2].GetString() == "committed",
            "Commit or rollback on EOF failed.");
        Check(!client.Call("disconnect").GetProperty("connected").GetBoolean(), "Disconnect failed.");
    }
    Console.WriteLine($"PASS: SQLite and worker protocol ({assertions} assertions plus rejected requests)");
}

sealed class Client : IDisposable
{
    private readonly Process process;
    private int sequence;

    public Client(string exe)
    {
        process = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        })!;
    }

    public string Send(string command, object? values = null)
    {
        var id = (++sequence).ToString();
        process.StandardInput.WriteLine(JsonSerializer.Serialize(new { id, action = "db." + command, data = values ?? new { } }));
        return id;
    }

    public JsonElement Read()
    {
        var line = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<JsonElement>(line ?? throw new EndOfStreamException());
    }

    private JsonElement Request(string command, object? values)
    {
        var id = Send(command, values);
        var reply = Read();
        if (reply.GetProperty("id").GetString() != id) throw new Exception("Wrong response id.");
        return reply;
    }

    public JsonElement Call(string command, object? values = null)
    {
        var reply = Request(command, values);
        if (!reply.GetProperty("ok").GetBoolean()) throw new Exception(command + " failed. " + reply.GetProperty("error"));
        return reply.GetProperty("result");
    }

    public void Reject(string command, object? values = null)
    {
        var reply = Request(command, values);
        if (reply.GetProperty("ok").GetBoolean() || string.IsNullOrWhiteSpace(reply.GetProperty("error").GetString()))
            throw new Exception("Expected rejection for " + command);
    }

    public JsonElement Rows(string table, int page = 1) =>
        Call("rows", new { schema = "main", table, page, pageSize = 1 });

    public void Dispose()
    {
        process.StandardInput.Close();
        if (!process.WaitForExit(10000))
        {
            process.Kill();
            throw new TimeoutException("Worker failed to stop on EOF.");
        }
        if (process.ExitCode != 0) throw new Exception($"Worker crashed ({process.ExitCode}).");
        process.Dispose();
    }
}
