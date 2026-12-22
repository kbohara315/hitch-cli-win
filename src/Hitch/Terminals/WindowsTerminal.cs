using System.Buffers;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static Hitch.Terminals.WindowsNative;

namespace Hitch.Terminals;

/// <summary>Windows ConPTY adapter. The pure helpers below are platform independent and unit tested everywhere.</summary>
internal static unsafe class WindowsTerminal
{
    private const uint EnableProcessedInput = 0x0001;
    private const uint EnableLineInput = 0x0002;
    private const uint EnableEchoInput = 0x0004;
    private const uint EnableExtendedFlags = 0x0080;
    private const uint EnableProcessedOutput = 0x0001;
    private const uint EnableVirtualTerminalInput = 0x0200;
    private const uint EnableVirtualTerminalProcessing = 0x0004;
    private const uint DisableNewlineAutoReturn = 0x0008;

    public static IManagedTerminal Start(ShellLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("ConPTY is available only on Windows.");
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            throw new PlatformNotSupportedException("Hitch requires Windows 10 version 1809 or later (ConPTY).");
        return WindowsConPty.Create(launch);
    }

    // ---- pure helpers -------------------------------------------------------------------------------------------

    /// <summary>Quotes one argument so CommandLineToArgvW / the MSVCRT parser reads it back unchanged.</summary>
    internal static void AppendQuoted(StringBuilder builder, string argument)
    {
        if (argument.Contains('\0'))
            throw new ArgumentException("A command line argument cannot contain NUL.", nameof(argument));
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \t\n\v\"") < 0)
        {
            builder.Append(argument);
            return;
        }
        builder.Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            // Backslashes directly before a quote (or the closing quote) must be doubled; the quote itself is escaped.
            if (c == '"')
                builder.Append('\\', backslashes * 2 + 1);
            else
                builder.Append('\\', backslashes);
            backslashes = 0;
            builder.Append(c);
        }
        builder.Append('\\', backslashes * 2);
        builder.Append('"');
    }

    internal static string QuoteArgument(string argument)
    {
        var builder = new StringBuilder(argument.Length + 2);
        AppendQuoted(builder, argument);
        return builder.ToString();
    }

    /// <summary>Executable followed by each argument, quoted. The executable is the first token, which has no escape syntax.</summary>
    internal static string BuildCommandLine(string executable, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        if (executable.Contains('"'))
            throw new ArgumentException("An executable path cannot contain a quote.", nameof(executable));
        var builder = new StringBuilder(executable.Length + 2 + arguments.Count * 16);
        AppendQuoted(builder, executable);
        foreach (var argument in arguments)
        {
            builder.Append(' ');
            AppendQuoted(builder, argument);
        }
        return builder.ToString();
    }

    /// <summary>
    /// Unicode environment block for CreateProcess: current variables overlaid with the launch values (null removes; names
    /// case-insensitive), sorted case-insensitively, each entry NUL terminated and the block ended by an extra NUL.
    /// </summary>
    internal static string BuildEnvironmentBlock(
        IEnumerable<KeyValuePair<string, string>> current,
        IReadOnlyDictionary<string, string?> overlay)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in current)
            merged[name] = value;
        foreach (var (name, value) in overlay)
        {
            // A leading '=' is legal (hidden "=C:" entries); any later '=' would corrupt the NAME=value split.
            if (name.Length == 0 || name.IndexOf('=', 1) >= 0 || name.Contains('\0') || (value?.Contains('\0') ?? false))
                throw new ArgumentException($"Invalid environment variable '{name}'.", nameof(overlay));
            merged.Remove(name);
            if (value is not null)
                merged[name] = value;
        }
        var names = new string[merged.Count];
        merged.Keys.CopyTo(names, 0);
        Array.Sort(names, StringComparer.OrdinalIgnoreCase);
        var builder = new StringBuilder();
        foreach (var name in names)
            builder.Append(name).Append('=').Append(merged[name]).Append('\0');
        if (names.Length == 0)
            builder.Append('\0'); // an empty block is still two NULs
        return builder.Append('\0').ToString();
    }

    internal static KeyValuePair<string, string>[] CurrentEnvironment()
    {
        var variables = Environment.GetEnvironmentVariables();
        var result = new KeyValuePair<string, string>[variables.Count];
        var index = 0;
        foreach (DictionaryEntry entry in variables)
            result[index++] = new((string)entry.Key, (string?)entry.Value ?? "");
        return result;
    }

    internal static uint GetVirtualTerminalOutputMode(uint originalMode) =>
        originalMode | EnableProcessedOutput | EnableVirtualTerminalProcessing | DisableNewlineAutoReturn;

    internal static uint GetRawInputMode(uint originalMode) =>
        (originalMode & ~(EnableProcessedInput | EnableLineInput | EnableEchoInput)) | EnableExtendedFlags | EnableVirtualTerminalInput;

    /// <summary>
    /// UTF-16 typed by the user to UTF-8. A trailing high surrogate is not encoded but returned in carry, to be placed
    /// in front of the next read, so a pair split across two console reads still yields one 4-byte character.
    /// </summary>
    internal static int EncodeConsoleInput(ReadOnlySpan<char> chars, out char carry, Span<byte> destination)
    {
        carry = '\0';
        if (chars.Length > 0 && char.IsHighSurrogate(chars[^1]))
        {
            carry = chars[^1];
            chars = chars[..^1];
        }
        return Encoding.UTF8.GetBytes(chars, destination);
    }

    /// <summary>Process image name without directory-less ".exe" suffix, cut at the first NUL.</summary>
    internal static ReadOnlySpan<char> TrimImageName(ReadOnlySpan<char> raw)
    {
        var end = raw.IndexOf('\0');
        if (end >= 0)
            raw = raw[..end];
        return raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw[..^4] : raw;
    }

    internal static bool IsHelperImage(ReadOnlySpan<char> name) =>
        name.Equals("hitch", StringComparison.OrdinalIgnoreCase)
        || name.Equals("conhost", StringComparison.OrdinalIgnoreCase)
        || name.Equals("OpenConsole", StringComparison.OrdinalIgnoreCase);

    internal static (short Columns, short Rows) QueryConsoleSize()
    {
        var info = default(ConsoleScreenBufferInfo);
        var output = GetStdHandle(StdOutputHandle);
        if (output is not (0 or -1) && GetConsoleScreenBufferInfo(output, &info) != 0)
            return WindowSize(in info);
        return (120, 30);
    }

    internal static (short Columns, short Rows) WindowSize(in ConsoleScreenBufferInfo info) =>
        ((short)Math.Max(1, info.Window.Right - info.Window.Left + 1),
         (short)Math.Max(1, info.Window.Bottom - info.Window.Top + 1));

    // ---- process inspection (Toolhelp) ---------------------------------------------------------------------------

    private struct Entry
    {
        public uint Pid;
        public uint Parent;
        public bool Marked;
    }

    private const int MaxTracked = 64;

    /// <summary>
    /// First descendant of rootPid that is not hitch/conhost/OpenConsole, or null. One snapshot, one pass collecting
    /// (pid, parent) pairs, a few linear passes marking descendants (cost n x depth; each entry is marked at most once, so
    /// PID-reuse cycles terminate), then a second pass that builds a string only for the winner.
    /// </summary>
    internal static string? FindForegroundCommand(uint rootPid)
    {
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot is 0 or -1)
            return null;
        var entries = ArrayPool<Entry>.Shared.Rent(512);
        try
        {
            var count = 0;
            var pe = default(ProcessEntry32);
            for (var ok = First(snapshot, &pe); ok; ok = Process32Next(snapshot, &pe) != 0)
            {
                if (count == entries.Length)
                {
                    var bigger = ArrayPool<Entry>.Shared.Rent(count * 2);
                    Array.Copy(entries, bigger, count);
                    ArrayPool<Entry>.Shared.Return(entries);
                    entries = bigger;
                }
                entries[count++] = new Entry { Pid = pe.ProcessId, Parent = pe.ParentProcessId };
            }

            Span<uint> known = stackalloc uint[MaxTracked];
            known[0] = rootPid;
            var knownCount = 1;
            bool changed;
            do
            {
                changed = false;
                for (var i = 0; i < count && knownCount < MaxTracked; i++)
                {
                    ref var e = ref entries[i];
                    if (e.Marked || e.Pid == rootPid || e.Pid == 0 || !known[..knownCount].Contains(e.Parent))
                        continue;
                    e.Marked = true;
                    known[knownCount++] = e.Pid;
                    changed = true;
                }
            } while (changed);
            if (knownCount == 1)
                return null;

            var tracked = known[1..knownCount];
            for (var ok = First(snapshot, &pe); ok; ok = Process32Next(snapshot, &pe) != 0)
            {
                if (pe.ProcessId == rootPid || !tracked.Contains(pe.ProcessId))
                    continue;
                var name = TrimImageName(new ReadOnlySpan<char>(pe.ExeFile, 260));
                if (!IsHelperImage(name))
                    return name.ToString();
            }
            return null;
        }
        finally
        {
            ArrayPool<Entry>.Shared.Return(entries);
            CloseHandle(snapshot);
        }
    }

    private static bool First(nint snapshot, ProcessEntry32* pe)
    {
        pe->Size = (uint)sizeof(ProcessEntry32);
        return Process32First(snapshot, pe) != 0;
    }

    /// <summary>Path of the parent process when it is cmd, powershell or pwsh; otherwise null.</summary>
    internal static string? FindInvokingShell()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            var self = (uint)Environment.ProcessId;
            var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
            if (snapshot is 0 or -1)
                return null;
            uint parent = 0;
            var parentIsShell = false;
            try
            {
                var pe = default(ProcessEntry32);
                for (var ok = First(snapshot, &pe); ok; ok = Process32Next(snapshot, &pe) != 0)
                    if (pe.ProcessId == self)
                    {
                        parent = pe.ParentProcessId;
                        break;
                    }
                if (parent == 0 || parent == self)
                    return null;
                for (var ok = First(snapshot, &pe); ok; ok = Process32Next(snapshot, &pe) != 0)
                    if (pe.ProcessId == parent)
                    {
                        var name = TrimImageName(new ReadOnlySpan<char>(pe.ExeFile, 260));
                        parentIsShell = name.Equals("cmd", StringComparison.OrdinalIgnoreCase)
                                        || name.Equals("powershell", StringComparison.OrdinalIgnoreCase)
                                        || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase);
                        break;
                    }
            }
            finally
            {
                CloseHandle(snapshot);
            }
            if (!parentIsShell)
                return null;

            var process = OpenProcess(ProcessQueryLimitedInformation, 0, parent);
            if (process == 0)
                return null;
            try
            {
                var buffer = stackalloc char[1024];
                uint length = 1024;
                return QueryFullProcessImageName(process, 0, buffer, &length) != 0 ? new string(buffer, 0, (int)length) : null;
            }
            finally
            {
                CloseHandle(process);
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}

/// <summary>One ConPTY session. Handles are SafeFileHandles so Dispose can never close one under a blocked reader or writer.</summary>
internal sealed unsafe class WindowsConPty : IManagedTerminal
{
    private readonly SafeFileHandle _process;
    private readonly SafeFileHandle _inputWrite;
    private readonly SafeFileHandle _outputRead;
    private readonly int _processId;
    private readonly nint _stdin;
    private readonly nint _stdout;
    private readonly bool _stdinIsConsole;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _ptyLock = new();
    private readonly object _inputLock = new();
    private readonly object _attachLock = new();
    private nint _pseudoConsole;
    private int _ended;
    private int _disposed;
    private int _lastSize;

    // Attach state (guarded by _attachLock).
    private bool _attached;
    private bool _restoreInput;
    private bool _restoreOutput;
    private bool _restoreCodePage;
    private uint _originalInputMode;
    private uint _originalOutputMode;
    private uint _originalCodePage;
    private Timer? _resizeTimer;

    // ReadKeyboard has a single caller thread.
    private char[]? _chars;
    private char _carry;

    private WindowsConPty(nint pseudoConsole, SafeFileHandle process, SafeFileHandle inputWrite, SafeFileHandle outputRead, int processId, (short Columns, short Rows) size)
    {
        _pseudoConsole = pseudoConsole;
        _process = process;
        _inputWrite = inputWrite;
        _outputRead = outputRead;
        _processId = processId;
        _lastSize = Pack(size.Columns, size.Rows);
        _stdin = GetStdHandle(StdInputHandle);
        _stdout = GetStdHandle(StdOutputHandle);
        uint mode;
        _stdinIsConsole = _stdin is not (0 or -1) && GetConsoleMode(_stdin, &mode) != 0;
    }

    public Task<int> Exited => _exited.Task;

    private static int Pack(short columns, short rows) => (columns << 16) | (ushort)rows;

    public static WindowsConPty Create(ShellLaunch launch)
    {
        var size = WindowsTerminal.QueryConsoleSize();
        var redirectStandardOutput = Console.IsOutputRedirected;
        var commandLine = WindowsTerminal.BuildCommandLine(launch.Executable, launch.Arguments);
        var environment = WindowsTerminal.BuildEnvironmentBlock(WindowsTerminal.CurrentEnvironment(), launch.Environment);
        var workingDirectory = string.IsNullOrEmpty(launch.WorkingDirectory) ? null : launch.WorkingDirectory;

        nint inputRead = 0, inputWrite = 0, outputRead = 0, outputWrite = 0;
        nint pseudoConsole = 0, attributeList = 0, processHandle = 0, threadHandle = 0;
        var attributeListInitialized = false;
        var handleList = stackalloc nint[2];

        try
        {
            if (CreatePipe(out inputRead, out inputWrite, 0, 0) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create ConPTY input pipe.");
            // A larger output buffer lets the shell keep writing while the reader is busy.
            if (CreatePipe(out outputRead, out outputWrite, 0, 64 * 1024) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create ConPTY output pipe.");

            var result = CreatePseudoConsole(new Coord(size.Columns, size.Rows), inputRead, outputWrite, 0, out pseudoConsole);
            if (result != 0)
                Marshal.ThrowExceptionForHR(result);

            nuint attributeListSize = 0;
            var attributeCount = redirectStandardOutput ? 2 : 1;
            _ = InitializeProcThreadAttributeList(0, attributeCount, 0, ref attributeListSize); // fails by design: size query
            attributeList = Marshal.AllocHGlobal((nint)attributeListSize);
            if (InitializeProcThreadAttributeList(attributeList, attributeCount, 0, ref attributeListSize) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not initialize process attributes.");
            attributeListInitialized = true;

            if (UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributePseudoConsole,
                    pseudoConsole, (nuint)sizeof(nint), 0, 0) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not associate the child process with ConPTY.");

            if (redirectStandardOutput)
            {
                // Limit inheritance to ConPTY's pipe ends; raw output handles are used as stdio.
                handleList[0] = inputRead;
                handleList[1] = outputWrite;
                if (UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeHandleList,
                        (nint)handleList, (nuint)(2 * sizeof(nint)), 0, 0) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not restrict inherited ConPTY handles.");
                if (SetHandleInformation(inputRead, HandleFlagInherit, HandleFlagInherit) == 0
                    || SetHandleInformation(outputWrite, HandleFlagInherit, HandleFlagInherit) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not prepare ConPTY standard handles.");
            }

            var startup = default(StartupInfoEx);
            startup.StartupInfo.Cb = sizeof(StartupInfoEx);
            startup.StartupInfo.Flags = redirectStandardOutput ? StartfUseStdHandles : 0;
            // Standard input stays unset: ConPTY routes interactive console input through HPCON.
            startup.StartupInfo.StandardOutput = redirectStandardOutput ? outputWrite : 0;
            startup.StartupInfo.StandardError = redirectStandardOutput ? outputWrite : 0;
            startup.AttributeList = attributeList;

            // CreateProcessW may write into the command line, so it gets a private copy rather than string memory.
            var commandChars = (commandLine + '\0').ToCharArray();
            var info = default(ProcessInformation);
            int created;
            fixed (char* pCommand = commandChars)
            fixed (char* pEnvironment = environment)
            fixed (char* pDirectory = workingDirectory)
            {
                created = CreateProcess(null, pCommand, 0, 0, redirectStandardOutput ? 1 : 0,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment, pEnvironment, pDirectory, &startup, &info);
            }
            if (created == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not start managed shell '{launch.Executable}'.");

            processHandle = info.Process;
            threadHandle = info.Thread;
            CloseHandle(threadHandle);
            threadHandle = 0;
            // ConPTY holds its own duplicates of these ends; ours must go so the pipe can break.
            CloseHandle(inputRead);
            inputRead = 0;
            CloseHandle(outputWrite);
            outputWrite = 0;

            var terminal = new WindowsConPty(pseudoConsole,
                new SafeFileHandle(processHandle, ownsHandle: true),
                new SafeFileHandle(inputWrite, ownsHandle: true),
                new SafeFileHandle(outputRead, ownsHandle: true),
                unchecked((int)info.ProcessId), size);
            // Ownership moved into the terminal.
            pseudoConsole = 0;
            processHandle = 0;
            inputWrite = 0;
            outputRead = 0;
            terminal.StartExitWatcher();
            return terminal;
        }
        finally
        {
            if (attributeListInitialized)
                DeleteProcThreadAttributeList(attributeList);
            if (attributeList != 0)
                Marshal.FreeHGlobal(attributeList);
            CloseIfSet(inputRead);
            CloseIfSet(inputWrite);
            CloseIfSet(outputRead);
            CloseIfSet(outputWrite);
            CloseIfSet(threadHandle);
            CloseIfSet(processHandle);
            if (pseudoConsole != 0)
                ClosePseudoConsole(pseudoConsole);
        }
    }

    private static void CloseIfSet(nint handle)
    {
        if (handle is not (0 or -1))
            CloseHandle(handle);
    }

    private static bool TryRef(SafeHandle handle, out nint raw)
    {
        var added = false;
        try { handle.DangerousAddRef(ref added); }
        catch (ObjectDisposedException) { }
        raw = added ? handle.DangerousGetHandle() : 0;
        return added;
    }

    // ---- exit ---------------------------------------------------------------------------------------------------

    private void StartExitWatcher() =>
        new Thread(static state => ((WindowsConPty)state!).WatchProcess(), 256 * 1024)
        { IsBackground = true, Name = "hitch-exit-watch" }.Start(this);

    private void WatchProcess()
    {
        var exitCode = -1;
        try
        {
            if (TryRef(_process, out var raw))
            {
                try
                {
                    uint code;
                    if (WaitForSingleObject(raw, Infinite) == WaitObject0 && GetExitCodeProcess(raw, &code) != 0)
                        exitCode = unchecked((int)code);
                }
                finally { _process.DangerousRelease(); }
            }
        }
        catch { /* Exited must never fault. */ }

        Volatile.Write(ref _ended, 1);
        _exited.TrySetResult(exitCode);
        try
        {
            // Release a writer stuck on a full input pipe, then close the pty: only that breaks the output pipe. This runs
            // here (not on the reader) because before Windows 11 24H2 the close blocks until output is drained.
            CancelPending(_inputWrite);
            ClosePty();
        }
        catch { }
    }

    private static void CancelPending(SafeHandle handle)
    {
        if (!TryRef(handle, out var raw))
            return;
        try { CancelIoEx(raw, 0); }
        finally { handle.DangerousRelease(); }
    }

    private void ClosePty()
    {
        nint pty;
        lock (_ptyLock)
        {
            pty = _pseudoConsole;
            _pseudoConsole = 0; // later Resize calls see 0; the close itself runs outside the lock
        }
        if (pty != 0)
            ClosePseudoConsole(pty);
    }

    private void Resize(short columns, short rows)
    {
        // Never wait: ClosePseudoConsole may be draining; a skipped resize is retried by the next poll.
        if (!Monitor.TryEnter(_ptyLock))
            return;
        try
        {
            if (_pseudoConsole != 0)
                _ = ResizePseudoConsole(_pseudoConsole, new Coord(columns, rows));
        }
        finally { Monitor.Exit(_ptyLock); }
    }

    // ---- shell side ---------------------------------------------------------------------------------------------

    public int ReadOutput(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            throw new ArgumentException("The buffer cannot be empty.", nameof(buffer));
        if (!TryRef(_outputRead, out var raw))
            return 0;
        try
        {
            fixed (byte* p = buffer)
            {
                while (true)
                {
                    uint read;
                    if (ReadFile(raw, p, (uint)buffer.Length, &read, 0) == 0)
                        return 0; // ERROR_BROKEN_PIPE (after ClosePseudoConsole) or a cancelled/closed handle
                    if (read > 0)
                        return (int)read;
                    if (Volatile.Read(ref _disposed) != 0)
                        return 0; // a zero-byte pipe write is not end of output
                }
            }
        }
        finally { _outputRead.DangerousRelease(); }
    }

    public void WriteInput(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || Volatile.Read(ref _ended) != 0)
            return;
        lock (_inputLock)
        {
            if (!TryRef(_inputWrite, out var raw))
                return;
            try
            {
                fixed (byte* p = bytes)
                {
                    var offset = 0;
                    while (offset < bytes.Length && Volatile.Read(ref _ended) == 0)
                    {
                        uint written;
                        if (WriteFile(raw, p + offset, (uint)(bytes.Length - offset), &written, 0) == 0)
                            return;
                        offset += (int)written;
                    }
                }
            }
            finally { _inputWrite.DangerousRelease(); }
        }
    }

    public Foreground GetForeground()
    {
        if (Volatile.Read(ref _ended) != 0 || Volatile.Read(ref _disposed) != 0)
            return new Foreground(null, null, false);
        return new Foreground(WindowsTerminal.FindForegroundCommand((uint)_processId), null, false);
    }

    // shortcut: ConPTY does not expose foreground-group/line-discipline state cheaply, so typeahead may be mistaken for program input.
    public InputTrackingMode GetInputTrackingMode(bool hookedCommandPending) =>
        hookedCommandPending ? InputTrackingMode.Skip : InputTrackingMode.Track;

    public void Stop()
    {
        if (_exited.Task.IsCompleted)
            return;
        try
        {
            // The process handle we hold keeps the PID from being reused while it is unsignalled-or-not-yet-closed.
            using var process = Process.GetProcessById(_processId);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception) { /* already gone, or a descendant could not be killed: escalate below */ }
        if (_exited.Task.Wait(2000))
            return;
        if (TryRef(_process, out var raw))
        {
            try { _ = TerminateProcess(raw, 1); }
            finally { _process.DangerousRelease(); }
        }
        _exited.Task.Wait(1000);
    }

    // ---- user's terminal ----------------------------------------------------------------------------------------

    public void Attach()
    {
        lock (_attachLock)
        {
            if (_attached || Volatile.Read(ref _disposed) != 0)
                return;
            _attached = true;
            uint mode;
            if (_stdinIsConsole && GetConsoleMode(_stdin, &mode) != 0)
            {
                _originalInputMode = mode;
                _restoreInput = SetConsoleMode(_stdin, WindowsTerminal.GetRawInputMode(mode)) != 0;
            }
            if (_stdout is not (0 or -1) && GetConsoleMode(_stdout, &mode) != 0)
            {
                _originalOutputMode = mode;
                _restoreOutput = SetConsoleMode(_stdout, WindowsTerminal.GetVirtualTerminalOutputMode(mode)) != 0;
                // The shell emits UTF-8 and WriteFile goes through the console output code page.
                var codePage = GetConsoleOutputCP();
                if (codePage != 65001 && SetConsoleOutputCP(65001) != 0)
                {
                    _originalCodePage = codePage;
                    _restoreCodePage = true;
                }
                var info = default(ConsoleScreenBufferInfo);
                if (GetConsoleScreenBufferInfo(_stdout, &info) != 0)
                    _resizeTimer = new Timer(static state => ((WindowsConPty)state!).PollSize(), this, 250, 250);
            }
        }
    }

    private void PollSize()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        var info = default(ConsoleScreenBufferInfo);
        if (GetConsoleScreenBufferInfo(_stdout, &info) == 0)
            return;
        var (columns, rows) = WindowsTerminal.WindowSize(in info);
        var packed = Pack(columns, rows);
        if (packed == _lastSize)
            return;
        _lastSize = packed;
        Resize(columns, rows);
    }

    public void WriteDisplay(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || _stdout is 0 or -1)
            return;
        fixed (byte* p = bytes)
        {
            var offset = 0;
            while (offset < bytes.Length)
            {
                uint written;
                if (WriteFile(_stdout, p + offset, (uint)(bytes.Length - offset), &written, 0) == 0)
                    throw new IOException("Could not write to the console.", new Win32Exception(Marshal.GetLastPInvokeError()));
                offset += (int)written;
            }
        }
    }

    public int ReadKeyboard(Span<byte> buffer)
    {
        // Worst case is 3 bytes per UTF-16 unit; 16 leaves room for a carried surrogate.
        if (buffer.Length < 16)
            throw new ArgumentException("The buffer must hold at least 16 bytes.", nameof(buffer));
        if (_stdin is 0 or -1)
            return 0;
        if (!_stdinIsConsole)
        {
            uint read;
            fixed (byte* p = buffer)
                return ReadFile(_stdin, p, (uint)buffer.Length, &read, 0) != 0 ? (int)read : 0; // 0 = EOF or broken pipe
        }

        var chars = _chars ??= new char[1024];
        var limit = Math.Min(buffer.Length / 3, chars.Length);
        var empty = 0;
        while (Volatile.Read(ref _disposed) == 0)
        {
            var start = 0;
            if (_carry != '\0')
            {
                chars[0] = _carry;
                _carry = '\0';
                start = 1;
            }
            uint read;
            fixed (char* p = chars)
            {
                if (ReadConsole(_stdin, p + start, (uint)(limit - start), &read, 0) == 0)
                    return 0;
            }
            var total = start + (int)read;
            if (total > 0)
            {
                var bytes = WindowsTerminal.EncodeConsoleInput(chars.AsSpan(0, total), out _carry, buffer);
                if (bytes > 0)
                    return bytes;
            }
            // A console read of zero characters (e.g. Ctrl+Z in cooked mode) is not end of input.
            if (++empty > 8)
                Thread.Sleep(10);
        }
        return 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { Stop(); } catch { }
        Timer? timer;
        lock (_attachLock)
        {
            timer = _resizeTimer;
            _resizeTimer = null;
            if (_restoreInput)
                _ = SetConsoleMode(_stdin, _originalInputMode);
            if (_restoreOutput)
                _ = SetConsoleMode(_stdout, _originalOutputMode);
            if (_restoreCodePage)
                _ = SetConsoleOutputCP(_originalCodePage);
            _restoreInput = _restoreOutput = _restoreCodePage = false;
        }
        timer?.Dispose();

        // Wake blocked readers/writers, then let the SafeHandles close once they have left their calls.
        if (_stdin is not (0 or -1))
            _ = CancelIoEx(_stdin, 0); // best effort: unblocks a pending ReadKeyboard where the OS allows it
        CancelPending(_outputRead);
        CancelPending(_inputWrite);
        _outputRead.Dispose();
        _inputWrite.Dispose();
        ClosePty(); // no-op when the watcher already closed it; our read end is gone so a draining close can finish
        _process.Dispose(); // really closes once the exit watcher has released it
    }
}
