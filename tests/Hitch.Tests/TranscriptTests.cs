using System.Text;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class TranscriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hitch-transcript-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private BoundedOutputLog NewLog(long max = BoundedOutputLog.MaxBytes, long retain = BoundedOutputLog.RetainBytes) =>
        new(Path.Combine(_root, "output.log"), max, retain);

    [Fact]
    public async Task TailOfMultiMegabyteLogEqualsFullRenderTail()
    {
        await using var log = NewLog();
        var text = new StringBuilder();
        for (var i = 0; i < 60_000; i++)
            text.Append("\u001b[32mline ").Append(i).Append(" é漢字\u001b[0m\r\n");
        await log.AppendAsync(Encoding.UTF8.GetBytes(text.ToString()));

        Assert.True(text.Length > 1024 * 1024);
        foreach (var limit in new[] { 1, 5, 80, 1000 })
            Assert.Equal(TerminalTextRenderer.Tail(text.ToString(), limit), await log.TailAsync(limit));
    }

    [Fact]
    public async Task WindowStartCuttingUtf8AndEscapeKeepsLaterLinesIntact()
    {
        await using var log = NewLog();
        // Fill so the 64 KB window starts inside a multi-byte character / escape sequence of the first line.
        var head = "\u001b[31;1m" + new string('漢', 30_000) + "\u001b[0m\n";
        var tail = string.Concat(Enumerable.Range(0, 3).Select(i => $"tail {i} é\n"));
        await log.AppendAsync(Encoding.UTF8.GetBytes(head + tail));

        var result = await log.TailAsync(3);
        Assert.Equal("tail 0 é" + Environment.NewLine + "tail 1 é" + Environment.NewLine + "tail 2 é", result);
        Assert.DoesNotContain('\uFFFD', await log.TailAsync(4));
    }

    [Fact]
    public async Task LogWithoutNewlineReturnsValidText()
    {
        await using var log = NewLog();
        await log.AppendAsync(Encoding.UTF8.GetBytes(new string('漢', 100_000)));

        var result = await log.TailAsync(5);
        Assert.NotEmpty(result);
        Assert.DoesNotContain('\uFFFD', result);
    }

    [Fact]
    public async Task ClearWorksBeforeAndAfterWrites()
    {
        await using var log = NewLog();
        await log.ClearAsync();
        Assert.Equal(string.Empty, await log.TailAsync(5));

        await log.AppendAsync(Encoding.UTF8.GetBytes("one\ntwo\n"));
        await log.ClearAsync();
        Assert.Equal(string.Empty, await log.TailAsync(5));

        await log.AppendAsync(Encoding.UTF8.GetBytes("three\n"));
        Assert.Equal("three", await log.TailAsync(5));
    }

    [Fact]
    public async Task CompactionRetainsExactTailAfterFirstNewline()
    {
        // Spans several copy chunks so the forward copy is exercised.
        var line = new string('x', 99) + "\n";
        var content = string.Concat(Enumerable.Range(0, 2000).Select(i => i.ToString("D4") + line[4..]));
        var bytes = Encoding.UTF8.GetBytes(content);
        const long retain = 150_000;
        var path = Path.Combine(_root, "output.log");
        await using (var log = NewLog(max: 190_000, retain: retain))
            await log.AppendAsync(bytes);

        var start = bytes.Length - (int)retain;
        var firstNewline = Array.IndexOf(bytes, (byte)'\n', start);
        Assert.Equal(bytes[(firstNewline + 1)..], await File.ReadAllBytesAsync(path));
    }
}
