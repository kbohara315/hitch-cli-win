using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace Hitch.Sessions;

/// <summary>
/// Single-pass renderer of raw terminal output (UTF-8 bytes) into plain text lines. Rows live in one flat char buffer;
/// no Regex, no LINQ, no per-line strings except the lines that are returned.
/// </summary>
internal static class TerminalText
{
    /// <summary>The last <paramref name="maxLines"/> non-empty rendered lines joined with Environment.NewLine.
    /// <paramref name="lineCount"/> is the number of non-empty lines found, counted up to maxLines.</summary>
    public static string Tail(ReadOnlySpan<byte> bytes, int maxLines, out int lineCount)
    {
        var r = new Renderer(bytes);
        try
        {
            r.Run();
            return r.Select(Math.Max(1, maxLines), out lineCount);
        }
        finally { r.Dispose(); }
    }

    /// <summary>All non-empty rendered lines.</summary>
    public static string[] Lines(ReadOnlySpan<byte> bytes)
    {
        var text = Tail(bytes, int.MaxValue, out var count);
        if (count == 0) return [];
        return text.Split(Environment.NewLine);
    }

    private const int MaxColumnJump = 4096;
    private const int PoolLimit = 64 * 1024;
    private static readonly SearchValues<byte> Controls = SearchValues.Create(
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 127]);

    private static T[] Rent<T>(int n) => n <= PoolLimit ? ArrayPool<T>.Shared.Rent(n) : GC.AllocateUninitializedArray<T>(n);
    private static void Return<T>(T[] a) { if (a.Length <= PoolLimit) ArrayPool<T>.Shared.Return(a); }

    private ref struct Renderer
    {
        private readonly ReadOnlySpan<byte> _in;
        private char[] _buf;
        private int _bufLen;
        private int[] _rows; // pairs: start, length
        private int _rowCount;
        private int _cr, _cc;
        private bool _inAlt, _sawAlt;

        public Renderer(ReadOnlySpan<byte> input)
        {
            _in = input;
            _buf = Rent<char>(Math.Min(input.Length, 1 << 24) + 64);
            _rows = Rent<int>(64);
            _rowCount = 1;
            _rows[0] = 0; _rows[1] = 0;
        }

        public void Dispose()
        {
            Return(_buf); Return(_rows);
        }

        // ---- row storage -------------------------------------------------------------------------------------

        private void EnsureBuf(int total)
        {
            if (total <= _buf.Length) return;
            var n = (int)Math.Min(Array.MaxLength, Math.Max((long)total, _buf.Length * 2L));
            var next = Rent<char>(n);
            Array.Copy(_buf, next, _bufLen);
            Return(_buf);
            _buf = next;
        }

        private void NewRow()
        {
            if (_cr + 1 < _rowCount) { _cr++; _cc = 0; return; }
            if (_rowCount * 2 + 2 > _rows.Length)
            {
                var next = Rent<int>(_rows.Length * 2);
                Array.Copy(_rows, next, _rowCount * 2);
                Return(_rows);
                _rows = next;
            }
            _rows[_rowCount * 2] = _bufLen;
            _rows[_rowCount * 2 + 1] = 0;
            _rowCount++;
            _cr = _rowCount - 1;
            _cc = 0;
        }

        private void SetLen(int row, int len)
        {
            var start = _rows[row * 2];
            if (start + _rows[row * 2 + 1] == _bufLen) _bufLen = start + len;
            _rows[row * 2 + 1] = len;
        }

        /// <summary>Makes row <paramref name="row"/> the tail of the buffer with room for newLen chars; returns its start.</summary>
        private int Grow(int row, int newLen)
        {
            var start = _rows[row * 2];
            var len = _rows[row * 2 + 1];
            if (start + len != _bufLen)
            {
                EnsureBuf(_bufLen + newLen);
                Array.Copy(_buf, start, _buf, _bufLen, len);
                start = _bufLen;
                _rows[row * 2] = start;
                _bufLen = start + len;
            }
            else EnsureBuf(start + newLen);
            return start;
        }

        /// <summary>Span of n chars at the cursor, padded with blanks up to the cursor. Commit(written) after filling.</summary>
        private Span<char> Prepare(int n)
        {
            var len = _rows[_cr * 2 + 1];
            var start = _rows[_cr * 2];
            if (_cc + n > len) start = Grow(_cr, _cc + n);
            if (_cc > len)
            {
                _buf.AsSpan(start + len, _cc - len).Fill(' ');
                _rows[_cr * 2 + 1] = _cc;
                if (start + len == _bufLen) _bufLen = start + _cc;
            }
            return _buf.AsSpan(start + _cc, n);
        }

        private void Commit(int written)
        {
            var end = _cc + written;
            if (end > _rows[_cr * 2 + 1])
            {
                var start = _rows[_cr * 2];
                _rows[_cr * 2 + 1] = end;
                if (start + end > _bufLen) _bufLen = start + end;
            }
            _cc = end;
        }

        // ---- main loop ---------------------------------------------------------------------------------------

        public void Run()
        {
            var b = _in;
            var i = 0;
            while (i < b.Length)
            {
                if (_inAlt)
                {
                    var e = b[i..].IndexOf((byte)0x1B);
                    if (e < 0) return;
                    i += e;
                    i = Escape(b, i);
                    continue;
                }

                var k = b[i..].IndexOfAny(Controls);
                var run = k < 0 ? b.Length - i : k;
                if (run > 0)
                {
                    var dst = Prepare(run);
                    Utf8.ToUtf16(b.Slice(i, run), dst, out _, out var written, replaceInvalidSequences: true, isFinalBlock: true);
                    Commit(written);
                    i += run;
                    if (k < 0) return;
                }

                switch (b[i])
                {
                    case 0x1B: i = Escape(b, i); break;
                    case (byte)'\r': _cc = 0; i++; break;
                    case (byte)'\n': NewRow(); i++; break;
                    case (byte)'\b': if (_cc > 0) _cc--; i++; break;
                    case (byte)'\t':
                        var n = 8 - _cc % 8;
                        Prepare(n).Fill(' ');
                        Commit(n);
                        i++;
                        break;
                    default: i++; break;
                }
            }
        }

        /// <summary>Handles the escape sequence starting at b[i] == ESC; returns the index after it (b.Length if unterminated).</summary>
        private int Escape(ReadOnlySpan<byte> b, int i)
        {
            if (i + 1 >= b.Length) return b.Length;
            var c = b[i + 1];
            switch (c)
            {
                case (byte)'[': return Csi(b, i + 2);
                case (byte)']': return Str(b, i + 2, bel: true);
                case (byte)'P': case (byte)'_': case (byte)'^': case (byte)'X': return Str(b, i + 2, bel: false);
            }
            if (c >= 0x20 && c <= 0x2F)
            {
                var j = i + 2;
                while (j < b.Length && b[j] >= 0x20 && b[j] <= 0x2F) j++;
                if (j >= b.Length) return b.Length;
                return b[j] >= 0x30 && b[j] <= 0x7E ? j + 1 : j;
            }
            return c >= 0x30 && c <= 0x7E ? i + 2 : i + 1;
        }

        /// <summary>Skips a string body up to ST (ESC \), or BEL for OSC. An ESC that is not ST aborts the string.</summary>
        private static int Str(ReadOnlySpan<byte> b, int j, bool bel)
        {
            var rest = b[j..];
            var e = bel ? rest.IndexOfAny((byte)0x07, (byte)0x1B) : rest.IndexOf((byte)0x1B);
            if (e < 0) return b.Length;
            j += e;
            if (b[j] == 0x07) return j + 1;
            if (j + 1 >= b.Length) return b.Length;
            return b[j + 1] == (byte)'\\' ? j + 2 : j;
        }

        private int Csi(ReadOnlySpan<byte> b, int j)
        {
            var priv = false;
            int p0 = -1, p1 = -1, idx = 0, cur = -1;
            var alt = false;
            if (j < b.Length && b[j] >= 0x3C && b[j] <= 0x3F) { priv = true; j++; }
            for (; j < b.Length; j++)
            {
                var c = b[j];
                if (c >= (byte)'0' && c <= (byte)'9')
                {
                    cur = cur < 0 ? c - '0' : Math.Min(cur * 10 + (c - '0'), 1_000_000);
                }
                else if (c == (byte)';' || c == (byte)':')
                {
                    EndParam();
                    cur = -1;
                    idx++;
                }
                else if (c >= 0x20 && c <= 0x3F) { /* intermediates and other parameter bytes */ }
                else if (c >= 0x40 && c <= 0x7E)
                {
                    EndParam();
                    Apply(c, priv, p0, p1, alt);
                    return j + 1;
                }
                else return j; // control or non-ASCII byte aborts the sequence
            }
            return b.Length;

            void EndParam()
            {
                if (idx == 0) p0 = cur;
                else if (idx == 1) p1 = cur;
                if (cur is 1049 or 1047 or 47) alt = true;
            }
        }

        private void Apply(byte final, bool priv, int p0, int p1, bool alt)
        {
            if (priv)
            {
                if (!alt) return;
                if (final == (byte)'h') { _inAlt = true; _sawAlt = true; }
                else if (final == (byte)'l')
                {
                    if (_inAlt) _inAlt = false;
                    else if (!_sawAlt) { _rowCount = 1; _rows[0] = 0; _rows[1] = 0; _bufLen = 0; _cr = _cc = 0; } // all before was the alt screen
                }
                return;
            }
            if (_inAlt) return;

            var n = p0 <= 0 ? 1 : p0;
            var len = _rows[_cr * 2 + 1];
            switch (final)
            {
                case (byte)'K':
                    switch (p0)
                    {
                        case 0 or -1: if (_cc < len) SetLen(_cr, _cc); break;
                        case 1:
                            if (_cc + 1 >= len) SetLen(_cr, 0);
                            else _buf.AsSpan(_rows[_cr * 2], _cc + 1).Fill(' ');
                            break;
                        case 2: SetLen(_cr, 0); break;
                    }
                    break;
                case (byte)'C': if (_cc < MaxColumnJump) _cc = Math.Min(_cc + Math.Min(n, MaxColumnJump), MaxColumnJump); break;
                case (byte)'D': _cc = Math.Max(0, _cc - n); break;
                case (byte)'G': _cc = Math.Min(n - 1, MaxColumnJump); break;
                case (byte)'A': _cr = Math.Max(0, _cr - n); break;
                case (byte)'B': _cr = Math.Min(_rowCount - 1, _cr + Math.Min(n, _rowCount)); break;
                case (byte)'P':
                    if (_cc < len)
                    {
                        var del = Math.Min(n, len - _cc);
                        var s = _rows[_cr * 2];
                        _buf.AsSpan(s + _cc + del, len - _cc - del).CopyTo(_buf.AsSpan(s + _cc));
                        SetLen(_cr, len - del);
                    }
                    break;
                case (byte)'@':
                    if (_cc < len)
                    {
                        var ins = Math.Min(n, MaxColumnJump);
                        var s = Grow(_cr, len + ins);
                        _buf.AsSpan(s + _cc, len - _cc).CopyTo(_buf.AsSpan(s + _cc + ins));
                        _buf.AsSpan(s + _cc, ins).Fill(' ');
                        _rows[_cr * 2 + 1] = len + ins;
                        _bufLen = s + len + ins;
                    }
                    break;
                case (byte)'X':
                    if (_cc < len) _buf.AsSpan(_rows[_cr * 2] + _cc, Math.Min(n, len - _cc)).Fill(' ');
                    break;
                case (byte)'J':
                    if (p0 <= 0)
                    {
                        if (_cc < len) SetLen(_cr, _cc);
                        if (_rowCount > _cr + 1) _rowCount = _cr + 1;
                    }
                    break;
                case (byte)'H': case (byte)'f':
                    // ConPTY starts new rows with ESC[row;1H; absolute rows cannot be mapped, but do not run text together.
                    if ((p1 <= 1) && _cc != 0) NewRow();
                    break;
            }
        }

        // ---- result ------------------------------------------------------------------------------------------

        public string Select(int maxLines, out int count)
        {
            count = 0;
            var first = _rowCount;
            var total = 0;
            for (var r = _rowCount - 1; r >= 0 && count < maxLines; r--)
            {
                var n = _buf.AsSpan(_rows[r * 2], _rows[r * 2 + 1]).TrimEnd().Length;
                if (n == 0) continue;
                count++;
                first = r;
                total += n;
            }
            if (count == 0) return string.Empty;
            total += (count - 1) * Environment.NewLine.Length;
            return string.Create(total, (buf: _buf, rows: _rows, first: first, end: _rowCount), static (dst, s) =>
            {
                var wrote = false;
                for (var r = s.first; r < s.end; r++)
                {
                    var line = s.buf.AsSpan(s.rows[r * 2], s.rows[r * 2 + 1]).TrimEnd();
                    if (line.Length == 0) continue;
                    if (wrote) { Environment.NewLine.CopyTo(dst); dst = dst[Environment.NewLine.Length..]; }
                    wrote = true;
                    line.CopyTo(dst);
                    var piece = dst[..line.Length];
                    for (var x = piece.IndexOfAnyInRange('\uD800', '\uDFFF'); x >= 0 && x < piece.Length; x++)
                    {
                        var ch = piece[x];
                        if (char.IsHighSurrogate(ch) && x + 1 < piece.Length && char.IsLowSurrogate(piece[x + 1])) { x++; continue; }
                        if (char.IsSurrogate(ch)) piece[x] = '\uFFFD';
                    }
                    dst = dst[line.Length..];
                }
            });
        }
    }
}
