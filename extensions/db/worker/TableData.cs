using System.Text.Json;

namespace PortBridge.Database;

internal sealed partial class DatabaseSession
{
    private sealed record Column(string Name, string Type, bool PrimaryKey, bool Nullable, bool Generated, bool Binary);

    private string Quote(string name) => engine switch
    {
        "mysql" => "`" + name.Replace("`", "``") + "`",
        "sqlserver" => "[" + name.Replace("]", "]]") + "]",
        _ => "\"" + name.Replace("\"", "\"\"") + "\""
    };

    private async Task<object> TableAsync(string action, JsonElement data, CancellationToken token)
    {
        var schema = data.Text("schema");
        var table = data.Text("table");
        var columns = new List<Column>();
        await using (var metadata = Command(Catalog.Columns(engine)))
        {
            Bind(metadata, "@sch", schema);
            Bind(metadata, "@tbl", table);
            await using var reader = await metadata.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                columns.Add(new(reader.GetString(0), reader.GetString(1), Convert.ToBoolean(reader.GetValue(2)),
                    Convert.ToBoolean(reader.GetValue(3)), Convert.ToBoolean(reader.GetValue(4)),
                    Convert.ToBoolean(reader.GetValue(5))));
        }
        if (columns.Count == 0) throw new InvalidOperationException("无法读取此表，请刷新表列表。");
        var keys = columns.Where(c => c.PrimaryKey).ToArray();
        var editable = keys.Length > 0 && !keys.Any(c => c.Binary);
        var target = $"{Quote(schema)}.{Quote(table)}";

        if (action == "db.rows")
        {
            var page = data.Number("page", int.MaxValue);
            var size = data.Number("pageSize", 200);
            var offset = ((long)page - 1) * size;
            var sort = keys.Length > 0 ? " ORDER BY " + string.Join(",", keys.Select(c => Quote(c.Name)))
                : engine == "sqlserver" ? " ORDER BY (SELECT NULL)" : "";
            var range = engine == "sqlserver"
                ? $" OFFSET {offset} ROWS FETCH NEXT {size + 1} ROWS ONLY"
                : $" LIMIT {size + 1} OFFSET {offset}";
            // PostgreSQL text I/O preserves precision for numeric, array, temporal and domain values.
            var fields = string.Join(",", columns.Select(c =>
                engine == "postgres" && !c.Binary ? Quote(c.Name) + "::text" : Quote(c.Name)));
            await using var select = Command($"SELECT {fields} FROM {target}{sort}{range}");
            await using var reader = await select.ExecuteReaderAsync(token);
            var (rows, more) = await ReadRowsAsync(reader, size, token);
            return new { columns, rows, more, editable };
        }

        if (!editable) throw new InvalidOperationException("此表缺少可用主键，仅支持浏览。");
        if (!data.Flag("confirm")) throw new InvalidOperationException("写入数据前请先确认。");
        await using var command = Command("");
        var names = new List<string>();
        var parameters = new List<string>();
        if (action != "db.delete")
        {
            var values = data.GetProperty("values");
            foreach (var field in values.EnumerateObject())
            {
                var column = columns.SingleOrDefault(c => c.Name == field.Name);
                if (column == null || column.Generated || column.Binary || (column.PrimaryKey && action == "db.update"))
                    throw new ArgumentException($"不可修改列 {field.Name}。");
                var value = field.Value.GetString();
                if (value == null && !column.Nullable)
                    throw new ArgumentException($"{field.Name} 不能为空。");
                var name = Quote(field.Name);
                if (names.Contains(name)) throw new ArgumentException($"列 {field.Name} 重复。");
                names.Add(name);
                var parameter = $"@v{parameters.Count}";
                Bind(command, parameter, value, inferType: true);
                parameters.Add(parameter);
            }
        }

        if (action == "db.insert")
        {
            var clause = names.Count == 0
                ? (engine == "mysql" ? "() VALUES ()" : "DEFAULT VALUES")
                : $"({string.Join(",", names)}) VALUES ({string.Join(",", parameters)})";
            command.CommandText = $"INSERT INTO {target} {clause}";
        }
        else
        {
            var input = data.GetProperty("key");
            if (input.EnumerateObject().Count() != keys.Length)
                throw new ArgumentException("必须提供完整的原始主键。");
            var where = new List<string>();
            foreach (var key in keys)
            {
                if (!input.TryGetPropertyValue(key.Name, out var value))
                    throw new ArgumentException("必须提供完整的原始主键。");
                var parameter = $"@k{where.Count}";
                Bind(command, parameter, value, inferType: true);
                where.Add($"{Quote(key.Name)}={parameter}");
            }
            if (action == "db.update" && names.Count == 0) throw new ArgumentException("没有需要更新的列。");
            var set = string.Join(",", names.Zip(parameters, (name, parameter) => $"{name}={parameter}"));
            var statement = action == "db.update" ? $"UPDATE {target} SET {set}" : $"DELETE FROM {target}";
            command.CommandText = statement + " WHERE " + string.Join(" AND ", where);
        }
        var affected = await command.ExecuteNonQueryAsync(token);
        return new { affected, transaction };
    }
}
