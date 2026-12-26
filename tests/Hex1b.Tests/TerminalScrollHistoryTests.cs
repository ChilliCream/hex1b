using System.Text;
using Hex1b.Reflow;
using Hex1b.Tokens;

namespace Hex1b.Tests;

[TestClass]
public class TerminalScrollHistoryTests
{
    private const int Width = 20;
    private const int Height = 5;

    // The screen only tracks which cells were written, so every way to change a row must reach history unchanged.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task ScrolledRow_EqualsTheRowThatWasOnScreen(int seed)
    {
        string[] writes =
        [
            "ab", "a longer line of text", "\u754c", "\x1b[44m", "\x1b[31;1m", "\x1b[0m", "\x1b[K", "\x1b[2K", "\x1b[1K",
            "\x1b[3;18Hx", "\x1b[1;1H", "\x1b[2;5H\x1b[3@", "\x1b[2P", "\x1b[4X", "\x1b[L", "\x1b[M", "\x1b#6", "\x1b#5",
            "\x1b[2;4r\x1b[4;1H\n\x1b[r", "\x1bM", "\x1b[S", "\x1b[T", "\x1b]8;;https://example.test\alink\x1b]8;;\a",
            "\x1b[?1049h alternate\x1b[?1049l", "\x1b[2J", "\t|", "\r"
        ];
        var random = new Random(seed);
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithHeadless().WithDimensions(Width, Height).WithScrollback(50).Build();

        for (var step = 0; step < 500; step++)
        {
            var written = new StringBuilder();
            for (var count = random.Next(4); count > 0; count--)
                written.Append(writes[random.Next(writes.Length)]);
            terminal.ApplyTokens(AnsiTokenizer.Tokenize(written + $"\x1b[{Height};1H"));
            var expected = ScreenRow(terminal, 0);

            terminal.ApplyTokens(AnsiTokenizer.Tokenize("\n"));

            TestSeq.AreEqual(expected, terminal.GetScrollbackRows(1)[0].Cells);
        }
    }

    [TestMethod]
    [DataRow(8, 3, 1)]
    [DataRow(8, 4, 2)]
    [DataRow(10, 3, 1)]
    public async Task Scroll_ScrollbackCallbackResizes_ExpiresMarkAndAnchorForDiscardedText(
        int width, int height, int scrollbackCapacity)
    {
        var resized = false;
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithHeadless().WithDimensions(8, 2).WithScrollback(scrollbackCapacity, args =>
            {
                if (resized)
                    return;
                Assert.AreEqual((1, 1), (args.Terminal.CommandMarks.Count, args.Terminal.TextAnchorCount));
                resized = true;
                args.Terminal.Resize(width, height);
            }).Build();

        terminal.ApplyTokens(AnsiTokenizer.Tokenize("\x1b]133;A\aold\r\none\r\ntwo"));
        terminal.ApplyTokens(AnsiTokenizer.Tokenize("\r\n3\r\n4\r\n5\r\n6"));

        using var snapshot = terminal.CreateSnapshot(scrollbackLines: scrollbackCapacity);
        Assert.IsTrue(resized);
        Assert.IsFalse(snapshot.ContainsText("old"));
        Assert.AreEqual((0, 0), (terminal.CommandMarks.Count, terminal.TextAnchorCount));
    }

    [TestMethod]
    [DataRow(true, "A", DisplayName = "Plain output on head")]
    [DataRow(false, "A", DisplayName = "Plain output on continuation")]
    [DataRow(true, "\u00e9", DisplayName = "Per-cell output on head")]
    [DataRow(false, "\u00e9", DisplayName = "Per-cell output on continuation")]
    [DataRow(true, "\x1b[b", DisplayName = "REP on head")]
    [DataRow(false, "\x1b[b", DisplayName = "REP on continuation")]
    public async Task Resize_WideGlyphRestoredFromHistory_ClearsOtherHalfOnOverwrite(bool overwriteHead, string output)
    {
        const string wide = "\u754c";
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithHeadless().WithDimensions(8, 3).WithReflow(KittyReflowStrategy.Instance).WithScrollback(10).Build();
        terminal.ApplyTokens(AnsiTokenizer.Tokenize($"x{wide}b\r\n1\r\n2\r\nA"));
        Assert.AreEqual(1, terminal.ScrollbackCount);

        terminal.Resize(8, 4);
        using (var before = terminal.CreateSnapshot())
        {
            Assert.AreEqual(wide, before.GetCell(1, 0).Character);
            Assert.AreEqual("", before.GetCell(2, 0).Character);
        }

        terminal.ApplyTokens(AnsiTokenizer.Tokenize($"\x1b[1;{(overwriteHead ? 2 : 3)}H"));
        if (output == "A")
            terminal.ApplyTokens([], plainOutput: "A"u8);
        else
            terminal.ApplyTokens(AnsiTokenizer.Tokenize(output));

        using var after = terminal.CreateSnapshot();
        var replacement = output == "\u00e9" ? "\u00e9" : "A";
        Assert.AreEqual("x", after.GetCell(0, 0).Character);
        Assert.AreEqual(overwriteHead ? replacement : " ", after.GetCell(1, 0).Character);
        Assert.AreEqual(overwriteHead ? " " : replacement, after.GetCell(2, 0).Character);
        Assert.AreEqual("b", after.GetCell(3, 0).Character);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Scroll_WithoutImages_AllocatesOnlyTheHistoryRow(bool markInHistory)
    {
        const int lines = 1000;
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithPresentation(new Hmp1PresentationAdapter(Width, Height)).WithDimensions(Width, Height)
            .WithScrollback(lines + 50).Build();
        var output = AnsiTokenizer.Tokenize(string.Concat(Enumerable.Repeat("ab\r\n", lines)));
        terminal.ApplyTokens(output);
        terminal.ApplyTokens(output);
        if (markInHistory)
            terminal.ApplyTokens(AnsiTokenizer.Tokenize("\x1b]133;A\a"));

        var before = GC.GetAllocatedBytesForCurrentThread();
        terminal.ApplyTokens(output);
        var allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / lines;

        // The packed row takes about 180 bytes. Anything else that runs for each line adds at least 24.
        Assert.IsLessThan(200L, allocated);
        Assert.AreEqual(lines + 50, terminal.ScrollbackCount);
        Assert.AreEqual(markInHistory ? 1 : 0, terminal.TextAnchorCount);
    }

    private static TerminalCell[] ScreenRow(Hex1bTerminal terminal, int row)
    {
        var cells = terminal.GetScreenBufferSnapshot().Buffer;
        return [.. Enumerable.Range(0, Width).Select(column => cells[row, column])];
    }
}
