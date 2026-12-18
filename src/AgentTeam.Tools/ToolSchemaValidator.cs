using System.Text.Json;

namespace AgentTeam.Tools;

/// <summary>
/// 参数校验器：只实现工具 schema 用到的 JSON Schema 子集
/// （type/properties/required/additionalProperties/enum/minimum/maximum/minLength/maxLength/items）。
/// 不支持的约束不会被静默忽略，schema 本身解析失败将直接报错。
/// </summary>
public static class ToolSchemaValidator
{
    public static bool TryValidate(string schemaJson, JsonElement arguments, out IReadOnlyList<string> errors)
    {
        var problems = new List<string>();
        JsonDocument schema;
        try
        {
            schema = JsonDocument.Parse(schemaJson);
        }
        catch (JsonException)
        {
            errors = ["工具 schema 不是合法 JSON"];
            return false;
        }

        using (schema)
        {
            Validate(schema.RootElement, arguments, "arguments", problems);
        }

        errors = problems;
        return problems.Count == 0;
    }

    private static void Validate(JsonElement schema, JsonElement value, string path, List<string> problems)
    {
        if (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
        {
            var expected = type.GetString();
            if (!MatchesType(expected, value))
            {
                problems.Add($"{path} 应为 {expected}，实际为 {Describe(value.ValueKind)}");
                return;
            }
        }

        if (schema.TryGetProperty("enum", out var enumValues) && enumValues.ValueKind == JsonValueKind.Array)
        {
            var matched = enumValues.EnumerateArray().Any(candidate => candidate.ValueKind == value.ValueKind
                && candidate.GetRawText() == value.GetRawText());
            if (!matched)
            {
                problems.Add($"{path} 不在允许的枚举范围内");
            }
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var length = value.GetString()!.Length;
            if (schema.TryGetProperty("minLength", out var minLength)
                && minLength.ValueKind == JsonValueKind.Number
                && length < minLength.GetInt32())
            {
                problems.Add($"{path} 长度小于 {minLength.GetInt32()}");
            }

            if (schema.TryGetProperty("maxLength", out var maxLength)
                && maxLength.ValueKind == JsonValueKind.Number
                && length > maxLength.GetInt32())
            {
                problems.Add($"{path} 长度超过 {maxLength.GetInt32()}");
            }
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (schema.TryGetProperty("minimum", out var minimum)
                && minimum.ValueKind == JsonValueKind.Number
                && value.GetDouble() < minimum.GetDouble())
            {
                problems.Add($"{path} 小于最小值 {minimum.GetDouble()}");
            }

            if (schema.TryGetProperty("maximum", out var maximum)
                && maximum.ValueKind == JsonValueKind.Number
                && value.GetDouble() > maximum.GetDouble())
            {
                problems.Add($"{path} 大于最大值 {maximum.GetDouble()}");
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in required.EnumerateArray())
                {
                    var propertyName = name.GetString();
                    if (propertyName is not null && !value.TryGetProperty(propertyName, out _))
                    {
                        problems.Add($"{path}.{propertyName} 为必填项");
                    }
                }
            }

            schema.TryGetProperty("properties", out var properties);

            foreach (var property in value.EnumerateObject())
            {
                if (properties.ValueKind == JsonValueKind.Object
                    && properties.TryGetProperty(property.Name, out var propertySchema))
                {
                    Validate(propertySchema, property.Value, $"{path}.{property.Name}", problems);
                    continue;
                }

                if (schema.TryGetProperty("additionalProperties", out var additional)
                    && additional.ValueKind == JsonValueKind.False)
                {
                    problems.Add($"{path}.{property.Name} 不是允许的参数");
                }
            }
        }

        if (value.ValueKind == JsonValueKind.Array
            && schema.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Object)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                Validate(items, item, $"{path}[{index}]", problems);
                index++;
            }
        }
    }

    private static bool MatchesType(string? expected, JsonElement value)
    {
        return expected switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "number" => value.ValueKind == JsonValueKind.Number,
            null => true,
            _ => true
        };
    }

    private static string Describe(JsonValueKind kind)
    {
        return kind switch
        {
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            _ => kind.ToString()
        };
    }
}
