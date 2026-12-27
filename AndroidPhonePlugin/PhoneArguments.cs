using System.Text;
using System.Text.Json;

namespace AndroidPhonePlugin;

internal static class PhoneArguments
{
    private static JsonValueKind Kind(string name) => name switch
    {
        "action" or "package" or "text" => JsonValueKind.String,
        "x" or "y" or "x2" or "y2" or "duration" or "frame" => JsonValueKind.Number,
        _ => JsonValueKind.Undefined
    };

    public static Dictionary<string, string>? FromJson(JsonElement arguments)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (arguments.ValueKind != JsonValueKind.Object) return null;
            foreach (var field in arguments.EnumerateObject())
            {
                var name = field.Name;
                if (field.Value.ValueKind != Kind(name)) return null;
                var value = field.Value.ValueKind switch
                {
                    JsonValueKind.String => field.Value.GetString(),
                    JsonValueKind.Number when field.Value.TryGetInt32(out _) => field.Value.GetRawText(),
                    _ => null
                };
                if (value is null || !fields.TryAdd(name, value)) return null;
            }
        }
        catch (InvalidOperationException) { return null; } // Invalid UTF-16 in a JSON escape.
        return fields;
    }

    // Consume the entire marker body. Commas inside values are literal. Quoted strings
    // use JSON escaping so even unmatched parentheses can be sent as input text.
    public static Dictionary<string, string>? FromMarker(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments) || arguments.Length > 4096) return null;
        for (int i = 0; i < arguments.Length;)
        {
            if (!Rune.TryGetRuneAt(arguments, i, out var rune)) return null;
            i += rune.Utf16SequenceLength;
        }
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var rest = arguments.AsSpan().Trim();
        while (true)
        {
            var open = rest.IndexOf('(');
            if (open <= 0) return null;
            var name = rest[..open].TrimEnd().ToString();
            var kind = Kind(name);
            if (kind == JsonValueKind.Undefined) return null;
            rest = rest[(open + 1)..];
            string value;
            if (rest.StartsWith("\""))
            {
                if (kind != JsonValueKind.String) return null;
                var quote = 1;
                for (; quote < rest.Length && rest[quote] != '"'; quote++)
                    if (rest[quote] == '\\') quote++;
                if (quote >= rest.Length) return null;
                try { value = JsonSerializer.Deserialize<string>(rest[..(quote + 1)])!; }
                catch (JsonException) { return null; }
                rest = rest[(quote + 1)..].TrimStart();
            }
            else
            {
                var depth = 1;
                var end = 0;
                for (; end < rest.Length; end++)
                {
                    if (rest[end] == '(') depth++;
                    if (rest[end] == ')' && --depth == 0) break;
                }
                value = rest[..end].ToString();
                rest = rest[end..];
            }
            if (!rest.StartsWith(")") || !fields.TryAdd(name, value)) return null;
            rest = rest[1..].TrimStart();
            if (rest.IsEmpty) return fields;
            if (!rest.StartsWith(",")) return null;
            rest = rest[1..].TrimStart();
        }
    }
}
