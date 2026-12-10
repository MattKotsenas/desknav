using System.Text.Json;
using System.Text.Json.Serialization;

namespace Desknav.App.DesktopRules;

internal sealed record KomorebiNotificationJson(
    KomorebiNotificationJson.NotificationEvent Event, KomorebiJson.State? State = null)
{
    // Serde emits either a bare string or an object tagged with "type".
    [JsonConverter(typeof(NotificationEventConverter))]
    internal readonly record struct NotificationEvent(EventMessage Value);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type", IgnoreUnrecognizedTypeDiscriminators = true)]
    [JsonDerivedType(typeof(Show), "Show")]
    [JsonDerivedType(typeof(TitleUpdate), "TitleUpdate")]
    [JsonDerivedType(typeof(FocusChange), "FocusChange")]
    [JsonDerivedType(typeof(Destroy), "Destroy")]
    [JsonDerivedType(typeof(MoveToMonitor), "MoveContainerToMonitorNumber")]
    [JsonDerivedType(typeof(TogglePause), "TogglePause")]
    [JsonDerivedType(typeof(AddSubscriberPipe), "AddSubscriberPipe")]
    internal record EventMessage;
    internal abstract record WindowEvent(
        [property: JsonPropertyName("content"), JsonConverter(typeof(WindowTupleConverter))]
        KomorebiWindow Window) : EventMessage;
    internal sealed record Show(KomorebiWindow Window) : WindowEvent(Window);
    internal sealed record TitleUpdate(KomorebiWindow Window) : WindowEvent(Window);
    internal sealed record FocusChange(KomorebiWindow Window) : WindowEvent(Window);
    internal sealed record Destroy(KomorebiWindow Window) : WindowEvent(Window);
    internal sealed record MoveToMonitor([property: JsonPropertyName("content")] int MonitorIndex) : EventMessage;
    internal sealed record TogglePause : EventMessage;
    internal sealed record AddSubscriberPipe : EventMessage;

    internal sealed class NotificationEventConverter : JsonConverter<NotificationEvent>
    {
        public override NotificationEvent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return new NotificationEvent(reader.GetString() switch
                {
                    "TogglePause" => new TogglePause(),
                    "AddSubscriberPipe" => new AddSubscriberPipe(),
                    _ => new EventMessage(),
                });
            }

            var start = reader;
            var evt = JsonSerializer.Deserialize(ref reader, KomorebiJsonContext.Default.EventMessage);
            if (evt is null || (evt.GetType() == typeof(EventMessage) && !HasStringTag(start)))
                throw new JsonException("Missing or invalid Komorebi event tag.");

            return new NotificationEvent(evt);
        }

        // STJ uses the base type both for unknown tags and for objects without a tag.
        // Only the former can supply the initial snapshot.
        private static bool HasStringTag(Utf8JsonReader reader)
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isTag = reader.ValueTextEquals("type"u8);
                if (!reader.Read())
                    return false;
                if (isTag)
                    return reader.TokenType == JsonTokenType.String;

                reader.Skip();
            }

            return false;
        }

        public override void Write(Utf8JsonWriter writer, NotificationEvent value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Komorebi notifications are read-only.");
    }

    // A window event's content is a positional [reason, window] array.
    internal sealed class WindowTupleConverter : JsonConverter<KomorebiWindow>
    {
        public override KomorebiWindow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray || !reader.Read() ||
                reader.TokenType != JsonTokenType.String || !reader.Read())
            {
                throw new JsonException("Expected a Komorebi [reason, window] tuple.");
            }

            var window = JsonSerializer.Deserialize(ref reader, KomorebiJsonContext.Default.Window);
            if (window is null || !reader.Read() || reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("Expected a Komorebi [reason, window] tuple.");

            return KomorebiJson.ToWindow(window);
        }

        public override void Write(Utf8JsonWriter writer, KomorebiWindow value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Komorebi window tuples are read-only.");
    }
}
