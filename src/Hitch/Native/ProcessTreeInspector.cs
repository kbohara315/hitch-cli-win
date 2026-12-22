using System.Runtime.InteropServices;

namespace Hitch.Native;

public readonly record struct LinuxForeground(int ShellProcessId, string? Command);

public static class ProcessTreeInspector
{
    private const uint SnapshotProcesses = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    public static int? GetParentProcessId(int processId)
    {
        if (OperatingSystem.IsLinux())
            return GetLinuxParentProcessId(processId);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Process inspection supports Windows and Linux only.");
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == InvalidHandle)
            return null;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry))
                return null;
            do
            {
                if (entry.ProcessId == (uint)processId)
                    return unchecked((int)entry.ParentProcessId);
                entry.Size = (uint)Marshal.SizeOf<ProcessEntry32>();
            } while (Process32Next(snapshot, ref entry));
            return null;
        }
        finally
        {
            _ = CloseHandle(snapshot);
        }
    }

    public static IReadOnlyList<string> GetDescendantNames(int rootProcessId)
    {
        if (OperatingSystem.IsLinux())
            return GetLinuxDescendantNames(rootProcessId);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Process inspection supports Windows and Linux only.");
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == InvalidHandle)
            return [];

        try
        {
            var entries = new List<(int Pid, int ParentPid, string Name)>();
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry))
                return [];
            do
            {
                entries.Add((unchecked((int)entry.ProcessId), unchecked((int)entry.ParentProcessId), entry.ExecutableFile));
                entry.Size = (uint)Marshal.SizeOf<ProcessEntry32>();
            } while (Process32Next(snapshot, ref entry));

            var descendants = new HashSet<int> { rootProcessId };
            var names = new List<string>();
            bool changed;
            do
            {
                changed = false;
                foreach (var item in entries)
                {
                    if (!descendants.Contains(item.ParentPid) || !descendants.Add(item.Pid))
                        continue;
                    changed = true;
                    if (item.Pid != rootProcessId)
                        names.Add(Path.GetFileNameWithoutExtension(item.Name));
                }
            } while (changed);
            return names;
        }
        finally
        {
            _ = CloseHandle(snapshot);
        }
    }

    private static int? GetLinuxParentProcessId(int processId) =>
        ReadLinuxStat(processId) is { } fields && int.TryParse(fields[1], out var parent) ? parent : null;

    /// <summary>Fields after the comm column of /proc/pid/stat (0 = state, 1 = ppid, 2 = pgrp, 5 = tpgid); null if the process is gone.</summary>
    private static string[]? ReadLinuxStat(int processId)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{processId}/stat");
            var close = stat.LastIndexOf(')');
            var fields = close < 0 ? [] : stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 5 ? fields : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static int[] ReadLinuxChildren(int processId)
    {
        try
        {
            return File.ReadAllText($"/proc/{processId}/task/{processId}/children")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException) { return []; }
    }

    private static string? ReadLinuxName(int processId)
    {
        try { return File.ReadAllText($"/proc/{processId}/comm").Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Compares the shell's process group with its terminal's foreground group; Command is null at the prompt.
    /// Returns null when the state cannot be read (for example the process vanished mid-read).
    /// </summary>
    public static LinuxForeground? GetLinuxForeground(int helperProcessId)
    {
        if (ReadLinuxChildren(helperProcessId) is not [var shell, ..] || ReadLinuxStat(shell) is not { } fields)
            return null;
        if (fields[2] == fields[5])
            return new LinuxForeground(shell, null);
        return int.TryParse(fields[5], out var foreground) && foreground > 0 && ReadLinuxName(foreground) is { } name
            ? new LinuxForeground(shell, name) : null;
    }

    private static List<string> GetLinuxDescendantNames(int rootProcessId)
    {
        var names = new List<string>();
        foreach (var child in ReadLinuxChildren(rootProcessId))
        {
            if (ReadLinuxName(child) is { } name) names.Add(name);
            names.AddRange(GetLinuxDescendantNames(child));
        }
        return names;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExecutableFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
