using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

using Desknav.ControlPlane;

using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed partial class LocalDesktopActions
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFileName = 0x00020000;

    private readonly ILogger<LocalDesktopActions> _logger;
    private readonly string _soundDirectory;
    private readonly string _keymap;
    private readonly string? _searchPath;
    private readonly Func<string, uint, bool> _play;
    private readonly Func<ProcessStartInfo, bool> _start;

    public LocalDesktopActions(ILogger<LocalDesktopActions> logger)
        : this(logger, Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH"),
            static (file, flags) => PlaySoundW(file, nint.Zero, flags), Start)
    {
    }

    internal LocalDesktopActions(
        ILogger<LocalDesktopActions> logger, string localAppData, string baseDirectory, string? searchPath,
        Func<string, uint, bool> play, Func<ProcessStartInfo, bool> start)
    {
        _logger = logger;
        _soundDirectory = Path.Combine(localAppData, "Desknav", "Sounds");
        _keymap = Path.Combine(baseDirectory, "KEYMAP.md");
        _searchPath = searchPath;
        _play = play;
        _start = start;
    }

    internal void PlaySound(DesktopSound sound)
    {
        var file = sound switch
        {
            DesktopSound.Hiyo => "hiyo.wav",
            DesktopSound.Horns => "horns.wav",
            _ => throw new ArgumentOutOfRangeException(nameof(sound), sound, "Unknown desktop sound"),
        };
        var path = Path.Combine(_soundDirectory, file);
        if (!File.Exists(path))
        {
            SoundMissing(path);
            return;
        }

        if (!_play(path, SndAsync | SndNoDefault | SndFileName))
            PlaybackFailed(path);
    }

    internal void OpenKeymap()
    {
        if (!File.Exists(_keymap))
        {
            KeymapMissing(_keymap);
            return;
        }

        // Windows Terminal treats semicolons as command separators within its arguments.
        if (!_keymap.Contains(';') && FindOnPath("wt.exe") is { } terminal
            && FindOnPath("glow.exe") is { } glow && !glow.Contains(';')
            && TryStart(terminal, "-w", "_quake", glow, "-p", _keymap))
        {
            return;
        }

        TryStart(Path.Combine(Environment.SystemDirectory, "notepad.exe"), _keymap);
    }

    private string? FindOnPath(string executable)
    {
        foreach (var entry in (_searchPath ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;

            var path = Path.Combine(directory, executable);
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    private bool TryStart(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            if (_start(start))
                return true;

            ViewerStartFailed(null, executable, _keymap);
        }
        catch (Win32Exception error)
        {
            ViewerStartFailed(error, executable, _keymap);
        }

        return false;
    }

    private static bool Start(ProcessStartInfo start)
    {
        using var process = Process.Start(start);
        return process is not null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local sound file does not exist: {Path}")]
    private partial void SoundMissing(string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Windows could not start local sound playback: {Path}")]
    private partial void PlaybackFailed(string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bundled keymap file does not exist: {Path}")]
    private partial void KeymapMissing(string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not start {Viewer} to open the keymap: {Path}")]
    private partial void ViewerStartFailed(Exception? error, string viewer, string path);

    [LibraryImport("winmm.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PlaySoundW(string sound, nint module, uint flags);
}