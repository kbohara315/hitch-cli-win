using System.Buffers;

namespace Hitch.Sessions;

/// <summary>The recent output of a shared session, held in memory only. Thread-safe.</summary>
internal sealed class Transcript(int capacity = 1024 * 1024)
{
    private const int InitialSize = 64 * 1024;
    private const int PoolLimit = 128 * 1024;
    private readonly Lock _gate = new();
    private readonly int _capacity = Math.Max(1, capacity);
    private byte[] _buf = [];
    private long _total; // absolute position of the end; the buffer holds the last min(_total, _buf.Length) bytes
    private long _mark;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        lock (_gate)
        {
            if (bytes.Length >= _capacity)
            {
                // Everything retained is replaced; only the end of the chunk survives.
                if (_buf.Length != _capacity) _buf = new byte[_capacity];
                _total += bytes.Length - _capacity;
                bytes = bytes[^_capacity..];
            }
            else if (_buf.Length < _capacity && _total + bytes.Length > _buf.Length)
            {
                var size = (long)Math.Max(InitialSize, _buf.Length * 2);
                while (size < _total + bytes.Length) size *= 2;
                var next = new byte[Math.Min(size, _capacity)];
                _buf.AsSpan(0, (int)_total).CopyTo(next); // not wrapped yet: data is [0, _total)
                _buf = next;
            }

            var at = (int)(_total % _buf.Length);
            var first = Math.Min(bytes.Length, _buf.Length - at);
            bytes[..first].CopyTo(_buf.AsSpan(at));
            if (first < bytes.Length) bytes[first..].CopyTo(_buf);
            _total += bytes.Length;
        }
    }

    /// <summary>Marks the current end as the start of the active command's output.</summary>
    public void MarkCommandStart()
    {
        lock (_gate) _mark = _total;
    }

    /// <summary>Bytes received so far. Pass it to TailSince to read only what came later.</summary>
    public long Position { get { lock (_gate) return _total; } }

    /// <summary>The visible text after the last newline, or null. A program that asks a question leaves one.</summary>
    public string? UnfinishedLine
    {
        get
        {
            Span<byte> end = stackalloc byte[512];
            lock (_gate)
            {
                end = end[..(int)Math.Min(end.Length, Math.Min(_total, _buf.Length))];
                for (var i = 0; i < end.Length; i++) end[i] = _buf[(int)((_total - end.Length + i) % _buf.Length)];
            }
            var text = TerminalText.Tail(end[(end.LastIndexOf((byte)'\n') + 1)..], 1, out _).Trim();
            return text.Length > 0 ? text : null;
        }
    }

    /// <summary>Last rendered non-empty lines, joined with Environment.NewLine. lines is clamped to 1..1000.</summary>
    public string Tail(int lines) => Render(lines, null);

    /// <summary>Like Tail, but only output since the last MarkCommandStart.</summary>
    public string CommandTail(int lines)
    {
        long mark;
        lock (_gate) mark = _mark;
        return Render(lines, mark);
    }

    /// <summary>Like Tail, but only output after a Position.</summary>
    public string TailSince(int lines, long position) => Render(lines, position);

    private string Render(int lines, long? from)
    {
        lines = Math.Clamp(lines, 1, 1000);
        for (var window = 64L * 1024; ; window *= 2)
        {
            byte[] copy;
            var length = 0;
            var covered = false;
            var lineStart = false;
            var pooled = false;
            lock (_gate)
            {
                var oldest = _total - Math.Min(_total, _buf.Length);
                var low = Math.Clamp(from ?? oldest, oldest, _total);
                var start = Math.Max(low, _total - window);
                covered = start == low;
                lineStart = start == 0 || start == from || (start > oldest && _buf[(int)((start - 1) % _buf.Length)] == (byte)'\n');
                length = (int)(_total - start);
                pooled = length <= PoolLimit;
                copy = pooled ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
                if (length > 0)
                {
                    var at = (int)(start % _buf.Length);
                    var first = Math.Min(length, _buf.Length - at);
                    _buf.AsSpan(at, first).CopyTo(copy);
                    _buf.AsSpan(0, length - first).CopyTo(copy.AsSpan(first));
                }
            }

            try
            {
                var span = copy.AsSpan(0, length);
                if (!lineStart)
                {
                    var newline = span.IndexOf((byte)'\n');
                    if (newline >= 0) span = span[(newline + 1)..];
                    else
                    {
                        var skip = 0;
                        while (skip < span.Length && (span[skip] & 0xC0) == 0x80) skip++;
                        span = span[skip..];
                    }
                }

                var text = TerminalText.Tail(span, lines, out var count);
                if (count >= lines || covered) return text;
            }
            finally
            {
                if (pooled) ArrayPool<byte>.Shared.Return(copy);
            }
        }
    }
}
