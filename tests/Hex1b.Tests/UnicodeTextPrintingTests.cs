using Hex1b.Tokens;

namespace Hex1b.Tests;

/// <summary>
/// Tests which graphemes the terminal writes to which cells for text that is not plain ASCII.
/// </summary>
[TestClass]
public class UnicodeTextPrintingTests
{
    // The expected cells are separated by |, and the second cell of a wide grapheme is empty.
    [TestMethod]
    [DataRow("a\u2500\u4E2D\u00E9\u2026", "a|\u2500|\u4E2D||\u00E9|\u2026", DisplayName = "Single characters")]
    [DataRow("\uE0B0\uE0B2", "\uE0B0|\uE0B2", DisplayName = "Private use")]
    [DataRow("\u2705x", "\u2705||x", DisplayName = "Emoji of the basic plane")]
    [DataRow("e\u0301x", "e\u0301|x", DisplayName = "Combining mark")]
    [DataRow("\u2500\u0301\u2500", "\u2500\u0301|\u2500", DisplayName = "Combining mark after a line")]
    [DataRow("\u2764\uFE0F!", "\u2764\uFE0F||!", DisplayName = "Variation selector")]
    [DataRow("\U0001F469\u200D\U0001F466x", "\U0001F469\u200D\U0001F466||x", DisplayName = "Joined emoji")]
    [DataRow("\U0001F1FA\U0001F1F8\U0001F1E9\U0001F1EA", "\U0001F1FA\U0001F1F8||\U0001F1E9\U0001F1EA|",
        DisplayName = "Flags")]
    [DataRow("\U0001F44D\U0001F3FDx", "\U0001F44D\U0001F3FD||x", DisplayName = "Skin tone")]
    [DataRow("\U0001F600\U0001F3FDx", "\U0001F600||\U0001F3FD||x", DisplayName = "Skin tone without a person")]
    [DataRow("\uAC00\uB098", "\uAC00||\uB098|", DisplayName = "Hangul syllables")]
    [DataRow("\u1112\u1161\u11AB\uAC00", "\u1112\u1161\u11AB||\uAC00|", DisplayName = "Hangul jamo")]
    [DataRow("\u0E01\u0E33\u0E01", "\u0E01\u0E33||\u0E01", DisplayName = "Spacing mark")]
    [DataRow("\u0600\u0661\u0661", "\u0600\u0661||\u0661", DisplayName = "Prefix")]
    public void Print_Text_WritesOneCellPerColumn(string text, string cells)
    {
        using var terminal = CreateTerminal();

        Feed(terminal, text);

        AssertCells(terminal, cells);
    }

    [TestMethod]
    [DataRow("e\u0301x", "e\u0301|x")]
    [DataRow("\u4E2D\u0301x", "\u4E2D\u0301||x")]
    [DataRow("\U0001F469\u200D\U0001F466x", "\U0001F469\u200D\U0001F466||x")]
    public void Print_ClusterSplitAcrossTokens_WritesSameCells(string text, string cells)
    {
        for (var split = 1; split < text.Length; split++)
        {
            if (char.IsLowSurrogate(text[split]))
                continue;
            using var terminal = CreateTerminal();

            Feed(terminal, text[..split]);
            Feed(terminal, text[split..]);

            AssertCells(terminal, cells);
        }
    }

    [TestMethod]
    public void Print_WithoutGraphemeClusters_WritesEachCharacter()
    {
        using var terminal = CreateTerminal();

        Feed(terminal, "\u001b[?2027l");
        Feed(terminal, "e\u0301\u4E2D\U0001F1FA\U0001F1F8");

        AssertCells(terminal, "e\u0301|\u4E2D||\U0001F1FA||\U0001F1F8|");
    }

    [TestMethod]
    public void Print_WithLineDrawingCharset_MapsOnlySingleAsciiCharacters()
    {
        using var terminal = CreateTerminal();

        Feed(terminal, "\u001b(0qx\u0301q\u2500");

        AssertCells(terminal, "\u2500|x\u0301|\u2500|\u2500");
    }

    [TestMethod]
    public void Print_UnpairedSurrogate_WritesItAsCharacter()
    {
        using var terminal = CreateTerminal();

        terminal.ApplyTokens([new TextToken("\uD83Dx\u4E2D")]);

        AssertCells(terminal, "\uD83D|x|\u4E2D|");
    }

    [TestMethod]
    public void Print_SameCharacterAgain_SharesString()
    {
        using var terminal = CreateTerminal();

        Feed(terminal, "\u2500\u4E2D\u2500\r\n\u2500");

        var cells = terminal.GetScreenBuffer();
        Assert.AreEqual("\u2500", cells[0, 0].Character);
        Assert.AreSame(cells[0, 0].Character, cells[0, 3].Character);
        Assert.AreSame(cells[0, 0].Character, cells[1, 0].Character);
    }

    private static Hex1bTerminal CreateTerminal() => Hex1bTerminal.CreateBuilder()
        .WithWorkload(new Hex1bAppWorkloadAdapter())
        .WithHeadless()
        .WithDimensions(20, 3)
        .Build();

    private static void Feed(Hex1bTerminal terminal, string text) =>
        terminal.ApplyTokens(AnsiTokenizer.Tokenize(text));

    private static void AssertCells(Hex1bTerminal terminal, string expected)
    {
        var cells = terminal.GetScreenBuffer();
        var column = 0;
        foreach (var character in expected.Split('|'))
            Assert.AreEqual(character, cells[0, column++].Character);
        Assert.AreEqual(column, terminal.CursorX);
    }
}
