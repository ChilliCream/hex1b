using Hex1b.Tokens;
using Microsoft.Extensions.Time.Testing;

namespace Hex1b.Tests;

[TestClass]
public class PlainTextPrintingTests
{
    private const int History = 5;

    [TestMethod]
    [DataRow("a")]
    [DataRow("ab")]
    [DataRow("one two")]
    [DataRow("ab\x1b[1;4:3;31;44mc\x1b[0;7md\x1b[38;5;120mefg\x1b[0m h")]
    [DataRow("abcdef\x1b[1;2Hx\x1b[1;4Hyz")]
    // The last column, wrapping and scrolling into the history.
    [DataRow("0123456789")]
    [DataRow("\x1b[1;10Ha")]
    [DataRow("\x1b[1;10Hab")]
    [DataRow("0123456789a")]
    [DataRow("0123456789\ra")]
    [DataRow("0123456789\x1b[32mabc")]
    [DataRow("0123456789012345678901234567890123456789012345")]
    [DataRow("\x1b[?7l0123456789abc")]
    // Wide glyphs that the text starts in, ends in or covers.
    [DataRow("\u754c\u754c\u754c\x1b[1;1Ha")]
    [DataRow("\u754c\u754c\u754c\x1b[1;2Ha")]
    [DataRow("\u754c\u754c\u754c\x1b[1;1Hab")]
    [DataRow("\u754c\u754c\u754c\x1b[1;2Hab")]
    [DataRow("\u754c\u754c\u754c\x1b[1;1Habc")]
    [DataRow("\u754c\u754c\u754c\x1b[1;2Habc")]
    [DataRow("\u754c\u754c\u754c\x1b[1;2Habcd")]
    [DataRow("\u754c\u754c\u754c\x1b[1;1Habcdef")]
    [DataRow("\x1b[1;9H\u754c\x1b[1;9Ha")]
    [DataRow("\x1b[1;9H\u754c\x1b[1;10Ha")]
    [DataRow("\x1b[1;9H\u754c\x1b[1;7Habc")]
    [DataRow("\x1b[1;9H\u754c\x1b[1;7Habcde")]
    [DataRow("012345678\u754cabc")]
    // Double-width lines.
    [DataRow("\x1b#6abcd")]
    [DataRow("\x1b#6abcdefgh")]
    // Margins.
    [DataRow("\x1b[?69h\x1b[3;7s\x1b[1;3Hab")]
    [DataRow("\x1b[?69h\x1b[3;7s\x1b[1;4Habcdefghijkl")]
    [DataRow("\x1b[?69h\x1b[3;7s\x1b[1;9Habc")]
    // Protected cells and insert mode.
    [DataRow("ab\x1b[1\"qcd\x1b[0\"qef")]
    [DataRow("\x1b[1\"qabcdef\x1b[0\"q\x1b[1;3Hxy")]
    [DataRow("abcdef\r\x1b[4hxy\x1b[4lz")]
    public void ApplyTokens_PlainText_MatchesPrintingOneCellAtATime(string output)
    {
        using var terminal = Create();
        using var expected = Create();

        // The second one collects the impact of every cell, which prints each cell on its own. REP and the
        // combining mark use what is left behind about the last printed cell.
        foreach (var part in new[] { output, "\x1b[2b", "\u0301", "z" })
        {
            Feed(terminal, part);
            expected.ApplyTokensWithImpacts(AnsiTokenizer.Tokenize(part));
            AssertSameState(expected, terminal);
        }
    }

    [TestMethod]
    [DataRow("", "\u2500\u2500")]
    [DataRow("", "\u2500\u2500\u2500\u2500\u2510")]
    [DataRow("", "\u2588\u2588\u2588\u2591\u2591\u2591 \u2588")]
    [DataRow("", "\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500")]
    [DataRow("", "\u2500\u2500\u2500\u0301\u2500")]
    [DataRow("\x1b(0", "lqqqqqqqqqqqqk")]
    [DataRow("\x1b[4h", "aaaa")]
    [DataRow("\u754c\u754c\u754c\x1b[1;2H", "\u2500\u2500\u2500")]
    public void ApplyTokens_RepeatedCharacter_MatchesSeparateCharacters(string setup, string text)
    {
        using var terminal = Create();
        using var expected = Create();
        Feed(terminal, setup);
        Feed(expected, setup);

        Feed(terminal, text);
        foreach (var character in text)
            Feed(expected, character.ToString());

        AssertSameState(expected, terminal);
        Feed(terminal, "\x1b[2b");
        Feed(expected, "\x1b[2b");
        AssertSameState(expected, terminal);
    }

    [TestMethod]
    public void ApplyTokens_RepeatOverAdjustedWidthGrapheme_KeepsOverwrittenAscii()
    {
        using var terminal = Create();
        Feed(terminal, "\x1b[1;4H\u0E01\u0E33\x1b[Hx");

        Feed(terminal, "\x1b[4b");

        var cells = terminal.GetScreenBuffer();
        Assert.AreEqual("x", cells[0, 3].Character);
        Assert.AreEqual("x", cells[0, 4].Character);
    }

    [TestMethod]
    public void ApplyTokens_PlainTextOverHyperlink_ReleasesOneReferencePerCell()
    {
        using var terminal = Create();
        Feed(terminal, "\x1b]8;;https://example.test\x1b\\link\x1b]8;;\x1b\\");
        Assert.AreEqual(4, terminal.GetTrackedHyperlinkAt(0, 0)!.RefCount);

        Feed(terminal, "\ra");
        Assert.AreEqual(3, terminal.GetTrackedHyperlinkAt(1, 0)!.RefCount);
        Feed(terminal, "bc");
        Assert.AreEqual(1, terminal.GetTrackedHyperlinkAt(3, 0)!.RefCount);
        Feed(terminal, "d");

        Assert.AreEqual(0, terminal.TrackedHyperlinkCount);
    }

    private static void AssertSameState(Hex1bTerminal expected, Hex1bTerminal actual)
    {
        using var expectedSnapshot = expected.CreateSnapshot(scrollbackLines: History);
        using var actualSnapshot = actual.CreateSnapshot(scrollbackLines: History);
        TestSeq.AreEqual(Cells(expectedSnapshot), Cells(actualSnapshot));
        Assert.AreEqual(expectedSnapshot.CursorX, actualSnapshot.CursorX);
        Assert.AreEqual(expectedSnapshot.CursorY, actualSnapshot.CursorY);
        Assert.AreEqual(expected.PendingWrap, actual.PendingWrap);
    }

    private static IEnumerable<TerminalCell> Cells(Hex1bTerminalSnapshot snapshot)
    {
        for (var row = 0; row < snapshot.Height; row++)
            for (var column = 0; column < snapshot.Width; column++)
                yield return snapshot.GetCell(column, row);
    }

    private static Hex1bTerminal Create() =>
        Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter()).WithHeadless()
            .WithDimensions(10, 3).WithScrollback(History).WithTimeProvider(new FakeTimeProvider()).Build();

    private static void Feed(Hex1bTerminal terminal, string text) =>
        terminal.ApplyTokens(AnsiTokenizer.Tokenize(text));
}
