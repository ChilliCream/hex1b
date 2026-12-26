using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using System.Threading.Channels;
using Hex1b.Automation;
using Hex1b.Diagnostics;
using Hex1b.Sixel;
using Hex1b.Theming;
using Hex1b.Tokens;

namespace Hex1b.Tests;

/// <summary>
/// Plain text at the start of a raw chunk skips the tokens. A workload filter needs the tokens, so a terminal
/// with one is the reference: both must show the same screen and count the same tokens after every chunk.
/// </summary>
[TestClass]
public class PlainOutputTests
{
    [TestMethod]
    [DataRow("one\r\ntwo three four five\nsix\r\n\r\nseven\r\neight\r\nnine", DisplayName = "wrap and scroll")]
    [DataRow("\x1b[31mred\r\nline\r\n\x1b[0mplain\r\nabc", DisplayName = "colors")]
    [DataRow("ae\u0301b\r\nnext\u0301\r\n\u754c\u754c\rabc\r\nabcdefghijk\u754c", DisplayName = "combining and wide")]
    [DataRow("\U0001f469\u200dab\r\nc\u007fd\u0001e\r\nf", DisplayName = "joiner and other controls")]
    [DataRow("a\tb\bc\r\nd", DisplayName = "tab and backspace")]
    [DataRow("\x1b(0lqk\r\nx x\r\n\x1b(Babc\r\n", DisplayName = "line drawing charset")]
    [DataRow("abc\r\x1b[4hXY\r\nZ\r\n\x1b[4lw", DisplayName = "insert mode")]
    [DataRow("\x1b]8;;https://example.test\alink\r\nmore\x1b]8;;\arest\r\n", DisplayName = "hyperlink")]
    [DataRow("\x1b[20hab\ncd\nef\n\x1b[?7labcdefghijklmnop\r\nq", DisplayName = "newline mode without wraparound")]
    [DataRow("\x1b[?69h\x1b[3;8sabcdefgh\r\nij\r\nkl\r\nmn\r\n", DisplayName = "horizontal margins")]
    [DataRow("\x1b]2;ti\r\ntle\atext\r\nmore", DisplayName = "line break inside OSC")]
    [DataRow("\x1bP1+r54\r\n4e\x1b\\text\r\nmore", DisplayName = "line break inside DCS")]
    public async Task Output_EverySplit_MatchesTokenPath(string output)
    {
        var bytes = Encoding.UTF8.GetBytes(output);
        for (var split = 1; split <= bytes.Length; split++)
        {
            // The final mark must join the last printed cell, whichever path printed it.
            await AssertMatchesTokenPathAsync(
                $"split {split}", bytes[..split], bytes[split..], Encoding.UTF8.GetBytes("\u0301z"));
        }
    }

    [TestMethod]
    public async Task Output_PlainChunksAfterUnfinishedInput_MatchesTokenPath()
    {
        await AssertMatchesTokenPathAsync("unfinished UTF-8",
            [0x41, 0xe2, 0x94], "bc\r\nd"u8.ToArray(), [0xe0, 0x80], "e\r\n"u8.ToArray(), [0xf0, 0x1b], "[1mx\r\n"u8.ToArray());
        await AssertMatchesTokenPathAsync("oversized program status",
            Encoding.ASCII.GetBytes("\x1b]7501;" + new string('x', TerminalProgramStatusCodec.MaximumSequenceBytes + 1)),
            "discarded\r\n"u8.ToArray(), "\x1b\\shown\r\n"u8.ToArray(), "next\r\n"u8.ToArray());
    }

    [TestMethod]
    [DataRow(255)]
    [DataRow(256)]
    [DataRow(257)]
    public async Task Output_LongPlainLinesWithCrAndLfNearChunkBoundary_MatchesTokenPath(int length)
    {
        var first = new string('x', length - 1) + "!";
        var second = new string('y', length - 1) + "?";
        var output = first + "\r" + second + "\nN\r\nend";

        await AssertMatchesTokenPathAsync("long lines", Encoding.ASCII.GetBytes(output));
    }

    [TestMethod]
    [DataRow(4, 15, 257, DisplayName = "256-byte split")]
    [DataRow(2, 1, 82, DisplayName = "first cell after pending wrap")]
    public async Task Output_PlainChunkOverAdjustedWidthGrapheme_KeepsOverwrittenAscii(int row, int column, int length)
    {
        const string grapheme = "\u0E01\u0E33";
        var x = column - 1;
        var y = row - 1;
        await using var observed = new ObservedTerminal(width: 80, height: 5);
        await observed.WriteAsync(Encoding.UTF8.GetBytes($"\x1b[{row};{column}H{grapheme}\x1b[H"));
        using (var before = observed.Terminal.CreateSnapshot())
        {
            Assert.AreEqual(grapheme, before.GetCell(x, y).Character);
            Assert.AreEqual("", before.GetCell(x + 1, y).Character);
        }

        await observed.WriteAsync(Encoding.ASCII.GetBytes(new string('x', length)));

        using var after = observed.Terminal.CreateSnapshot();
        Assert.AreEqual("x", after.GetCell(x, y).Character);
        Assert.AreEqual("x", after.GetCell(x + 1, y).Character);
    }

    [TestMethod]
    [DataRow("\u754c", 255, "", "x ", DisplayName = "CJK head, plain output")]
    [DataRow("\u754c", 254, "\u00e9", "\u00e9 ", DisplayName = "CJK head, general grapheme printing")]
    [DataRow("\u754c", 253, "\x1b[2b", "x ", DisplayName = "CJK head, repeat character")]
    [DataRow("\u0E01\u0E33", 255, "", "x ", DisplayName = "adjusted-width head, plain output")]
    [DataRow("\u0E01\u0E33", 256, "", "xx", DisplayName = "adjusted-width head, exact chunk boundary")]
    [DataRow("\u0E01\u0E33", 257, "", "xx", DisplayName = "adjusted-width head, 256-byte split")]
    [DataRow("\u0E01\u0E33", 254, "\u00e9", "\u00e9 ", DisplayName = "adjusted-width head, general grapheme printing")]
    [DataRow("\u0E01\u0E33", 253, "\x1b[2b", "x ", DisplayName = "adjusted-width head, repeat character")]
    public async Task Output_OverWideHeadSplitByMarginScroll_KeepsOverwrittenText(
        string grapheme, int asciiLength, string suffix, string expected)
    {
        await using var observed = new ObservedTerminal(width: 80, height: 5);
        // Scroll the continuation in column 16 up from row 5 without moving the head in column 15.
        var setup = $"\x1b[4;15H{grapheme}\x1b[5;15H{grapheme}\x1b[4;5r\x1b[?69h\x1b[16;80s\x1b[1S\x1b[?69l\x1b[r\x1b[H";
        await observed.WriteAsync(Encoding.UTF8.GetBytes(setup));
        using (var before = observed.Terminal.CreateSnapshot())
        {
            var head = before.GetCell(14, 3);
            var continuation = before.GetCell(15, 3);
            Assert.AreEqual(grapheme, head.Character);
            Assert.AreEqual("", continuation.Character);
            Assert.AreNotEqual(head.Sequence, continuation.Sequence);
        }

        await observed.WriteAsync(Encoding.UTF8.GetBytes(new string('x', asciiLength) + suffix));

        using var after = observed.Terminal.CreateSnapshot();
        Assert.AreEqual(expected[..1], after.GetCell(14, 3).Character);
        Assert.AreEqual(expected[1..], after.GetCell(15, 3).Character);
    }

    [TestMethod]
    [DataRow("a", 256, "", "x", " ", DisplayName = "exact chunk boundary")]
    [DataRow("a", 257, "", "x", "x", DisplayName = "256-byte split")]
    [DataRow("\u00e9", 300, "", "x", "x", DisplayName = "non-ASCII narrow head")]
    [DataRow("a", 255, "\u00e9", "\u00e9", " ", DisplayName = "per-cell overwrite of the orphan")]
    public async Task Output_OverOrphanedContinuationFromMarginScroll_KeepsPrecedingText(
        string narrow, int asciiLength, string suffix, string replacement, string following)
    {
        await using var observed = new ObservedTerminal(width: 80, height: 5);
        var setup = $"\x1b[4;15H{narrow}\x1b[5;15H\u754c\x1b[4;5r\x1b[?69h\x1b[16;80s\x1b[1S\x1b[?69l\x1b[r\x1b[H";
        await observed.WriteAsync(Encoding.UTF8.GetBytes(setup));
        using (var before = observed.Terminal.CreateSnapshot())
        {
            Assert.AreEqual(narrow, before.GetCell(14, 3).Character);
            Assert.AreEqual("", before.GetCell(15, 3).Character);
        }

        await observed.WriteAsync(Encoding.UTF8.GetBytes(new string('x', asciiLength) + suffix));

        using var after = observed.Terminal.CreateSnapshot();
        Assert.AreEqual("x", after.GetCell(13, 3).Character);
        Assert.AreEqual("x", after.GetCell(14, 3).Character);
        Assert.AreEqual(replacement, after.GetCell(15, 3).Character);
        Assert.AreEqual(following, after.GetCell(16, 3).Character);
    }

    [TestMethod]
    [DataRow(256)]
    [DataRow(257)]
    public async Task Output_OverDeletedSixelAtChunkBoundary_KeepsPrecedingText(int length)
    {
        await using var observed = new ObservedTerminal(width: 80, height: 6);
        observed.Terminal.SetSixelCellMetrics(new SixelCellMetrics(
            1, 6, SixelCellMetricsSource.Direct, SixelCellMetricsReliability.Authoritative));
        await observed.WriteAsync("\x1b[48;2;0;0;255m\x1b[4;15H\x1bPq#1;2;100;0;0#1!3~\x1b\\"u8.ToArray());
        Assert.IsNotNull(observed.Terminal.GetSixelDataAt(14, 4));
        await observed.WriteAsync("\x1b[0m\x1b[4;1H\x1b[M\x1b[H"u8.ToArray());
        Assert.AreEqual(0, observed.Terminal.SixelPlacementCount);
        using (var before = observed.Terminal.CreateSnapshot())
        {
            Assert.AreEqual("", before.GetCell(14, 3).Character);
            Assert.AreEqual("", before.GetCell(15, 3).Character);
        }

        await observed.WriteAsync(Encoding.ASCII.GetBytes(new string('x', length)));

        using var after = observed.Terminal.CreateSnapshot();
        Assert.AreEqual("x", after.GetCell(13, 3).Character);
        Assert.AreEqual("x", after.GetCell(14, 3).Character);
        Assert.AreEqual("x", after.GetCell(15, 3).Character);
        var next = after.GetCell(16, 3);
        Assert.AreEqual(length == 256 ? "" : "x", next.Character);
        if (length == 256)
            Assert.AreEqual(Hex1bColor.FromRgb(0, 0, 255), next.Background);
    }

    [TestMethod]
    [DataRow(true, "X", 2, "X", DisplayName = "plain output, active placement")]
    [DataRow(true, "\u00e9", 2, "\u00e9", DisplayName = "per-cell printing, active placement")]
    [DataRow(true, "\x1b[2b", 1, "X", DisplayName = "REP, active placement")]
    [DataRow(false, "X", 2, "X", DisplayName = "plain output, deleted placement")]
    [DataRow(false, "\u00e9", 2, "\u00e9", DisplayName = "per-cell printing, deleted placement")]
    [DataRow(false, "\x1b[2b", 1, "X", DisplayName = "REP, deleted placement")]
    public async Task Output_BeforeSixelThatCutAdjustedWidthGrapheme_PreservesAdjacentCell(
        bool active, string output, int startColumn, string expected)
    {
        await using var observed = new ObservedTerminal(width: 80, height: 5);
        observed.Terminal.SetSixelCellMetrics(new SixelCellMetrics(
            1, 6, SixelCellMetricsSource.Direct, SixelCellMetricsReliability.Authoritative));
        // The graphic covers the tail in column 3 and the other head in column 5.
        await observed.WriteAsync("\x1b[2;2H\u0E01\u0E33\x1b[2;5H\u0E01\u0E33\x1b[4;1HX"u8.ToArray());
        using (var text = observed.Terminal.CreateSnapshot())
        {
            Assert.AreEqual("", text.GetCell(2, 1).Character);
            Assert.AreEqual("", text.GetCell(5, 1).Character);
        }
        await observed.WriteAsync("\x1b[48;2;0;0;255m\x1b[1;3H\x1bPq#1;2;100;0;0#1!3~\x1b\\"u8.ToArray());
        Assert.IsNotNull(observed.Terminal.GetSixelDataAt(2, 1));
        if (!active)
            await observed.WriteAsync("\x1b[1;1H\x1b[M"u8.ToArray());
        var row = active ? 2 : 1;
        await observed.WriteAsync(Encoding.ASCII.GetBytes($"\x1b[0m\x1b[{row};{startColumn}H"));
        Assert.AreEqual(active ? 1 : 0, observed.Terminal.SixelPlacementCount);
        using (var before = observed.Terminal.CreateSnapshot())
        {
            Assert.AreEqual("", before.GetCell(2, row - 1).Character);
            Assert.AreEqual(Hex1bColor.FromRgb(0, 0, 255), before.GetCell(2, row - 1).Background);
        }

        await observed.WriteAsync(Encoding.UTF8.GetBytes(output));

        using var after = observed.Terminal.CreateSnapshot();
        Assert.AreEqual(expected, after.GetCell(1, row - 1).Character);
        Assert.AreEqual("", after.GetCell(2, row - 1).Character);
        Assert.AreEqual(Hex1bColor.FromRgb(0, 0, 255), after.GetCell(2, row - 1).Background);
        Assert.AreEqual(active, observed.Terminal.GetSixelDataAt(2, row - 1) is not null);
        Assert.AreEqual(" ", after.GetCell(5, row - 1).Character);
    }

    [TestMethod]
    [DataRow(true, "", DisplayName = "preserves deleted Sixel placeholder")]
    [DataRow(false, " ", DisplayName = "clears CJK continuation")]
    public async Task Output_ShrinkWideGraphemeAfterMarginScroll_OnlyClearsGraphemeContinuation(
        bool sixelPlaceholder, string expected)
    {
        var blue = Hex1bColor.FromRgb(0, 0, 255);
        await using var observed = new ObservedTerminal(width: 80, height: 5);
        if (sixelPlaceholder)
        {
            observed.Terminal.SetSixelCellMetrics(new SixelCellMetrics(
                1, 6, SixelCellMetricsSource.Direct, SixelCellMetricsReliability.Authoritative));
            await observed.WriteAsync("\x1b[48;2;0;0;255m\x1b[1;16H\x1bPq#1;2;100;0;0#1!3~-!3~\x1b\\"u8.ToArray());
            Assert.IsNotNull(observed.Terminal.GetSixelDataAt(15, 1));
            await observed.WriteAsync("\x1b[1;1H\x1b[M"u8.ToArray());
            Assert.AreEqual(0, observed.Terminal.SixelPlacementCount);
        }
        else
        {
            await observed.WriteAsync("\x1b[48;2;0;0;255m\x1b[1;15H\u754c"u8.ToArray());
        }

        await observed.WriteAsync("\x1b[0m\x1b[2;15H\u2614"u8.ToArray());
        // Scroll column 16 down over the umbrella's tail, leaving its head outside the margins.
        await observed.WriteAsync("\x1b[1;2r\x1b[?69h\x1b[16;80s\x1b[1T\x1b[?69l\x1b[r"u8.ToArray());
        using (var before = observed.Terminal.CreateSnapshot())
        {
            Assert.AreEqual("\u2614", before.GetCell(14, 1).Character);
            Assert.AreEqual("", before.GetCell(15, 1).Character);
            Assert.AreEqual(blue, before.GetCell(15, 1).Background);
        }

        await observed.WriteAsync("\uFE0E"u8.ToArray());

        using var after = observed.Terminal.CreateSnapshot();
        Assert.AreEqual("\u2614\uFE0E", after.GetCell(14, 1).Character);
        Assert.AreEqual(expected, after.GetCell(15, 1).Character);
        Assert.AreEqual(sixelPlaceholder ? blue : (Hex1bColor?)null, after.GetCell(15, 1).Background);
    }

    [TestMethod]
    public async Task Output_PlainStartOfChunk_IsAppliedAndCapturedWithTheRest()
    {
        const string output = "one\r\ntwo\r\n\x1b[31mred";
        await using var observed = new ObservedTerminal();
        var invalidations = new ConcurrentQueue<bool>();
        observed.Terminal.PresentationInvalidated += () =>
        {
            using var snapshot = observed.Terminal.CreateSnapshot();
            invalidations.Enqueue(snapshot.ContainsText("one") && snapshot.ContainsText("red"));
        };

        await observed.WriteAsync(Encoding.ASCII.GetBytes(output));
        Assert.IsTrue(TestSeq.Single(invalidations));

        var captured = new ConcurrentQueue<string>();
        await using var capture = await observed.Terminal.BeginCaptureAsync((item, _) =>
        {
            if (item.Kind == TerminalCaptureEventKind.Output)
                captured.Enqueue(item.Output);
            return ValueTask.CompletedTask;
        }, TestContext.Current.CancellationToken);
        await observed.WriteAsync(Encoding.ASCII.GetBytes(output));
        using var final = await capture.DetachAsync(TestContext.Current.CancellationToken);
        Assert.AreEqual(output, TestSeq.Single(captured));
    }

    private static async Task AssertMatchesTokenPathAsync(string message, params byte[][] chunks)
    {
        using var filter = new AsciinemaRecorder();
        await using var reference = new ObservedTerminal(filter);
        await using var observed = new ObservedTerminal();

        for (var index = 0; index < chunks.Length; index++)
        {
            // An empty output item is EOF.
            if (chunks[index].Length == 0)
                continue;
            await reference.WriteAsync(chunks[index]);
            await observed.WriteAsync(chunks[index]);
            AssertSameState(reference.Terminal, observed.Terminal, $"{message}, chunk {index}");
        }
        TestSeq.AreEqual(reference.TokenCounts, observed.TokenCounts, message);
    }

    private static void AssertSameState(Hex1bTerminal reference, Hex1bTerminal observed, string message)
    {
        using var expected = reference.CreateSnapshot(20);
        using var actual = observed.CreateSnapshot(20);
        Assert.AreEqual(expected.Height, actual.Height, message);
        Assert.AreEqual(expected.CursorX, actual.CursorX, message);
        Assert.AreEqual(expected.CursorY, actual.CursorY, message);
        Assert.AreEqual(reference.PendingWrap, observed.PendingWrap, message);
        for (var row = 0; row < expected.Height; row++)
        {
            for (var column = 0; column < expected.Width; column++)
            {
                var a = expected.GetCell(column, row);
                var b = actual.GetCell(column, row);
                var position = $"{message}, ({column},{row})";
                Assert.AreEqual(a.Character, b.Character, position);
                Assert.AreEqual(a.Attributes, b.Attributes, position);
                Assert.AreEqual(a.Foreground, b.Foreground, position);
                Assert.AreEqual(a.Background, b.Background, position);
                Assert.AreEqual(a.HyperlinkData?.Uri, b.HyperlinkData?.Uri, position);
            }
        }
    }

    private sealed class ObservedTerminal : IAsyncDisposable
    {
        private readonly ChunkWorkload _workload = new();
        private readonly Hex1bMetrics _metrics = new();
        private readonly MeterListener _listener = new();

        internal ObservedTerminal(IHex1bTerminalWorkloadFilter? filter = null, int width = 12, int height = 4)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, _metrics.Meter) &&
                    instrument.Name == "hex1b.terminal.output.tokens")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<int>((_, value, _, _) => TokenCounts.Add(value));
            _listener.Start();

            var builder = Hex1bTerminal.CreateBuilder().WithWorkload(_workload)
                .WithHeadless(new TerminalCapabilities { SupportsRetroactiveVariationSelectors = true })
                .WithDimensions(width, height).WithScrollback(20).WithMetrics(_metrics);
            if (filter is not null)
                builder.AddWorkloadFilter(filter);
            Terminal = builder.Build();
        }

        internal Hex1bTerminal Terminal { get; }

        internal List<int> TokenCounts { get; } = [];

        internal Task WriteAsync(byte[] chunk) => _workload.WriteAsync(chunk);

        public async ValueTask DisposeAsync()
        {
            await Terminal.DisposeAsync();
            _listener.Dispose();
            _metrics.Dispose();
        }
    }

    private sealed class ChunkWorkload : IHex1bTerminalTokenWorkloadAdapter
    {
        private readonly Channel<WorkloadOutputItem> _output = Channel.CreateUnbounded<WorkloadOutputItem>();

        public event Action? Disconnected { add { } remove { } }

        /// <summary>Completes when the terminal has finished with the chunk.</summary>
        internal async Task WriteAsync(byte[] chunk)
        {
            var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _output.Writer.WriteAsync(new WorkloadOutputItem(chunk, Tokens: null)
            {
                PooledTokens = [],
                PooledTokensReturn = _ => processed.TrySetResult()
            }, TestContext.Current.CancellationToken);
            await processed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        public ValueTask<WorkloadOutputItem> ReadOutputItemAsync(CancellationToken ct = default) =>
            _output.Reader.ReadAsync(ct);

        public async ValueTask<ReadOnlyMemory<byte>> ReadOutputAsync(CancellationToken ct = default) =>
            (await ReadOutputItemAsync(ct)).Bytes;

        public ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
            ValueTask.CompletedTask;

        public ValueTask ResizeAsync(int width, int height, CancellationToken ct = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
