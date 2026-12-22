namespace Hitch.Sessions;

public sealed class BoundedOutputLog : IAsyncDisposable
{
    public const long MaxBytes = 32 * 1024 * 1024;
    public const long RetainBytes = 28 * 1024 * 1024;
    private const long MaxTailWindow = 1024 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly long _retainBytes;
    private FileStream? _stream;
    private bool _disposed;

    public BoundedOutputLog(string path, long maxBytes = MaxBytes, long retainBytes = RetainBytes)
    {
        if (maxBytes <= 0 || retainBytes <= 0 || retainBytes > maxBytes)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _path = path;
        _maxBytes = maxBytes;
        _retainBytes = retainBytes;
    }

    public async Task AppendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var stream = GetWriter();
            stream.Position = stream.Length;
            await stream.WriteAsync(bytes, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            if (stream.Length <= _maxBytes)
                return;

            await CompactAsync(stream, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            GetWriter().SetLength(0);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> TailAsync(int limit, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var file = _stream is null && File.Exists(_path)
                ? File.OpenHandle(_path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous)
                : null;
            var handle = _stream?.SafeFileHandle ?? file;
            if (handle is null)
                return string.Empty;

            var length = RandomAccess.GetLength(handle);
            for (var window = 64L * 1024; ; window *= 2)
            {
                var start = Math.Max(0, length - window);
                var bytes = new byte[length - start];
                var read = 0;
                while (read < bytes.Length)
                {
                    var count = await RandomAccess.ReadAsync(handle, bytes.AsMemory(read), start + read, cancellationToken);
                    if (count == 0)
                        break;
                    read += count;
                }

                var skip = 0;
                if (start > 0)
                {
                    // Window starts mid-line: drop the partial line so no UTF-8 character or escape is cut.
                    var newline = Array.IndexOf(bytes, (byte)'\n', 0, read);
                    skip = newline >= 0 ? newline + 1 : 0;
                    while (newline < 0 && skip < read && (bytes[skip] & 0xC0) == 0x80)
                        skip++;
                }

                var lines = TerminalTextRenderer.Lines(System.Text.Encoding.UTF8.GetString(bytes, skip, read - skip));
                if (lines.Length >= limit || start == 0 || window >= MaxTailWindow)
                    return string.Join(Environment.NewLine, lines.TakeLast(limit));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // Copies the retained tail to the file start in small chunks (forward copy, so source stays ahead of destination).
    private async Task CompactAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var length = stream.Length;
        var start = length - Math.Min(_retainBytes, length);
        var buffer = new byte[64 * 1024];
        var source = start;
        var found = -1L;
        while (found < 0 && source < length)
        {
            stream.Position = source;
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - source)), cancellationToken);
            if (count == 0)
                break;
            var index = Array.IndexOf(buffer, (byte)'\n', 0, count);
            if (index >= 0)
                found = source + index;
            source += count;
        }

        source = found >= 0 ? found + 1 : start;
        var destination = 0L;
        while (source < length)
        {
            stream.Position = source;
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - source)), cancellationToken);
            if (count == 0)
                break;
            stream.Position = destination;
            await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            source += count;
            destination += count;
        }
        stream.SetLength(destination);
        await stream.FlushAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_stream is not null)
            {
                await _stream.FlushAsync();
                await _stream.DisposeAsync();
                _stream = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private FileStream GetWriter()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stream is not null)
            return _stream;

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, FileOptions.Asynchronous);
        _stream.Position = _stream.Length;
        return _stream;
    }
}
