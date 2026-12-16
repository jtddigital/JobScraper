using System.Text.Json;
using System.Text.Json.Serialization;

namespace JobScraper.Templates;

/// <summary>Lets a field be written as <c>"title": "text"</c> shorthand or as a full object.</summary>
internal sealed class FieldSpecConverter : JsonConverter<FieldSpec>
{
    public override FieldSpec? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new FieldSpec { Path = reader.GetString() };

        using var doc = JsonDocument.ParseValue(ref reader);
        var spec = new FieldSpec();
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            var value = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.GetRawText();
            switch (prop.Name.ToLowerInvariant())
            {
                case "path": case "selector": spec.Path = value; break;
                case "attr": spec.Attr = value; break;
                case "regex": spec.Regex = value; break;
                case "format": spec.Format = value; break;
                case "const": spec.Const = value; break;
                case "transform": spec.Transform = value; break;
                default: throw new JsonException($"Unknown field property '{prop.Name}'.");
            }
        }
        return spec;
    }

    public override void Write(Utf8JsonWriter writer, FieldSpec value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Path is not null) writer.WriteString("path", value.Path);
        if (value.Attr is not null) writer.WriteString("attr", value.Attr);
        if (value.Regex is not null) writer.WriteString("regex", value.Regex);
        if (value.Format is not null) writer.WriteString("format", value.Format);
        if (value.Const is not null) writer.WriteString("const", value.Const);
        if (value.Transform is not null) writer.WriteString("transform", value.Transform);
        writer.WriteEndObject();
    }
}
