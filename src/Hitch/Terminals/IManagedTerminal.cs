namespace Hitch.Terminals;

/// <summary>How to launch the managed shell. A null environment value removes the variable.</summary>
internal sealed record ShellLaunch(
    string Executable,
    string[] Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string?> Environment);

/// <summary>
/// What occupies the managed shell. Command is null when nothing but the shell itself is in front.
/// Authoritative means a null Command proves the shell is in front (Unix foreground process group);
/// otherwise it only means no child process was seen (Windows).
/// </summary>
internal readonly record struct Foreground(string? Command, string? WorkingDirectory, bool Authoritative);

internal enum InputTrackingMode { Track, Skip, TrackUntilPrompt }

/// <summary>
/// The managed shell in a pseudoterminal, attached to the user's own terminal. Owns raw mode, window size,
/// resizing, process inspection and teardown. All reads block; each Read method has a single caller thread.
/// </summary>
internal interface IManagedTerminal : IDisposable
{
    /// <summary>Completes with the shell's exit code. Never faults.</summary>
    Task<int> Exited { get; }

    /// <summary>Puts the user's terminal in raw mode and starts following its size. Restored on Dispose and on fatal signals.</summary>
    void Attach();

    /// <summary>Next bytes printed by the shell; 0 once the shell has ended and its output is drained.</summary>
    int ReadOutput(Span<byte> buffer);

    /// <summary>Writes to the user's terminal.</summary>
    void WriteDisplay(ReadOnlySpan<byte> bytes);

    /// <summary>Next bytes typed by the user; 0 at end of input.</summary>
    int ReadKeyboard(Span<byte> buffer);

    /// <summary>Sends bytes to the shell as if typed. Thread-safe; ignored after the shell ended.</summary>
    void WriteInput(ReadOnlySpan<byte> bytes);

    /// <summary>On-demand and cheap; never called on a timer.</summary>
    Foreground GetForeground();

    /// <summary>Whether user keystrokes should be tracked as shell input, program input, or until the next hooked prompt.</summary>
    InputTrackingMode GetInputTrackingMode(bool hookedCommandPending);

    /// <summary>Ends the shell and its descendants with bounded escalation. Idempotent; returns when Exited has completed (at most ~3 s).</summary>
    void Stop();
}

internal static class ManagedTerminal
{
    public static IManagedTerminal Start(ShellLaunch launch) =>
        OperatingSystem.IsWindows() ? WindowsTerminal.Start(launch) : UnixTerminal.Start(launch);
}
