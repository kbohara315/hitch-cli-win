using System.Text;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class UserInputTrackerTests
{
    [Fact]
    public void IgnoresTerminalRepliesAndCursorMotionButTracksHistoryAndTab()
    {
        var tracker = new UserInputTracker();
        tracker.Process(Encoding.ASCII.GetBytes("\x1b[12;4R\x1b[I\x1b[?1;2c"), false);
        Assert.False(tracker.Pending);
        tracker.Process("\x1b[A"u8, false);
        Assert.True(tracker.Pending);
        tracker.Process("\x1b[3D"u8, false);
        Assert.True(tracker.Pending);

        var tab = new UserInputTracker();
        tab.Process("\t"u8, false);
        Assert.True(tab.Pending);
    }

    [Fact]
    public void SplitBracketedPasteKeepsNewlinesFromSubmitting()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1b[20"u8, false);
        tracker.Process("0~hello\r\nworld\x1b[20"u8, false);
        Assert.False(tracker.Process("1~"u8, false));
        Assert.True(tracker.Pending);
    }

    [Fact]
    public void Win32InputModeUsesKeyDownAndUnicodeCharacter()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1b[65;30;97;0;0;0_"u8, false);
        Assert.False(tracker.Pending);
        tracker.Process("\x1b[65;30;97;1;0;0_"u8, false);
        Assert.True(tracker.Pending);
    }

    [Fact]
    public void InputToRunningProgramIsNotCounted()
    {
        var tracker = new UserInputTracker();
        tracker.Process("command\r"u8, false);
        Assert.True(tracker.Process("command\r"u8, false));
        tracker.Process("program input\r"u8, true);
        Assert.False(tracker.Pending);
    }
}
