using System.Runtime.InteropServices;
using System.Text;
using static Hitch.Terminals.UnixNative;

namespace Hitch.Terminals;

/// <summary>
/// Linux/macOS adapter: pty master + posix_spawn'd shell, no helper process, no System.Console, no Process.
/// The master is non-blocking: ReadOutput is a plain read while data flows and parks in poll() (master + wake pipe) only when empty.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed unsafe class UnixTerminal : IManagedTerminal
{
    private const int TermiosBytes = 128;
    internal static int LocalFlagsOffset => IsMac ? 24 : 12;

    private readonly int _pid;
    private int _master;
    private readonly int _wakeRead, _wakeWrite;
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _readGate = new(), _writeGate = new(), _attachGate = new();
    private volatile bool _ended;
    private int _disposed;
    private byte[]? _savedTermios;
    private readonly List<IDisposable> _registrations = [];

    public static IManagedTerminal Start(ShellLaunch launch) => new UnixTerminal(launch);

    private UnixTerminal(ShellLaunch launch)
    {
        if (launch.WorkingDirectory.Length > 0 && !Directory.Exists(launch.WorkingDirectory))
            throw new IOException($"Working directory '{launch.WorkingDirectory}' does not exist.");

        int master = -1, slaveKeep = -1, wr = -1, ww = -1;
        try
        {
            master = posix_openpt(O_RDWR | O_NOCTTY | (IsMac ? 0 : O_CLOEXEC | O_NONBLOCK));
            if (master < 0) throw Fail("posix_openpt");
            if (IsMac) SetNonBlockingCloexec(master);
            if (grantpt(master) != 0 || unlockpt(master) != 0) throw Fail("grantpt/unlockpt");

            byte* name = stackalloc byte[256];
            if (IsMac) { var p = ptsname(master); if (p == null) throw Fail("ptsname"); new ReadOnlySpan<byte>(p, 255).CopyTo(new Span<byte>(name, 256)); name[255] = 0; }
            else if (ptsname_r(master, name, 256) != 0) throw Fail("ptsname_r");

            var size = QueryWindowSize(1);
            if (IsMac) // TIOCSWINSZ on a master needs the slave open; the open also keeps the pty from reading EOF before the child opens it
            {
                slaveKeep = open(name, O_RDWR | O_NOCTTY);
            }
            Ioctl(master, TIOCSWINSZ, &size);

            int* fds = stackalloc int[2];
            if (IsMac) { if (pipe(fds) != 0) throw Fail("pipe"); SetNonBlockingCloexec(fds[0]); SetNonBlockingCloexec(fds[1]); }
            else if (pipe2(fds, O_CLOEXEC | O_NONBLOCK) != 0) throw Fail("pipe2");
            wr = fds[0]; ww = fds[1];

            _pid = Spawn(launch, name);
            _master = master; _wakeRead = wr; _wakeWrite = ww;
            master = wr = ww = -1;
        }
        finally
        {
            if (slaveKeep >= 0) close(slaveKeep);
            if (master >= 0) close(master);
            if (wr >= 0) close(wr);
            if (ww >= 0) close(ww);
        }

        new Thread(WaitForShell, 192 * 1024) { IsBackground = true, Name = "hitch-wait" }.Start();
    }

    private static IOException Fail(string what) =>
        new($"{what} failed: {Marshal.GetPInvokeErrorMessage(Errno)}");

    private static WinSize QueryWindowSize(int fd)
    {
        WinSize ws = default;
        if (isatty(fd) == 0 || Ioctl(fd, TIOCGWINSZ, &ws) != 0 || ws.Rows == 0 || ws.Cols == 0)
            return new WinSize { Rows = 30, Cols = 120 };
        return ws;
    }

    private static int Spawn(ShellLaunch launch, byte* slavePath)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && e.Value is string v) env[k] = v;
        foreach (var (k, v) in launch.Environment)
        {
            if (v is null) env.Remove(k); else env[k] = v;
        }

        var strings = new List<nint>();
        byte* attr = (byte*)NativeMemory.AllocZeroed(512), fa = (byte*)NativeMemory.AllocZeroed(512);
        byte* sigAll = (byte*)NativeMemory.AllocZeroed(128), sigNone = (byte*)NativeMemory.AllocZeroed(128);
        bool attrInit = false, faInit = false;
        try
        {
            string[] command = [launch.Executable, .. launch.Arguments];
            if (IsMac)
            {
                // macOS runs the open below before the new session exists, so it yields no controlling terminal and
                // Ctrl+C would reach nobody. sh opens the pty again as session leader, then becomes the shell.
                if (!File.Exists(launch.Executable)) throw new IOException($"Cannot start '{launch.Executable}': no such file.");
                command = ["/bin/sh", "-c", "exec \"$@\" <>\"$0\"", Marshal.PtrToStringUTF8((nint)slavePath)!,
                    "/usr/bin/env", .. env.Where(e => e.Key is "PS1" or "PS2").Select(e => $"{e.Key}={e.Value}"), .. command]; // a non-interactive sh unsets these
            }
            var argv = new nint[command.Length + 1];
            for (int i = 0; i < command.Length; i++) argv[i] = Dup(command[i]);
            var envp = new nint[env.Count + 1];
            int n = 0;
            foreach (var (k, v) in env) envp[n++] = Dup(k + "=" + v);

            nint Dup(string s) { var p = Marshal.StringToCoTaskMemUTF8(s); strings.Add(p); return p; }

            sigfillset(sigAll); sigemptyset(sigNone);
            posix_spawnattr_init(attr); attrInit = true;
            posix_spawnattr_setsigdefault(attr, sigAll);
            posix_spawnattr_setsigmask(attr, sigNone);
            posix_spawnattr_setflags(attr, (short)(SpawnSetSid + SpawnSetSigDef + SpawnSetSigMask + (IsMac ? SpawnCloexecDefault : 0)));

            posix_spawn_file_actions_init(fa); faInit = true;
            // No O_NOCTTY: on Linux, as the new session leader, this open makes the slave the controlling terminal.
            posix_spawn_file_actions_addopen(fa, 0, slavePath, O_RDWR, 0);
            posix_spawn_file_actions_adddup2(fa, 0, 1);
            posix_spawn_file_actions_adddup2(fa, 0, 2);
            if (launch.WorkingDirectory.Length > 0)
            {
                var cwd = Marshal.StringToCoTaskMemUTF8(launch.WorkingDirectory);
                strings.Add(cwd);
                posix_spawn_file_actions_addchdir_np(fa, (byte*)cwd);
            }

            int pid, rc;
            fixed (nint* av = argv)
            fixed (nint* ev = envp)
                rc = posix_spawnp(&pid, (byte*)argv[0], fa, attr, (byte**)av, (byte**)ev);
            if (rc != 0) throw new IOException($"Cannot start '{launch.Executable}' in '{launch.WorkingDirectory}': {Marshal.GetPInvokeErrorMessage(rc)}");
            return pid;
        }
        finally
        {
            if (faInit) posix_spawn_file_actions_destroy(fa);
            if (attrInit) posix_spawnattr_destroy(attr);
            NativeMemory.Free(attr); NativeMemory.Free(fa); NativeMemory.Free(sigAll); NativeMemory.Free(sigNone);
            foreach (var p in strings) Marshal.FreeCoTaskMem(p);
        }
    }

    public Task<int> Exited => _exit.Task;

    // ---- shell lifetime ----

    private void WaitForShell()
    {
        int status = 0, rc;
        while ((rc = waitpid(_pid, &status, 0)) < 0 && Errno == EINTR) { }
        int code = rc < 0 ? 1 : (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);
        try { TerminateGroup(); } catch { }
        _ended = true;
        byte b = 1;
        write(_wakeWrite, &b, 1); // never drained: level-triggered "ended" for every poll
        _exit.TrySetResult(code);
    }

    /// <summary>The shell is gone; descendants of its session leader may still hold the pty open. HUP, TERM, KILL, ~1 s each.</summary>
    private void TerminateGroup()
    {
        foreach (int sig in stackalloc int[] { SIGHUP, SIGTERM, SIGKILL })
        {
            if (kill(-_pid, sig) < 0) return; // ESRCH: group is empty
            for (int i = 0; i < 100; i++)
            {
                if (kill(-_pid, 0) < 0) return;
                Thread.Sleep(10);
            }
        }
    }

    public void Stop()
    {
        var done = _exit.Task;
        if (!done.IsCompleted)
        {
            Signal(SIGHUP); Signal(SIGCONT);
            if (!done.Wait(700))
            {
                Signal(SIGTERM);
                if (!done.Wait(700)) { Signal(SIGKILL); done.Wait(1200); }
            }
        }
    }

    /// <summary>Signals the shell's group and the current foreground group (job-control children have their own).</summary>
    private void Signal(int sig)
    {
        int fg = _master >= 0 ? tcgetpgrp(_master) : -1;
        kill(-_pid, sig);
        if (fg > 1 && fg != _pid) kill(-fg, sig);
    }

    // ---- shell I/O ----

    public int ReadOutput(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        lock (_readGate)
        {
            int fd = _master;
            if (fd < 0) return 0;
            PollFd* pf = stackalloc PollFd[2];
            fixed (byte* p = buffer)
                for (;;)
                {
                    nint n = read(fd, p, (nuint)buffer.Length);
                    if (n > 0) return (int)n;
                    if (n == 0) return 0; // macOS: slave closed
                    int err = Errno;
                    if (err == EINTR) continue;
                    if (err == EAGAIN) // nothing buffered
                    {
                        if (_ended) return 0;
                        pf[0] = new PollFd { Fd = fd, Events = POLLIN };
                        pf[1] = new PollFd { Fd = _wakeRead, Events = POLLIN };
                        poll(pf, 2, -1);
                    }
                    else if (err == EIO) // slave closed (Linux); the shell may still run, so wait for its end
                    {
                        if (_ended) return 0;
                        pf[0] = new PollFd { Fd = _wakeRead, Events = POLLIN };
                        poll(pf, 1, -1);
                    }
                    else return 0;
                }
        }
    }

    public void WriteInput(ReadOnlySpan<byte> bytes)
    {
        lock (_writeGate)
        {
            int fd = _master;
            if (fd < 0 || _ended) return;
            PollFd* pf = stackalloc PollFd[2];
            fixed (byte* p = bytes)
            {
                int done = 0;
                while (done < bytes.Length)
                {
                    nint n = write(fd, p + done, (nuint)(bytes.Length - done));
                    if (n > 0) { done += (int)n; continue; }
                    int err = Errno;
                    if (err == EINTR) continue;
                    if (err != EAGAIN) return; // EIO/EBADF: shell is gone
                    // Input queue full (child not reading): wait for room or for the shell to end, never forever past Stop.
                    pf[0] = new PollFd { Fd = fd, Events = POLLOUT };
                    pf[1] = new PollFd { Fd = _wakeRead, Events = POLLIN };
                    poll(pf, 2, -1);
                    if (_ended) return;
                }
            }
        }
    }

    // ---- user's terminal ----

    public void WriteDisplay(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* p = bytes)
        {
            int done = 0;
            while (done < bytes.Length)
            {
                nint n = write(1, p + done, (nuint)(bytes.Length - done));
                if (n > 0) { done += (int)n; continue; }
                int err = Errno;
                if (err == EINTR) continue;
                if (err == EAGAIN) { PollFd pf = new() { Fd = 1, Events = POLLOUT }; poll(&pf, 1, -1); continue; }
                return; // EPIPE etc.: display is gone
            }
        }
    }

    public int ReadKeyboard(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        fixed (byte* p = buffer)
            for (;;)
            {
                nint n = read(0, p, (nuint)buffer.Length);
                if (n >= 0) return (int)n;
                int err = Errno;
                if (err == EINTR) continue;
                if (err == EAGAIN) { PollFd pf = new() { Fd = 0, Events = POLLIN }; poll(&pf, 1, -1); continue; }
                return 0;
            }
    }

    public void Attach()
    {
        lock (_attachGate)
        {
            if (_savedTermios is not null || _disposed != 0 || isatty(0) == 0 || isatty(1) == 0) return;
            var saved = new byte[TermiosBytes];
            byte* raw = stackalloc byte[TermiosBytes];
            new Span<byte>(raw, TermiosBytes).Clear();
            fixed (byte* s = saved)
            {
                if (tcgetattr(0, s) != 0) return;
                new ReadOnlySpan<byte>(s, TermiosBytes).CopyTo(new Span<byte>(raw, TermiosBytes));
            }
            cfmakeraw(raw);
            if (tcsetattr(0, TCSANOW, raw) != 0) return;
            _savedTermios = saved;

            _registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGWINCH, ctx => { ctx.Cancel = true; SyncSize(); }));
            foreach (var sig in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGINT })
                _registrations.Add(PosixSignalRegistration.Create(sig, ctx => { ctx.Cancel = true; RestoreTerminal(); Stop(); }));
            SyncSize();
        }
    }

    private void SyncSize()
    {
        int fd = _master;
        if (fd < 0 || _ended) return;
        var ws = QueryWindowSize(1);
        Ioctl(fd, TIOCSWINSZ, &ws);
    }

    private void RestoreTerminal()
    {
        byte[]? saved;
        lock (_attachGate) { saved = _savedTermios; _savedTermios = null; }
        if (saved is null) return;
        fixed (byte* s = saved) tcsetattr(0, TCSANOW, s);
    }

    // ---- inspection ----

    public Foreground GetForeground()
    {
        try
        {
            int fd = _master;
            if (_ended || fd < 0) return new(null, null, false);
            int pg = tcgetpgrp(fd);
            if (pg <= 0) return new(null, null, false);
            string? cwd = ShellCwd();
            if (pg == _pid) return new(null, cwd, true);
            return new(ProcessName(pg), cwd, false);
        }
        catch { return new(null, null, false); }
    }

    public InputTrackingMode GetInputTrackingMode(bool hookedCommandPending)
    {
        // shortcut: foreground-group plus ICANON is a heuristic; canonical programs can consume Ctrl+D, and raw-mode exits can leave typeahead.
        try
        {
            int fd = _master;
            if (_ended || fd < 0) return InputTrackingMode.Track;
            int pg = tcgetpgrp(fd);
            if (pg <= 0) return InputTrackingMode.Track;
            byte* attributes = stackalloc byte[TermiosBytes];
            if (tcgetattr(fd, attributes) != 0) return InputTrackingMode.Track;
            ulong localFlags = IsMac ? *(ulong*)(attributes + LocalFlagsOffset) : *(uint*)(attributes + LocalFlagsOffset);
            ulong canonical = IsMac ? 0x100u : 0x2u;
            if ((localFlags & canonical) != 0) return InputTrackingMode.Track;
            if (pg != _pid) return InputTrackingMode.Skip;
            return hookedCommandPending ? InputTrackingMode.TrackUntilPrompt : InputTrackingMode.Track;
        }
        catch { return InputTrackingMode.Track; }
    }

    private string? ShellCwd()
    {
        if (!IsMac) return ReadLink($"/proc/{_pid}/cwd");
        byte* buf = stackalloc byte[2352];
        if (proc_pidinfo(_pid, 9, 0, buf, 2352) < 2352) return null;
        var path = new ReadOnlySpan<byte>(buf + 152, 1024);
        int len = path.IndexOf((byte)0);
        return len > 0 ? Encoding.UTF8.GetString(path[..len]) : null;
    }

    private static string? ProcessName(int pid)
    {
        byte* buf = stackalloc byte[256];
        int len;
        if (IsMac) len = proc_name(pid, buf, 256);
        else
        {
            Span<byte> path = stackalloc byte[48];
            int pl = Encoding.UTF8.GetBytes($"/proc/{pid}/comm", path);
            path[pl] = 0;
            int fd;
            fixed (byte* pp = path) fd = open(pp, O_CLOEXEC);
            if (fd < 0) return null;
            len = (int)read(fd, buf, 256);
            close(fd);
        }
        if (len <= 0) return null;
        var s = new ReadOnlySpan<byte>(buf, len);
        int nl = s.IndexOfAny((byte)'\n', (byte)0);
        if (nl >= 0) s = s[..nl];
        return s.Length == 0 ? null : Encoding.UTF8.GetString(s);
    }

    // ---- teardown ----

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        RestoreTerminal();
        foreach (var r in _registrations) r.Dispose();
        Stop();
        // Close only once no reader/writer can still be using the fds (fd reuse); otherwise leak rather than race.
        if (Monitor.TryEnter(_readGate, 2000))
        {
            try
            {
                if (Monitor.TryEnter(_writeGate, 2000))
                {
                    try
                    {
                        int fd = _master; _master = -1;
                        if (fd >= 0) close(fd);
                        close(_wakeRead); close(_wakeWrite);
                    }
                    finally { Monitor.Exit(_writeGate); }
                }
            }
            finally { Monitor.Exit(_readGate); }
        }
    }
}
