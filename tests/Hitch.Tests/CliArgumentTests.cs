using System.Diagnostics;
using System.Net.Sockets;
using Hitch.Protocol;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class CliArgumentTests
{
    [Fact]
    public void FindMatchesOnlyTheExactSessionId()
    {
        var root = Path.Combine(Path.GetTempPath(), "ht-" + Guid.NewGuid().ToString("N")[..8]); // short: macOS limits socket paths to 103 bytes
        var store = new SessionStore(root);
        var start = new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime());
        using var listener = OperatingSystem.IsWindows() ? null : new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            if (listener is not null)
            {
                Directory.CreateDirectory(store.SessionDirectory("10"));
                listener.Bind(new UnixDomainSocketEndPoint(ControlChannel.AddressFor("10", store.SessionDirectory("10"))));
                listener.Listen(1);
            }
            var pipeName = listener is null ? "hitch-10" : ControlChannel.AddressFor("10", store.SessionDirectory("10"));
            var record = new SessionRecord("10", Environment.ProcessId, "bash", root, pipeName, start);
            store.Save(record);
            Assert.Null(store.Find("1"));
            Assert.Equal(record, store.Find("10"));
            store.Delete(record.Id);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SendKeysParsesLeadingOptionsInAnyOrderThenTypesTheRestVerbatim()
    {
        var parsed = Program.ParseSendKeys(["--force", "--tail", "5", "-t", "1", "git", "commit", "--amend", "--force", "--tail", "9", "Enter"]);
        Assert.Null(parsed.Error);
        Assert.Equal("1", parsed.Target);
        Assert.True(parsed.Force);
        Assert.Equal(5, parsed.Tail);
        Assert.Equal(["git", "commit", "--amend", "--force", "--tail", "9", "Enter"], parsed.Keys);
    }

    [Fact]
    public void SendKeysDefaultsTailAndStopsAtDoubleDash()
    {
        var parsed = Program.ParseSendKeys(["-t", "1", "--", "--wait", "Enter"]);
        Assert.Equal(20, parsed.Tail);
        Assert.Equal(["--wait", "Enter"], parsed.Keys);
        Assert.Equal(1000, Program.ParseSendKeys(["-t", "1", "--tail", "99999", "x"]).Tail);
    }

    [Fact]
    public void SendKeysRejectsWaitWithoutANumber()
    {
        var parsed = Program.ParseSendKeys(["-t", "1", "--wait", "npm test", "Enter"]);
        Assert.Contains("--wait", parsed.Error, StringComparison.Ordinal);
        Assert.Empty(parsed.Keys);
    }

    [Fact]
    public void SendKeysRejectsUnknownOptionsAndParsesWait()
    {
        Assert.Contains("--until", Program.ParseSendKeys(["-t", "1", "--until", "x"]).Error, StringComparison.Ordinal);
        var parsed = Program.ParseSendKeys(["-t", "1", "--wait", "60", "npm test", "Enter"]);
        Assert.Equal((60, 100), (parsed.Wait, parsed.Tail)); // waiting shows more by default
        Assert.Equal(["npm test", "Enter"], parsed.Keys);
        Assert.Equal(5, Program.ParseSendKeys(["-t", "1", "--tail", "5", "--wait", "60", "x"]).Tail);
        Assert.NotNull(Program.ParseSendKeys(["-t", "1", "--wait", "0", "x"]).Error);
    }

    [Fact]
    public void ContextAndCaptureTailValueIsNeverTheSessionId()
    {
        Assert.Equal((null, "5"), Program.ParseIdAndTail(["--tail", "5"]));
        Assert.Equal(("1", "50"), Program.ParseIdAndTail(["1", "--tail", "50"]));
        Assert.Equal(("2", "7"), Program.ParseIdAndTail(["--tail", "7", "-t", "2"]));
        Assert.Equal(80, Program.ClampTail(null, 80));
        Assert.Equal(1, Program.ClampTail("0", 80));
        Assert.Equal(1000, Program.ClampTail("5000", 80));
    }

    [Fact]
    public void RunParsesOptionsBeforeLiteralCommandAndUsesDefaults()
    {
        var parsed = Program.ParseRun(["--tail", "12", "-t", "2", "--wait", "99999", "--", "Enter", "--force"]);
        Assert.Null(parsed.Error);
        Assert.Equal(("2", 3600, 12, "Enter --force"), (parsed.Target, parsed.Wait, parsed.Tail, parsed.Command));
        Assert.Equal((null, 60, 100, "npm test"), (Program.ParseRun(["npm", "test"]).Target,
            Program.ParseRun(["npm", "test"]).Wait, Program.ParseRun(["npm", "test"]).Tail, Program.ParseRun(["npm", "test"]).Command));
    }

    [Fact]
    public void RunRejectsEmptyCommandAndUnknownOrLateOptions()
    {
        Assert.NotNull(Program.ParseRun(["-t", "1"]).Error);
        Assert.Contains("--force", Program.ParseRun(["--force", "npm", "test"]).Error, StringComparison.Ordinal);
        Assert.Contains("--tail", Program.ParseRun(["npm", "--tail", "5"]).Command, StringComparison.Ordinal);
        Assert.NotNull(Program.ParseRun(["--wait", "0", "npm"]).Error);
    }

    [Theory]
    [InlineData("true\nfalse")]
    [InlineData("true\rfalse")]
    [InlineData("true\u000f false")]
    [InlineData("true\u001b false")]
    public void RunRejectsMultilineCommands(string command)
    {
        var parsed = Program.ParseRun(["-t", "1", command]);
        Assert.Contains("join commands with ';' or '&&'", parsed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void RunAllowsTabButRejectsOtherControlCharacters()
    {
        Assert.Null(Program.ParseRun(["-t", "1", "printf\tok"]).Error);
        Assert.NotNull(Program.ParseRun(["-t", "1", "printf\u0001ok"]).Error);
    }

    [Theory]
    [InlineData(20, 80)]
    [InlineData(300, 1000)]
    [InlineData(1000, null)]
    public void TailHintSuggestsMoreOrOmitsCommandAtMaximum(int tail, int? expected)
    {
        Assert.Equal(expected, Program.ContextTailHint(tail));
    }

    [Fact]
    public void DetectsMultipleOrNonFinalSubmissions()
    {
        Assert.True(Program.HasMultipleSubmissions(["first", "Enter", "second"]));
        Assert.True(Program.HasMultipleSubmissions(["first\r\nsecond"]));
        Assert.True(Program.HasMultipleSubmissions(["first", "Enter", "second", "Enter"]));
        Assert.True(Program.HasMultipleSubmissions(["first", "C-o", "second"]));
    }

    [Fact]
    public void AllowsSingleFinalSubmissionOrTypedInput()
    {
        Assert.False(Program.HasMultipleSubmissions(["first", "Enter"]));
        Assert.False(Program.HasMultipleSubmissions(["first"]));
        Assert.False(Program.HasMultipleSubmissions(["first", "C-o"]));
    }
}
