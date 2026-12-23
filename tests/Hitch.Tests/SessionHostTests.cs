using System.Collections.Concurrent;
using System.Text;
using Hitch.Protocol;
using Hitch.Sessions;
using Hitch.Terminals;
using Xunit;

namespace Hitch.Tests;

public sealed class SessionHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hh-" + Guid.NewGuid().ToString("N")[..8]); // short: macOS limits socket paths to 103 bytes
    private readonly FakeTerminal _terminal = new();
    private static readonly string Shell = OperatingSystem.IsWindows() ? "cmd.exe" : "sh";

    public void Dispose()
    {
        _terminal.Stop();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private SessionStore Store => new(_root);

    private Task<int> StartHost(Func<ShellLaunch, IManagedTerminal>? start = null) =>
        Task.Run(() => new SessionHost(Store, start ?? (launch => { _terminal.Launch = launch; return _terminal; }), "/opt/hitch").Run(Shell));

    private async Task<SessionRecord> WaitListeningAsync()
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (_terminal.Attached && Store.ListLive().FirstOrDefault() is { } record) return record;
            await Task.Delay(10);
        }
        throw new TimeoutException("The session never became reachable.");
    }

    [Fact]
    public async Task ServesAgentsOnlyOnceListeningAndForwardsBytesBothWays()
    {
        var host = StartHost();
        var record = await WaitListeningAsync();
        Assert.True(_terminal.Attached);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Equal(self.StartTime.ToUniversalTime(), record.StartedAt.UtcDateTime); // not the current time: a slow start would look dead
        Assert.Equal("1", _terminal.Launch!.Environment["HITCH_SESSION"]);
        Assert.Equal(record.PipeName, _terminal.Launch.Environment["HITCH_PIPE"]);

        _terminal.Print("hello from the shell\r\n");
        _terminal.Keyboard.Add("ls\r"u8.ToArray());
        Assert.Equal("ls\r", await _terminal.NextInput());

        var capture = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("capture", Tail: 5));
        Assert.Contains("hello from the shell", capture.Output, StringComparison.Ordinal);
        Assert.Equal("hello from the shell\r\n", _terminal.Displayed());

        var sent = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("send-keys", ["x", "Enter"], Force: true));
        Assert.True(sent.Ok);
        Assert.Equal("x\r", await _terminal.NextInput());

        var stop = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("stop"));
        Assert.True(stop.Ok);
        Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(_terminal.Disposed);
        Assert.False(Directory.Exists(Store.SessionDirectory("1")));
    }

    [Fact]
    public async Task CtrlBackslashStopsWithoutForwardingTheKey()
    {
        var host = StartHost();
        await WaitListeningAsync();
        _terminal.Keyboard.Add([0x1c]);
        Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(_terminal.Input);
        Assert.True(_terminal.StopCalls > 0);
    }

    [Fact]
    public async Task UserHalfTypedLineIsProtectedFromAgentInput()
    {
        var host = StartHost();
        var record = await WaitListeningAsync();
        _terminal.Print("\u001b]7;file://localhost/\u0007");
        for (var attempt = 0; attempt < 100 && (await ControlChannel.SendAsync(record.PipeName, new PipeRequest("status"))).CommandRunning; attempt++)
            await Task.Delay(10);
        _terminal.Keyboard.Add("echo HUMAN "u8.ToArray());
        Assert.Equal("echo HUMAN ", await _terminal.NextInput());

        var refused = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("send-keys", ["echo agent"]));

        Assert.False(refused.Ok);
        Assert.Contains("half-typed line", refused.Message);
        Assert.Empty(_terminal.Input);
        _terminal.Keyboard.Add("\r"u8.ToArray());
        Assert.Equal("\r", await _terminal.NextInput());
        _terminal.Print("\u001b]7;file://localhost/\u0007");
        for (var attempt = 0; attempt < 100 && (await ControlChannel.SendAsync(record.PipeName, new PipeRequest("status"))).CommandRunning; attempt++)
            await Task.Delay(10);
        var sent = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("send-keys", ["echo agent"]));
        Assert.True(sent.Ok);
        Assert.Equal("echo agent", await _terminal.NextInput());
        _terminal.Exit(0);
        Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task EndOfInputStopsTheSession()
    {
        var host = StartHost();
        await WaitListeningAsync();
        _terminal.Keyboard.CompleteAdding();
        Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ShellExitReturnsItsCodeStartsAFreshLineAndSyncsTheLastMarkerDirectory()
    {
        var sync = Path.Combine(_root + "-sync");
        var workDirectory = Directory.CreateTempSubdirectory("hitch-cwd-").FullName;
        Environment.SetEnvironmentVariable("HITCH_CWD_SYNC_FILE", sync);
        try
        {
            var host = StartHost();
            await WaitListeningAsync();
            _terminal.Print($"\u001b]7;file://localhost/{workDirectory.TrimStart('/')}\a$ exit");
            _terminal.Exit(7);
            Assert.Equal(7, await host.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.EndsWith("$ exit\r\n", _terminal.Displayed(), StringComparison.Ordinal);
            Assert.Equal(workDirectory, File.ReadAllText(sync));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HITCH_CWD_SYNC_FILE", null);
            File.Delete(sync);
            Directory.Delete(workDirectory);
        }
    }

    [Fact]
    public async Task FailingToStartTheShellLeavesNoSessionDirectory()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartHost(_ => throw new InvalidOperationException("no pty")));
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task FailingToAttachRestoresAndCleansUp()
    {
        _terminal.FailAttach = true;
        await Assert.ThrowsAsync<IOException>(() => StartHost());
        Assert.True(_terminal.Disposed);
        Assert.Empty(Directory.GetDirectories(_root));
    }

    private sealed class FakeTerminal : IManagedTerminal
    {
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly BlockingCollection<byte[]> _output = new();
        private readonly StringBuilder _displayed = new();
        private readonly BlockingCollection<byte[]> _input = new();
        private int _stopCalls;

        public ShellLaunch? Launch;
        public volatile bool Attached, Disposed, FailAttach;
        public BlockingCollection<byte[]> Keyboard { get; } = new();
        public IEnumerable<byte[]> Input => _input;
        public int StopCalls => _stopCalls;

        public Task<int> Exited => _exited.Task;
        public void Attach() { if (FailAttach) throw new IOException("not a terminal"); Attached = true; }
        public int ReadOutput(Span<byte> buffer) =>
            _output.TryTake(out var chunk, Timeout.Infinite) ? Copy(chunk, buffer) : 0;
        public void WriteDisplay(ReadOnlySpan<byte> bytes) { lock (_displayed) _displayed.Append(Encoding.UTF8.GetString(bytes)); }
        public int ReadKeyboard(Span<byte> buffer)
        {
            if (!Keyboard.TryTake(out var chunk, Timeout.Infinite)) return 0;
            return Copy(chunk, buffer);
        }
        public void WriteInput(ReadOnlySpan<byte> bytes)
        {
            _input.Add(bytes.ToArray());
        }
        public Foreground GetForeground() => default;
        public bool ShouldSkipInputTracking(bool hookedCommandPending) => hookedCommandPending;
        public void Stop() { Interlocked.Increment(ref _stopCalls); Exit(0); }
        public void Dispose() => Disposed = true;

        public void Print(string text) => _output.Add(Encoding.UTF8.GetBytes(text));
        public Task<string> NextInput() => Task.Run(() => Encoding.UTF8.GetString(_input.Take()));
        public string Displayed() { lock (_displayed) return _displayed.ToString(); }
        public void Exit(int code)
        {
            _output.CompleteAdding();
            _exited.TrySetResult(code);
        }

        private static int Copy(byte[] chunk, Span<byte> buffer) { chunk.CopyTo(buffer); return chunk.Length; }
    }
}
