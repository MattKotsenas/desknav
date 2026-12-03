using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Desknav.App.DesktopRules;

// The application uses command names independent of their v0.1.41 socket spellings.
internal sealed record KomorebiRequest(string Type, object? Content = null, bool ExpectsReply = false)
{
    internal static KomorebiRequest FromArguments(string[] arguments) => arguments switch
    {
        ["focus", var direction] => new("FocusWindow", Direction(direction)),
        ["move", var direction] => new("MoveWindow", Direction(direction)),
        ["stack", var direction] => new("StackWindow", Direction(direction)),
        ["cycle-focus", var direction] => new("CycleFocusWindow", Variant(direction, "next", "previous")),
        ["cycle-stack", var direction] => new("CycleStack", Variant(direction, "next", "previous")),
        ["unstack"] => new("UnstackWindow"),
        ["focus-last-workspace"] => new("FocusLastWorkspace"),
        ["focus-workspaces", var index] => new("FocusWorkspaceNumbers", Number(index)),
        ["move-to-workspace", var index] => new("MoveContainerToWorkspaceNumber", Number(index)),
        ["move-to-monitor", var index] => new("MoveContainerToMonitorNumber", Number(index)),
        ["resize-axis", var axis, var sizing] =>
            new("ResizeWindowAxis", new object[] { Axis(axis), Variant(sizing, "increase", "decrease") }),
        ["flip-layout", var axis] => new("FlipLayout", Axis(axis)),
        ["manage"] => new("ManageFocusedWindow"),
        ["promote"] => new("Promote"),
        ["retile"] => new("Retile"),
        ["toggle-float"] => new("ToggleFloat"),
        ["toggle-monocle"] => new("ToggleMonocle"),
        ["toggle-pause"] => new("TogglePause"),
        ["border-colour", var r, var g, var b, "--window-kind", var kind] =>
            new("BorderColour", new object[]
            {
                Variant(kind, "single", "stack", "monocle", "floating"), Number(r), Number(g), Number(b),
            }),
        ["state"] => new("State", ExpectsReply: true),
        ["global-state"] => new("GlobalState", ExpectsReply: true),
        ["subscribe-pipe", var name] => new("AddSubscriberPipe", name),
        ["unsubscribe-pipe", var name] => new("RemoveSubscriberPipe", name),
        _ => throw new ArgumentException("Unsupported Komorebi command or argument count.", nameof(arguments)),
    };

    internal ReadOnlyMemory<byte> Encode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", Type);
            if (Content is not null)
            {
                json.WritePropertyName("content");
                WriteContent(json, Content);
            }
            json.WriteEndObject();
        }

        buffer.GetSpan(1)[0] = (byte)'\n';
        buffer.Advance(1);
        return buffer.WrittenMemory;
    }

    private static void WriteContent(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string text:
                writer.WriteStringValue(text);
                break;
            case uint number:
                writer.WriteNumberValue(number);
                break;
            case object[] tuple:
                writer.WriteStartArray();
                foreach (var item in tuple)
                    WriteContent(writer, item);
                writer.WriteEndArray();
                break;
            default:
                throw new ArgumentException("Unsupported Komorebi message content.", nameof(value));
        }
    }

    private static uint Number(string text) => uint.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static string Direction(string text) => Variant(text, "left", "right", "up", "down");

    private static string Axis(string text) => Variant(text, "horizontal", "vertical");

    private static string Variant(string text, params string[] choices) =>
        choices.Contains(text, StringComparer.Ordinal)
            ? char.ToUpperInvariant(text[0]) + text[1..]
            : throw new ArgumentException($"Unknown Komorebi variant: {text}.", nameof(text));
}
