using Hex1b.Tokens;

namespace Hex1b.Tests;

[TestClass]
public class ClearScreenStyleTests
{
    // Neovim sets its colors, clears the screen and then paints it with spaces.
    [TestMethod]
    [DataRow("\x1b[2J")]
    [DataRow("\x1b[3J")]
    [DataRow("\x1b[?1049h")]
    public async Task ClearingTheScreen_KeepsTheCurrentStyle(string clear)
    {
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithHeadless().WithDimensions(10, 2).Build();
        const string style = "\x1b[38;2;1;2;3m\x1b[48;2;4;5;6m\x1b[4:3m\x1b[58;2;7;8;9m";
        terminal.ApplyTokens(AnsiTokenizer.Tokenize(style + "a"));
        var expected = terminal.GetScreenBufferSnapshot().Buffer[0, 0];

        terminal.ApplyTokens(AnsiTokenizer.Tokenize(clear + "\x1b[Hb"));

        var actual = terminal.GetScreenBufferSnapshot().Buffer[0, 0];
        Assert.AreEqual("b", actual.Character);
        Assert.IsNotNull(expected.Background);
        Assert.AreEqual(expected.Foreground, actual.Foreground);
        Assert.AreEqual(expected.Background, actual.Background);
        Assert.AreEqual(expected.UnderlineColor, actual.UnderlineColor);
        Assert.AreEqual(expected.UnderlineStyle, actual.UnderlineStyle);
    }
}
