using System.Text;
using System.Text.RegularExpressions;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class RingTranscriptTests
{
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>Naive model: all bytes kept; retained = last capacity bytes; a partial first line is dropped.</summary>
    private static string Reference(List<byte> all, int capacity, long from, int lines)
    {
        var start = Math.Max(Math.Max(0, all.Count - capacity), from);
        var oldest = Math.Max(0, all.Count - capacity);
        var span = all.Skip((int)start).ToArray();
        var known = start == 0 || start == from && from >= oldest || start > oldest && all[(int)start - 1] == '\n';
        if (!known)
        {
            var nl = Array.IndexOf(span, (byte)'\n');
            span = nl >= 0 ? span[(nl + 1)..] : span.SkipWhile(b => (b & 0xC0) == 0x80).ToArray();
        }
        return TerminalText.Tail(span, lines, out _);
    }

    [Fact]
    public void EmptyAndSmall()
    {
        var t = new Transcript();
        Assert.Equal("", t.Tail(5));
        t.Append(B("hello\nworld\n"));
        Assert.Equal(Join("hello", "world"), t.Tail(80));
        Assert.Equal("world", t.Tail(1));
        Assert.Equal(Join("hello", "world"), t.Tail(-3 + 80));
        Assert.Equal("world", t.Tail(0)); // clamped to 1
    }

    private static string Join(params string[] l) => string.Join(Environment.NewLine, l);

    [Theory]
    [InlineData(100)]
    [InlineData(777)]
    [InlineData(4096)]
    [InlineData(200_000)]
    public void DifferentialAgainstNaiveReference(int capacity)
    {
        var random = new Random(capacity);
        var t = new Transcript(capacity);
        var all = new List<byte>();
        long mark = 0;
        var n = 0;
        for (var step = 0; step < 150; step++)
        {
            var sb = new StringBuilder();
            var size = random.Next(0, 5) == 0 ? random.Next(0, capacity * 2 + 10) : random.Next(1, 300);
            while (sb.Length < size)
            {
                if (random.Next(8) == 0) sb.Append("\x1b[3").Append(random.Next(8)).Append('m');
                else if (random.Next(10) == 0) sb.Append("é漢");
                sb.Append("line ").Append(n++).Append(random.Next(6) == 0 ? "\r\n" : "\n");
            }
            var chunk = B(sb.ToString());
            t.Append(chunk);
            all.AddRange(chunk);
            if (random.Next(5) == 0) { t.MarkCommandStart(); mark = all.Count; }
            foreach (var lines in new[] { 1, 3, 80 })
            {
                Assert.Equal(Reference(all, capacity, 0, lines), t.Tail(lines));
                Assert.Equal(Reference(all, capacity, mark, lines), t.CommandTail(lines));
            }
        }
    }

    [Fact]
    public void ChunkLargerThanCapacityKeepsItsEnd()
    {
        var t = new Transcript(100);
        t.Append(B("old\n"));
        var big = string.Concat(Enumerable.Range(0, 100).Select(i => $"row{i:000}\n"));
        t.Append(B(big));
        var tail = t.Tail(1000);
        Assert.EndsWith("row099", tail);
        Assert.DoesNotContain("old", tail);
        Assert.DoesNotContain("row000", tail);
    }

    [Fact]
    public void MarkOverwrittenByWraparoundClampsToOldestRetained()
    {
        var t = new Transcript(64);
        t.Append(B("before\nmark here\n"));
        t.MarkCommandStart();
        t.Append(B("after1\n"));
        Assert.Equal("after1", t.CommandTail(10));
        for (var i = 0; i < 20; i++) t.Append(B($"fill {i:00}\n"));
        Assert.Equal(t.Tail(1000), t.CommandTail(1000));
        Assert.EndsWith("fill 19", t.CommandTail(1));
        t.MarkCommandStart();
        Assert.Equal("", t.CommandTail(5));
        t.Append(B("x\n"));
        Assert.Equal("x", t.CommandTail(5));
    }

    [Fact]
    public void WindowStartCuttingAMultiByteCharacterOrLineIsDropped()
    {
        var t = new Transcript(1 << 20);
        t.Append(B("\x1b[31;1m" + new string('漢', 40_000) + "\x1b[0m\n" + "t0 é\nt1 é\nt2 é\n"));
        Assert.Equal(Join("t0 é", "t1 é", "t2 é"), t.Tail(3));
        Assert.DoesNotContain('\uFFFD', t.Tail(4));
        var t2 = new Transcript(1 << 20);
        t2.Append(B(new string('漢', 100_000)));
        Assert.NotEmpty(t2.Tail(5));
        Assert.DoesNotContain('\uFFFD', t2.Tail(5));
    }

    [Fact]
    public void GrowsFromSmallAndMatchesAcrossGrowthBoundaries()
    {
        var t = new Transcript(1 << 20);
        var all = new List<byte>();
        for (var i = 0; i < 6000; i++)
        {
            var c = B($"{i} {new string('z', i % 50)}\n");
            t.Append(c);
            all.AddRange(c);
        }
        Assert.Equal(Reference(all, 1 << 20, 0, 80), t.Tail(80));
        Assert.StartsWith("5920 ", t.Tail(80));
    }

    [Fact]
    public void ConcurrentAppendersAndReadersSeeIntactLines()
    {
        var t = new Transcript(32 * 1024);
        using var cts = new CancellationTokenSource(400);
        var errors = new List<Exception>();
        var line = new Regex(@"^w\d line \d+ [a-z]{5,40}$");
        Task Run(Action a) => Task.Run(() => { try { a(); } catch (Exception e) { lock (errors) errors.Add(e); } });
        var tasks = new List<Task>();
        for (var w = 0; w < 3; w++)
        {
            var id = w;
            tasks.Add(Run(() =>
            {
                for (var n = 0; n == 0 || !cts.IsCancellationRequested; n++)
                    t.Append(B($"w{id} line {n} {new string((char)('a' + n % 26), 5 + n % 30)}\n"));
            }));
        }
        for (var r = 0; r < 2; r++)
            tasks.Add(Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    t.MarkCommandStart();
                    foreach (var l in t.Tail(50).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
                        Assert.Matches(line, l);
                    t.CommandTail(5);
                }
            }));
        Task.WaitAll(tasks.ToArray());
        Assert.Empty(errors);
        Assert.NotEmpty(t.Tail(10));
    }
}
