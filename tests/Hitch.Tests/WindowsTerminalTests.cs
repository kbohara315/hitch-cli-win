using System.Text;
using Hitch.Terminals;
using Xunit;

namespace Hitch.Tests;

public sealed class WindowsTerminalPureTests
{
    [Theory]
    [InlineData("a", "a")]
    [InlineData("", "\"\"")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("C:\\dir\\", "C:\\dir\\")]
    [InlineData("a b\\", "\"a b\\\\\"")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    [InlineData("/Q", "/Q")]
    public void QuotesArguments(string argument, string expected) =>
        Assert.Equal(expected, WindowsTerminal.QuoteArgument(argument));

    [Fact]
    public void ArgumentsRoundTripThroughArgvParsing()
    {
        string[] arguments = ["plain", "", "a b", "a\"b", "a\\", "a b\\", "a b\\\\", "\\\"", "\"", "x\\\\\"y z", " ", "\t", "C:\\Program Files\\x\\", "-Command", "Write-Output \"hi there\""];
        var line = WindowsTerminal.BuildCommandLine("C:\\Program Files\\Tool\\tool.exe", arguments);
        var parsed = ParseArgv(line);
        Assert.Equal(["C:\\Program Files\\Tool\\tool.exe", .. arguments], parsed);
    }

    [Fact]
    public void RejectsNulAndQuotedExecutable()
    {
        Assert.Throws<ArgumentException>(() => WindowsTerminal.QuoteArgument("a\0b"));
        Assert.Throws<ArgumentException>(() => WindowsTerminal.BuildCommandLine("a\"b.exe", []));
    }

    [Fact]
    public void EnvironmentBlockOverlaysSortsAndTerminates()
    {
        KeyValuePair<string, string>[] current = [new("Zeta", "1"), new("path", "p"), new("Keep", "k"), new("Drop", "d")];
        var overlay = new Dictionary<string, string?> { ["PATH"] = "new", ["drop"] = null, ["Alpha"] = "a", ["missing"] = null };
        var block = WindowsTerminal.BuildEnvironmentBlock(current, overlay);
        Assert.Equal("Alpha=a\0Keep=k\0PATH=new\0Zeta=1\0\0", block);
    }

    [Fact]
    public void EmptyEnvironmentBlockIsTwoNuls() =>
        Assert.Equal("\0\0", WindowsTerminal.BuildEnvironmentBlock([], new Dictionary<string, string?>()));

    [Fact]
    public void EnvironmentBlockKeepsHiddenDriveEntriesAndRejectsBadNames()
    {
        var block = WindowsTerminal.BuildEnvironmentBlock([new("=C:", "C:\\x"), new("A", "1")], new Dictionary<string, string?>());
        Assert.Equal("=C:=C:\\x\0A=1\0\0", block);
        Assert.Throws<ArgumentException>(() => WindowsTerminal.BuildEnvironmentBlock([], new Dictionary<string, string?> { ["a=b"] = "x" }));
        Assert.Throws<ArgumentException>(() => WindowsTerminal.BuildEnvironmentBlock([], new Dictionary<string, string?> { [""] = "x" }));
    }

    [Fact]
    public void BuildingTheBlockDoesNotMutateTheProcessEnvironment()
    {
        var name = "HITCH_TEST_" + Guid.NewGuid().ToString("N");
        WindowsTerminal.BuildEnvironmentBlock(WindowsTerminal.CurrentEnvironment(), new Dictionary<string, string?> { [name] = "x" });
        Assert.Null(Environment.GetEnvironmentVariable(name));
    }

    [Fact]
    public void VirtualTerminalOutputModeAddsProcessingFlags()
    {
        Assert.Equal(0x0Du, WindowsTerminal.GetVirtualTerminalOutputMode(0));
        Assert.Equal(0x1Fu, WindowsTerminal.GetVirtualTerminalOutputMode(0x12));
        // raw input: drop processed/line/echo, add extended flags + VT input, keep the rest
        Assert.Equal(0x0280u | 0x0040u, WindowsTerminal.GetRawInputMode(0x0007 | 0x0040));
    }

    [Fact]
    public void ConsoleInputEncodingCarriesSplitSurrogates()
    {
        var buffer = new byte[16];
        char[] first = ['a', '\ud83d'];
        var n = WindowsTerminal.EncodeConsoleInput(first, out var carry, buffer);
        Assert.Equal("a", Encoding.UTF8.GetString(buffer, 0, n));
        Assert.Equal('\ud83d', carry);
        char[] second = [carry, '\ude00', 'é'];
        n = WindowsTerminal.EncodeConsoleInput(second, out carry, buffer);
        Assert.Equal('\0', carry);
        Assert.Equal("\U0001F600é", Encoding.UTF8.GetString(buffer, 0, n));
        n = WindowsTerminal.EncodeConsoleInput(['\ud83d'], out carry, buffer);
        Assert.Equal(0, n);
    }

    [Fact]
    public void ImageNamesAreTrimmedAndHelpersRecognised()
    {
        Assert.Equal("PING", WindowsTerminal.TrimImageName("PING.EXE\0junk").ToString());
        Assert.Equal("tool", WindowsTerminal.TrimImageName("tool").ToString());
        Assert.True(WindowsTerminal.IsHelperImage("Conhost"));
        Assert.True(WindowsTerminal.IsHelperImage("OPENCONSOLE"));
        Assert.True(WindowsTerminal.IsHelperImage("hitch"));
        Assert.False(WindowsTerminal.IsHelperImage("ping"));
    }

    [Fact]
    public void FindInvokingShellIsNullOffWindows()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Null(WindowsTerminal.FindInvokingShell());
    }

    /// <summary>Reference CommandLineToArgvW (post-2008 rules) for the arguments after a quoted or plain program name.</summary>
    private static List<string> ParseArgv(string line)
    {
        var result = new List<string>();
        var i = 0;
        // program name: quoted run or up to whitespace; no escapes
        if (line[0] == '"')
        {
            var end = line.IndexOf('"', 1);
            result.Add(line[1..end]);
            i = end + 1;
        }
        else
        {
            var end = line.IndexOf(' ');
            if (end < 0) end = line.Length;
            result.Add(line[..end]);
            i = end;
        }
        while (true)
        {
            while (i < line.Length && line[i] is ' ' or '\t') i++;
            if (i >= line.Length) break;
            var arg = new StringBuilder();
            var inQuotes = false;
            while (i < line.Length && (inQuotes || line[i] is not (' ' or '\t')))
            {
                var slashes = 0;
                while (i < line.Length && line[i] == '\\') { slashes++; i++; }
                if (i < line.Length && line[i] == '"')
                {
                    arg.Append('\\', slashes / 2);
                    if (slashes % 2 == 1) arg.Append('"');
                    else inQuotes = !inQuotes;
                    i++;
                }
                else
                {
                    arg.Append('\\', slashes);
                    if (i < line.Length && (inQuotes || line[i] is not (' ' or '\t'))) { arg.Append(line[i]); i++; }
                }
            }
            result.Add(arg.ToString());
        }
        return result;
    }
}

public sealed class WindowsTerminalIntegrationTests
{
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static string Cmd => Path.Combine(System32, "cmd.exe");

    private static readonly IReadOnlyDictionary<string, string?> NoEnvironment = new Dictionary<string, string?>();

    private sealed class Capture : IDisposable
    {
        private readonly MemoryStream _bytes = new();
        public readonly Task Reader;
        public readonly IManagedTerminal Terminal;

        public Capture(IManagedTerminal terminal)
        {
            Terminal = terminal;
            Reader = Task.Factory.StartNew(() =>
            {
                var buffer = new byte[4096];
                int n;
                while ((n = terminal.ReadOutput(buffer)) > 0)
                    lock (_bytes) _bytes.Write(buffer, 0, n);
            }, TaskCreationOptions.LongRunning);
        }

        public string Text { get { lock (_bytes) return Encoding.UTF8.GetString(_bytes.ToArray()); } }

        public async Task WaitForAsync(string needle, int seconds = 20)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!Text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for '{needle}'. Output: {Text}");
                await Task.Delay(50);
            }
        }

        public void Dispose()
        {
            Terminal.Stop();
            Terminal.Dispose();
        }
    }

    private static Capture Launch(string exe, string[] args, string? cwd = null, IReadOnlyDictionary<string, string?>? env = null) =>
        new(WindowsTerminal.Start(new ShellLaunch(exe, args, cwd ?? Environment.CurrentDirectory, env ?? NoEnvironment)));

    [WindowsFact]
    public async Task RunsCommandAndCapturesOutputThenEnds()
    {
        var ps = Path.Combine(System32, "WindowsPowerShell", "v1.0", "powershell.exe");
        using var session = Launch(ps, ["-NoLogo", "-NoProfile", "-Command", "Write-Output HITCH_CONPTY_OK"]);
        Assert.Equal(0, await session.Terminal.Exited.WaitAsync(TimeSpan.FromSeconds(30)));
        await session.Reader.WaitAsync(TimeSpan.FromSeconds(20)); // ReadOutput returned 0
        Assert.Contains("HITCH_CONPTY_OK", session.Text, StringComparison.OrdinalIgnoreCase);
    }

    [WindowsFact]
    public async Task ForwardsTypedInputToInteractiveCmdAndReportsExitCode()
    {
        using var session = Launch(Cmd, ["/Q"]);
        session.Terminal.Attach();
        await Task.Delay(300);
        session.Terminal.WriteInput(Encoding.UTF8.GetBytes("echo HITCH_INTERACTIVE_OK\r\n"));
        await session.WaitForAsync("HITCH_INTERACTIVE_OK");
        session.Terminal.WriteInput("exit 7\r\n"u8);
        Assert.Equal(7, await session.Terminal.Exited.WaitAsync(TimeSpan.FromSeconds(30)));
        await session.Reader.WaitAsync(TimeSpan.FromSeconds(20));
        session.Terminal.WriteInput("ignored\r\n"u8); // ignored after exit
    }

    [WindowsFact]
    public async Task AppliesEnvironmentOverlayAndWorkingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "h" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var env = new Dictionary<string, string?> { ["hitch_t"] = "overlay_ok", ["USERNAME"] = null };
            using var session = Launch(Cmd, ["/Q", "/C", "echo", "V=%HITCH_T%", "U=[%USERNAME%]", "&", "cd"], dir, env);
            Assert.Equal(0, await session.Terminal.Exited.WaitAsync(TimeSpan.FromSeconds(30)));
            await session.Reader.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("V=overlay_ok", session.Text);
            Assert.Contains("U=[%USERNAME%]", session.Text);
            Assert.Contains(Path.GetFileName(dir), session.Text);
            Assert.Null(Environment.GetEnvironmentVariable("hitch_t"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [WindowsFact]
    public async Task ReportsForegroundCommandAndStopsQuickly()
    {
        using var session = Launch(Cmd, ["/Q"]);
        await Task.Delay(300);
        session.Terminal.WriteInput("ping -n 30 127.0.0.1\r\n"u8);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        Foreground foreground;
        do
        {
            await Task.Delay(100);
            foreground = session.Terminal.GetForeground();
        } while (!string.Equals(foreground.Command, "ping", StringComparison.OrdinalIgnoreCase) && DateTime.UtcNow < deadline);
        Assert.Equal("ping", foreground.Command, ignoreCase: true);
        Assert.False(foreground.Authoritative);
        Assert.Null(foreground.WorkingDirectory);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        session.Terminal.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"Stop took {watch.Elapsed}");
        Assert.True(session.Terminal.Exited.IsCompleted);
        session.Terminal.Stop(); // idempotent
        await session.Reader.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(session.Terminal.GetForeground().Command);
    }

    [WindowsFact]
    public async Task DisposeIsSafeWhileReaderIsBlocked()
    {
        var session = Launch(Cmd, ["/Q"]);
        await Task.Delay(300);
        session.Dispose(); // shell still running and a reader thread blocked in ReadOutput
        await session.Reader.WaitAsync(TimeSpan.FromSeconds(20));
        session.Terminal.Dispose();
    }

    [WindowsFact]
    public void FindInvokingShellDoesNotThrow() => _ = WindowsTerminal.FindInvokingShell();
}
