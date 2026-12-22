using System.Runtime.InteropServices;

namespace Hitch.Native;

internal sealed class LinuxTerminalModeScope : IDisposable
{
    private readonly byte[]? _savedMode;
    private readonly PosixSignalRegistration? _term;
    private readonly PosixSignalRegistration? _hangup;
    private bool _disposed;

    private LinuxTerminalModeScope()
    {
        if (!Console.IsInputRedirected && !Console.IsOutputRedirected)
        {
            var saved = new byte[TermiosBufferSize];
            if (tcgetattr(0, saved) != 0) return;
            _savedMode = saved;
            var raw = (byte[])saved.Clone();
            cfmakeraw(raw);
            _ = tcsetattr(0, 0, raw);
            _term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => Restore());
            _hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => Restore());
        }
    }

    public static LinuxTerminalModeScope Enter() => new();

    public static (short Columns, short Rows) GetSize()
    {
        var size = new ushort[4]; // struct winsize: rows, cols, xpixel, ypixel
        return !Console.IsOutputRedirected && ioctl(1, TiocGwinsz, size) == 0 && size[0] > 0 && size[1] > 0
            ? ((short)size[1], (short)size[0]) : ((short)120, (short)30);
    }

    private void Restore()
    {
        if (_disposed) return;
        _disposed = true;
        if (_savedMode is not null)
            _ = tcsetattr(0, 0, _savedMode);
    }

    public void Dispose()
    {
        Restore();
        _term?.Dispose();
        _hangup?.Dispose();
    }

    private const nuint TiocGwinsz = 0x5413;
    private const int TermiosBufferSize = 128; // struct termios is 60 bytes on glibc; leave headroom for other libcs

    [DllImport("libc")] private static extern int tcgetattr(int fd, byte[] termios);
    [DllImport("libc")] private static extern int tcsetattr(int fd, int actions, byte[] termios);
    [DllImport("libc")] private static extern void cfmakeraw(byte[] termios);
    [DllImport("libc")] private static extern int ioctl(int fd, nuint request, ushort[] size);
}
