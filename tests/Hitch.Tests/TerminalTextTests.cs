using System.Diagnostics;
using System.Text;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class TerminalTextTests
{
    private static string[] L(string text) => TerminalText.Lines(Encoding.UTF8.GetBytes(text));
    private static string Join(params string[] lines) => string.Join(Environment.NewLine, lines);

    [Fact]
    public void NpmProgressBarKeepsOnlyTheFinalState() =>
        Assert.Equal(["added 5 packages"], L("(##        ) fetch: 20%\r\x1b[K(#####     ) fetch: 50%\r\x1b[K\x1b[2K\radded 5 packages\n"));

    [Fact]
    public void CargoOutputWithColourAndProgress() =>
        Assert.Equal(["   Compiling foo v0.1.0", "    Finished dev"],
            L("\x1b[1m\x1b[32m   Compiling\x1b[0m foo v0.1.0\r\n\x1b[1m\x1b[36m    Building\x1b[0m [=>   ] 1/5\r\x1b[K\x1b[1m\x1b[32m    Finished\x1b[0m dev\r\n".Replace("[=>   ] 1/5", "[=>   ] 1/5")));

    [Fact]
    public void GitProgressOverwritesInPlace() =>
        Assert.Equal(["Receiving objects: 100% (2/2), done."], L("Receiving objects:  50% (1/2)\rReceiving objects: 100% (2/2), done.\n"));

    [Fact]
    public void ReadlineRedraw() => Assert.Equal(["$ ls -la"], L("$ ls\r\x1b[K$ ls -la"));

    [Fact]
    public void FishStartupDcsIsDropped() => Assert.Equal(["prompt>"], L("\x1bP+q696e646e\x1b\\prompt> "));

    [Fact]
    public void VimSessionViaAlternateScreenIsOmitted() =>
        Assert.Equal(["before", "after"], L("before\n\x1b[?1049h\x1b[H\x1b[2Jtext in vim\n~\n\x1b[?1049lafter\n"));

    [Theory]
    [InlineData("?1047")]
    [InlineData("?47")]
    public void OtherAlternateScreenModes(string mode) =>
        Assert.Equal(["a", "b"], L($"a\n\x1b[{mode}hhidden\x1b[{mode}lb"));

    [Fact]
    public void LeaveWithoutEnterDiscardsEverythingBefore() =>
        Assert.Equal(["after"], L("junk\nmore\x1b[?1049lafter"));

    [Fact]
    public void EnterWithoutLeaveOmitsTheRest() => Assert.Equal(["a"], L("a\n\x1b[?1049hvim stuff\x1b[31mred"));

    [Fact]
    public void OscDcsApcPmSosAndCharsetsAreSkipped()
    {
        Assert.Equal(["hello link"], L("\x1b]0;title\x07hello \x1b]8;;http://x\x1b\\link"));
        Assert.Equal(["ab"], L("a\x1b_Gdata\x1b\\\x1b^pm\x1b\\\x1bXsos\x1b\\b"));
        Assert.Equal(["hi"], L("\x1b(B\x1b)0\x1b=hi\u001b7"));
        Assert.Equal(["x"], L("x\x1b]0;unterminated title"));
        Assert.Equal(["x"], L("x\x1b[3"));
        Assert.Equal(["x"], L("x\x1b"));
        Assert.Equal(["xz"], L("x\x1b[1;2 qz"));
        Assert.Equal(["ok"], L("\x1b]0;a\x1b[31mok")); // ESC inside a string that is not ST ends it
    }

    [Fact]
    public void CursorMovementAndEditing()
    {
        Assert.Equal(["abcdef"], L("abc\x1b[2D\x1b[2Cdef"));
        Assert.Equal(["ab Xf"], L("abcdef\x1b[3G\x1b[2P\x1b[1@\x1b[4GX"));
        Assert.Equal(["a  d"], L("abcd\x1b[2G\x1b[2X"));
        Assert.Equal(["adef"], L("abcdef\x1b[2G\x1b[2P"));
        Assert.Equal(["a bcd"], L("abcd\x1b[2G\x1b[@"));
        Assert.Equal(["ab"], L("abcdef\x1b[3G\x1b[K"));
        Assert.Equal(["   def"], L("abcdef\x1b[3G\x1b[1K"));
        Assert.Equal(["x"], L("abcdef\x1b[2Kx").Select(s => s.Trim()).ToArray());
        Assert.Equal(["XXa", "bbb"], L("aaa\nbbb\x1b[A\rXX"));
        Assert.Equal(["a", "b"], L("a\nb\x1b[99A\x1b[99B"));
        Assert.Equal(["one", "two"], L("one\ntwo\nthree\x1b[1A\x1b[0J"));
    }

    [Fact]
    public void AbsoluteHomeStartsANewLineOnlyWhenTheCursorIsNotAtColumnZero()
    {
        Assert.Equal(["abc", "def"], L("abc\x1b[2;1Hdef"));
        Assert.Equal(["abc", "x"], L("abc\r\n\x1b[3;1Hx"));
        Assert.Equal(["abcdef"], L("abc\x1b[2;5Hdef"));
    }

    [Fact]
    public void TabsBackspaceCarriageReturnAndControls()
    {
        Assert.Equal(["a       b"], L("a\tb"));
        Assert.Equal(["abX"], L("abc\bX"));
        Assert.Equal(["x"], L("\x01\x07x\x7f"));
        Assert.Equal(["a", "b"], L("a   \n   \nb  "));
        Assert.Equal(["xyc"], L("abc\rxy"));
    }

    [Fact]
    public void Utf8IsDecodedProperly()
    {
        Assert.Equal(["é漢😀"], L("é漢😀"));
        Assert.Equal(["a\uFFFDb"], TerminalText.Lines([(byte)'a', 0xFF, (byte)'b']));
        Assert.Equal(["a\uFFFD"], TerminalText.Lines([(byte)'a', 0xC3]));
        Assert.Equal(["\uFFFD"], TerminalText.Lines([0xE6, 0xBC]));
        var overwritten = L("😀\rx"); // half of a surrogate pair is overwritten: must stay valid UTF-16
        Assert.Single(overwritten);
        Assert.DoesNotContain(overwritten[0], c => char.IsLowSurrogate(c) && !char.IsHighSurrogate(overwritten[0][Math.Max(0, overwritten[0].IndexOf(c) - 1)]));
    }

    [Fact]
    public void AbsurdParametersAreClamped()
    {
        var text = L("a\x1b[999999999Cb\x1b[99999999999999999999Cc\x1b[2147483647@d\x1b[2147483647Ge");
        Assert.Single(text);
        Assert.True(text[0].Length < 20_000, text[0].Length.ToString());
        Assert.StartsWith("a", text[0]);
    }

    [Fact]
    public void TailReturnsOnlyTheLastLinesAndCountsThem()
    {
        var bytes = Encoding.UTF8.GetBytes("a\nb\n\nc\nd\n");
        Assert.Equal(Join("c", "d"), TerminalText.Tail(bytes, 2, out var n));
        Assert.Equal(2, n);
        Assert.Equal(Join("a", "b", "c", "d"), TerminalText.Tail(bytes, 10, out n));
        Assert.Equal(4, n);
        Assert.Equal("", TerminalText.Tail([], 3, out n));
        Assert.Equal(0, n);
    }

    [Fact]
    public void PathologicalInputStaysLinear()
    {
        var sw = Stopwatch.StartNew();
        var line = new byte[1 << 20];
        Array.Fill(line, (byte)'x');
        Assert.Single(TerminalText.Lines(line));

        var mixed = new StringBuilder();
        for (var i = 0; i < 200_000; i++) mixed.Append("a\x1b[Kb\x1b[2C\r");
        L(mixed.ToString());
        L(string.Concat(Enumerable.Repeat("\x1b]0;", 100_000)));
        L(string.Concat(Enumerable.Repeat("\x1b[1;", 100_000)));
        L("x" + new string('y', 1 << 20) + "\x1b[1G" + new string('z', 1000));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), sw.Elapsed.ToString());
    }
}
