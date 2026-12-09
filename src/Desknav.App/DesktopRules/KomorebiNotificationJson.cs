using System.Text.Json;
using System.Text.Json.Serialization;

namespace Desknav.App.DesktopRules;

internal sealed record KomorebiNotificationJson(
    KomorebiNotificationJson.NotificationEvent Event, KomorebiJson.State? State = null)
{
    // Serde emits either a bare string or an object tagged with "type".
    [JsonConverter(typeof(NotificationEventConverter))]
    internal readonly record struct NotificationEvent(TaggedEvent Value);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type", IgnoreUnrecognizedTypeDiscriminators = true)]
    [JsonDerivedType(typeof(Show), "Show")]
    [JsonDerivedType(typeof(TitleUpdate), "TitleUpdate")]
    [JsonDerivedType(typeof(FocusChange), "FocusChange")]
    [JsonDerivedType(typeof(Destroy), "Destroy")]
    [JsonDerivedType(typeof(MoveToMonitor), KomorebiEvent.MoveToMonitor)]
    [JsonDerivedType(typeof(TogglePause), "TogglePause")]
    [JsonDerivedType(typeof(AddSubscriberPipe), "AddSubscriberPipe")]
    internal record TaggedEvent
    {
        internal string Kind => this switch
        {
            BareEvent bare => bare.Name,
            Show => nameof(Show),
            TitleUpdate => nameof(TitleUpdate),
            FocusChange => nameof(FocusChange),
            Destroy => nameof(Destroy),
            MoveToMonitor => KomorebiEvent.MoveToMonitor,
            TogglePause => nameof(TogglePause),
            AddSubscriberPipe => nameof(AddSubscriberPipe),
            _ => "Unknown",
        };
    }

    internal sealed record BareEvent(string Name) : TaggedEvent;
    internal abstract record WindowEvent(WindowTuple Content) : TaggedEvent;
    internal sealed record Show(WindowTuple Content) : WindowEvent(Content);
    internal sealed record TitleUpdate(WindowTuple Content) : WindowEvent(Content);
    internal sealed record FocusChange(WindowTuple Content) : WindowEvent(Content);
    internal sealed record Destroy(WindowTuple Content) : WindowEvent(Content);
    internal sealed record MoveToMonitor(int Content) : TaggedEvent;
    internal sealed record TogglePause : TaggedEvent;
    internal sealed record AddSubscriberPipe : TaggedEvent;

    // Window events are positional arrays [reason, window], not JSON objects.
    [JsonConverter(typeof(WindowTupleConverter))]
    internal readonly record struct WindowTuple(KomorebiJson.Window Window);

    internal sealed class NotificationEventConverter : JsonConverter<NotificationEvent>
    {
        public override NotificationEvent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
                return new NotificationEvent(new BareEvent(reader.GetString()!));

            var start = reader;
            var evt = JsonSerializer.Deserialize(ref reader, KomorebiJsonContext.Default.TaggedEvent);
            if (evt is null || (evt.GetType() == typeof(TaggedEvent) && !HasStringTag(start)))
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

    internal sealed class WindowTupleConverter : JsonConverter<WindowTuple>
    {
        public override WindowTuple Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray || !reader.Read() ||
                reader.TokenType != JsonTokenType.String || !reader.Read())
            {
                throw new JsonException("Expected a Komorebi [reason, window] tuple.");
            }

            var window = JsonSerializer.Deserialize(ref reader, KomorebiJsonContext.Default.Window);
            if (window is null || !reader.Read() || reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("Expected a Komorebi [reason, window] tuple.");

            return new WindowTuple(window);
        }

        public override void Write(Utf8JsonWriter writer, WindowTuple value, JsonSerializerOptions options) =>
            throw new NotSupportedException("Komorebi window tuples are read-only.");
    }
}
