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
        tracker.Process(Encoding.ASCII.GetBytes("\x1b[12;4R\x1b[13;28R\x1b[I\x1b[?1;2c"), false);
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
    public void BracketedPasteControlCAndControlUAreTextNotClearKeys()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1b[200~"u8, false);

        Assert.False(tracker.Process("\x03\x15\x1b[201~"u8, false));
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

        Assert.True(tracker.Process("\x1b[13;28;13;1;0;0_"u8, false));
        Assert.False(tracker.Pending);
        tracker.Process("text"u8, false);
        tracker.Process("\x1b[17;45;21;1;0;0_"u8, false);
        Assert.True(tracker.Pending);
    }

    [Fact]
    public void Win32EnterUsesControlStateNotScanCode()
    {
        foreach (var controlState in new[] { 0, 0x20, 0x80, 0x100 })
        {
            var tracker = new UserInputTracker();
            tracker.Process("typed"u8, false);

            Assert.True(tracker.Process(Encoding.ASCII.GetBytes(
                $"\x1b[13;28;13;1;{controlState};0_"), false));
            Assert.False(tracker.Pending);
        }

        foreach (var controlState in new[] { 0x10, 0x8, 0x2 })
        {
            var tracker = new UserInputTracker();
            tracker.Process("typed"u8, false);

            Assert.False(tracker.Process(Encoding.ASCII.GetBytes(
                $"\x1b[13;28;13;1;{controlState};0_"), false));
            Assert.True(tracker.Pending);
        }
    }

    [Fact]
    public void Ss3HistoryRecallCountsOtherKeysAreIgnoredAndEscapeDoesNotSwallowEnter()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1bO"u8, false);
        tracker.Process("A"u8, false);
        Assert.True(tracker.Pending);
        tracker.Clear();
        tracker.Process("\x1bO"u8, false);
        tracker.Process("P"u8, false);
        Assert.True(tracker.Pending);
        tracker.Clear();
        Assert.False(tracker.Process("\x1b\r"u8, false));
        Assert.True(tracker.Pending);
        tracker.Clear();
        tracker.Process("\x1b"u8, false);
        Assert.True(tracker.Process("\r"u8, false));

        tracker.Clear();
        Assert.False(tracker.Process("\x1b\n"u8, false));
        Assert.True(tracker.Pending);
    }

    [Fact]
    public void StringEscapesNeedPlausibleSameReadOpenersAndControlsReleaseThem()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1bP"u8, false);
        tracker.Process("7x"u8, false); // a split escape cannot open DCS and trap the line
        Assert.True(tracker.Pending);
        tracker.Clear();

        tracker.Process("\x1b]0;title"u8, false); // plausible OSC opener
        Assert.False(tracker.Process("\x15"u8, false)); // Ctrl+U escapes string state but does not clear
        tracker.Process("typed"u8, false);
        Assert.True(tracker.Pending);

        tracker.Clear();
        tracker.Process("\x1b]0;title"u8, false);
        tracker.Process("\x16"u8, false);
        Assert.False(tracker.Pending);
    }

    [Fact]
    public void ProgramInputDoesNotLeaveParserEscapeStateBehind()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1b"u8, false);
        tracker.Process("program"u8, true);
        tracker.Process("x"u8, false);
        Assert.True(tracker.Pending);
    }

    [Fact]
    public void HarmlessAltAndCsiEditingKeysDoNotCreateFalsePendingLines()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\u001bb\u001bf\u001bd\u001b\x7f\x1b[1~\x1b[3~\x1b[4~"u8, false);
        Assert.False(tracker.Pending);
        tracker.Process("\x1b.\x1b_"u8, false);
        Assert.True(tracker.Pending);
    }

    [Fact]
    public void OtherControlAndAltShortcutsSetPendingInRawAndModifiedInput()
    {
        foreach (var bytes in new byte[][]
                 {
                     [(byte)22], // Ctrl+V
                     [(byte)26], // Ctrl+Z
                     [(byte)0x1b, (byte)'e'], // Alt+E
                     [(byte)0x1b, (byte)'v'], // Alt+V
                     "\x1b[86;47;22;1;4;0_"u8.ToArray(), // Win32 Ctrl+V
                     "\x1b[69;18;101;1;2;0_"u8.ToArray(), // Win32 Alt+E
                     "\x1b[27;3;101~"u8.ToArray(), // modified-key Alt+E
                     "\x1b[118;3u"u8.ToArray(), // kitty Alt+V
                     "\x1b[27;7;101~"u8.ToArray(), // Ctrl+Alt+E
                     "\x1b[27;2;120~"u8.ToArray() // shift-only modified printable
                 })
        {
            var tracker = new UserInputTracker();
            tracker.Process(bytes, false);
            Assert.True(tracker.Pending);
        }
    }

    [Fact]
    public void CtrlVConsumesNextEnterBeforeNormalEnter()
    {
        var tracker = new UserInputTracker();

        Assert.False(tracker.Process("\x16\r"u8, false));
        Assert.True(tracker.Pending);
        Assert.True(tracker.Process("\r"u8, false));
        Assert.False(tracker.Pending);
    }

    [Fact]
    public void QuotedInsertMakesTheNextRawControlKeyUnableToUnlockOrSubmit()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x16"u8, false); // Ctrl+V

        Assert.False(tracker.Process("\x03"u8, false));
        Assert.True(tracker.Pending);
        Assert.False(tracker.Process("\x03"u8, false));
        Assert.False(tracker.Pending);

        tracker.Process("\x11"u8, false); // Ctrl+Q
        Assert.False(tracker.Process("\r"u8, false));
        Assert.True(tracker.Pending);
        Assert.True(tracker.Process("\r"u8, false));
        Assert.False(tracker.Pending);
    }

    [Fact]
    public void QuotedInsertWorksAcrossModifiedKeyEncodings()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1b[118;5u"u8, false); // kitty Ctrl+V

        Assert.False(tracker.Process("\x1b[99;5u"u8, false));
        Assert.True(tracker.Pending);
        Assert.False(tracker.Process("\x1b[99;5u"u8, false));
        Assert.False(tracker.Pending);

        tracker.Process("\x1b[113;5u"u8, false); // kitty Ctrl+Q
        Assert.False(tracker.Process("\x1b[13;1u"u8, false));
        Assert.True(tracker.Pending);
        Assert.True(tracker.Process("\x1b[13;1u"u8, false));
        Assert.False(tracker.Pending);
    }

    [Fact]
    public void TerminalRepliesDoNotConsumeQuotedInsertAndClearResetsIt()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x16"u8, false);
        tracker.Process("\x1b[13;28R"u8, false);
        Assert.False(tracker.Process("\x03"u8, false));
        Assert.True(tracker.Pending);
        Assert.False(tracker.Process("\x03"u8, false));

        tracker.Process("\x16"u8, false);
        tracker.Process("\x1b]0;title\x07"u8, false);
        Assert.False(tracker.Process("\x03"u8, false));
        Assert.True(tracker.Pending);
        Assert.False(tracker.Process("\x03"u8, false));

        tracker.Process("\x16"u8, false);
        tracker.Clear();
        Assert.True(tracker.Process("\r"u8, false));

        tracker.Process("\x16"u8, false);
        tracker.Process("program"u8, true);
        Assert.True(tracker.Process("\r"u8, false));
    }

    [Fact]
    public void KnownHarmlessControlAndAltShortcutsLeaveAnEmptyLineUnlocked()
    {
        foreach (var control in new byte[] { 1, 2, 4, 5, 6, 8, 11, 12, 21, 23, 27, 28, 127 })
        {
            var tracker = new UserInputTracker();
            tracker.Process(new[] { control }, false);
            Assert.False(tracker.Pending);
        }

        foreach (var sequence in new[] { "\u001bb", "\u001bf", "\u001bd", "\u001b\x7f" })
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes(sequence), false);
            Assert.False(tracker.Pending);
        }

        foreach (var sequence in new[] { "\x1b[27;5;1~", "\x1b[117;5u", "\x1b[27;3;98~", "\x1b[57347;3u" })
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes(sequence), false);
            Assert.False(tracker.Pending);
        }
    }

    [Fact]
    public void PageUpAndPageDownSetPendingAcrossInputProtocols()
    {
        static byte[] Win32(int virtualKey) => Encoding.ASCII.GetBytes($"\x1b[{virtualKey};0;0;1;0;0_");
        var tracker = new UserInputTracker();
        tracker.Process("\x1b[5~"u8, false);
        Assert.True(tracker.Pending);
        tracker.Clear();
        tracker.Process("\x1b[6~"u8, false);
        Assert.True(tracker.Pending);

        tracker.Clear();
        tracker.Process("\x1b[27;3;5~"u8, false);
        Assert.True(tracker.Pending);
        tracker.Clear();
        tracker.Process("\x1b[6;3u"u8, false);
        Assert.True(tracker.Pending);

        foreach (var virtualKey in new[] { 33, 34 })
        {
            tracker.Clear();
            tracker.Process(Win32(virtualKey), false);
            Assert.True(tracker.Pending);
        }

        tracker.Clear();
        tracker.Process("\x1b[1~\x1b[4~\x1b[3~"u8, false);
        Assert.False(tracker.Pending);
    }

    [Fact]
    public void FunctionKeysSetPendingAcrossEscapeAndWin32Protocols()
    {
        foreach (var key in new[] { 'P', 'Q', 'R', 'S' })
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes($"\x1bO{key}"), false);
            Assert.True(tracker.Pending);
        }

        foreach (var final in new[] { 'P', 'Q', 'S' })
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes($"\x1b[{final}"), false);
            Assert.True(tracker.Pending);
        }

        foreach (var key in Enumerable.Range(11, 14))
        foreach (var sequence in new[] { $"\x1b[{key}~", $"\x1b[{key};2~" })
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes(sequence), false);
            Assert.True(tracker.Pending);
        }

        foreach (var key in Enumerable.Range(57364, 12))
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes($"\x1b[{key}u"), false);
            Assert.True(tracker.Pending);
        }

        foreach (var sequence in new[] { "\x1b[1084::118;5u", "\x1b[101:69;4u" })
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes(sequence), false);
            Assert.True(tracker.Pending);
        }

        foreach (var virtualKey in Enumerable.Range(112, 12).Append(39))
        {
            var tracker = new UserInputTracker();
            tracker.Process(Encoding.ASCII.GetBytes($"\x1b[{virtualKey};0;0;1;0;0_"), false);
            Assert.True(tracker.Pending);
        }

        var report = new UserInputTracker();
        report.Process("\x1b[13;28R"u8, false);
        Assert.False(report.Pending);
    }

    [Fact]
    public void RightArrowSetsPendingAcrossVtEncodings()
    {
        foreach (var sequence in new[] { "\x1b[C", "\x1bOC", "\x1b[1;5C" })
        {
            var tracker = new UserInputTracker(windows: true);
            tracker.Process(Encoding.ASCII.GetBytes(sequence), false);
            Assert.True(tracker.Pending);
        }

        foreach (var sequence in new[] { "\x1b[C", "\x1bOC", "\x1b[1;5C" })
        {
            var tracker = new UserInputTracker(windows: false);
            tracker.Process(Encoding.ASCII.GetBytes(sequence), false);
            Assert.False(tracker.Pending);
        }

        foreach (var sequence in new[] { "\x1b[C", "\x1bOC", "\x1b[1;5C" })
        {
            var quoted = new UserInputTracker(windows: false);
            quoted.Process("\x16"u8, false);
            quoted.Process(Encoding.ASCII.GetBytes(sequence), false);
            Assert.True(quoted.Pending);
            quoted.Process("\x03"u8, false);
            Assert.False(quoted.Pending);
        }

        var left = new UserInputTracker();
        left.Process("\x1b[D"u8, false);
        Assert.False(left.Pending);

        var home = new UserInputTracker();
        home.Process("\x1b[H"u8, false);
        Assert.False(home.Pending);

        var end = new UserInputTracker();
        end.Process("\x1b[F"u8, false);
        Assert.False(end.Pending);
    }

    [Fact]
    public void ControlHistoryAndKittyModifiedKeysUpdatePendingState()
    {
        var tracker = new UserInputTracker();
        foreach (var control in new byte[] { 16, 14, 18, 25 })
        {
            tracker.Clear();
            tracker.Process(new[] { control }, false);
            Assert.True(tracker.Pending);
        }

        tracker.Process("\x1b[27;5;99~"u8, false);
        Assert.False(tracker.Pending);
        tracker.Process("typed"u8, false);
        tracker.Process("\x1b[99;5u"u8, false);
        Assert.False(tracker.Pending);
        tracker.Process("typed"u8, false);
        tracker.Process("\x1b[117;5u"u8, false);
        Assert.True(tracker.Pending);
        foreach (var modifier in new[] { 69, 133 })
        {
            tracker.Process("typed"u8, false);
            tracker.Process(Encoding.ASCII.GetBytes($"\x1b[99;{modifier}u"), false);
            Assert.False(tracker.Pending);
            tracker.Process("typed"u8, false);
            tracker.Process(Encoding.ASCII.GetBytes($"\x1b[27;{modifier};99~"), false);
            Assert.False(tracker.Pending);
        }
        tracker.Process("typed"u8, false);
        Assert.True(tracker.Process("\x1b[27;1;13~"u8, false));
        Assert.True(tracker.Process("\x1b[13u"u8, false));
    }

    [Fact]
    public void EveryCtrlOEncodingSubmitsButKeepsUserInputPending()
    {
        static void AssertCtrlO(ReadOnlySpan<byte> bytes)
        {
            var tracker = new UserInputTracker();
            tracker.Process("typed"u8, false);

            Assert.True(tracker.Process(bytes, false));
            Assert.True(tracker.Pending);
        }

        AssertCtrlO([(byte)15]);
        AssertCtrlO("\x1b[0;0;15;1;0;0_"u8);
        AssertCtrlO("\x1b[27;5;111~"u8);
        AssertCtrlO("\x1b[27;69;111~"u8);
        AssertCtrlO("\x1b[111;5u"u8);
        AssertCtrlO("\x1b[111;133u"u8);
        AssertCtrlO("\x1b[15;1u"u8);
    }

    [Fact]
    public void ControlUNeverSetsOrClearsPendingAcrossEncodings()
    {
        byte[][] encodings =
        [
            [(byte)21],
            Encoding.ASCII.GetBytes("\x1b[17;45;21;1;0;0_"),
            Encoding.ASCII.GetBytes("\x1b[27;5;21~"),
            Encoding.ASCII.GetBytes("\x1b[27;5;117~"),
            Encoding.ASCII.GetBytes("\x1b[21;5u"),
            Encoding.ASCII.GetBytes("\x1b[117;5u"),
            Encoding.ASCII.GetBytes("\x1b[21;1u")
        ];

        foreach (var bytes in encodings)
        {
            var tracker = new UserInputTracker();
            tracker.Process(bytes, false);
            Assert.False(tracker.Pending);
            tracker.Process("typed"u8, false);
            tracker.Process(bytes, false);
            Assert.True(tracker.Pending);
        }
    }

    [Fact]
    public void ModifiedWin32EnterDoesNotSubmitAndLeavesPendingInput()
    {
        foreach (var controlState in new[] { 0x10, 0x2, 0x8 })
        foreach (var character in new[] { 10, 13 })
        {
            var tracker = new UserInputTracker();
            tracker.Process("typed"u8, false);
            Assert.False(tracker.Process(Encoding.ASCII.GetBytes(
                $"\x1b[13;28;{character};1;{controlState};0_"), false));
            Assert.True(tracker.Pending);
        }
    }

    [Fact]
    public void OnlyUnmodifiedEnterClearsPendingInputAcrossKeyProtocols()
    {
        foreach (var character in new[] { 10, 13 })
        {
            var tracker = new UserInputTracker();
            tracker.Process("typed"u8, false);
            Assert.True(tracker.Process(new[] { (byte)character }, false));
            Assert.False(tracker.Pending);
        }

        foreach (var modifier in new[] { 2, 3, 5 })
        foreach (var sequence in new[]
                 {
                     $"\x1b[27;{modifier};13~",
                     $"\x1b[13;{modifier}u"
                 })
        {
            var tracker = new UserInputTracker();
            tracker.Process("typed"u8, false);
            Assert.False(tracker.Process(Encoding.ASCII.GetBytes(sequence), false));
            Assert.True(tracker.Pending);
        }
    }

    [Fact]
    public void Win32DecodedCharactersUseTheSameCsiReplyParser()
    {
        static byte[] Key(int unicode) => Encoding.ASCII.GetBytes($"\x1b[0;0;{unicode};1;0;0_");
        var tracker = new UserInputTracker();
        foreach (var character in "\x1b[12;4R")
            tracker.Process(Key(character), false);

        Assert.False(tracker.Pending);
    }

    [Fact]
    public void ShiftFlagsDoNotBypassWin32ReplyOrPasteParsing()
    {
        static byte[] Key(int character, int controlState) =>
            Encoding.ASCII.GetBytes($"\x1b[0;0;{character};1;{controlState};0_");

        var reply = new UserInputTracker();
        foreach (var character in "\x1b[13;28R")
            reply.Process(Key(character, character == '\x1b' ? 0 : 0x10), false);
        Assert.False(reply.Pending);

        var paste = new UserInputTracker();
        foreach (var character in "\x1b[200~")
            paste.Process(Key(character, 0), false);
        foreach (var character in "\x1b[201~")
            paste.Process(Key(character, 0x10), false);
        Assert.False(paste.Pending);
        paste.Process(Key('x', 0), false);
        Assert.True(paste.Pending);
    }

    [Fact]
    public void BackspaceDoesNotCreatePendingInputInAnyKeyProtocol()
    {
        foreach (var backspace in new[] { 8, 127 })
        {
            static byte[] Win32(int code) => Encoding.ASCII.GetBytes($"\x1b[0;0;{code};1;0;0_");
            static byte[] Modified(int code) => Encoding.ASCII.GetBytes($"\x1b[{code};1u");

            var tracker = new UserInputTracker();
            tracker.Process(new[] { (byte)backspace }, false);
            Assert.False(tracker.Pending);
            tracker.Process("typed"u8, false);
            tracker.Process(new[] { (byte)backspace }, false);
            Assert.True(tracker.Pending);

            tracker = new UserInputTracker();
            tracker.Process(Modified(backspace), false);
            Assert.False(tracker.Pending);
            tracker.Process("typed"u8, false);
            tracker.Process(Modified(backspace), false);
            Assert.True(tracker.Pending);

            tracker = new UserInputTracker();
            tracker.Process(Win32(backspace), false);
            Assert.False(tracker.Pending);
            tracker.Process("typed"u8, false);
            tracker.Process(Win32(backspace), false);
            Assert.True(tracker.Pending);
        }
    }

    [Fact]
    public void CarriedEscapeDoesNotSwallowTheNextOrdinaryCharacter()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1b"u8, false);
        tracker.Process("x"u8, false);
        Assert.True(tracker.Pending);

        tracker.Clear();
        tracker.Process("\x1b"u8, false);
        Assert.True(tracker.Process("\r"u8, false));
    }

    [Fact]
    public void BareAltPAndAltRightBracketSetPending()
    {
        foreach (var bytes in new[] { "\x1bP"u8.ToArray(), "\x1b]"u8.ToArray() })
        {
            var tracker = new UserInputTracker();
            tracker.Process(bytes, false);
            Assert.True(tracker.Pending);
        }
    }

    [Fact]
    public void SplitEscapeThenHarmlessAltLetterIsTrackedAsOrdinaryInput()
    {
        var tracker = new UserInputTracker();
        tracker.Process("\x1b"u8, false);

        tracker.Process("f"u8, false);

        Assert.True(tracker.Pending);
    }

    [Fact]
    public void InputToHookedRunningProgramIsNotCounted()
    {
        var tracker = new UserInputTracker();
        tracker.Process("program input\r"u8, true);
        Assert.False(tracker.Pending);
        Assert.False(tracker.Process("\x1b[13;28;13;1;0;0_"u8, true));
        Assert.False(tracker.Pending);
    }
}
