using Hex1b.Tokens;
using Microsoft.Extensions.Time.Testing;

namespace Hex1b.Tests;

[TestClass]
public class EraseAndFillTests
{
    private const int Width = 20;
    private const int Height = 5;
    private const int History = 5;

    private static readonly string[] Writes =
    [
        "ab", "a longer line of text", "\u754c\u754c\u754c", "\x1b[44m", "\x1b[31;1m", "\x1b[0m",
        "\x1b[1;1H", "\x1b[2;5H", "\x1b[3;18Hx", "\x1b[4;6H", "\x1b[5;1H\n", "\x1b[2;4r", "\x1b[r",
        "\x1b]8;;https://example.test\alink\x1b]8;;\a", "\x1b[1\"qkept\x1b[0\"q", "\x1b[4h", "\x1b[4l"
    ];

    private static readonly string[] Erases =
    [
        "\x1b[K", "\x1b[1K", "\x1b[2K", "\x1b[?K", "\x1b[?2K", "\x1b[J", "\x1b[1J", "\x1b[2J", "\x1b[?J", "\x1b[?2J",
        "\x1b[X", "\x1b[3X", "\x1b[40X", "\x1b[@", "\x1b[3@", "\x1b[40@", "\x1b[P", "\x1b[3P", "\x1b[40P",
        "\x1b[L", "\x1b[2L", "\x1b[9L", "\x1b[M", "\x1b[2M", "\x1b[9M", "\x1b[b", "\x1b[7b", "\x1b[60b",
        "\x1b[2;4;4;9$z", "\x1b[2;4;4;9${", "\x1b[2'}", "\x1b[2'~", "\x1b#8", "\x1b[?1049h", "\x1b[?1049l"
    ];

    // Collecting impacts changes cell by cell, so it shows what whole spans must result in.
    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(3, false)]
    [DataRow(4, true)]
    [DataRow(5, true)]
    [DataRow(6, true)]
    public void ApplyTokens_EraseAndFill_MatchesChangingOneCellAtATime(int seed, bool margins)
    {
        string[] writes = margins
            ? [.. Writes, "\x1b[?69h\x1b[4;15s", "\x1b[?69l"]
            : [.. Writes, "\x1b#6", "\x1b#5"];
        var random = new Random(seed);
        using var terminal = Create();
        using var expected = Create();

        for (var step = 0; step < 600; step++)
        {
            for (var count = random.Next(4); count > 0; count--)
            {
                var write = AnsiTokenizer.Tokenize(writes[random.Next(writes.Length)]);
                terminal.ApplyTokens(write);
                expected.ApplyTokens(write);
            }
            var erase = Erases[random.Next(Erases.Length)];

            terminal.ApplyTokens(AnsiTokenizer.Tokenize(erase));
            expected.ApplyTokensWithImpacts(AnsiTokenizer.Tokenize(erase));

            AssertSameState(expected, terminal, $"Step {step}: {erase[1..]}");
        }
    }

    [TestMethod]
    [DataRow("\x1b[1;1H\x1b[2K")]
    [DataRow("\x1b[1;1H\x1b[J")]
    [DataRow("\x1b[1;1H\x1b[4P")]
    [DataRow("\x1b[1;1H\x1b[20@")]
    [DataRow("\x1b[1;1H\x1b[M")]
    [DataRow("\x1b[1;1H-\x1b[3b")]
    [DataRow("\x1b[?1049h\x1b[2J\x1b[?1049l\x1b[2J")]
    public void ApplyTokens_EraseLinkedCells_ReleasesTheHyperlink(string erase)
    {
        using var terminal = Create();
        terminal.ApplyTokens(AnsiTokenizer.Tokenize("\x1b]8;;https://example.test\alink\x1b]8;;\a"));
        Assert.AreEqual(4, terminal.GetTrackedHyperlinkAt(0, 0)!.RefCount);

        terminal.ApplyTokens(AnsiTokenizer.Tokenize(erase));

        Assert.AreEqual(0, terminal.TrackedHyperlinkCount);
    }

    [TestMethod]
    public void AlternateScreen_EnterAndExit_KeepsTheLinksOfTheMainScreen()
    {
        using var terminal = Create();
        terminal.ApplyTokens(AnsiTokenizer.Tokenize("\x1b]8;;https://example.test\alink\x1b]8;;\a"));
        var link = terminal.GetTrackedHyperlinkAt(0, 0)!;

        terminal.ApplyTokens(AnsiTokenizer.Tokenize("\x1b[?1049h"));
        Assert.IsNull(terminal.GetTrackedHyperlinkAt(0, 0));
        Assert.AreEqual(4, link.RefCount);
        terminal.ApplyTokens(AnsiTokenizer.Tokenize("\x1b[Hother\x1b[?1049l"));

        Assert.AreSame(link, terminal.GetTrackedHyperlinkAt(3, 0));
        Assert.AreEqual(4, link.RefCount);
    }

    private static void AssertSameState(Hex1bTerminal expected, Hex1bTerminal actual, string message)
    {
        var expectedScreen = expected.GetScreenBufferSnapshot();
        var actualScreen = actual.GetScreenBufferSnapshot();
        for (var row = 0; row < Height; row++)
            for (var column = 0; column < Width; column++)
                AssertSameCell(expectedScreen.Buffer[row, column], actualScreen.Buffer[row, column],
                    $"{message}, row {row}, column {column}");
        Assert.AreEqual(expectedScreen.CursorX, actualScreen.CursorX, message);
        Assert.AreEqual(expectedScreen.CursorY, actualScreen.CursorY, message);
        Assert.AreEqual(expected.PendingWrap, actual.PendingWrap, message);

        var expectedHistory = expected.GetScrollbackRows(History);
        var actualHistory = actual.GetScrollbackRows(History);
        Assert.HasCount(expectedHistory.Length, actualHistory, message);
        for (var row = 0; row < expectedHistory.Length; row++)
            for (var column = 0; column < Width; column++)
                AssertSameCell(expectedHistory[row].Cells[column], actualHistory[row].Cells[column],
                    $"{message}, history row {row}, column {column}");

        using var expectedSnapshot = expected.CreateSnapshot();
        using var actualSnapshot = actual.CreateSnapshot();
        for (var row = 0; row < Height; row++)
            Assert.AreEqual(expectedSnapshot.GetLineRendition(row), actualSnapshot.GetLineRendition(row), message);
    }

    private static void AssertSameCell(TerminalCell expected, TerminalCell actual, string message)
    {
        // Each terminal tracks its own links.
        Assert.AreEqual(expected with { TrackedHyperlink = null }, actual with { TrackedHyperlink = null }, message);
        Assert.AreEqual(expected.TrackedHyperlink?.RefCount, actual.TrackedHyperlink?.RefCount, message);
    }

    private static Hex1bTerminal Create() =>
        Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter()).WithHeadless()
            .WithDimensions(Width, Height).WithScrollback(History).WithTimeProvider(new FakeTimeProvider()).Build();
}
