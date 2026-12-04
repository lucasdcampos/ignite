using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ignite.Core.Settings;

/// <summary>Keeps the earlier boolean setting: true selects 30 to 60 fps.</summary>
internal sealed class SmoothMotionJsonConverter : JsonConverter<SmoothMotionMode>
{
    public override SmoothMotionMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.True)
            return SmoothMotionMode.Fps60;
        if (reader.TokenType == JsonTokenType.String &&
            Enum.TryParse<SmoothMotionMode>(reader.GetString(), out var mode) && Enum.IsDefined(mode))
            return mode;

        reader.Skip();
        return SmoothMotionMode.Off;
    }

    public override void Write(Utf8JsonWriter writer, SmoothMotionMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
