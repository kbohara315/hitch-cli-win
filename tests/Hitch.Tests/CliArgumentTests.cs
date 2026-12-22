using System.Diagnostics;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class CliArgumentTests
{
    [Fact]
    public void FindMatchesOnlyTheExactSessionId()
    {
        var root = Path.Combine(Path.GetTempPath(), "hitch-tests-" + Guid.NewGuid().ToString("N"));
        var store = new SessionStore(root);
        var start = new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime());
        var record = new SessionRecord("10", Environment.ProcessId, "bash", root, "hitch-10", start);
        try
        {
            store.Save(record);
            Assert.Null(store.Find("1"));
            Assert.Equal(record, store.Find("10"));
        }
        finally
        {
            store.Delete(record.Id);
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
}
