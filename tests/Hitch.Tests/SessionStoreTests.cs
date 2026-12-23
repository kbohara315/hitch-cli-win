using System.Diagnostics;
using System.Net.Sockets;
using Hitch.Protocol;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hs-" + Guid.NewGuid().ToString("N")[..8]); // short: macOS limits socket paths to 103 bytes
    private SessionStore Store => new(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static DateTimeOffset OwnStart => new(Process.GetCurrentProcess().StartTime.ToUniversalTime());

    private static Socket? ListenOnUnix(string address)
    {
        if (OperatingSystem.IsWindows()) return null;
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(address));
        socket.Listen(16);
        return socket;
    }

    [Fact]
    public void SavedSessionIsListedAndFoundExactly()
    {
        var store = Store;
        var address = ControlChannel.AddressFor("10", store.SessionDirectory("10"));
        var record = new SessionRecord("10", Environment.ProcessId, "bash", _root, address, OwnStart);
        store.Save(record);
        using var listener = ListenOnUnix(address);
        Assert.Equal([record], store.ListLive());
        Assert.Equal(record, store.Find("10"));
        Assert.Null(store.Find("1"));
        Assert.Contains("\"ProcessId\"", File.ReadAllText(store.RecordPath("10")), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(store.SessionDirectory("10"), "*.tmp"));
    }

    [Fact]
    public void UnfindablePidWithListeningSocketStaysListedAndSurvivesAllocateId()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Store;
        var address = ControlChannel.AddressFor("1", store.SessionDirectory("1"));
        // Recorded path may come from another mount; liveness must probe the session's own directory.
        var record = new SessionRecord("1", int.MaxValue, "bash", _root, "/different-mount/1/control.sock", OwnStart);
        store.Save(record);
        using var listener = ListenOnUnix(address);

        Assert.Equal([record], store.ListLive());
        Assert.Equal(record, store.Find("1"));
        Assert.Equal("2", store.AllocateId()); // the live session keeps its id
        Assert.Equal([record], store.ListLive());
        Assert.Equal(record, store.Find("1"));
    }

    [Fact]
    public void DeadSessionIsNotListedButPrunedOnlyByAllocateId()
    {
        var store = Store;
        var address = ControlChannel.AddressFor("1", store.SessionDirectory("1"));
        store.Save(new SessionRecord("1", int.MaxValue, "bash", _root, address, OwnStart));
        if (!OperatingSystem.IsWindows())
            ListenOnUnix(address)!.Dispose(); // killed host: stale socket file, connect refused

        Assert.Empty(store.ListLive());
        Assert.True(Directory.Exists(store.SessionDirectory("1")));
        Assert.Empty(store.ListLive());
        Assert.True(Directory.Exists(store.SessionDirectory("1")));

        Assert.Equal("1", store.AllocateId()); // prunes the dead session and reuses its id
        Assert.Equal(0, new FileInfo(store.RecordPath("1")).Length); // fresh claim, not the old record
    }

    [Fact]
    public void RunningProcessPidKeepsSessionLiveWhenSocketProbeFails()
    {
        var store = Store;
        foreach (var (id, listenThenClose) in new[] { ("1", false), ("2", true) })
        {
            var address = ControlChannel.AddressFor(id, store.SessionDirectory(id));
            var record = new SessionRecord(id, Environment.ProcessId, "bash", _root, address, OwnStart);
            store.Save(record);
            if (listenThenClose && !OperatingSystem.IsWindows())
                ListenOnUnix(address)!.Dispose(); // stale socket: connect refused
            Assert.Equal(record, store.Find(id));
        }

        Assert.Equal(2, store.ListLive().Count);
        Assert.Equal("3", store.AllocateId()); // neither live session is pruned
        Assert.Equal(2, store.ListLive().Count);
    }

    [Fact]
    public async Task ProbeToleratedByServingHostAndHostStaysLive()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Store;
        var address = ControlChannel.AddressFor("1", store.SessionDirectory("1"));
        var record = new SessionRecord("1", int.MaxValue, "bash", _root, address, OwnStart);
        using var cancellation = new CancellationTokenSource();
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serving = ControlChannel.ServeAsync(address,
            _ => new ControlReply(new PipeResponse(true, SessionId: "1")),
            () => { store.Save(record); listening.TrySetResult(); }, cancellation.Token);
        try
        {
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal([record], store.ListLive()); // connect-then-close probe
            Assert.Equal([record], store.ListLive());
            var response = await ControlChannel.SendAsync(address, new PipeRequest("status")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(response.Ok);
            Assert.Equal([record], store.ListLive());
        }
        finally
        {
            cancellation.Cancel();
            await serving.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void AllocatesLowestFreeIdsAndKeepsClaimedOnesReserved()
    {
        var store = Store;
        Assert.Equal("1", store.AllocateId());
        Assert.Equal("2", store.AllocateId());
        store.Delete("1");
        Assert.Equal("1", store.AllocateId());
    }

    [Fact]
    public async Task ConcurrentAllocatorsGetDistinctIds()
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => Store.AllocateId())));
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void ClaimedButUnsavedIdIsPrunedOnlyAfterTheGracePeriod()
    {
        var store = Store;
        var id = store.AllocateId();
        Assert.Empty(store.ListLive());
        Assert.True(Directory.Exists(store.SessionDirectory(id)));

        File.SetLastWriteTimeUtc(store.RecordPath(id), DateTime.UtcNow.AddMinutes(-1));
        Assert.Empty(store.ListLive());
        Assert.True(Directory.Exists(store.SessionDirectory(id)));
        Assert.Equal("1", store.AllocateId()); // expired claim pruned and id reused
        Assert.Equal(0, new FileInfo(store.RecordPath("1")).Length);
    }

    [Fact]
    public void DirectoryWithoutRecordIsPrunedOnlyByAllocateIdAfterTheGracePeriod()
    {
        var store = Store;
        Directory.CreateDirectory(store.SessionDirectory("old"));
        Directory.CreateDirectory(store.SessionDirectory("recent"));
        Directory.SetLastWriteTimeUtc(store.SessionDirectory("old"), DateTime.UtcNow.AddMinutes(-1));
        Assert.Empty(store.ListLive());
        Assert.True(Directory.Exists(store.SessionDirectory("old")));
        Assert.True(Directory.Exists(store.SessionDirectory("recent")));

        Assert.Equal("1", store.AllocateId());
        Assert.False(Directory.Exists(store.SessionDirectory("old")));
        Assert.True(Directory.Exists(store.SessionDirectory("recent")));
    }

    [Fact]
    public void RecordOfAnotherProcessIncarnationIsStale()
    {
        var store = Store;
        var address = ControlChannel.AddressFor("1", store.SessionDirectory("1"));
        store.Save(new SessionRecord("1", Environment.ProcessId, "bash", _root, address, OwnStart.AddMinutes(-1)));
        Assert.Empty(store.ListLive());
        Assert.True(Directory.Exists(store.SessionDirectory("1")));

        Assert.Equal("1", store.AllocateId());
        Assert.Equal(0, new FileInfo(store.RecordPath("1")).Length);
    }

    [Fact]
    public void GracePeriodBoundaryIsStrictlyOlderThanFiveSeconds()
    {
        var now = DateTime.UtcNow;
        Assert.False(SessionStore.IsPastStartupGracePeriod(now - SessionStore.IncompleteRecordGracePeriod, now));
        Assert.True(SessionStore.IsPastStartupGracePeriod(now - SessionStore.IncompleteRecordGracePeriod - TimeSpan.FromTicks(1), now));
    }

    [Fact]
    public void UnixSessionFilesAreOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Store;
        var id = store.AllocateId();
        store.Save(new SessionRecord(id, Environment.ProcessId, "bash", _root, "address", OwnStart));
        const UnixFileMode directory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(directory, File.GetUnixFileMode(_root));
        Assert.Equal(directory, File.GetUnixFileMode(store.SessionDirectory(id)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.RecordPath(id)));
    }

    [Fact]
    public void DefaultRootNeverUsesTheOriginalHitchDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Environment.GetEnvironmentVariable("HOME");
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", null);
            Environment.SetEnvironmentVariable("HOME", "/h");
            Assert.Equal("/h/.local/state/hitch-cli-win/sessions", new SessionStore().Root);
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", "/s");
            Assert.Equal("/s/hitch-cli-win/sessions", new SessionStore().Root);
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "/r");
            Assert.Equal("/r/hitch/sessions", new SessionStore().Root);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtime);
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", state);
        }
    }
}
