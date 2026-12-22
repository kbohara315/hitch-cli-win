using System.Text;
using Hitch.Protocol;
using Hitch.Sessions;
using Hitch.Terminals;
using Xunit;

namespace Hitch.Tests;

// These tests rely on the real ActivityMonitor and Transcript behaving as their contract says:
// idle after an OSC 7 marker, running after InputSent with CR (or while foreground() reports a Command),
// Tail/CommandTail returning rendered non-empty lines joined by Environment.NewLine.
public sealed class SessionControlTests
{
    // Must exist: the monitor ignores markers for missing directories.
    private static readonly string Cwd = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);

    private sealed class Rig
    {
        public Transcript Transcript = new(16 * 1024 * 1024);
        public ActivityMonitor Activity;
        public SessionControl Control;
        public List<byte[]> Written = [];
        public int Stops;
        public Foreground Foreground = new(null, null, true);

        public Rig()
        {
            Activity = new ActivityMonitor("/start", () => Foreground, Transcript);
            Control = new SessionControl("s1", Activity, Transcript, bytes => { lock (Written) Written.Add(bytes); }, () => Interlocked.Increment(ref Stops));
            Prompt(Cwd);
        }

        public void Prompt(string cwd) => Activity.OutputReceived(Encoding.UTF8.GetBytes($"\u001b]7;file://localhost/{Uri.EscapeDataString(cwd)}\u0007"));
        public void Print(string text) { var bytes = Encoding.UTF8.GetBytes(text); Transcript.Append(bytes); Activity.OutputReceived(bytes); }
        public PipeResponse Send(params string[] keys) => Control.Handle(new PipeRequest("send-keys", keys)).Response;
        public PipeResponse Ask(string action, int? tail = null) => Control.Handle(new PipeRequest(action, Tail: tail)).Response;
        public void Type(string text, InputTrackingMode mode = InputTrackingMode.Track) =>
            Control.ForwardKeyboard(Encoding.UTF8.GetBytes(text), () => mode, () => { });
    }

    [Fact]
    public void StatusReportsIdleAndRunning()
    {
        var rig = new Rig();
        var idle = rig.Ask("status");
        Assert.True(idle.Ok);
        Assert.Equal("s1", idle.SessionId);
        Assert.Equal(Cwd, idle.WorkingDirectory);
        Assert.False(idle.CommandRunning);

        rig.Foreground = new Foreground("node server.js", null, true);
        var running = rig.Ask("status");
        Assert.True(running.CommandRunning);
        Assert.Equal("node server.js", running.Message);
    }

    [Fact]
    public void StatusReportsKnownExitCodeOnlyWhenIdle()
    {
        var rig = new Rig();
        rig.Send("false", "Enter");
        Assert.Null(rig.Ask("status").ExitCode);
        rig.Activity.OutputReceived(Encoding.UTF8.GetBytes($"\u001b]7;exit:1\a\u001b]7;file://localhost/{Cwd}\a"));

        Assert.Equal(1, rig.Ask("status").ExitCode);
        rig.Send("true", "Enter");
        Assert.Null(rig.Ask("status").ExitCode);
    }

    [Fact]
    public void ActionNamesAreCaseInsensitive() => Assert.True(new Rig().Ask("STATUS").Ok);

    [Fact]
    public void CaptureReturnsTheRequestedTail()
    {
        var rig = new Rig();
        rig.Print("one\r\ntwo\r\nthree\r\n");

        var capture = rig.Ask("capture", tail: 2);

        Assert.True(capture.Ok);
        Assert.Equal($"two{Environment.NewLine}three", capture.Output);
        Assert.Equal(Cwd, capture.WorkingDirectory);
    }

    [Fact]
    public void ContextFormatsIdleAndRunningSessions()
    {
        var rig = new Rig();
        rig.Print("old line\r\n");
        var nl = Environment.NewLine;

        var idle = rig.Ask("context");
        Assert.Equal($"session: s1{nl}cwd: {Cwd}{nl}command: idle{nl}--- recent output ---{nl}old line", idle.Output);

        rig.Foreground = new Foreground("npm test", null, true);
        var running = rig.Ask("context");
        Assert.StartsWith($"session: s1{nl}cwd: {Cwd}{nl}command: running: npm test", running.Output);
        Assert.Contains("--- recent output ---", running.Output);
        Assert.True(running.CommandRunning);
    }

    [Fact]
    public void SendKeysEncodesWritesAndMarksTheShellBusy()
    {
        var rig = new Rig();

        var sent = rig.Send("echo hi", "Enter");

        Assert.True(sent.Ok);
        Assert.Equal("Input sent.", sent.Message);
        Assert.Equal("echo hi\r", Encoding.UTF8.GetString(Assert.Single(rig.Written)));
        Assert.True(rig.Ask("status").CommandRunning); // running until the next prompt marker
        rig.Prompt(Cwd);
        Assert.False(rig.Ask("status").CommandRunning);
    }

    [Fact]
    public void OrdinaryInputIsRefusedWhileACommandRuns()
    {
        var rig = new Rig();
        rig.Send("sleep 9", "Enter");
        rig.Written.Clear();

        var refused = rig.Send("typing");

        Assert.False(refused.Ok);
        Assert.Contains("--force", refused.Message);
        Assert.True(refused.CommandRunning);
        Assert.Empty(rig.Written);
    }

    [Fact]
    public void HalfTypedUserLineRefusesTextAndBareEnterUntilSubmitted()
    {
        var rig = new Rig();
        rig.Type("echo HUMAN ");

        var refusedText = rig.Send("echo agent");
        var refusedEnter = rig.Send("Enter");
        var refusedControl = rig.Send("C-u");
        var refusedExecute = rig.Send("C-o");
        var refusedComposite = rig.Send("C-c", "echo agent", "Enter");
        var refusedLongControl = rig.Send("C-x agent");
        Assert.False(refusedText.Ok);
        Assert.False(refusedEnter.Ok);
        Assert.False(refusedControl.Ok);
        Assert.False(refusedExecute.Ok);
        Assert.False(refusedComposite.Ok);
        Assert.False(refusedLongControl.Ok);
        Assert.DoesNotContain("--force", refusedControl.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("half-typed line", refusedText.Message);
        Assert.DoesNotContain("erase", refusedText.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(rig.Written);

        rig.Type("\r");
        rig.Prompt(Cwd);
        Assert.True(rig.Send("echo agent", "Enter").Ok);
    }

    [Fact]
    public void UserControlKeysCanClearTheHalfTypedLineAndForceOverridesIt()
    {
        var rig = new Rig();
        rig.Type("rm ");
        Assert.False(rig.Send("C-c").Ok);
        Assert.True(rig.Control.Handle(new PipeRequest("send-keys", ["C-c"], Force: true)).Response.Ok);
        rig.Prompt(Cwd);
        Assert.True(rig.Send("Enter").Ok);

        var second = new Rig();
        second.Type("rm ");
        Assert.False(second.Send("C-u").Ok);
        Assert.True(second.Control.Handle(new PipeRequest("send-keys", ["C-u"], Force: true)).Response.Ok);
        second.Prompt(Cwd);
        Assert.True(second.Send("Enter").Ok);

        var third = new Rig();
        third.Type("rm ");
        Assert.True(third.Control.Handle(new PipeRequest("send-keys", ["y"], Force: true)).Response.Ok);

        var fourth = new Rig();
        fourth.Type("rm ");
        Assert.True(fourth.Control.Handle(new PipeRequest("send-keys", ["C-o"], Force: true)).Response.Ok);
        Assert.True(fourth.Send("C-c").Ok);
    }

    [Fact]
    public void Win32EnterThroughForwardKeyboardStartsActivity()
    {
        var rig = new Rig();
        rig.Control.ForwardKeyboard("\x1b[13;28;13;1;0;0_"u8, () => InputTrackingMode.Track, () => { });

        Assert.True(rig.Ask("status").CommandRunning);
    }

    [Fact]
    public void AgentClearIsNotUndoneByNextKeyboardReply()
    {
        var rig = new Rig();
        rig.Type("rm ");

        Assert.False(rig.Send("C-u").Ok);
        Assert.True(rig.Control.Handle(new PipeRequest("send-keys", ["C-u"], Force: true)).Response.Ok);
        rig.Control.ForwardKeyboard("\u001b[I"u8, () => InputTrackingMode.Track, () => { });

        Assert.True(rig.Send("echo agent").Ok);
    }

    [Fact]
    public void TrackUntilPromptDoesNotExpireMultiByteTypeahead()
    {
        var rig = new Rig();
        rig.Prompt(Cwd);
        rig.Type("qecho USER", InputTrackingMode.TrackUntilPrompt);
        Assert.False(rig.Send("echo agent").Ok);

        rig.Prompt(Cwd);
        Assert.False(rig.Send("echo agent").Ok);

        var permanent = new Rig();
        permanent.Prompt(Cwd);
        permanent.Type("typed", InputTrackingMode.Track);
        permanent.Prompt(Cwd);
        Assert.False(permanent.Send("echo agent").Ok);
    }

    [Fact]
    public void TrackUntilPromptLaterKeystrokeMakesContinuationPermanent()
    {
        var rig = new Rig();
        rig.Prompt(Cwd);
        rig.Type("q", InputTrackingMode.TrackUntilPrompt);
        rig.Type("echo USER", InputTrackingMode.TrackUntilPrompt);
        rig.Prompt(Cwd);

        Assert.False(rig.Send("echo agent").Ok);
    }

    [Fact]
    public void TrackUntilPromptClearsSingleCharacterReadAfterItsPromptMarker()
    {
        var rig = new Rig();
        rig.Prompt(Cwd);
        rig.Type("q", InputTrackingMode.TrackUntilPrompt);
        rig.Prompt(Cwd);

        Assert.True(rig.Send("echo agent").Ok);
    }

    [Fact]
    public void BusyRefusalNamesCommandAndIncludesOnlyFiveOutputLines()
    {
        var rig = new Rig { Foreground = new Foreground("npm test", null, true) };
        rig.Print("one\ntwo\nthree\nfour\nfive\nsix\n");

        var response = rig.Send("text");

        Assert.False(response.Ok);
        Assert.Contains("npm test", response.Message);
        Assert.Contains("--force only to answer", response.Message);
        Assert.Contains($"two{Environment.NewLine}three{Environment.NewLine}four{Environment.NewLine}five{Environment.NewLine}six", response.Message);
        Assert.Null(response.Output);
    }

    [Fact]
    public void BusyRefusalBoundsAHugeSingleOutputLine()
    {
        var rig = new Rig { Foreground = new Foreground("npm test", null, true) };
        rig.Print(new string('x', 100_000));

        var response = rig.Send("text");

        Assert.False(response.Ok);
        Assert.Contains("[truncated]", response.Message);
        Assert.True(response.Message!.Length < 2200);
        Assert.EndsWith(new string('x', 50), response.Message);
    }

    [Fact]
    public void ContextBoundsActiveOutputTail()
    {
        var rig = new Rig();
        rig.Send("command", "Enter");
        rig.Print(string.Join("\n", Enumerable.Repeat(new string('y', 1000), 5)) + "\n");
        rig.Foreground = new Foreground("npm test", null, true);

        var response = rig.Control.Handle(new PipeRequest("context", Tail: 1)).Response;

        Assert.Contains("[truncated]", response.Output);
        Assert.True(response.Output!.Length < 3500);
        Assert.EndsWith(new string('y', 50), response.Output);
    }

    [Fact]
    public void ContextDoesNotRepeatActiveOutputAlreadyInRecentTail()
    {
        var rig = new Rig();
        rig.Send("x", "Enter");
        rig.Print("one\ntwo\nthree\nfour\nfive\n");
        rig.Foreground = new Foreground("npm test", null, true);

        var output = rig.Ask("context").Output!;

        Assert.DoesNotContain("--- active output ---", output);
    }

    [Fact]
    public void ContextDoesNotRepeatUnboundedActiveOutputWhenItsDisplayTailIsTruncated()
    {
        var rig = new Rig();
        rig.Send("x", "Enter");
        rig.Print(new string('z', 2500) + "\n");
        rig.Foreground = new Foreground("npm test", null, true);

        var output = rig.Ask("context").Output!;

        Assert.DoesNotContain("--- active output ---", output);
    }

    [Fact]
    public void InterruptsControlKeysAndForceStillGoThroughWhileBusy()
    {
        var rig = new Rig();
        rig.Send("sleep 9", "Enter");
        rig.Written.Clear();

        Assert.True(rig.Send("C-c").Ok);
        Assert.True(rig.Send("C-d").Ok);
        Assert.True(rig.Send("C-c", "ls").Ok); // starts with an interrupt
        Assert.True(rig.Control.Handle(new PipeRequest("send-keys", ["y", "Enter"], Force: true)).Response.Ok);
        Assert.Equal(4, rig.Written.Count);
        Assert.Equal(new byte[] { 3 }, rig.Written[0]);
    }

    [Fact]
    public void StopRepliesFirstAndRunsTheStopCallbackOnlyAfterSending()
    {
        var rig = new Rig();

        var reply = rig.Control.Handle(new PipeRequest("stop"));

        Assert.True(reply.Response.Ok);
        Assert.Equal("Stopping shared session.", reply.Response.Message);
        Assert.Equal(0, rig.Stops);
        reply.AfterSent!();
        Assert.Equal(1, rig.Stops);
    }

    [Fact]
    public void BadRequestsGetErrorResponsesInsteadOfCrashing()
    {
        var rig = new Rig();

        Assert.False(rig.Control.Handle(new PipeRequest(null!)).Response.Ok);
        Assert.Contains("Unknown session action 'fly'", rig.Ask("fly").Message);
        Assert.False(rig.Control.Handle(new PipeRequest("send-keys")).Response.Ok);
        Assert.False(rig.Control.Handle(new PipeRequest("send-keys", [])).Response.Ok);
        Assert.False(rig.Control.Handle(new PipeRequest("send-keys", ["a", null!])).Response.Ok);
        Assert.Empty(rig.Written);
    }

    [Fact]
    public void ConcurrentSendersCannotBothPassTheIdleGuard()
    {
        var rig = new Rig();
        using var start = new Barrier(16);

        var results = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            start.SignalAndWait();
            return rig.Send("cmd" + i, "Enter");
        })).ToArray();
        Task.WaitAll(results);

        Assert.Equal(1, results.Count(task => task.Result.Ok));
        Assert.Single(rig.Written);
    }

    [Fact]
    public void ConcurrentSendersNeverInterleaveTheirBytes()
    {
        var rig = new Rig();
        rig.Foreground = new Foreground("repl", null, true); // busy: only forced sends pass
        var writing = 0;
        var overlapped = false;
        var control = new SessionControl("s1", rig.Activity, rig.Transcript, _ =>
        {
            if (Interlocked.Increment(ref writing) > 1) overlapped = true;
            Thread.Sleep(2);
            Interlocked.Decrement(ref writing);
        }, () => { });

        Task.WaitAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            control.Handle(new PipeRequest("send-keys", ["x"], Force: true)))).ToArray());

        Assert.False(overlapped);
    }

    [Fact]
    public void AnOversizedCaptureIsTrimmedFromTheFrontToFitOneFrame()
    {
        var rig = new Rig();
        for (var i = 1; i <= 1000; i++)
            rig.Print($"L{i:0000}:" + string.Concat(Enumerable.Repeat("\"é", 700)) + "\r\n"); // ~2.8 KB of JSON per line

        var capture = rig.Ask("capture", tail: 1000);

        Assert.True(capture.Ok);
        Assert.True(FramedJson.PayloadSize(capture) <= FramedJson.MaxMessageBytes);
        var lines = capture.Output!.Split(Environment.NewLine);
        Assert.StartsWith("L1000:", lines[^1]); // the newest line is kept
        Assert.StartsWith("L", lines[0]);       // the cut falls on a line boundary
        Assert.Equal(1406, lines[0].Length);    // ...and the first kept line is whole
        Assert.True(lines.Length > 200);        // not trimmed far more than needed
    }

    [Fact]
    public void AnOversizedContextKeepsItsHeader()
    {
        var rig = new Rig();
        for (var i = 1; i <= 1000; i++)
            rig.Print($"L{i:0000}:" + new string('"', 1000) + "\r\n");

        var context = rig.Ask("context", tail: 1000);

        Assert.True(FramedJson.PayloadSize(context) <= FramedJson.MaxMessageBytes);
        Assert.StartsWith("session: s1", context.Output);
        Assert.Contains("L1000:", context.Output);
    }
}
