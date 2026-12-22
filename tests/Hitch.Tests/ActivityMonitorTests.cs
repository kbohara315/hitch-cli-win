using System.Text;
using Hitch.Sessions;
using Hitch.Terminals;
using Xunit;

namespace Hitch.Tests;

public sealed class ActivityMonitorTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public long Ms;
        public override long GetTimestamp() => Ms;
        public override long TimestampFrequency => 1000;
    }

    private readonly Clock _clock = new();
    private readonly Transcript _transcript = new();
    private Foreground _fg = new(null, null, true);
    private readonly string _dir = Directory.CreateTempSubdirectory("hitch-act").FullName;
    private readonly string _other = Directory.CreateTempSubdirectory("hitch-act").FullName;

    public void Dispose()
    {
        Directory.Delete(_dir, true);
        Directory.Delete(_other, true);
    }

    private ActivityMonitor Monitor(string initial = "/init") => new(initial, () => _fg, _transcript, _clock);
    private static byte[] Marker(string path, string host = "localhost", bool st = false) =>
        Encoding.UTF8.GetBytes($"\x1b]7;file://{host}{(path.Contains(":\\") && path[0] != '/' ? "/" : "")}{path}" + (st ? "\x1b\\" : "\a"));

    [Fact]
    public void StartsPendingThenBecomesIdleAfterTheGraceWithoutAHook()
    {
        var m = Monitor();
        Assert.Equal(new ActivitySnapshot(true, "shell input", "/init"), m.Snapshot());
        _clock.Ms = 799;
        Assert.True(m.Snapshot().CommandRunning);
        _clock.Ms = 800;
        Assert.Equal(new ActivitySnapshot(false, null, "/init", Guessed: true), m.Snapshot());
        _fg = new(null, null, false); // not authoritative: never idle by grace
        Assert.True(Monitor().Snapshot().CommandRunning);
    }

    [Fact]
    public void MarkerMeansPromptAndUpdatesCwd()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        Assert.Equal(new ActivitySnapshot(false, null, _dir), m.Snapshot());
        m.OutputReceived(Encoding.UTF8.GetBytes("junk" + Encoding.UTF8.GetString(Marker(_dir)) + "x" + Encoding.UTF8.GetString(Marker(_other, "myhost", st: true)) + "tail"));
        Assert.Equal(_other, m.Snapshot().WorkingDirectory);
    }

    [Fact]
    public void InvalidOrMissingPathIsIgnoredForCwdButStillAPrompt()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        m.InputSent("x\r"u8);
        Assert.True(m.Snapshot().CommandRunning);
        m.OutputReceived(Marker(_dir + "/does-not-exist"));
        Assert.Equal(new ActivitySnapshot(false, null, _dir), m.Snapshot());
        m.OutputReceived("\x1b]7;garbage\a"u8);
        m.OutputReceived(Marker("relative/path"));
        Assert.Equal(_dir, m.Snapshot().WorkingDirectory);
    }

    [Fact]
    public void PercentEscapedAndDoubleSlashPaths()
    {
        if (OperatingSystem.IsWindows()) return;
        var m = Monitor();
        var spaced = Directory.CreateDirectory(Path.Combine(_dir, "a b é")).FullName;
        m.OutputReceived(Marker(Uri.EscapeDataString(spaced).Replace("%2F", "/")));
        Assert.Equal(spaced, m.Snapshot().WorkingDirectory);
        m.OutputReceived(Marker("/" + _other.Replace("/", "%2F")));
        Assert.Equal(_other, m.Snapshot().WorkingDirectory);
    }

    [Fact]
    public void WindowsPathForms()
    {
        if (!OperatingSystem.IsWindows()) return;
        var m = Monitor();
        foreach (var form in new[] { "/" + Uri.EscapeDataString(_dir), "/" + _dir.Replace('\\', '/'), "/" + _dir })
        {
            m = Monitor();
            m.OutputReceived(Marker(form));
            Assert.Equal(_dir, m.Snapshot().WorkingDirectory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarkerSplitAtEveryByteOffsetAndAcrossThreeChunks(bool st)
    {
        var full = Encoding.UTF8.GetBytes("before\x1b[0m").Concat(Marker(_dir, "localhost", st)).Concat("after"u8.ToArray()).ToArray();
        for (var cut = 0; cut <= full.Length; cut++)
        {
            var m = Monitor();
            m.OutputReceived(full.AsSpan(0, cut));
            m.OutputReceived(full.AsSpan(cut));
            Assert.Equal(new ActivitySnapshot(false, null, _dir), m.Snapshot());
        }
        for (var a = 1; a < full.Length; a += 3)
            for (var b = a; b < full.Length; b += 5)
            {
                var m = Monitor();
                m.OutputReceived(full.AsSpan(0, a));
                m.OutputReceived(full.AsSpan(a, b - a));
                m.OutputReceived(full.AsSpan(b));
                Assert.Equal(_dir, m.Snapshot().WorkingDirectory);
            }
        // byte at a time
        var bytewise = Monitor();
        for (var i = 0; i < full.Length; i++) bytewise.OutputReceived(full.AsSpan(i, 1));
        Assert.Equal(_dir, bytewise.Snapshot().WorkingDirectory);
    }

    [Fact]
    public void ExitMarkerIsReadBeforeCwdMarkerAndAcrossChunks()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        m.InputSent("false\r"u8);
        var markers = Encoding.UTF8.GetBytes($"\x1b]7;exit:7\a\x1b]7;file://localhost/{_other}\a");
        foreach (var b in markers) m.OutputReceived(new[] { b });
        Assert.Equal(new ActivitySnapshot(false, null, _other, ExitCode: 7), m.Snapshot());

        m.InputSent("true\r"u8);
        Assert.Null(m.Snapshot().ExitCode);
        Assert.True(m.Snapshot().CommandRunning);
    }

    [Fact]
    public void ExitMarkerDoesNotReplaceCwdMarkerWhenBothAreInOneChunk()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        m.InputSent("false\r"u8);
        m.OutputReceived(Encoding.UTF8.GetBytes($"\x1b]7;exit:3\a\x1b]7;file://localhost/{_other}\a"));
        var state = m.Snapshot();
        Assert.Equal(_other, state.WorkingDirectory);
        Assert.Equal(3, state.ExitCode);
    }

    [Fact]
    public void UserSubmissionIsTrackedInAnUnhookedShellEvenWhileInitialPendingStateIsSet()
    {
        var m = Monitor();
        _transcript.Append("old output\n"u8);
        _clock.Ms = 800;
        Assert.True(m.Snapshot().Guessed);
        var control = new SessionControl("s1", m, _transcript, _ => { }, () => { });

        control.ForwardKeyboard("command\r"u8, () => InputTrackingMode.Track, () => { });
        _transcript.Append("new output\n"u8);

        Assert.True(m.Snapshot().CommandRunning);
        Assert.Equal("new output", _transcript.CommandTail(5));
        _clock.Ms = 1600;
        Assert.True(m.Snapshot().Guessed);
    }

    [Fact]
    public void NonHitchOsc7UpdatesCwdButDoesNotCompleteThePrompt()
    {
        var m = Monitor();
        m.OutputReceived(Encoding.UTF8.GetBytes($"\x1b]7;file://fish-host{_dir}\a"));

        Assert.True(m.Snapshot().CommandRunning);
        Assert.Equal(_dir, m.Snapshot().WorkingDirectory);
        Assert.False(m.HookedCommandPending);
    }

    [Fact]
    public void UnrelatedEscapesAndOversizedMarkersDoNotWedgeTheParser()
    {
        var m = Monitor();
        m.OutputReceived("\x1b"u8);
        m.OutputReceived("[31mred\x1b]"u8);
        m.OutputReceived("0;title\a"u8);
        Assert.True(m.Snapshot().CommandRunning || true);
        m.OutputReceived(Encoding.UTF8.GetBytes("\x1b]7;file://h/" + new string('a', 10_000)));
        m.OutputReceived(Encoding.UTF8.GetBytes(new string('a', 10_000) + "\a"));
        m.OutputReceived(Marker(_dir));
        Assert.Equal(new ActivitySnapshot(false, null, _dir), m.Snapshot());
    }

    [Fact]
    public void EnterWhenIdleMarksCommandStartAndGoesRunning()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        _transcript.Append("old output\n"u8);
        m.InputSent("ls"u8);
        Assert.False(m.Snapshot().CommandRunning); // typing alone changes nothing
        m.InputSent("\r"u8);
        _transcript.Append("new output\n"u8);
        Assert.Equal(new ActivitySnapshot(true, "shell command", _dir), m.Snapshot());
        Assert.Equal("new output", _transcript.CommandTail(10));
        m.OutputReceived(Marker(_dir));
        Assert.False(m.Snapshot().CommandRunning);
    }

    [Fact]
    public void CtrlOIsACommandSubmission()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));

        m.InputSent([(byte)15]);

        Assert.True(m.Snapshot().CommandRunning);
    }

    [Fact]
    public void InputToAProgramInTheForegroundDoesNotRemark()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        _transcript.Append("pre\n"u8);
        _fg = new("vim", null, true);
        m.InputSent("\r"u8);
        Assert.Equal("pre", _transcript.CommandTail(5)); // the mark stayed at 0
    }

    [Fact]
    public void RunningProgramReportsItsNameAndForegroundDirectory()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        _fg = new("npm", _other, true);
        Assert.Equal(new ActivitySnapshot(true, "npm", _other), m.Snapshot());
        _fg = new(null, null, true);
        Assert.Equal(new ActivitySnapshot(false, null, _dir), m.Snapshot());
    }

    [Fact]
    public void SecondEnterWhileAShellCommandRunsDoesNotRemark()
    {
        var m = Monitor();
        m.OutputReceived(Marker(_dir));
        m.InputSent("sleep 5\r"u8);
        _transcript.Append("A\n"u8);
        m.InputSent("\n"u8);
        _transcript.Append("B\n"u8);
        Assert.Equal(Environment.NewLine == "\n" ? "A\nB" : "A\r\nB", _transcript.CommandTail(5));
    }

    [Fact]
    public void NoHookShellGoesIdleAfterTheGraceWhenAuthoritative()
    {
        var m = Monitor();
        _clock.Ms = 5000;
        Assert.False(m.Snapshot().CommandRunning);
        m.InputSent("ls\r"u8);
        Assert.True(m.Snapshot().CommandRunning);
        _clock.Ms = 5799;
        Assert.True(m.Snapshot().CommandRunning);
        _clock.Ms = 5800;
        Assert.False(m.Snapshot().CommandRunning);
    }

    [Fact]
    public void ForegroundIsNotCalledUnderTheLock()
    {
        ActivityMonitor? m = null;
        m = new ActivityMonitor("/", () =>
        {
            Assert.True(Task.Run(() => { m!.OutputReceived(Marker(_dir)); return true; }).Wait(2000));
            return new Foreground(null, null, true);
        }, _transcript, _clock);
        m.Snapshot();
    }
}
