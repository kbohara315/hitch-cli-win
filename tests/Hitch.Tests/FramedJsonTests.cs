using Hitch.Protocol;
using Xunit;

namespace Hitch.Tests;

public sealed class FramedJsonTests
{
    [Fact]
    public async Task RoundTripsJsonAcrossPartialReads()
    {
        await using var stream = new FragmentingStream();
        var sent = new PipeRequest("send-keys", ["Write-Output hello", "Enter"], Force: true);

        await FramedJson.WriteAsync(stream, sent);
        stream.Position = 0;
        var received = await FramedJson.ReadAsync<PipeRequest>(stream);

        Assert.NotNull(received);
        Assert.Equal(sent.Action, received.Action);
        Assert.Equal(sent.Keys, received.Keys);
        Assert.Equal(sent.Force, received.Force);
    }

    [Fact]
    public async Task RejectsAnInvalidFrameLength()
    {
        await using var stream = new MemoryStream(BitConverter.GetBytes(-1));

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await FramedJson.ReadAsync<PipeRequest>(stream));
    }

    [Fact]
    public async Task ReadsWebDefaultNumberValuesEncodedAsStrings()
    {
        await using var stream = new MemoryStream();
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"action\":\"context\",\"tail\":\"42\"}");
        await stream.WriteAsync(BitConverter.GetBytes(payload.Length));
        await stream.WriteAsync(payload);
        stream.Position = 0;

        var received = await FramedJson.ReadAsync<PipeRequest>(stream);

        Assert.NotNull(received);
        Assert.Equal(42, received.Tail);
    }

    [Fact]
    public async Task WritesHeaderAndPayloadInOneCall()
    {
        var stream = new CountingStream();

        await FramedJson.WriteAsync(stream, new PipeResponse(true, "hi"));

        Assert.Equal(1, stream.Writes);
    }

    [Fact]
    public async Task WireFormatIsCamelCaseAndKeepsNonAsciiUnescaped()
    {
        await using var stream = new MemoryStream();

        await FramedJson.WriteAsync(stream, new PipeResponse(true, SessionId: "s", Output: "caf\u00e9 \"q\"", CommandRunning: true));

        var bytes = stream.ToArray();
        Assert.Equal(bytes.Length - 4, BitConverter.ToInt32(bytes));
        var json = System.Text.Encoding.UTF8.GetString(bytes, 4, bytes.Length - 4);
        Assert.Contains("\"sessionId\":\"s\"", json);
        Assert.Contains("\"commandRunning\":true", json);
        Assert.Contains("caf\u00e9 \\\"q\\\"", json);
    }

    [Fact]
    public async Task RefusesToWriteAnOversizedMessageWithoutWritingAnything()
    {
        var stream = new CountingStream();

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await FramedJson.WriteAsync(stream, new PipeResponse(true, Output: new string('x', 1024 * 1024))));

        Assert.Equal(0, stream.Writes);
    }

    [Fact]
    public async Task RejectsOversizedLengthTruncatedPayloadAndBadJson()
    {
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await FramedJson.ReadAsync<PipeRequest>(new MemoryStream(BitConverter.GetBytes(1024 * 1024 + 1))));
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await FramedJson.ReadAsync<PipeRequest>(new MemoryStream([.. BitConverter.GetBytes(50), .. "{\"a\":"u8.ToArray()])));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await FramedJson.ReadAsync<PipeRequest>(new MemoryStream([.. BitConverter.GetBytes(5), .. "{nope"u8.ToArray()])));
    }

    [Fact]
    public async Task ReadsAFullSizeFrameDeliveredInPieces()
    {
        await using var stream = new FragmentingStream();
        var sent = new PipeResponse(true, Output: new string('y', 1024 * 1024 - 200));
        await FramedJson.WriteAsync(stream, sent);
        stream.Position = 0;

        var received = await FramedJson.ReadAsync<PipeResponse>(stream);

        Assert.Equal(sent.Output, received?.Output);
    }

    private sealed class CountingStream : MemoryStream
    {
        public int Writes { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class FragmentingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
    }
}
