using System.Text;
using System.Text.Json;

namespace PortBridge.Status;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Main()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);

        // 界面直接调用 host.*；worker 只需随宿主存活并干净地回绝转发进来的拓展动作。
        while (Console.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            string? id = null;
            try
            {
                using var request = JsonDocument.Parse(line);
                if (request.RootElement.ValueKind == JsonValueKind.Object &&
                    request.RootElement.TryGetProperty("id", out var field) &&
                    field.ValueKind == JsonValueKind.String)
                {
                    id = field.GetString();
                }
            }
            catch (JsonException)
            {
                id = "";
            }

            if (string.IsNullOrEmpty(id))
            {
                Reply("", "请求格式无效。");
                continue;
            }

            Reply(id, "Status 界面不支持此操作。");
        }
        return 0;
    }

    private static void Reply(string id, string error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { id, ok = false, error }, Json));
    }
}
