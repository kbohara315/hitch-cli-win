using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using Hitch.Protocol;
using Xunit;

namespace Hitch.Tests;

// The tests share ControlChannel's static timeouts, so they must not run in parallel with each other (one class = serial).
public sealed class ControlChannelTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private readonly int _connectTimeout = ControlChannel.ConnectTimeoutMs, _ioTimeout = ControlChannel.IoTimeoutMs;

    public void Dispose()
    {
        ControlChannel.ConnectTimeoutMs = _connectTimeout;
        ControlChannel.IoTimeoutMs = _ioTimeout;
    }

    private static ControlReply Echo(PipeRequest request) => new(new PipeResponse(true, request.Action));

    [Fact]
    public async Task ServesConcurrentClientsInParallel()
    {
        using var barrier = new Barrier(4);
        await using var host = await Host.StartAsync(request =>
        {
            // All four requests must be inside the handler at the same time, or the barrier times out.
            return new ControlReply(new PipeResponse(barrier.SignalAndWait(Patience), request.Action));
        });

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            ControlChannel.SendAsync(host.Address, new PipeRequest("req" + i))));

        for (var i = 0; i < 4; i++)
        {
            Assert.True(responses[i].Ok);
            Assert.Equal("req" + i, responses[i].Message);
        }
    }

    [Fact]
    public async Task AStuckClientDoesNotBlockOthers()
    {
        await using var host = await Host.StartAsync(Echo);
        var stuck = new List<Stream>();
        try
        {
            for (var i = 0; i < 5; i++)
                stuck.Add(await Host.ConnectRawAsync(host.Address)); // connected, never sends

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var response = await ControlChannel.SendAsync(host.Address, new PipeRequest("status")).WaitAsync(Patience);
            Assert.True(response.Ok);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
        }
        finally { foreach (var stream in stuck) await stream.DisposeAsync(); }
    }

    [Fact]
    public async Task ASlowClientIsDroppedAfterTheIoLimit()
    {
        ControlChannel.IoTimeoutMs = 300;
        await using var host = await Host.StartAsync(Echo);
        await using var stuck = await Host.ConnectRawAsync(host.Address);

        await Host.AssertPeerClosesAsync(stuck);
        Assert.True((await ControlChannel.SendAsync(host.Address, new PipeRequest("status"))).Ok);
    }

    [Fact]
    public async Task ConnectionsAreCappedWithoutBlockingRecovery()
    {
        await using var host = await Host.StartAsync(Echo);
        var stuck = new List<Stream>();
        try
        {
            for (var i = 0; i < 16; i++)
                stuck.Add(await Host.ConnectRawAsync(host.Address));
            // The 17th is refused promptly rather than queued behind the stuck ones.
            await using var extra = await Host.ConnectRawAsync(host.Address);
            await Host.AssertPeerClosesAsync(extra);
        }
        finally { foreach (var stream in stuck) await stream.DisposeAsync(); }

        // Once the stuck clients are gone the slots come back.
        var deadline = DateTime.UtcNow + Patience;
        PipeResponse response;
        do { response = await ControlChannel.SendAsync(host.Address, new PipeRequest("status")); }
        while (!response.Ok && DateTime.UtcNow < deadline);
        Assert.True(response.Ok);
    }

    public static TheoryData<string> BadFrames() => new()
    {
        "negative", "zero", "huge", "badjson", "truncated", "null", "binary",
    };

    [Theory]
    [MemberData(nameof(BadFrames))]
    public async Task GarbageFramesOnlyCostTheirOwnConnection(string kind)
    {
        await using var host = await Host.StartAsync(Echo);
        await using (var raw = await Host.ConnectRawAsync(host.Address))
        {
            try
            {
                switch (kind)
                {
                    case "negative": await raw.WriteAsync(BitConverter.GetBytes(-5)); break;
                    case "zero": await raw.WriteAsync(BitConverter.GetBytes(0)); break;
                    case "huge": await raw.WriteAsync(BitConverter.GetBytes(2 * 1024 * 1024)); break;
                    case "badjson": await Host.WriteFrameAsync(raw, "{not json"); break;
                    case "null": await Host.WriteFrameAsync(raw, "null"); break;
                    case "truncated":
                        await raw.WriteAsync(BitConverter.GetBytes(100));
                        await raw.WriteAsync(Encoding.UTF8.GetBytes("{\"action\":"));
                        break;
                    default: await raw.WriteAsync(new byte[] { 0xff, 0xfe, 0x00, 0x80, 0x12, 0x34, 0x56, 0x78, 0x9a }); break;
                }
            }
            catch (IOException) { } // the host may hang up on a bad length before the write ends
        } // disconnects without reading

        Assert.True((await ControlChannel.SendAsync(host.Address, new PipeRequest("alive"))).Ok);
    }

    [Fact]
    public async Task AHandlerExceptionBecomesAnErrorResponse()
    {
        await using var host = await Host.StartAsync(request =>
            request.Action == "boom" ? throw new InvalidOperationException("kaboom") : Echo(request));

        var failed = await ControlChannel.SendAsync(host.Address, new PipeRequest("boom"));
        Assert.False(failed.Ok);
        Assert.Equal("kaboom", failed.Message);
        Assert.True((await ControlChannel.SendAsync(host.Address, new PipeRequest("fine"))).Ok);
    }

    [Fact]
    public async Task AnOversizedResponseBecomesAnErrorResponse()
    {
        await using var host = await Host.StartAsync(_ => new ControlReply(new PipeResponse(true, Output: new string('x', 2 * 1024 * 1024))));

        var response = await ControlChannel.SendAsync(host.Address, new PipeRequest("capture"));

        Assert.False(response.Ok);
        Assert.Contains("too large", response.Message);
    }

    [Fact]
    public async Task LargeResponsesArriveIntact()
    {
        var output = new string('é', 300_000); // 600 KB as UTF-8, sent unescaped
        await using var host = await Host.StartAsync(_ => new ControlReply(new PipeResponse(true, Output: output)));

        var response = await ControlChannel.SendAsync(host.Address, new PipeRequest("capture"));

        Assert.Equal(output, response.Output);
    }

    [Fact]
    public async Task AfterSentRunsExactlyOnceAfterTheResponse()
    {
        var runs = 0;
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Host.StartAsync(request => request.Action == "stop"
            ? new ControlReply(new PipeResponse(true, "bye"), () => { Interlocked.Increment(ref runs); ran.TrySetResult(); })
            : Echo(request));

        var response = await ControlChannel.SendAsync(host.Address, new PipeRequest("stop"));
        await ran.Task.WaitAsync(Patience);
        await ControlChannel.SendAsync(host.Address, new PipeRequest("status")); // later traffic must not rerun it

        Assert.Equal("bye", response.Message);
        Assert.Equal(1, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task TheClientGetsItsStopResponseEvenThoughTheHostGoesAwayAtOnce()
    {
        for (var round = 0; round < 20; round++)
        {
            using var shutdown = new CancellationTokenSource();
            await using var host = await Host.StartAsync(
                _ => new ControlReply(new PipeResponse(true, "Stopping."), shutdown.Cancel), shutdown);

            var response = await ControlChannel.SendAsync(host.Address, new PipeRequest("stop")).WaitAsync(Patience);

            Assert.True(response.Ok, $"round {round}: {response.Message}");
            Assert.Equal("Stopping.", response.Message);
            await host.Serve.WaitAsync(Patience);
        }
    }

    [Fact]
    public async Task ResponseSurvivesTheHostDyingBeforeTheClientReads()
    {
        if (OperatingSystem.IsWindows())
            return; // a pipe's unread data is lost when the server closes; the Windows server waits for the client instead
        using var shutdown = new CancellationTokenSource();
        await using var host = await Host.StartAsync(
            _ => new ControlReply(new PipeResponse(true, "Stopping."), shutdown.Cancel), shutdown);
        await using var raw = await Host.ConnectRawAsync(host.Address);
        await Host.WriteFrameAsync(raw, "{\"action\":\"stop\"}");
        await host.Serve.WaitAsync(Patience); // host fully gone, socket file removed

        var response = await FramedJson.ReadAsync<PipeResponse>(raw);

        Assert.Equal("Stopping.", response?.Message);
    }

    [Fact]
    public async Task AfterSentStillRunsWhenTheClientVanishes()
    {
        var runs = 0;
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Host.StartAsync(request => request.Action != "capture" ? Echo(request) : new ControlReply(
            new PipeResponse(true, Output: new string('x', 900_000)), () => { Interlocked.Increment(ref runs); ran.TrySetResult(); }));

        await using (var raw = await Host.ConnectRawAsync(host.Address))
            await Host.WriteFrameAsync(raw, "{\"action\":\"capture\"}");

        await ran.Task.WaitAsync(Patience);
        Assert.True((await ControlChannel.SendAsync(host.Address, new PipeRequest("status"))).Ok);
        Assert.Equal(1, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task CancellationEndsServeQuietlyAndCleansUp()
    {
        ControlChannel.ConnectTimeoutMs = 300;
        using var shutdown = new CancellationTokenSource();
        await using var host = await Host.StartAsync(Echo, shutdown);

        shutdown.Cancel();
        await host.Serve.WaitAsync(Patience); // completes, does not throw

        if (!OperatingSystem.IsWindows())
            Assert.False(File.Exists(host.Address));
        await Assert.ThrowsAsync<IOException>(() => ControlChannel.SendAsync(host.Address, new PipeRequest("status")));
    }

    [Fact]
    public async Task ACancelledClientCallThrowsCancellation()
    {
        await using var host = await Host.StartAsync(Echo);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ControlChannel.SendAsync(host.Address, new PipeRequest("status"), cancelled.Token));
    }

    [Fact]
    public async Task ConnectingToNoHostIsAClearIOException()
    {
        ControlChannel.ConnectTimeoutMs = 300;
        var address = ControlChannel.AddressFor("nohost" + Guid.NewGuid().ToString("N")[..6], Path.Combine(Path.GetTempPath(), "hc-none"));

        var error = await Assert.ThrowsAsync<IOException>(() => ControlChannel.SendAsync(address, new PipeRequest("status")));

        Assert.Contains("not running", error.Message);
        Assert.DoesNotContain("   at ", error.Message);
    }

    [Fact]
    public async Task ASocketFileIsOwnerOnlyInsideAnOwnerOnlyDirectory()
    {
        if (OperatingSystem.IsWindows())
            return;
        var directory = Host.NewDirectory();
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(directory, (UnixFileMode)0b111_101_101); // a careless 0755 parent
        await using var host = await Host.StartAsync(Echo, directory: directory);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(host.Address));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
    }

    [Fact]
    public void AddressForRejectsPathsLongerThanSunPath()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("hitch-abc", ControlChannel.AddressFor("abc", "C:\\whatever"));
            return;
        }
        Assert.EndsWith("control.sock", ControlChannel.AddressFor("abc", "/tmp/short"));
        var error = Assert.Throws<IOException>(() => ControlChannel.AddressFor("abc", "/tmp/" + new string('d', 120)));
        Assert.Contains("too long", error.Message);
    }

    [Fact]
    public async Task ASecondHostOnTheSameWindowsPipeNameFailsLoudly()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await using var host = await Host.StartAsync(Echo);

        await Assert.ThrowsAsync<IOException>(() =>
            ControlChannel.ServeAsync(host.Address, Echo, () => { }, CancellationToken.None));
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        public string Address { get; }
        public Task Serve { get; }
        private readonly string _directory;

        private Host(string address, string directory, Task serve, CancellationTokenSource cts)
            => (Address, _directory, Serve, _cts) = (address, directory, serve, cts);

        public static string NewDirectory() => Path.Combine(Path.GetTempPath(), "hc" + Guid.NewGuid().ToString("N")[..8]);

        public static async Task<Host> StartAsync(Func<PipeRequest, ControlReply> handle,
            CancellationTokenSource? cts = null, string? directory = null)
        {
            directory ??= NewDirectory();
            cts ??= new CancellationTokenSource();
            var address = ControlChannel.AddressFor(Path.GetFileName(directory), directory);
            var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serve = ControlChannel.ServeAsync(address, handle, () => listening.SetResult(), cts.Token);
            await Task.WhenAny(listening.Task, serve).WaitAsync(Patience);
            await (serve.IsFaulted ? serve : listening.Task); // surface startup errors
            return new Host(address, directory, serve, cts);
        }

        public static async Task<Stream> ConnectRawAsync(string address)
        {
            if (OperatingSystem.IsWindows())
            {
                var pipe = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(3000);
                return pipe;
            }
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(address));
            return new NetworkStream(socket, ownsSocket: true);
        }

        public static async Task WriteFrameAsync(Stream stream, string json)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
            payload.CopyTo(frame, 4);
            await stream.WriteAsync(frame);
            await stream.FlushAsync();
        }

        /// <summary>The server ends the conversation: EOF or a reset, soon.</summary>
        public static async Task AssertPeerClosesAsync(Stream stream)
        {
            try { Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5))); }
            catch (IOException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await Serve.WaitAsync(Patience); } catch (Exception) when (!Serve.IsCompletedSuccessfully) { }
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }
}
