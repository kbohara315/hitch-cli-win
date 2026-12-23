using System.Diagnostics;
using System.Text;
using Hitch.Terminals;
using Xunit;

namespace Hitch.Tests;

/// <summary>Runs the built hitch under a real pty (hosted by UnixTerminal itself) and drives it with CLI processes, as an agent would.</summary>
public sealed class EndToEndTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("hitch-e2e-").FullName;
    private readonly StringBuilder _screen = new();
    private IManagedTerminal? _outer;

    public void Dispose()
    {
        _outer?.Dispose();
        Directory.Delete(_temp, recursive: true);
    }

    // The test project's own copy of the apphost has no runtime beside it; use the build output of src/Hitch.
    private static string Hitch
    {
        get
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            var root = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName; // tests/Hitch.Tests/bin/<configuration>/<tfm>
            var path = Environment.GetEnvironmentVariable("HITCH_TEST_EXE")
                ?? Directory.EnumerateFiles(Path.Combine(root, "src", "Hitch", "bin", output.Parent.Name), "hitch", SearchOption.AllDirectories).FirstOrDefault();
            Assert.True(File.Exists(path), "Build src/Hitch first or set HITCH_TEST_EXE to the hitch executable.");
            return path;
        }
    }

    private Dictionary<string, string?> Environment_() => new()
    {
        ["HOME"] = Path.Combine(_temp, "home"),
        ["XDG_RUNTIME_DIR"] = Path.Combine(_temp, "run"),
        ["XDG_STATE_HOME"] = Path.Combine(_temp, "state"),
        ["SHELL"] = "/bin/bash",
        ["TERM"] = "xterm",
        ["HITCH_SESSION"] = null,
        ["HITCH_PIPE"] = null,
        ["HITCH_HOST_PID"] = null,
        ["HITCH_EXE"] = null,
        ["HITCH_SHELL"] = null,
        ["HITCH_CWD_SYNC_FILE"] = null,
    };

    private string Screen { get { lock (_screen) return _screen.ToString(); } }

    private async Task WaitForAsync(Func<bool> condition, string what)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(20), $"timeout waiting for {what}; screen: {Screen}");
            await Task.Delay(20);
        }
    }

    private async Task<(int Code, string Output)> CliAsync(params string[] args)
    {
        var start = new ProcessStartInfo(Hitch) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in Environment_())
            if (value is null) start.Environment.Remove(name); else start.Environment[name] = value;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        return (process.ExitCode, await output + await error);
    }

    [Fact]
    public async Task SharedBashSessionIsDrivenLikeAnAgentWouldAndLeavesNothingBehind()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_temp, "home"));
        var before = Path.Combine(_temp, "stty-before");
        var after = Path.Combine(_temp, "stty-after");
        var env = Environment_();
        env["HITCH_UNDER_TEST"] = Hitch;
        _outer = ManagedTerminal.Start(new ShellLaunch("/bin/sh",
            ["-c", $"stty -g > '{before}'; \"$HITCH_UNDER_TEST\"; echo \"rc=$?\"; stty -g > '{after}'"], _temp, env));
        var reader = new Thread(() =>
        {
            var buffer = new byte[8192];
            int read;
            while ((read = _outer.ReadOutput(buffer)) > 0)
                lock (_screen) _screen.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }) { IsBackground = true };
        reader.Start();

        await WaitForAsync(() => Screen.Contains("#1", StringComparison.Ordinal), "the bash prompt");
        var sessionDirectory = Path.Combine(_temp, "run", "hitch", "sessions", "1");
        Assert.True(Directory.Exists(sessionDirectory));

        // At the prompt, send-keys needs no --force.
        var sent = await CliAsync("send-keys", "-t", "1", "echo MARK$((20+22))", "Enter");
        Assert.True(sent.Code == 0, sent.Output);
        await WaitForAsync(() => Screen.Contains("MARK42", StringComparison.Ordinal), "the command's output");

        var multiline = await CliAsync("run", "-t", "1", "true\nfor i in 1; do read -t 3; done; false");
        Assert.Equal(2, multiline.Code);
        Assert.Contains("join commands with ';' or '&&'", multiline.Output, StringComparison.Ordinal);

        var multilineKeys = await CliAsync("send-keys", "-t", "1", "--wait", "1", "echo first\nfalse");
        Assert.Equal(2, multilineKeys.Code);
        Assert.Contains("send one line at a time", multilineKeys.Output, StringComparison.Ordinal);

        var run = await CliAsync("run", "-t", "1", "--tail", "20", "--", "printf", "'%s\\n'", "Enter");
        Assert.Equal(0, run.Code);
        Assert.Contains("Enter", run.Output, StringComparison.Ordinal);
        Assert.Contains("[hitch] finished", run.Output, StringComparison.Ordinal);
        Assert.Contains("· session 1 · ", run.Output, StringComparison.Ordinal);

        var changedDirectory = await CliAsync("run", "-t", "1", "--", "cd", "/usr"); // not a symlink on macOS, unlike /tmp
        Assert.Equal(0, changedDirectory.Code);
        Assert.Contains("· session 1 · /usr", changedDirectory.Output, StringComparison.Ordinal);

        // While a command runs, plain input is refused; Ctrl+C is not.
        Assert.Equal(0, (await CliAsync("send-keys", "-t", "1", "sleep 30", "Enter")).Code);
        await WaitUntilStatusAsync("True");
        var refused = await CliAsync("send-keys", "-t", "1", "echo refused", "Enter");
        Assert.NotEqual(0, refused.Code);
        Assert.Contains("--force", refused.Output, StringComparison.Ordinal);
        Assert.Equal(0, (await CliAsync("send-keys", "-t", "1", "C-c")).Code);
        await WaitUntilStatusAsync("False");

        var context = await CliAsync("context", "1");
        Assert.Equal(0, context.Code);
        Assert.Contains("MARK42", context.Output, StringComparison.Ordinal);
        var capture = await CliAsync("capture", "-t", "1");
        Assert.Contains("MARK42", capture.Output, StringComparison.Ordinal);

        // Transcripts live in memory only.
        foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories).Where(file => Path.GetFileName(file) != "control.sock"))
            Assert.DoesNotContain("MARK42", File.ReadAllText(file), StringComparison.Ordinal);

        Assert.Equal(0, (await CliAsync("kill", "1")).Code);
        await _outer.Exited.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(reader.Join(5000), "the screen did not end");
        Assert.Contains("rc=0", Screen, StringComparison.Ordinal);
        Assert.Equal(File.ReadAllText(before), File.ReadAllText(after)); // terminal modes restored
        Assert.False(Directory.Exists(sessionDirectory));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_temp, "run", "hitch", "sessions")));
    }

    private async Task WaitUntilStatusAsync(string commandRunning)
    {
        var last = "";
        await WaitForAsync(() =>
        {
            last = CliAsync("status", "1").GetAwaiter().GetResult().Output;
            return last.Contains("command running: " + commandRunning, StringComparison.OrdinalIgnoreCase);
        }, $"command running: {commandRunning}; last status: {last}");
    }
}
