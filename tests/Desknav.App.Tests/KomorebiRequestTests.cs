using System.Text;

using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed class KomorebiRequestTests
{
    // Socket message names and variant casing from Komorebi v0.1.41.
    [Theory]
    [InlineData("focus left", """{"type":"FocusWindow","content":"Left"}""")]
    [InlineData("focus down", """{"type":"FocusWindow","content":"Down"}""")]
    [InlineData("move up", """{"type":"MoveWindow","content":"Up"}""")]
    [InlineData("stack right", """{"type":"StackWindow","content":"Right"}""")]
    [InlineData("cycle-focus next", """{"type":"CycleFocusWindow","content":"Next"}""")]
    [InlineData("cycle-stack next", """{"type":"CycleStack","content":"Next"}""")]
    [InlineData("cycle-stack previous", """{"type":"CycleStack","content":"Previous"}""")]
    [InlineData("unstack", """{"type":"UnstackWindow"}""")]
    [InlineData("focus-last-workspace", """{"type":"FocusLastWorkspace"}""")]
    [InlineData("focus-workspaces 0", """{"type":"FocusWorkspaceNumbers","content":0}""")]
    [InlineData("move-to-workspace 7", """{"type":"MoveContainerToWorkspaceNumber","content":7}""")]
    [InlineData("move-to-monitor 1", """{"type":"MoveContainerToMonitorNumber","content":1}""")]
    [InlineData("resize-axis horizontal decrease", """{"type":"ResizeWindowAxis","content":["Horizontal","Decrease"]}""")]
    [InlineData("resize-axis vertical increase", """{"type":"ResizeWindowAxis","content":["Vertical","Increase"]}""")]
    [InlineData("flip-layout vertical", """{"type":"FlipLayout","content":"Vertical"}""")]
    [InlineData("manage", """{"type":"ManageFocusedWindow"}""")]
    [InlineData("promote", """{"type":"Promote"}""")]
    [InlineData("retile", """{"type":"Retile"}""")]
    [InlineData("toggle-float", """{"type":"ToggleFloat"}""")]
    [InlineData("toggle-monocle", """{"type":"ToggleMonocle"}""")]
    [InlineData("toggle-pause", """{"type":"TogglePause"}""")]
    [InlineData("border-colour 166 227 161 --window-kind floating", """{"type":"BorderColour","content":["Floating",166,227,161]}""")]
    [InlineData("border-colour 116 199 236 --window-kind single", """{"type":"BorderColour","content":["Single",116,199,236]}""")]
    [InlineData("state", """{"type":"State"}""")]
    [InlineData("global-state", """{"type":"GlobalState"}""")]
    [InlineData("subscribe-pipe desknav-ABC", """{"type":"AddSubscriberPipe","content":"desknav-ABC"}""")]
    [InlineData("unsubscribe-pipe desknav-ABC", """{"type":"RemoveSubscriberPipe","content":"desknav-ABC"}""")]
    public void WritesExactlyOneNewlineTerminatedRequest(string command, string expected)
    {
        var request = KomorebiRequest.FromArguments(command.Split(' '));

        Assert.Equal(expected + "\n", Encoding.UTF8.GetString(request.Encode().Span));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("move")]
    [InlineData("state extra")]
    [InlineData("focus ")]
    [InlineData("focus next")]
    [InlineData("resize-axis horizontal up")]
    public void RejectsUnsupportedRequests(string command) =>
        Assert.Throws<ArgumentException>(() => KomorebiRequest.FromArguments(command.Split(' ')));
}
