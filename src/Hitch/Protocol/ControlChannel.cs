using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;

namespace Hitch.Protocol;

/// <summary>AfterSent runs once the response is flushed (or the client is gone).</summary>
internal sealed record ControlReply(PipeResponse Response, Action? AfterSent = null);

/// <summary>Same-user local request/response channel: named pipe on Windows, Unix socket elsewhere.</summary>
internal static class ControlChannel
{
    private const int MaxConnections = 16;
    private const int SocketFileNameBytesLinux = 108, SocketFileNameBytesMac = 104; // sun_path, including the NUL
    // Mutable only so tests need not wait out real timeouts.
    internal static int ConnectTimeoutMs = 3000;
    internal static int IoTimeoutMs = 5000;
    internal static int DrainTimeoutMs = 1000;

    public static string AddressFor(string sessionId, string sessionDirectory)
    {
        if (OperatingSystem.IsWindows())
            return "hitch-" + sessionId;
        var path = Path.Combine(Path.GetFullPath(sessionDirectory), "control.sock");
        var limit = OperatingSystem.IsMacOS() ? SocketFileNameBytesMac : SocketFileNameBytesLinux;
        if (Encoding.UTF8.GetByteCount(path) >= limit)
            throw new IOException($"The control socket path is too long ({Encoding.UTF8.GetByteCount(path)} bytes, limit {limit - 1}): {path}. Use a shorter session directory.");
        return path;
    }

    /// <summary>Accepts until cancelled. The address is connectable once onListening has run.</summary>
    public static async Task ServeAsync(string address, Func<PipeRequest, ControlReply> handle, Action onListening, CancellationToken cancellationToken)
    {
        using var listener = Listen(address);
        var slots = new SemaphoreSlim(MaxConnections); // not disposed: late connections still Release it
        try
        {
            onListening();
            while (!cancellationToken.IsCancellationRequested)
            {
                Stream stream;
                try { stream = await listener.AcceptAsync(cancellationToken); }
                catch (OperationCanceledException) { break; }
                catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
                {
                    // A client that gave up while connecting, or a transient limit such as EMFILE: pause instead of spinning.
                    try { await Task.Delay(50, cancellationToken); } catch (OperationCanceledException) { break; }
                    continue;
                }

                if (!slots.Wait(0))
                {
                    stream.Dispose(); // over the cap: the client sees an immediate close instead of waiting
                    continue;
                }
                // Off the accept loop: a request that is already readable would otherwise run its handler right here.
                _ = Task.Run(() => ServeConnectionAsync(stream, handle, slots, cancellationToken), CancellationToken.None);
            }
        }
        finally
        {
            listener.Dispose();
            // Let in-flight connections finish their AfterSent, but never hang the host.
            var deadline = Environment.TickCount64 + DrainTimeoutMs * 2;
            for (var i = 0; i < MaxConnections; i++)
                if (!await slots.WaitAsync((int)Math.Max(0, deadline - Environment.TickCount64)))
                    break;
        }
    }

    private static async Task ServeConnectionAsync(Stream stream, Func<PipeRequest, ControlReply> handle, SemaphoreSlim slots, CancellationToken cancellationToken)
    {
        Action? afterSent = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(IoTimeoutMs);
            var request = await FramedJson.ReadAsync<PipeRequest>(stream, limit.Token);
            if (request is null)
                return;

            ControlReply reply;
            try { reply = handle(request); }
            catch (Exception exception) { reply = new ControlReply(new PipeResponse(false, exception.Message)); }
            afterSent = reply.AfterSent;

            limit.CancelAfter(IoTimeoutMs);
            var response = FramedJson.PayloadSize(reply.Response) <= FramedJson.MaxMessageBytes ? reply.Response : new PipeResponse(false, "Response is too large for the control channel.");
            await FramedJson.WriteAsync(stream, response, limit.Token);
            await FinishAsync(stream, cancellationToken);
        }
        catch (Exception)
        {
            // Malformed, slow or vanished client: it only loses its own request.
        }
        finally
        {
            try { stream.Dispose(); } catch (Exception) { }
            try { afterSent?.Invoke(); } catch (Exception) { }
            slots.Release();
        }
    }

    /// <summary>Makes sure the client can still read what was written once the host goes away.</summary>
    private static async Task FinishAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (stream is SocketStream socket)
        {
            socket.ShutdownSend(); // queued bytes stay readable by the peer after we close
            return;
        }
        // A pipe loses unread data when the server end closes: wait for the client to close first.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DrainTimeoutMs);
        try { await stream.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false, limit.Token); }
        catch (Exception) { }
    }

    /// <summary>Throws IOException when the host cannot be reached.</summary>
    public static async Task<PipeResponse> SendAsync(string address, PipeRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows())
                return await SendPipeAsync(address, request, cancellationToken);
            return await SendSocketAsync(address, request, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("The session host did not respond in time.");
        }
        catch (TimeoutException)
        {
            throw new IOException("Timed out connecting to the session host (it may not be running).");
        }
        catch (SocketException exception)
        {
            throw Describe(exception, address);
        }
        catch (IOException exception) when (exception.InnerException is SocketException socket)
        {
            throw Describe(socket, address);
        }
        catch (InvalidDataException)
        {
            throw new IOException("The session host sent an invalid response.");
        }
        catch (EndOfStreamException)
        {
            throw new IOException("The session host closed the connection while responding.");
        }
        catch (ObjectDisposedException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("The session host closed the connection.");
        }
    }

    private static IOException Describe(SocketException exception, string address) => exception.SocketErrorCode switch
    {
        SocketError.TimedOut or SocketError.WouldBlock => new IOException("The session host did not respond in time.", exception),
        SocketError.ConnectionRefused or SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported
            or SocketError.HostUnreachable or SocketError.NotConnected => new IOException("The session host is not running.", exception),
        _ when !File.Exists(address) => new IOException("The session host is not running.", exception),
        SocketError.ConnectionReset or SocketError.Shutdown or SocketError.ConnectionAborted => new IOException("The session host closed the connection.", exception),
        _ => new IOException($"Cannot talk to the session host: {exception.Message}", exception),
    };

    private static async Task<PipeResponse> SendPipeAsync(string address, PipeRequest request, CancellationToken cancellationToken)
    {
        await using var pipe = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ConnectTimeoutMs, cancellationToken);
        return await ExchangeAsync(pipe, request, cancellationToken);
    }

    private static async Task<PipeResponse> SendSocketAsync(string address, PipeRequest request, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConnectTimeoutMs);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(address), limit.Token);
        limit.CancelAfter(IoTimeoutMs * 2);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        return await ExchangeAsync(stream, request, limit.Token);
    }

    private static async Task<PipeResponse> ExchangeAsync(Stream stream, PipeRequest request, CancellationToken cancellationToken)
    {
        await FramedJson.WriteAsync(stream, request, cancellationToken);
        return await FramedJson.ReadAsync<PipeResponse>(stream, cancellationToken)
            ?? new PipeResponse(false, "Session host closed the connection without responding.");
    }

    private static IListener Listen(string address) =>
        OperatingSystem.IsWindows() ? new PipeListener(address) : new SocketListener(address);

    private interface IListener : IDisposable
    {
        ValueTask<Stream> AcceptAsync(CancellationToken cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    private sealed class PipeListener : IListener
    {
        private readonly string _name;
        private NamedPipeServerStream? _pending;

        public PipeListener(string name)
        {
            _name = name;
            try { _pending = Create(first: true); }
            catch (UnauthorizedAccessException exception) { throw new IOException($"Another process already owns the control pipe '{name}'.", exception); }
        }

        public async ValueTask<Stream> AcceptAsync(CancellationToken cancellationToken)
        {
            _pending ??= Create(first: false);
            try { await _pending.WaitForConnectionAsync(cancellationToken); }
            catch { _pending.Dispose(); _pending = null; throw; }
            var connected = _pending;
            _pending = null;
            // Re-arm at once so a connecting client always finds an instance. Clients also wait for a busy pipe.
            try { _pending = Create(first: false); }
            catch { connected.Dispose(); throw; }
            return connected;
        }

        // FirstPipeInstance only on the first instance: later ones would fail, and it makes a squatted name fail loudly.
        private NamedPipeServerStream Create(bool first) => new(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : 0));

        public void Dispose() => _pending?.Dispose();
    }

    [UnsupportedOSPlatform("windows")]
    private sealed class SocketListener : IListener
    {
        private readonly Socket _socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly string _path;

        public SocketListener(string path)
        {
            _path = path;
            try
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
                const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(directory, OwnerOnly);
                File.SetUnixFileMode(directory, OwnerOnly);
                File.Delete(path); // a stale socket from a host that died
                _socket.Bind(new UnixDomainSocketEndPoint(path));
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                _socket.Listen(64);
            }
            catch (Exception)
            {
                Dispose();
                throw;
            }
        }

        public async ValueTask<Stream> AcceptAsync(CancellationToken cancellationToken) =>
            new SocketStream(await _socket.AcceptAsync(cancellationToken));

        public void Dispose()
        {
            _socket.Dispose();
            try { File.Delete(_path); } catch (IOException) { }
        }
    }

    private sealed class SocketStream(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        public void ShutdownSend() => Socket.Shutdown(SocketShutdown.Send);
    }
}
