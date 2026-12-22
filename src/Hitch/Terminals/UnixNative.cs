using System.Runtime.InteropServices;

namespace Hitch.Terminals;

/// <summary>Direct libc bindings for the Unix terminal. Variadic functions (fcntl, ioctl) get Apple-arm64 stack-passing variants.</summary>
internal static unsafe partial class UnixNative
{
    private const string Libc = "libc";

    public static readonly bool IsMac = OperatingSystem.IsMacOS();
    public static readonly bool AppleArm64 = IsMac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    // errno / flags (Linux vs macOS)
    public const int EINTR = 4, EIO = 5, ESRCH = 3, EBADF = 9, EPIPE = 32;
    public static readonly int EAGAIN = IsMac ? 35 : 11;
    public static readonly int O_NONBLOCK = IsMac ? 0x4 : 0x800;
    public static readonly int O_NOCTTY = IsMac ? 0x20000 : 0x100;
    public static readonly int O_CLOEXEC = IsMac ? 0x1000000 : 0x80000;
    public const int O_RDWR = 2;
    public const int F_GETFD = 1, F_SETFD = 2, F_GETFL = 3, F_SETFL = 4, FD_CLOEXEC = 1;
    public const short POLLIN = 1, POLLOUT = 4, POLLERR = 8, POLLHUP = 0x10;
    public const int SIGHUP = 1, SIGINT = 2, SIGKILL = 9, SIGTERM = 15;
    public static readonly int SIGCONT = IsMac ? 19 : 18;
    public static readonly nuint TIOCGWINSZ = IsMac ? 0x40087468u : 0x5413u;
    public static readonly nuint TIOCSWINSZ = IsMac ? 0x80087467u : 0x5414u;
    public const int TCSANOW = 0;
    public static readonly short SpawnSetSigDef = 0x04, SpawnSetSigMask = 0x08;
    public static readonly short SpawnSetSid = (short)(IsMac ? 0x400 : 0x80);
    public const short SpawnCloexecDefault = 0x4000; // macOS only

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd { public int Fd; public short Events; public short Revents; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WinSize { public ushort Rows, Cols, XPixel, YPixel; }

    public static int Errno => Marshal.GetLastPInvokeError();

    [LibraryImport(Libc, SetLastError = true)] public static partial int posix_openpt(int flags);
    [LibraryImport(Libc, SetLastError = true)] public static partial int grantpt(int fd);
    [LibraryImport(Libc, SetLastError = true)] public static partial int unlockpt(int fd);
    [LibraryImport(Libc, SetLastError = true)] public static partial int ptsname_r(int fd, byte* buf, nuint len);
    [LibraryImport(Libc, SetLastError = true)] public static partial byte* ptsname(int fd);
    [LibraryImport(Libc, SetLastError = true)] public static partial int open(byte* path, int flags);
    [LibraryImport(Libc, SetLastError = true)] public static partial int close(int fd);
    [LibraryImport(Libc, SetLastError = true)] public static partial nint read(int fd, byte* buf, nuint count);
    [LibraryImport(Libc, SetLastError = true)] public static partial nint write(int fd, byte* buf, nuint count);
    [LibraryImport(Libc, SetLastError = true)] public static partial int poll(PollFd* fds, nuint nfds, int timeout);
    [LibraryImport(Libc, SetLastError = true)] public static partial int pipe2(int* fds, int flags);
    [LibraryImport(Libc, SetLastError = true)] public static partial int pipe(int* fds);
    [LibraryImport(Libc, EntryPoint = "fcntl", SetLastError = true)] private static partial int fcntl_plain(int fd, int cmd, nint arg);
    [LibraryImport(Libc, EntryPoint = "fcntl", SetLastError = true)] private static partial int fcntl_stack(int fd, int cmd, nint p2, nint p3, nint p4, nint p5, nint p6, nint p7, nint arg);
    [LibraryImport(Libc, EntryPoint = "ioctl", SetLastError = true)] private static partial int ioctl_plain(int fd, nuint req, void* arg);
    [LibraryImport(Libc, EntryPoint = "ioctl", SetLastError = true)] private static partial int ioctl_stack(int fd, nuint req, nint p2, nint p3, nint p4, nint p5, nint p6, nint p7, void* arg);
    [LibraryImport(Libc, SetLastError = true)] public static partial int kill(int pid, int sig);
    [LibraryImport(Libc, SetLastError = true)] public static partial int waitpid(int pid, int* status, int options);
    [LibraryImport(Libc)] public static partial int isatty(int fd);
    [LibraryImport(Libc, SetLastError = true)] public static partial int tcgetattr(int fd, byte* termios);
    [LibraryImport(Libc, SetLastError = true)] public static partial int tcsetattr(int fd, int action, byte* termios);
    [LibraryImport(Libc)] public static partial void cfmakeraw(byte* termios);
    [LibraryImport(Libc, SetLastError = true)] public static partial int tcgetpgrp(int fd);
    [LibraryImport(Libc, SetLastError = true)] public static partial nint readlink(byte* path, byte* buf, nuint size);
    [LibraryImport(Libc)] public static partial int sigfillset(byte* set);
    [LibraryImport(Libc)] public static partial int sigemptyset(byte* set);

    [LibraryImport(Libc)] public static partial int posix_spawnattr_init(void* attr);
    [LibraryImport(Libc)] public static partial int posix_spawnattr_destroy(void* attr);
    [LibraryImport(Libc)] public static partial int posix_spawnattr_setflags(void* attr, short flags);
    [LibraryImport(Libc)] public static partial int posix_spawnattr_setsigdefault(void* attr, byte* set);
    [LibraryImport(Libc)] public static partial int posix_spawnattr_setsigmask(void* attr, byte* set);
    [LibraryImport(Libc)] public static partial int posix_spawn_file_actions_init(void* fa);
    [LibraryImport(Libc)] public static partial int posix_spawn_file_actions_destroy(void* fa);
    [LibraryImport(Libc)] public static partial int posix_spawn_file_actions_addopen(void* fa, int fd, byte* path, int oflag, uint mode);
    [LibraryImport(Libc)] public static partial int posix_spawn_file_actions_adddup2(void* fa, int fd, int newfd);
    [LibraryImport(Libc)] public static partial int posix_spawn_file_actions_addchdir_np(void* fa, byte* path);
    [LibraryImport(Libc)] public static partial int posix_spawnp(int* pid, byte* file, void* fa, void* attr, byte** argv, byte** envp);

    [LibraryImport(Libc, EntryPoint = "proc_name")] public static partial int proc_name(int pid, byte* buf, uint size);
    [LibraryImport(Libc, EntryPoint = "proc_pidinfo")] public static partial int proc_pidinfo(int pid, int flavor, ulong arg, byte* buf, int size);

    public static int Fcntl(int fd, int cmd, int arg) =>
        AppleArm64 ? fcntl_stack(fd, cmd, 0, 0, 0, 0, 0, 0, arg) : fcntl_plain(fd, cmd, arg);

    public static int Ioctl(int fd, nuint req, void* arg) =>
        AppleArm64 ? ioctl_stack(fd, req, 0, 0, 0, 0, 0, 0, arg) : ioctl_plain(fd, req, arg);

    public static void SetNonBlockingCloexec(int fd)
    {
        Fcntl(fd, F_SETFL, Fcntl(fd, F_GETFL, 0) | O_NONBLOCK);
        Fcntl(fd, F_SETFD, FD_CLOEXEC);
    }

    public static string? ReadLink(string path)
    {
        Span<byte> p = stackalloc byte[64];
        int len = System.Text.Encoding.UTF8.GetBytes(path, p);
        p[len] = 0;
        byte* buf = stackalloc byte[4096];
        nint n;
        fixed (byte* pp = p) n = readlink(pp, buf, 4096);
        return n > 0 ? System.Text.Encoding.UTF8.GetString(buf, (int)n) : null;
    }
}
