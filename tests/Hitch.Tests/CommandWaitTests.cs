using System.Text;
using Hitch.Protocol;
using Hitch.Sessions;
using Hitch.Terminals;
using Xunit;

namespace Hitch.Tests;

/// <summary>Drives the real SessionControl; onKeys plays the shell and runs once for each send.</summary>
public sealed class CommandWaitTests
{
    private static readonly string Cwd = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
    private readonly Transcript _transcript = new();
    private readonly ActivityMonitor _activity;
    private readonly SessionControl _control;
    private readonly List<string> _sent = [];
    private Action<string> _onKeys = _ => { };
    private int _looks;
    private Action<int> _onLook = _ => { };
    private Foreground _foreground = new(null, null, true);

    public CommandWaitTests()
    {
        _activity = new ActivityMonitor(Cwd, () => _foreground, _transcript);
        _control = new SessionControl("1", _activity, _transcript, bytes =>
        {
            var keys = Encoding.UTF8.GetString(bytes);
            _sent.Add(keys);
            _onKeys(keys);
        }, () => { });
        Print("old output\r\n");
        Prompt();
    }

    private void Print(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        _transcript.Append(bytes);
        _activity.OutputReceived(bytes);
    }

    private void Prompt() => Print($"\u001b]7;file://localhost/{Uri.EscapeDataString(Cwd)}\u0007$ ");

    private Task<(WaitOutcome Outcome, PipeResponse Response)> Run(int limitMs, params string[] keys) =>
        new CommandWait(request =>
        {
            if (request.Action == "status") _onLook(++_looks);
            return Task.FromResult(_control.Handle(request).Response);
        }) { PollMs = 5, QuestionMs = 60, UnfinishedLineMs = 100_000 }.RunAsync(keys, force: false, 100, TimeSpan.FromMilliseconds(limitMs));

    [Fact]
    public async Task ReturnsOnlyTheNewOutputOnceThePromptIsBack()
    {
        _onKeys = _ => Print("ls\r\nfile-a\r\n");
        _onLook = look => { if (look == 5) { Print("file-b\r\n"); Prompt(); } };
        var (outcome, response) = await Run(10_000, "ls", "Enter");
        Assert.Equal(WaitOutcome.Finished, outcome);
        Assert.Equal(["ls", "file-a", "file-b", "$"], response.Output!.Split(Environment.NewLine));
    }

    [Fact]
    public async Task ACommandFasterThanTheFirstLookIsNotMissed()
    {
        _onKeys = _ => { Print("ls\r\nfile-a\r\n"); Prompt(); };
        var (outcome, response) = await Run(10_000, "ls", "Enter");
        Assert.Equal(WaitOutcome.Finished, outcome);
        Assert.Contains("file-a", response.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Deploy? [y/N] ", "MaybeWaitingForInput")]
    [InlineData("\u001b[1mPassword:\u001b[0m ", "MaybeWaitingForInput")]
    [InlineData("tests/a.py .....", "StillRunning")] // a test runner between two dots
    [InlineData("ready on http://localhost:4310\r\n", "StillRunning")] // a server
    public async Task OnlyAnUnansweredQuestionReturnsBeforeTheLimit(string output, string expected)
    {
        _onKeys = _ => Print("run\r\n" + output);
        var (outcome, response) = await Run(600, "run", "Enter");
        Assert.Equal(expected, outcome.ToString());
        Assert.DoesNotContain("old output", response.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARestartSendsTheCommandOnlyAfterTheOldProgramStopped()
    {
        _onKeys = _ => Print("serve\r\nready\r\n");
        await Run(50, "serve", "Enter");
        _sent.Clear();
        _looks = 0;
        var stoppedAtLook = 6;
        _onLook = look => { if (look == stoppedAtLook) { Print("^C\r\n"); Prompt(); } };
        _onKeys = keys => { if (keys != "\u0003") Assert.True(_looks > stoppedAtLook, "sent too early"); };
        var (outcome, _) = await Run(400, "C-c", "serve", "Enter");
        Assert.Equal(WaitOutcome.StillRunning, outcome);
        Assert.Equal(["\u0003", "serve\r"], _sent);
    }

    [Fact]
    public async Task ARestartSendsNothingMoreWhenTheProgramIgnoresTheInterrupt()
    {
        await Run(50, "serve", "Enter");
        _sent.Clear();
        var (outcome, _) = await Run(100, "C-c", "serve", "Enter");
        Assert.Equal(WaitOutcome.NotInterrupted, outcome);
        Assert.Equal(["\u0003"], _sent);
    }

    [Fact]
    public async Task ABusyTerminalRefusesTheInput()
    {
        _foreground = new Foreground("node", null, true);
        var (outcome, response) = await Run(1000, "ls", "Enter");
        Assert.Equal(WaitOutcome.Refused, outcome);
        Assert.Contains("--force", response.Message, StringComparison.Ordinal);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task IdleInputWithoutEnterIsReportedAsTypedNotSubmitted()
    {
        var (outcome, _) = await Run(1000, "unfinished text");
        Assert.Equal(WaitOutcome.TypedNotSubmitted, outcome);
    }

    [Fact]
    public async Task CarriesKnownExitCodeFromFinalIdleStatus()
    {
        _onKeys = _ => Prompt();
        var wait = new CommandWait(request =>
        {
            if (request.Action == "status")
            {
                _onLook(++_looks);
                return Task.FromResult(_control.Handle(request).Response with
                {
                    ExitCode = _looks > 1 ? 7 : null,
                    WorkingDirectory = "/after-cd"
                });
            }
            return Task.FromResult(_control.Handle(request).Response);
        }) { PollMs = 5 };
        var (outcome, response) = await wait.RunAsync(["true", "Enter"], false, 100, TimeSpan.FromSeconds(1));
        Assert.Equal(WaitOutcome.Finished, outcome);
        Assert.Equal(7, response.ExitCode);
        Assert.Equal("/after-cd", response.WorkingDirectory);
    }

    [Theory]
    [InlineData("C-j")]
    [InlineData("C-o")]
    [InlineData("c-m")]
    public void RecognizesEncodedLineSubmissionKeys(string key)
    {
        Assert.True(CommandWait.KeysSubmitted([key]));
    }
}
