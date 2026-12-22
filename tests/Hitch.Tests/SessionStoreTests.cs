using System.Diagnostics;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hitch-store-" + Guid.NewGuid().ToString("N"));
    private SessionStore Store => new(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static DateTimeOffset OwnStart => new(Process.GetCurrentProcess().StartTime.ToUniversalTime());

    [Fact]
    public void SavedSessionIsListedAndFoundExactly()
    {
        var record = new SessionRecord("10", Environment.ProcessId, "bash", _root, "address", OwnStart);
        Store.Save(record);
        Assert.Equal([record], Store.ListLive());
        Assert.Equal(record, Store.Find("10"));
        Assert.Null(Store.Find("1"));
        Assert.Contains("\"ProcessId\"", File.ReadAllText(Store.RecordPath("10")), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Store.SessionDirectory("10"), "*.tmp"));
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
        Assert.False(Directory.Exists(store.SessionDirectory(id)));
    }

    [Fact]
    public void DirectoryWithoutRecordIsPrunedAfterTheGracePeriod()
    {
        var store = Store;
        Directory.CreateDirectory(store.SessionDirectory("old"));
        Directory.CreateDirectory(store.SessionDirectory("recent"));
        Directory.SetLastWriteTimeUtc(store.SessionDirectory("old"), DateTime.UtcNow.AddMinutes(-1));
        Assert.Empty(store.ListLive());
        Assert.False(Directory.Exists(store.SessionDirectory("old")));
        Assert.True(Directory.Exists(store.SessionDirectory("recent")));
    }

    [Fact]
    public void RecordOfAnotherProcessIncarnationIsStale()
    {
        var store = Store;
        store.Save(new SessionRecord("1", Environment.ProcessId, "bash", _root, "address", OwnStart.AddMinutes(-1)));
        Assert.Empty(store.ListLive());
        Assert.False(Directory.Exists(store.SessionDirectory("1")));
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
