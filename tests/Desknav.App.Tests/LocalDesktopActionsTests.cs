using System.ComponentModel;
using System.Diagnostics;
using System.IO;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class LocalDesktopActionsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Desknav local actions ");
    private string _appDirectory = "app";
    private string Keymap => Path.Combine(_root.FullName, _appDirectory, "KEYMAP.md");

    [Theory]
    [InlineData("hiyo", "hiyo.wav")]
    [InlineData("horns", "horns.wav")]
    public void PlaysTheUserInstalledClipWithoutBlockingOrFallingBack(string sound, string fileName)
    {
        var directory = _root.CreateSubdirectory(Path.Combine("Desknav", "Sounds"));
        var path = Path.Combine(directory.FullName, fileName);
        File.WriteAllBytes(path, []);
        var playback = new List<(string Path, uint Flags)>();
        var actions = Create(play: (path, flags) =>
        {
            playback.Add((path, flags));
            return true;
        });

        actions.PlaySound(Enum.Parse<DesktopSound>(sound, ignoreCase: true));

        // SND_FILENAME | SND_ASYNC | SND_NODEFAULT (no SND_NOSTOP).
        Assert.Equal((path, 0x00020003u), Assert.Single(playback));
    }

    [Fact]
    public void DoesNotAttemptPlaybackWhenTheClipIsAbsent()
    {
        Assert.False(File.Exists(Path.Combine(_root.FullName, "Desknav", "Sounds", "hiyo.wav")));
        var actions = Create(play: (_, _) => throw new InvalidOperationException("Unexpected playback"));

        actions.PlaySound(DesktopSound.Hiyo);
    }

    [Fact]
    public void OpensTheBundledReferenceInTerminalWithGlow()
    {
        CreateKeymap();
        var terminal = CreateTool("wt.exe");
        var glow = CreateTool("glow.exe");
        var launches = new List<ProcessStartInfo>();
        var actions = Create(start: info =>
        {
            launches.Add(info);
            return true;
        });

        actions.OpenKeymap();

        var launch = Assert.Single(launches);
        Assert.Equal(terminal, launch.FileName);
        Assert.False(launch.UseShellExecute);
        Assert.Equal(["-w", "_quake", glow, "-p", Keymap], launch.ArgumentList);
    }

    [Theory]
    [InlineData("wt.exe")]
    [InlineData("glow.exe")]
    public void OpensTheReferenceInNotepadWhenEitherToolIsMissing(string availableTool)
    {
        CreateKeymap();
        CreateTool(availableTool);
        var launches = new List<ProcessStartInfo>();
        var actions = Create(start: info =>
        {
            launches.Add(info);
            return true;
        });

        actions.OpenKeymap();

        AssertNotepad(Assert.Single(launches));
    }

    [Fact]
    public void OpensNotepadWhenTheReferencePathContainsATerminalCommandSeparator()
    {
        _appDirectory = "app; preview";
        CreateKeymap();
        CreateTool("wt.exe");
        CreateTool("glow.exe");
        var launches = new List<ProcessStartInfo>();
        var actions = Create(start: info =>
        {
            launches.Add(info);
            return true;
        });

        actions.OpenKeymap();

        AssertNotepad(Assert.Single(launches));
    }

    [Fact]
    public void OpensNotepadIfTerminalCannotStart()
    {
        CreateKeymap();
        var terminal = CreateTool("wt.exe");
        CreateTool("glow.exe");
        var launches = new List<ProcessStartInfo>();
        var actions = Create(start: info =>
        {
            launches.Add(info);
            if (info.FileName == terminal)
                throw new Win32Exception(2);
            return true;
        });

        actions.OpenKeymap();

        Assert.Collection(launches, launch => Assert.Equal(terminal, launch.FileName), AssertNotepad);
    }

    [Fact]
    public void DoesNotStartAViewerWhenTheReferenceIsAbsent()
    {
        Assert.False(File.Exists(Keymap));
        var actions = Create(start: _ => throw new InvalidOperationException("Unexpected launch"));

        actions.OpenKeymap();
    }

    private LocalDesktopActions Create(Func<string, uint, bool>? play = null, Func<ProcessStartInfo, bool>? start = null) =>
        new(NullLogger<LocalDesktopActions>.Instance, _root.FullName, Path.GetDirectoryName(Keymap)!, _root.FullName,
            play ?? ((_, _) => throw new InvalidOperationException("Unexpected playback")),
            start ?? (_ => throw new InvalidOperationException("Unexpected launch")));

    private void CreateKeymap()
    {
        _root.CreateSubdirectory(_appDirectory);
        File.WriteAllText(Keymap, "# Keymap");
    }

    private string CreateTool(string name)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllBytes(path, []);
        return path;
    }

    private void AssertNotepad(ProcessStartInfo launch)
    {
        Assert.Equal("notepad.exe", Path.GetFileName(launch.FileName));
        Assert.False(launch.UseShellExecute);
        Assert.Equal(Keymap, Assert.Single(launch.ArgumentList));
    }

    public void Dispose() => _root.Delete(recursive: true);
}