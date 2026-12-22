using System.Diagnostics;
using System.Text.Json;

namespace Hitch.Sessions;

/// <summary>One private directory per live session, holding session.json and the host's own files.</summary>
public sealed class SessionStore
{
    internal static readonly TimeSpan IncompleteRecordGracePeriod = TimeSpan.FromSeconds(5);
    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _root;

    public SessionStore(string? root = null) => _root = root ?? GetDefaultRoot();

    public string Root => _root;

    private static string GetDefaultRoot()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hitch", "sessions");

        if (Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime)
            return Path.Combine(runtime, "hitch", "sessions");

        // Not .../hitch/sessions: that is the original Hitch's directory and pruning would delete its live sessions.
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } stateHome ? stateHome
            : Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home ? Path.Combine(home, ".local", "state")
            : throw new InvalidOperationException("HOME or XDG_STATE_HOME must be set to store Hitch sessions securely.");
        return Path.Combine(state, "hitch-cli-win", "sessions");
    }

    public string SessionDirectory(string id) => Path.Combine(_root, id);

    public string RecordPath(string id) => Path.Combine(SessionDirectory(id), "session.json");

    /// <summary>Creates a file only its owner can use (executable when asked); the one place private files are made.</summary>
    internal static FileStream CreatePrivateFile(string path, FileMode mode, bool executable = false)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = executable ? PrivateDirectoryMode : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, PrivateDirectoryMode);
    }

    public void Save(SessionRecord record)
    {
        CreatePrivateDirectory(SessionDirectory(record.Id));
        var path = RecordPath(record.Id);
        var temporary = path + ".tmp";
        using (var file = CreatePrivateFile(temporary, FileMode.Create))
            JsonSerializer.Serialize(file, record, SessionStoreJsonContext.Default.SessionRecord);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Live sessions by start time. Prunes dead hosts and abandoned startups on the way.</summary>
    public IReadOnlyList<SessionRecord> ListLive()
    {
        var live = new List<SessionRecord>();
        if (!Directory.Exists(_root))
            return live;
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            var path = Path.Combine(directory, "session.json");
            SessionRecord? record = null;
            try
            {
                record = JsonSerializer.Deserialize(File.ReadAllBytes(path), SessionStoreJsonContext.Default.SessionRecord);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // Missing or half-written: an interrupted startup is pruned only after the grace period,
                // so another host can finish initialising.
                var written = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : Directory.GetLastWriteTimeUtc(directory);
                if (IsPastStartupGracePeriod(written, DateTime.UtcNow))
                    TryDeleteDirectory(directory);
                continue;
            }

            if (record is not null && IsSameRunningProcess(record))
                live.Add(record);
            else
                TryDeleteDirectory(directory);
        }

        live.Sort(static (a, b) => a.StartedAt.CompareTo(b.StartedAt));
        return live;
    }

    // Exact only: IDs are small integers, so a prefix match would hit another session (1 -> 10).
    public SessionRecord? Find(string id) =>
        ListLive().FirstOrDefault(record => record.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public void Delete(string id) => TryDeleteDirectory(SessionDirectory(id));

    /// <summary>
    /// Claims the lowest free id by creating its session.json exclusively (works across processes on every OS).
    /// The empty file reads as an interrupted startup until Save replaces it, and is pruned after the grace period.
    /// </summary>
    public string AllocateId()
    {
        CreatePrivateDirectory(_root);
        _ = ListLive(); // prunes confirmed stale sessions before their ids are reused
        for (var number = 1; ; number++)
        {
            var id = number.ToString();
            CreatePrivateDirectory(SessionDirectory(id));
            try
            {
                CreatePrivateFile(RecordPath(id), FileMode.CreateNew).Dispose();
                return id;
            }
            catch (IOException) when (File.Exists(RecordPath(id)))
            {
                // Taken by a live session or a concurrent allocator.
            }
        }
    }

    internal static bool IsPastStartupGracePeriod(DateTime lastWriteUtc, DateTime nowUtc) =>
        lastWriteUtc < nowUtc - IncompleteRecordGracePeriod;

    private static bool IsSameRunningProcess(SessionRecord record)
    {
        try
        {
            using var process = Process.GetProcessById(record.ProcessId);
            // PID alone is reusable; matching the recorded start time avoids treating a later
            // unrelated process as a live session after a host crash.
            return !process.HasExited
                && Math.Abs((process.StartTime.ToUniversalTime() - record.StartedAt.UtcDateTime).TotalSeconds) < 10;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A live host can briefly hold a file while shutting down; a later listing retries.
        }
    }
}
