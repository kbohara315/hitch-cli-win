using Hitch.Terminals;

namespace Hitch.Sessions;

internal readonly record struct ActivitySnapshot(bool CommandRunning, string? ActiveCommand, string WorkingDirectory, bool Guessed = false, int? ExitCode = null);

/// <summary>Sole owner of "is a command running, and where". Fed by the byte streams, computed on demand. Thread-safe.</summary>
internal sealed class ActivityMonitor(string workingDirectory, Func<Foreground> foreground, Transcript transcript, TimeProvider? clock = null)
{
    private const int MaxMarker = 4096;
    private static readonly TimeSpan NoHookGrace = TimeSpan.FromMilliseconds(800);
    private static ReadOnlySpan<byte> Prefix => "\u001b]7;"u8;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private string _cwd = workingDirectory;
    private bool _pending = true;
    private bool _hooked;
    private int? _exitCode;
    private long _submittedAt = (clock ?? TimeProvider.System).GetTimestamp();
    private byte[]? _carry; // start of a marker cut across chunks
    private int _carryLength;

    /// <summary>Call before forwarding input to the shell, from the keyboard or an agent.</summary>
    public void InputSent(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOfAny((byte)'\r', (byte)'\n') < 0) return;
        var wasRunning = Snapshot().CommandRunning;
        lock (_gate)
        {
            _pending = true;
            _exitCode = null;
            _submittedAt = _clock.GetTimestamp();
        }
        if (!wasRunning) transcript.MarkCommandStart();
    }

    public bool CommandPending { get { lock (_gate) return _pending; } }
    public int? ExitCode { get { lock (_gate) return _pending ? null : _exitCode; } }

    public void SetUserInputPending(bool pending)
    {
        lock (_gate) _userInputPending = pending;
    }

    private bool _userInputPending;
    public bool HasUserInputPending { get { lock (_gate) return _userInputPending; } }

    /// <summary>Call for each output chunk, after Transcript.Append.</summary>
    public void OutputReceived(ReadOnlySpan<byte> bytes)
    {
        if (_carryLength == 0)
        {
            // Racy read is fine: output has a single writer thread. Common case: no marker, no carry, nothing allocated.
            if (bytes.IndexOf(Prefix) < 0 && !EndsWithPartialPrefix(bytes)) return;
        }
        lock (_gate) Scan(bytes);
    }

    public ActivitySnapshot Snapshot()
    {
        var f = foreground();
        bool pending, hooked;
        int? exitCode;
        long submitted;
        string cwd;
        lock (_gate)
        {
            pending = _pending; hooked = _hooked; submitted = _submittedAt; cwd = _cwd; exitCode = _exitCode;
        }
        cwd = f.WorkingDirectory ?? cwd;
        if (f.Command != null) return new(true, f.Command, cwd);
        if (!pending) return new(false, null, cwd, ExitCode: exitCode);
        if (f.Authoritative && !hooked && _clock.GetElapsedTime(submitted) >= NoHookGrace) return new(false, null, cwd, Guessed: true);
        return new(true, hooked ? "shell command" : "shell input", cwd);
    }

    private static bool EndsWithPartialPrefix(ReadOnlySpan<byte> b)
    {
        for (var k = Math.Min(3, b.Length); k > 0; k--)
            if (b[^k..].SequenceEqual(Prefix[..k])) return true;
        return false;
    }

    private enum Status { Complete, Incomplete, Invalid }

    /// <summary>Parses a marker that must begin at s[0]. On Complete, end is the length consumed and payload the text between "ESC ] 7 ;" and the terminator.</summary>
    private static Status Parse(ReadOnlySpan<byte> s, out int end, out ReadOnlySpan<byte> payload)
    {
        end = 0; payload = default;
        if (s.Length < Prefix.Length) return s.SequenceEqual(Prefix[..s.Length]) ? Status.Incomplete : Status.Invalid;
        if (!s.StartsWith(Prefix)) return Status.Invalid;
        var body = s[Prefix.Length..];
        var t = body.IndexOfAny((byte)0x07, (byte)0x1B);
        if (t < 0) return Status.Incomplete;
        payload = body[..t];
        if (body[t] == 0x07) { end = Prefix.Length + t + 1; return Status.Complete; }
        if (t + 1 >= body.Length) return Status.Incomplete;
        if (body[t + 1] != (byte)'\\') return Status.Invalid;
        end = Prefix.Length + t + 2;
        return Status.Complete;
    }

    private void Scan(ReadOnlySpan<byte> bytes)
    {
        if (_carryLength > 0)
        {
            var take = Math.Min(bytes.Length, MaxMarker - _carryLength);
            bytes[..take].CopyTo(_carry.AsSpan(_carryLength));
            var all = _carry.AsSpan(0, _carryLength + take);
            var status = Parse(all, out var end, out var payload);
            var carried = _carryLength;
            if (status == Status.Incomplete && take == bytes.Length && all.Length < MaxMarker)
            {
                _carryLength = all.Length;
                return;
            }
            if (status == Status.Complete) Marker(payload);
            _carryLength = 0;
            if (status == Status.Complete) bytes = bytes[(end - carried)..];
        }

        var pos = 0;
        while (pos < bytes.Length)
        {
            var idx = bytes[pos..].IndexOf(Prefix);
            if (idx < 0) break;
            var s = pos + idx;
            var status = Parse(bytes[s..], out var end, out var payload);
            if (status == Status.Complete) { pos = s + end; Marker(payload); }
            else if (status == Status.Incomplete) { pos = s; break; }
            else pos = s + 1;
        }
        if (pos < bytes.Length && Parse(bytes[pos..], out _, out _) == Status.Incomplete && bytes[pos] == 0x1B) { Keep(bytes[pos..]); return; }
        var tail = bytes[Math.Min(pos, bytes.Length)..];
        for (var k = Math.Min(3, tail.Length); k > 0; k--)
            if (tail[^k..].SequenceEqual(Prefix[..k])) { Keep(tail[^k..]); return; }
    }

    private void Keep(ReadOnlySpan<byte> start)
    {
        if (start.Length >= MaxMarker) return;
        _carry ??= new byte[MaxMarker];
        start.CopyTo(_carry);
        _carryLength = start.Length;
    }

    private void Marker(ReadOnlySpan<byte> payload)
    {
        if (payload.StartsWith("exit:"u8)
            && int.TryParse(System.Text.Encoding.ASCII.GetString(payload[5..]), System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var exitCode))
        {
            _exitCode = exitCode;
            return;
        }
        if (!payload.StartsWith("file://"u8)) return;
        _pending = false;
        _hooked = true;
        if (ParsePath(payload) is { } path) _cwd = path;
    }

    private static string? ParsePath(ReadOnlySpan<byte> payload)
    {
        if (!payload.StartsWith("file://"u8)) return null;
        var rest = payload["file://".Length..];
        var slash = rest.IndexOf((byte)'/');
        if (slash < 0) return null;
        try
        {
            var path = Uri.UnescapeDataString(System.Text.Encoding.UTF8.GetString(rest[slash..])).Replace('/', Path.DirectorySeparatorChar);
            if (OperatingSystem.IsWindows() && path.Length >= 3 && path[0] == Path.DirectorySeparatorChar && path[2] == ':')
                path = path[1..];
            else if (!OperatingSystem.IsWindows() && path.StartsWith("//", StringComparison.Ordinal))
                path = path[1..];
            return Path.IsPathFullyQualified(path) && Directory.Exists(path) ? path : null;
        }
        catch (UriFormatException) { return null; }
    }
}
