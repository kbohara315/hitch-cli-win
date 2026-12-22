using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Hitch.Protocol;

/// <summary>Wire format: 4-byte little-endian length, then camelCase UTF-8 JSON of at most 1 MiB.</summary>
public static class FramedJson
{
    internal const int MaxMessageBytes = 1024 * 1024;
    private const int HeaderBytes = sizeof(int);
    private const int FirstReadBytes = 16 * 1024;
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Header and payload go out in one write, so a frame is never torn by a concurrent writer.</summary>
    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken = default)
    {
        var frame = Frame(message);
        if (frame.WrittenCount - HeaderBytes > MaxMessageBytes)
            throw new InvalidDataException("IPC message exceeds the 1 MiB limit.");
        await stream.WriteAsync(frame.WrittenMemory, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>Null when the peer closed before sending anything. Throws InvalidDataException for a bad frame.</summary>
    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderBytes];
        var read = 0;
        while (read < HeaderBytes)
        {
            var amount = await stream.ReadAsync(header.AsMemory(read), cancellationToken);
            if (amount == 0)
            {
                if (read == 0)
                    return default;
                throw new EndOfStreamException("IPC message ended inside its header.");
            }
            read += amount;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessageBytes)
            throw new InvalidDataException($"Invalid IPC message length: {length}.");

        // Grow with the data actually received: a peer that only claims 1 MiB does not make us allocate it.
        var payload = new byte[Math.Min(length, FirstReadBytes)];
        var filled = 0;
        while (filled < length)
        {
            if (filled == payload.Length)
                Array.Resize(ref payload, Math.Min(length, payload.Length * 2));
            var amount = await stream.ReadAsync(payload.AsMemory(filled), cancellationToken);
            if (amount == 0)
                throw new EndOfStreamException("IPC message ended inside its payload.");
            filled += amount;
        }
        return Decode<T>(payload);
    }

    /// <summary>Size of the JSON payload; a message fits one frame when this is at most MaxMessageBytes.</summary>
    internal static int PayloadSize<T>(T message) => Frame(message).WrittenCount - HeaderBytes;

    private static T? Decode<T>(byte[] payload)
    {
        try { return JsonSerializer.Deserialize(payload, JsonFor<T>()); }
        catch (JsonException exception) { throw new InvalidDataException("IPC message is not valid JSON.", exception); }
    }

    private static ArrayBufferWriter<byte> Frame<T>(T message)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        buffer.Advance(HeaderBytes);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            JsonSerializer.Serialize(writer, message, JsonFor<T>());
        BinaryPrimitives.WriteInt32LittleEndian(MemoryMarshal.AsMemory(buffer.WrittenMemory).Span, buffer.WrittenCount - HeaderBytes);
        return buffer;
    }

    private static JsonTypeInfo<T> JsonFor<T>() =>
        (JsonTypeInfo<T>?)HitchJsonContext.Wire.GetTypeInfo(typeof(T))
        ?? throw new NotSupportedException($"IPC JSON type {typeof(T)} is not registered.");
}
