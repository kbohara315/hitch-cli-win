using Hitch.Protocol;
using Hitch.Terminals;

namespace Hitch.Sessions;

/// <summary>Answers agent requests for one shared session. Knows nothing about transport.</summary>
internal sealed class SessionControl(string sessionId, ActivityMonitor activity, Transcript transcript,
    Action<byte[]> writeInput, Action stop)
{
    private const int DefaultTail = 80;
    private const int OutputTailCharacters = 2000;
    // Past this many chars the JSON may approach the frame limit (6 bytes per char at worst), so measure it.
    private const int MeasureAbove = 100_000;
    private readonly object _inputGate = new();
    private readonly UserInputTracker _userInput = new();
    private long? _pendingUntilPrompt;

    public ControlReply Handle(PipeRequest request)
    {
        switch (request.Action?.ToLowerInvariant())
        {
            case null:
                return Reply(new PipeResponse(false, "Missing session action."));

            case "status":
                {
                    var state = activity.Snapshot();
                    return Reply(new PipeResponse(true, SessionId: sessionId, WorkingDirectory: state.WorkingDirectory,
                        CommandRunning: state.CommandRunning, Message: state.ActiveCommand,
                        Position: transcript.Position, UnfinishedLine: transcript.UnfinishedLine, Guessed: state.Guessed,
                        ExitCode: state.ExitCode));
                }

            case "capture":
                {
                    var state = activity.Snapshot();
                    var lines = request.Tail ?? DefaultTail;
                    return Reply(Fit(request.Since is { } since ? transcript.TailSince(lines, since) : transcript.Tail(lines), recent =>
                        new PipeResponse(true, SessionId: sessionId, Output: recent,
                            WorkingDirectory: state.WorkingDirectory, CommandRunning: state.CommandRunning)));
                }

            case "context":
                {
                    var state = activity.Snapshot();
                    var recent = transcript.Tail(request.Tail ?? DefaultTail);
                    var nl = Environment.NewLine;
                    var running = state.CommandRunning ? $"running: {state.ActiveCommand}" : "idle";
                    var activeTail = state.CommandRunning ? transcript.CommandTail(5) : string.Empty;
                    if (activeTail.Length > 0 && recent.Contains(activeTail, StringComparison.Ordinal)) activeTail = string.Empty;
                    var active = BoundOutputTail(activeTail);
                    var head = $"session: {sessionId}{nl}cwd: {state.WorkingDirectory}{nl}command: {running}"
                               + (active.Length > 0 ? $"{nl}--- active output ---{nl}{active}" : string.Empty);
                    return Reply(Fit(recent, tail => new PipeResponse(true, SessionId: sessionId,
                        Output: head + (tail.Length > 0 ? $"{nl}--- recent output ---{nl}{tail}" : string.Empty),
                        WorkingDirectory: state.WorkingDirectory, CommandRunning: state.CommandRunning)));
                }

            case "send-keys":
                return Reply(SendKeys(request));

            case "stop":
                return new ControlReply(new PipeResponse(true, "Stopping shared session.", SessionId: sessionId), stop);

            default:
                return Reply(new PipeResponse(false, $"Unknown session action '{request.Action}'."));
        }
    }

    private PipeResponse SendKeys(PipeRequest request)
    {
        var keys = request.Keys ?? [];
        if (keys.Length == 0)
            return new PipeResponse(false, "Provide text or keys to send.");
        if (Array.IndexOf(keys, null!) >= 0)
            return new PipeResponse(false, "Keys must not contain null.");

        var encoded = KeyEncoder.Encode(keys);
        long position;
        // One agent at a time: the idle check and the send are a unit, so a second sender sees the first one's command as running.
        lock (_inputGate)
        {
            RefreshPromptBoundPending();
            var state = activity.Snapshot();
            if (_userInput.Pending && !request.Force)
                return new PipeResponse(false,
                    "The user has a half-typed line in this session. Do not send keys to this session.",
                    SessionId: sessionId, WorkingDirectory: state.WorkingDirectory, CommandRunning: state.CommandRunning);
            if (state.CommandRunning && !request.Force
                && !KeyEncoder.IsControlOnly(keys) && !KeyEncoder.StartsWithInterrupt(keys))
            {
                var tail = BoundOutputTail(transcript.CommandTail(5));
                var message = $"'{state.ActiveCommand}' is running. Use --force only to answer that program.";
                if (tail.Length > 0) message += $"{Environment.NewLine}--- recent output ---{Environment.NewLine}{tail}";
                return new PipeResponse(false, message, SessionId: sessionId, WorkingDirectory: state.WorkingDirectory,
                    CommandRunning: true);
            }
            position = transcript.Position;
            activity.InputSent(encoded);
            if (encoded.Any(b => b is (byte)'\r' or (byte)'\n' or 3 or 21))
            {
                _userInput.Clear();
                _pendingUntilPrompt = null;
            }
            writeInput(encoded);
        }
        return new PipeResponse(true, "Input sent.", SessionId: sessionId, Position: position);
    }

    /// <summary>Forwards physical keyboard input under the same gate as agent validation and writes.</summary>
    public void ForwardKeyboard(ReadOnlySpan<byte> bytes, Func<InputTrackingMode> getTrackingMode, Action write)
    {
        lock (_inputGate)
        {
            RefreshPromptBoundPending();
            var promptCount = activity.HookedPromptCount;
            var mode = getTrackingMode();
            var wasPending = _userInput.Pending;
            var submitted = _userInput.Process(bytes, mode == InputTrackingMode.Skip);
            if (submitted)
            {
                _pendingUntilPrompt = null;
                activity.InputSent("\r"u8);
            }
            else if (!_userInput.Pending)
                _pendingUntilPrompt = null;
            else if (mode == InputTrackingMode.Track && _userInput.Pending)
                _pendingUntilPrompt = null;
            else if (mode == InputTrackingMode.TrackUntilPrompt && !wasPending && _userInput.Pending)
                _pendingUntilPrompt = promptCount;
            write();
        }
    }

    private void RefreshPromptBoundPending()
    {
        if (_pendingUntilPrompt is { } count && activity.HookedPromptCount > count)
        {
            _userInput.Clear();
            _pendingUntilPrompt = null;
        }
    }

    /// <summary>Drops the oldest whole lines of <paramref name="recent"/> until the response fits one frame.</summary>
    private static PipeResponse Fit(string recent, Func<string, PipeResponse> build)
    {
        var response = build(recent);
        if (recent.Length <= MeasureAbove)
            return response;
        for (var size = FramedJson.PayloadSize(response); size > FramedJson.MaxMessageBytes && recent.Length > 0;
             size = FramedJson.PayloadSize(response))
        {
            // Drop the share that overflows plus 10% slack; the loop corrects any misjudged escaping.
            var cut = (int)(recent.Length * (1 - 0.9 * FramedJson.MaxMessageBytes / size));
            var newline = recent.IndexOf('\n', cut);
            recent = newline < 0 ? string.Empty : recent[(newline + 1)..];
            response = build(recent);
        }
        return response;
    }

    private static ControlReply Reply(PipeResponse response) => new(response);

    private static string BoundOutputTail(string text)
    {
        if (text.Length <= OutputTailCharacters) return text;
        var start = text.Length - OutputTailCharacters;
        if (char.IsLowSurrogate(text[start])) start++;
        return $"…[truncated]…{text[start..]}";
    }
}
