using System.Text;
using System.Text.Json;

namespace PortBridge.Database;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task Main()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        await using var session = new DatabaseSession();
        var gate = new object();
        CancellationTokenSource? active = null;
        var work = Task.CompletedTask;

        while (Console.ReadLine() is { } line)
        {
            Request request;
            try
            {
                request = JsonSerializer.Deserialize<Request>(line, Json) ?? throw new JsonException();
                if (string.IsNullOrEmpty(request.Id) || string.IsNullOrEmpty(request.Action))
                    throw new JsonException();
            }
            catch (JsonException)
            {
                Reply(new { id = "", ok = false, error = "请求格式无效。" });
                continue;
            }

            lock (gate)
            {
                var id = request.Id;
                if (request.Action == "db.cancel")
                {
                    var cancelled = active != null;
                    active?.Cancel();
                    Reply(new { id, ok = true, result = new { cancelled } });
                    continue;
                }
                if (active != null)
                {
                    Reply(new { id, ok = false, error = "请等待当前数据库操作完成。" });
                    continue;
                }

                var operation = active = new CancellationTokenSource();
                // SQLite runs ADO.NET calls synchronously. Keep stdin free for cancellation.
                work = Task.Run(async () =>
                {
                    object reply;
                    try
                    {
                        var result = await session.RunAsync(request.Action, request.Data, operation.Token);
                        reply = new { id, ok = true, result };
                    }
                    catch (Exception ex)
                    {
                        var error = operation.IsCancellationRequested ? "数据库操作已取消。" : ex.Message;
                        if (request.Data.TryGetPropertyValue("password", out var password) && password.Length > 0)
                            error = error.Replace(password, "***", StringComparison.Ordinal);
                        reply = new { id, ok = false, error };
                    }
                    lock (gate)
                    {
                        active = null;
                        operation.Dispose();
                        Reply(reply, id);
                    }
                });
            }
        }

        lock (gate)
            active?.Cancel();
        await work;
    }

    private static void Reply(object message, string id = "")
    {
        var line = JsonSerializer.Serialize(message, Json);
        if (Encoding.UTF8.GetByteCount(line) > 8 * 1024 * 1024)
            line = JsonSerializer.Serialize(new { id, ok = false, error = "响应超过 8 MiB，请减少行数或选择部分字段。已执行的语句可能已生效。" }, Json);
        Console.WriteLine(line);
    }

    private sealed record Request(string Id, string Action, JsonElement Data);
}

internal static class Input
{
    public static bool TryGetPropertyValue(this JsonElement data, string name, out string value)
    {
        value = "";
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var field) ||
            field.ValueKind != JsonValueKind.String)
            return false;
        value = field.GetString()!;
        return true;
    }

    public static string Text(this JsonElement data, string name) =>
        data.TryGetPropertyValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"请输入有效的 {name}。");

    public static bool Flag(this JsonElement data, string name) =>
        data.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.True;

    public static int Number(this JsonElement data, string name, int max, int? fallback = null)
    {
        if (data.TryGetProperty(name, out var field))
        {
            if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var n) && n >= 1 && n <= max)
                return n;
        }
        else if (fallback.HasValue) return fallback.Value;
        throw new ArgumentException($"{name} 必须是 1 到 {max} 的整数。");
    }
}
