using System.Diagnostics;
using System.Text;
using Hitch.Terminals;
using Xunit;

namespace Hitch.Tests;

public sealed class UnixTerminalTests
{
    private static readonly IReadOnlyDictionary<string, string?> NoEnv = new Dictionary<string, string?>();

    private sealed class Session : IDisposable
    {
        public readonly IManagedTerminal Terminal;
        private readonly StringBuilder _text = new();
        public readonly Thread Reader;

        public Session(string exe, string[] args, string? cwd = null, IReadOnlyDictionary<string, string?>? env = null)
        {
            Terminal = ManagedTerminal.Start(new ShellLaunch(exe, args, cwd ?? Path.GetTempPath(), env ?? NoEnv));
            Reader = new Thread(() =>
            {
                var buf = new byte[8192];
                int n;
                while ((n = Terminal.ReadOutput(buf)) > 0) lock (_text) _text.Append(Encoding.UTF8.GetString(buf, 0, n));
            }) { IsBackground = true };
            Reader.Start();
        }

        public static Session Sh(string script, string? cwd = null, IReadOnlyDictionary<string, string?>? env = null) =>
            new("/bin/sh", ["-c", script], cwd, env);

        public string Text { get { lock (_text) return _text.ToString(); } }

        public void WaitFor(string needle, int ms = 10000)
        {
            var sw = Stopwatch.StartNew();
            while (!Text.Contains(needle, StringComparison.Ordinal))
            {
                Assert.True(sw.ElapsedMilliseconds < ms, $"timeout waiting for '{needle}', got: {Text}");
                Thread.Sleep(10);
            }
        }

        public int Exit(int ms = 10000)
        {
            Assert.True(Terminal.Exited.Wait(ms), "shell did not exit");
            Assert.True(Reader.Join(ms), "ReadOutput did not end");
            return Terminal.Exited.Result;
        }

        public void Dispose() => Terminal.Dispose();
    }

    private static bool Skip => OperatingSystem.IsWindows();

    [Fact]
    public void EchoesOutputAndReportsExitCode()
    {
        if (Skip) return;
        using var s = Session.Sh("echo hello; exit 7");
        Assert.Equal(7, s.Exit());
        Assert.Contains("hello", s.Text);
    }

    [Fact]
    public void SignalledShellExitsWith128PlusSignal()
    {
        if (Skip) return;
        using var s = Session.Sh("kill -9 $$");
        Assert.Equal(137, s.Exit());
    }

    [Fact]
    public void AppliesWorkingDirectoryAndEnvironmentOverlay()
    {
        if (Skip) return;
        var dir = Directory.CreateTempSubdirectory("hitchcwd").FullName;
        Environment.SetEnvironmentVariable("HITCH_TEST_REMOVED", "x");
        try
        {
            using var s = Session.Sh("pwd; echo \"[$HITCH_TEST_ADDED|${HITCH_TEST_REMOVED-unset}]\"", dir,
                new Dictionary<string, string?> { ["HITCH_TEST_ADDED"] = "yes", ["HITCH_TEST_REMOVED"] = null });
            Assert.Equal(0, s.Exit());
            Assert.Contains(Path.GetFileName(dir), s.Text);
            Assert.Contains("[yes|unset]", s.Text);
            Assert.Equal("x", Environment.GetEnvironmentVariable("HITCH_TEST_REMOVED"));
        }
        finally { Environment.SetEnvironmentVariable("HITCH_TEST_REMOVED", null); Directory.Delete(dir); }
    }

    [Fact]
    public void DeliversASingleRawKey()
    {
        if (Skip) return;
        using var s = Session.Sh("stty raw -echo; echo ready; dd bs=1 count=1 2>/dev/null | od -An -c");
        s.WaitFor("ready");
        s.Terminal.WriteInput("q"u8);
        Assert.Equal(0, s.Exit());
        Assert.Contains("q", s.Text.Replace("ready", ""));
    }

    [Fact]
    public void CtrlCInterruptsTheForegroundProcess()
    {
        if (Skip) return;
        // Not a sh script: dash itself can lose a SIGINT that lands while it forks its child.
        using var s = new Session("/bin/cat", []);
        s.Terminal.WriteInput("ready\n"u8);
        s.WaitFor("ready\r\nready"); // the echo, then cat's own copy
        s.Terminal.WriteInput([0x03]);
        Assert.Equal(130, s.Exit(5000));
    }

    [Fact]
    public void ForegroundShowsPromptThenRunningCommand()
    {
        if (Skip || !File.Exists("/bin/bash")) return;
        var dir = Directory.CreateTempSubdirectory("hitchfg").FullName;
        try
        {
            using var s = new Session("/bin/bash", ["--norc", "--noprofile", "-i"], dir,
                new Dictionary<string, string?> { ["PS1"] = "READY> " });
            s.WaitFor("READY> ");
            var fg = s.Terminal.GetForeground();
            Assert.Null(fg.Command);
            Assert.True(fg.Authoritative);
            Assert.Contains(Path.GetFileName(dir), fg.WorkingDirectory);

            s.Terminal.WriteInput("sleep 30\n"u8);
            var sw = Stopwatch.StartNew();
            while (s.Terminal.GetForeground().Command != "sleep")
            {
                Assert.True(sw.ElapsedMilliseconds < 5000, "sleep never became foreground");
                Thread.Sleep(20);
            }
            s.Terminal.WriteInput([0x03]);
            sw.Restart();
            while (s.Terminal.GetForeground().Command is not null)
            {
                Assert.True(sw.ElapsedMilliseconds < 5000, "prompt never returned");
                Thread.Sleep(20);
            }
            s.Terminal.WriteInput("exit\n"u8);
            s.Exit();
        }
        finally { Directory.Delete(dir); }
    }

    [Fact]
    public void InputTrackingSkipsOnlyNonCanonicalForegroundPrograms()
    {
        Assert.Equal(OperatingSystem.IsMacOS() ? 24 : 12, UnixTerminal.LocalFlagsOffset);
        if (Skip || !File.Exists("/bin/bash")) return;
        using var s = new Session("/bin/bash", ["--norc", "--noprofile", "-i"],
            env: new Dictionary<string, string?> { ["PS1"] = "READY> " });
        s.WaitFor("READY> ");

        s.Terminal.WriteInput("sleep 30\n"u8);
        WaitForForeground(s.Terminal, "sleep");
        Assert.Equal(InputTrackingMode.Track, s.Terminal.GetInputTrackingMode(true)); // canonical input remains typeahead

        s.Terminal.WriteInput([0x03]);
        WaitForForeground(s.Terminal, null);
        s.Terminal.WriteInput("stty -icanon -echo; sleep 30\n"u8);
        WaitForForeground(s.Terminal, "sleep");
        Assert.Equal(InputTrackingMode.Skip, s.Terminal.GetInputTrackingMode(true)); // raw foreground program input is not shell input
    }

    [Fact]
    public void InstalledFishReportsItsOwnHostnameOsc7()
    {
        if (Skip || !File.Exists("/usr/bin/fish")) return;
        var config = Directory.CreateTempSubdirectory("hitch-fish-config").FullName;
        try
        {
            using var s = new Session("/usr/bin/fish", ["--interactive"],
                env: new Dictionary<string, string?> { ["TERM"] = "xterm-256color", ["XDG_CONFIG_HOME"] = config });
            s.WaitFor("> ");
            s.Terminal.WriteInput("cd /\n"u8);
            var sw = Stopwatch.StartNew();
            while (!s.Text.Contains("\u001b]7;file://", StringComparison.Ordinal))
            {
                Assert.True(sw.ElapsedMilliseconds < 5000, "fish did not emit its OSC 7 cwd marker");
                Thread.Sleep(10);
            }
            Assert.DoesNotContain("\u001b]7;file://localhost/", s.Text);
        }
        finally { Directory.Delete(config, recursive: true); }
    }

    [Fact]
    public void NonCanonicalShellBuiltinStillTracksWhenThePromptHookSaysCommandPending()
    {
        if (Skip || !File.Exists("/bin/bash")) return;
        using var s = new Session("/bin/bash", ["--norc", "--noprofile", "-i"],
            env: new Dictionary<string, string?> { ["PS1"] = "READY> " });
        s.WaitFor("READY> ");
        s.Terminal.WriteInput("stty -icanon -echo; read -n1 answer\n"u8);
        var sw = Stopwatch.StartNew();
        while (s.Terminal.GetInputTrackingMode(true) != InputTrackingMode.TrackUntilPrompt)
        {
            Assert.True(sw.ElapsedMilliseconds < 5000, "shell builtin did not enter non-canonical mode");
            Thread.Sleep(20);
        }

        Assert.Equal(InputTrackingMode.Track, s.Terminal.GetInputTrackingMode(false));
        Assert.Equal(InputTrackingMode.TrackUntilPrompt, s.Terminal.GetInputTrackingMode(true));
        s.Terminal.WriteInput("q"u8);
    }

    private static void WaitForForeground(IManagedTerminal terminal, string? command)
    {
        var sw = Stopwatch.StartNew();
        while (terminal.GetForeground().Command != command)
        {
            Assert.True(sw.ElapsedMilliseconds < 5000, $"foreground command did not become '{command}'");
            Thread.Sleep(20);
        }
    }

    [Fact]
    public void BackgroundJobHoldingThePtyDoesNotDelayEnd()
    {
        if (Skip) return;
        using var s = Session.Sh("sleep 100 & echo started; exit 0");
        var sw = Stopwatch.StartNew();
        Assert.Equal(0, s.Exit(6000));
        Assert.True(sw.ElapsedMilliseconds < 5000);
    }

    [Fact]
    public void BackgroundJobInItsOwnProcessGroupDoesNotBlockEnd()
    {
        if (Skip || !File.Exists("/bin/bash")) return;
        using var s = new Session("/bin/bash", ["-c", "set -m; sleep 40 & echo pid=$!; exit 0"]);
        var sw = Stopwatch.StartNew();
        Assert.Equal(0, s.Exit(6000));
        var m = System.Text.RegularExpressions.Regex.Match(s.Text, @"pid=(\d+)");
        if (m.Success) try { Process.GetProcessById(int.Parse(m.Groups[1].Value)).Kill(); } catch { }
    }

    [Fact]
    public void StopEndsAShellThatIgnoresHupAndTerm()
    {
        if (Skip) return;
        using var s = Session.Sh("trap '' HUP TERM; echo ready; while :; do sleep 1; done");
        s.WaitFor("ready");
        var sw = Stopwatch.StartNew();
        s.Terminal.Stop();
        Assert.True(sw.ElapsedMilliseconds < 4000, $"Stop took {sw.ElapsedMilliseconds} ms");
        Assert.True(s.Terminal.Exited.IsCompleted);
        Assert.Equal(137, s.Terminal.Exited.Result);
        s.Terminal.Stop(); // idempotent
    }

    [Fact]
    public void FullInputQueueDoesNotDeadlockStop()
    {
        if (Skip) return;
        using var s = Session.Sh("trap '' HUP TERM; echo ready; sleep 60");
        s.WaitFor("ready");
        var writer = new Thread(() => { var junk = new byte[64 * 1024]; Array.Fill(junk, (byte)'x'); for (int i = 0; i < 64; i++) s.Terminal.WriteInput(junk); }) { IsBackground = true };
        writer.Start();
        Thread.Sleep(300);
        var sw = Stopwatch.StartNew();
        s.Terminal.Stop();
        Assert.True(sw.ElapsedMilliseconds < 4000, $"Stop took {sw.ElapsedMilliseconds} ms");
        Assert.True(writer.Join(3000), "WriteInput stayed blocked");
        s.Terminal.WriteInput("late"u8); // ignored after exit
    }

    [Fact]
    public void MissingExecutableOrDirectoryThrowsWithoutLeakingFds()
    {
        if (Skip) return;
        int Fds() => OperatingSystem.IsLinux() ? Directory.GetFileSystemEntries("/proc/self/fd").Length : 0;
        int before = Fds();
        Assert.Throws<IOException>(() => ManagedTerminal.Start(new ShellLaunch("/nonexistent/hitch-shell", [], Path.GetTempPath(), NoEnv)));
        Assert.Throws<IOException>(() => ManagedTerminal.Start(new ShellLaunch("/bin/sh", [], "/nonexistent/hitch-dir", NoEnv)));
        Assert.Equal(before, Fds());
    }
}
