using System.Diagnostics;
using Hitch.Protocol;

namespace Hitch.Sessions;

internal enum WaitOutcome { Refused, NotInterrupted, Finished, LooksFinished, MaybeWaitingForInput, StillRunning, TypedNotSubmitted }

/// <summary>Sends keys and waits for what they start. Runs in the short-lived client, so the session host never polls.</summary>
internal sealed class CommandWait(Func<PipeRequest, Task<PipeResponse>> ask)
{
    // Mutable only so tests need not wait out real pauses.
    internal int PollMs = 50;
    internal int QuestionMs = 1500;
    internal int UnfinishedLineMs = 10_000;

    public async Task<(WaitOutcome Outcome, PipeResponse Response)> RunAsync(string[] keys, bool force, int tail, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        long? since = null;
        if (keys.Length > 1 && KeyEncoder.StartsWithInterrupt(keys))
        {
            // Text sent together with Ctrl+C could reach the dying program, so wait for the prompt in between.
            var interrupt = await ask(new PipeRequest("send-keys", keys[..1]));
            if (!interrupt.Ok) return (WaitOutcome.Refused, interrupt);
            since = interrupt.Position;
            var interrupted = await UntilAsync(clock, limit, mayAsk: false, typedWithoutSubmission: false);
            if (interrupted.Outcome == WaitOutcome.StillRunning)
                return (WaitOutcome.NotInterrupted, (await OutputAsync(since, tail)) with
                {
                    ExitCode = interrupted.Status.ExitCode,
                    WorkingDirectory = interrupted.Status.WorkingDirectory
                });
            keys = keys[1..];
        }
        var sent = await ask(new PipeRequest("send-keys", keys, force));
        if (!sent.Ok) return (WaitOutcome.Refused, sent);
        var typedWithoutSubmission = !KeysSubmitted(keys) && !KeyEncoder.IsControlOnly(keys);
        var (outcome, status) = await UntilAsync(clock, limit, mayAsk: true, typedWithoutSubmission);
        var response = await OutputAsync(since ?? sent.Position, tail);
        return (outcome, response with { ExitCode = status.ExitCode, WorkingDirectory = status.WorkingDirectory });
    }

    private Task<PipeResponse> OutputAsync(long? since, int tail) => ask(new PipeRequest("capture", Tail: tail, Since: since));

    private async Task<(WaitOutcome Outcome, PipeResponse Status)> UntilAsync(Stopwatch clock, TimeSpan limit, bool mayAsk, bool typedWithoutSubmission)
    {
        long? position = null;
        var idleBefore = false;
        var quiet = Stopwatch.StartNew();
        while (true)
        {
            var state = await ask(new PipeRequest("status"));
            var moved = state.Position != position;
            if (moved) { position = state.Position; quiet.Restart(); }
            // Idle must hold for two looks with no new output: the prompt text follows its marker, and a shell
            // without a prompt hook looks idle between two commands of a list.
            if (!state.CommandRunning && idleBefore && !moved)
                return (typedWithoutSubmission ? WaitOutcome.TypedNotSubmitted
                    : state.Guessed ? WaitOutcome.LooksFinished : WaitOutcome.Finished, state);
            idleBefore = !state.CommandRunning;
            // Test runners and progress bars also stop mid-line, so only a line that looks like a question returns soon.
            if (mayAsk && state.CommandRunning && state.UnfinishedLine is { } line
                && quiet.ElapsedMilliseconds >= ("?:>])".Contains(line[^1]) ? QuestionMs : UnfinishedLineMs))
                return (WaitOutcome.MaybeWaitingForInput, state);
            if (clock.Elapsed >= limit) return (WaitOutcome.StillRunning, state);
            await Task.Delay(PollMs);
        }
    }

    internal static bool KeysSubmitted(IReadOnlyList<string> keys)
    {
        var bytes = KeyEncoder.Encode(keys);
        return bytes.Contains((byte)'\r') || bytes.Contains((byte)'\n') || bytes.Contains((byte)15)
            // C-m is an alias even though KeyEncoder's named-key switch is case-sensitive.
            || keys.Any(key => key.Equals("C-m", StringComparison.OrdinalIgnoreCase));
    }
}
