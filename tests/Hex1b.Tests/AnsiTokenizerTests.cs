using Hex1b.Tokens;

namespace Hex1b.Tests;

[TestClass]
public class AnsiTokenizerTests
{
    #region Basic Text Tests

    [TestMethod]
    public void Tokenize_EmptyString_ReturnsEmptyList()
    {
        var result = AnsiTokenizer.Tokenize("");
        Assert.IsEmpty(result);
    }

    [TestMethod]
    public void Tokenize_NullString_ReturnsEmptyList()
    {
        var result = AnsiTokenizer.Tokenize(null!);
        Assert.IsEmpty(result);
    }

    [TestMethod]
    public void Tokenize_PlainText_ReturnsSingleTextToken()
    {
        var result = AnsiTokenizer.Tokenize("Hello, World!");

        var token = TestSeq.Single(result);
        var textToken = TestSeq.IsType<TextToken>(token);
        Assert.AreEqual("Hello, World!", textToken.Text);
    }

    [TestMethod]
    public void Tokenize_ConsecutiveTextAndControlChars_BatchesTextCorrectly()
    {
        var result = AnsiTokenizer.Tokenize("Hello\nWorld");

        TestSeq.Collection(result, t => Assert.AreEqual("Hello", TestSeq.IsType<TextToken>(t).Text), t => Assert.AreSame(ControlCharacterToken.LineFeed, t), t => Assert.AreEqual("World", TestSeq.IsType<TextToken>(t).Text));
    }

    [TestMethod]
    public void Tokenize_UnicodeEmoji_PreservesGraphemeClusters()
    {
        // Family emoji is a complex grapheme cluster
        var result = AnsiTokenizer.Tokenize("Hello 👨‍👩‍👧 World");

        var token = TestSeq.Single(result);
        var textToken = TestSeq.IsType<TextToken>(token);
        Assert.AreEqual("Hello 👨‍👩‍👧 World", textToken.Text);
    }

    [TestMethod]
    public void Tokenize_NonAsciiAndUnhandledControlCharacters_StayInOneTextToken()
    {
        string[] texts =
        [
            "\u2588\u2593 \u00fc\u00b7x\u754c",   // ASCII and non-ASCII in turns
            "e\u0301\U0001f469\u200d\U0001f4bb!", // Combining mark and joined emoji
            "a\u0007\u0301\0\u007f\u0085\u00a0b", // Control characters without a token of their own
            "a\u009d\u0301b\u0090c\u009fd",       // C1 introducers without a terminator
            "a\ud83d\u00fc\udc69",                // Unpaired surrogates
        ];

        foreach (var text in texts)
        {
            var result = AnsiTokenizer.Tokenize($"{text}\n{text}\x1b[1m{text}");

            TestSeq.Collection(result,
                t => Assert.AreEqual(text, TestSeq.IsType<TextToken>(t).Text),
                t => Assert.AreSame(ControlCharacterToken.LineFeed, t),
                t => Assert.AreEqual(text, TestSeq.IsType<TextToken>(t).Text),
                t => TestSeq.IsType<SgrToken>(t),
                t => Assert.AreEqual(text, TestSeq.IsType<TextToken>(t).Text));
        }
    }

    [TestMethod]
    public void Tokenize_C1IntroducerInNonAsciiText_StartsSequence()
    {
        var result = AnsiTokenizer.Tokenize("\u754c\u009d2;t\u009c\u754c\u009fGa=q\u009c\u754c\u0090q\u009c\u754c");

        TestSeq.Collection(result,
            t => Assert.AreEqual("\u754c", TestSeq.IsType<TextToken>(t).Text),
            t => TestSeq.IsType<OscToken>(t),
            t => Assert.AreEqual("\u754c", TestSeq.IsType<TextToken>(t).Text),
            t => TestSeq.IsType<KgpToken>(t),
            t => Assert.AreEqual("\u754c", TestSeq.IsType<TextToken>(t).Text),
            t => TestSeq.IsType<DcsToken>(t),
            t => Assert.AreEqual("\u754c", TestSeq.IsType<TextToken>(t).Text));
    }

    [TestMethod]
    public void TokenizeWithoutDcs_ListWithTokens_AppendsToList()
    {
        List<AnsiToken> tokens = [ControlCharacterToken.Tab];

        AnsiTokenizer.TokenizeWithoutDcs("a\n", tokens);
        AnsiTokenizer.TokenizeWithoutDcs("b", tokens);

        TestSeq.Collection(tokens,
            t => Assert.AreSame(ControlCharacterToken.Tab, t),
            t => Assert.AreEqual("a", TestSeq.IsType<TextToken>(t).Text),
            t => Assert.AreSame(ControlCharacterToken.LineFeed, t),
            t => Assert.AreEqual("b", TestSeq.IsType<TextToken>(t).Text));
    }

    #endregion

    #region Control Character Tests

    [TestMethod]
    public void Tokenize_LineFeed_ReturnsLineFeedToken()
    {
        var result = AnsiTokenizer.Tokenize("\n");

        var token = TestSeq.Single(result);
        Assert.AreSame(ControlCharacterToken.LineFeed, token);
    }

    [TestMethod]
    public void Tokenize_CarriageReturn_ReturnsCarriageReturnToken()
    {
        var result = AnsiTokenizer.Tokenize("\r");

        var token = TestSeq.Single(result);
        Assert.AreSame(ControlCharacterToken.CarriageReturn, token);
    }

    [TestMethod]
    public void Tokenize_Tab_ReturnsTabToken()
    {
        var result = AnsiTokenizer.Tokenize("\t");

        var token = TestSeq.Single(result);
        Assert.AreSame(ControlCharacterToken.Tab, token);
    }

    [TestMethod]
    public void Tokenize_CrLf_ReturnsTwoTokens()
    {
        var result = AnsiTokenizer.Tokenize("\r\n");

        TestSeq.Collection(result, t => Assert.AreSame(ControlCharacterToken.CarriageReturn, t), t => Assert.AreSame(ControlCharacterToken.LineFeed, t));
    }

    [TestMethod]
    public void Tokenize_MultipleNewlines_ReturnsSeparateTokens()
    {
        var result = AnsiTokenizer.Tokenize("\n\n\n");

        Assert.AreEqual(3, result.Count);
        TestSeq.All(result, t => Assert.AreSame(ControlCharacterToken.LineFeed, t));
    }

    #endregion

    #region Reset and DEC Editing Tests

    [TestMethod]
    public void Tokenize_RisEscapeC_ReturnsRisToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b" + "c");

        TestSeq.IsType<RisToken>(TestSeq.Single(result));
    }

    [TestMethod]
    public void Tokenize_Decera_ReturnsRectangularEraseToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[2;3;4;5$z");

        var token = TestSeq.IsType<RectangularEraseToken>(TestSeq.Single(result));
        Assert.AreEqual(2, token.Top);
        Assert.AreEqual(3, token.Left);
        Assert.AreEqual(4, token.Bottom);
        Assert.AreEqual(5, token.Right);
        Assert.IsFalse(token.Selective);
    }

    [TestMethod]
    public void Tokenize_Decsera_ReturnsSelectiveRectangularEraseToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[2;3;4;5${");

        var token = TestSeq.IsType<RectangularEraseToken>(TestSeq.Single(result));
        Assert.IsTrue(token.Selective);
    }

    [TestMethod]
    public void Tokenize_DecicAndDecdc_ReturnColumnEditTokens()
    {
        var insert = TestSeq.IsType<InsertColumnsToken>(TestSeq.Single(AnsiTokenizer.Tokenize("\x1b[2'}")));
        var delete = TestSeq.IsType<DeleteColumnsToken>(TestSeq.Single(AnsiTokenizer.Tokenize("\x1b[3'~")));

        Assert.AreEqual(2, insert.Count);
        Assert.AreEqual(3, delete.Count);
    }

    #endregion

    #region SGR Token Tests

    [TestMethod]
    public void Tokenize_SgrReset_ReturnsSgrToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[0m");

        var token = TestSeq.Single(result);
        var sgrToken = TestSeq.IsType<SgrToken>(token);
        Assert.AreEqual("0", sgrToken.Parameters);
    }

    [TestMethod]
    public void Tokenize_SgrEmpty_ReturnsSgrTokenWithEmptyParams()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[m");

        var token = TestSeq.Single(result);
        var sgrToken = TestSeq.IsType<SgrToken>(token);
        Assert.AreEqual("", sgrToken.Parameters);
    }

    [TestMethod]
    public void Tokenize_SgrBold_ReturnsSgrToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[1m");

        var token = TestSeq.Single(result);
        var sgrToken = TestSeq.IsType<SgrToken>(token);
        Assert.AreEqual("1", sgrToken.Parameters);
    }

    [TestMethod]
    public void Tokenize_SgrMultipleParams_PreservesAllParams()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[1;31;42m");

        var token = TestSeq.Single(result);
        var sgrToken = TestSeq.IsType<SgrToken>(token);
        Assert.AreEqual("1;31;42", sgrToken.Parameters);
    }

    [TestMethod]
    public void Tokenize_Sgr256Color_PreservesParams()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[38;5;196m");

        var token = TestSeq.Single(result);
        var sgrToken = TestSeq.IsType<SgrToken>(token);
        Assert.AreEqual("38;5;196", sgrToken.Parameters);
    }

    [TestMethod]
    public void Tokenize_SgrRgbColor_PreservesParams()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[38;2;255;128;64m");

        var token = TestSeq.Single(result);
        var sgrToken = TestSeq.IsType<SgrToken>(token);
        Assert.AreEqual("38;2;255;128;64", sgrToken.Parameters);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("密碼;31")]
    [DataRow("31$;1")]
    public void Tokenize_MalformedSgrParameters_PreservesParametersWithoutCaching(string parameters)
    {
        var input = $"\x1b[{parameters}m";
        _ = AnsiTokenizer.Tokenize(input); // A repeat can populate the parsed SGR cache.
        var first = TestSeq.Single(AnsiTokenizer.Tokenize(input));
        var second = TestSeq.Single(AnsiTokenizer.Tokenize(input));

        Assert.AreEqual(new SgrToken(parameters), first);
        Assert.AreEqual(first, second);
        Assert.AreNotSame(first, second);
    }

    #endregion

    #region Cursor Position Tests

    [TestMethod]
    public void Tokenize_CursorPositionDefault_ReturnsOneOne()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[H");

        var token = TestSeq.Single(result);
        var posToken = TestSeq.IsType<CursorPositionToken>(token);
        Assert.AreEqual(1, posToken.Row);
        Assert.AreEqual(1, posToken.Column);
    }

    [TestMethod]
    public void Tokenize_CursorPositionExplicit_ReturnsCorrectPosition()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[10;20H");

        var token = TestSeq.Single(result);
        var posToken = TestSeq.IsType<CursorPositionToken>(token);
        Assert.AreEqual(10, posToken.Row);
        Assert.AreEqual(20, posToken.Column);
    }

    [TestMethod]
    public void Tokenize_CursorPositionRowOnly_ReturnsRowWithDefaultColumn()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[5H");

        var token = TestSeq.Single(result);
        var posToken = TestSeq.IsType<CursorPositionToken>(token);
        Assert.AreEqual(5, posToken.Row);
        Assert.AreEqual(1, posToken.Column);
    }

    [TestMethod]
    public void Tokenize_CursorPositionWithF_SameAsH()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[10;20f");

        var token = TestSeq.Single(result);
        var posToken = TestSeq.IsType<CursorPositionToken>(token);
        Assert.AreEqual(10, posToken.Row);
        Assert.AreEqual(20, posToken.Column);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("密碼123", 1, 1)]
    [DataRow("2:3", 1, 1)]
    [DataRow("1;2;3", 1, 2)]
    public void Tokenize_MalformedCursorPosition_PreservesParametersWithoutCaching(
        string parameters, int row, int column)
    {
        var input = $"\x1b[{parameters}H";
        var first = TestSeq.Single(AnsiTokenizer.Tokenize(input));
        var second = TestSeq.Single(AnsiTokenizer.Tokenize(input));

        Assert.AreEqual(new CursorPositionToken(row, column, parameters), first);
        Assert.AreEqual(first, second);
        Assert.AreNotSame(first, second);
    }

    #endregion

    #region Clear Screen Tests

    [TestMethod]
    public void Tokenize_ClearScreenDefault_ReturnsClearToEnd()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[J");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearScreenToken>(token);
        Assert.AreEqual(ClearMode.ToEnd, clearToken.Mode);
    }

    [TestMethod]
    public void Tokenize_ClearScreenToEnd_ReturnsClearToEnd()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[0J");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearScreenToken>(token);
        Assert.AreEqual(ClearMode.ToEnd, clearToken.Mode);
    }

    [TestMethod]
    public void Tokenize_ClearScreenToStart_ReturnsClearToStart()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[1J");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearScreenToken>(token);
        Assert.AreEqual(ClearMode.ToStart, clearToken.Mode);
    }

    [TestMethod]
    public void Tokenize_ClearScreenAll_ReturnsClearAll()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[2J");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearScreenToken>(token);
        Assert.AreEqual(ClearMode.All, clearToken.Mode);
    }

    [TestMethod]
    public void Tokenize_ClearScreenAllAndScrollback_ReturnsClearAllAndScrollback()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[3J");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearScreenToken>(token);
        Assert.AreEqual(ClearMode.AllAndScrollback, clearToken.Mode);
    }

    #endregion

    #region Clear Line Tests

    [TestMethod]
    public void Tokenize_ClearLineDefault_ReturnsClearToEnd()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[K");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearLineToken>(token);
        Assert.AreEqual(ClearMode.ToEnd, clearToken.Mode);
    }

    [TestMethod]
    public void Tokenize_ClearLineToEnd_ReturnsClearToEnd()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[0K");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearLineToken>(token);
        Assert.AreEqual(ClearMode.ToEnd, clearToken.Mode);
    }

    [TestMethod]
    public void Tokenize_ClearLineToStart_ReturnsClearToStart()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[1K");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearLineToken>(token);
        Assert.AreEqual(ClearMode.ToStart, clearToken.Mode);
    }

    [TestMethod]
    public void Tokenize_ClearLineAll_ReturnsClearAll()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[2K");

        var token = TestSeq.Single(result);
        var clearToken = TestSeq.IsType<ClearLineToken>(token);
        Assert.AreEqual(ClearMode.All, clearToken.Mode);
    }

    #endregion

    #region Private Mode Tests

    [TestMethod]
    public void Tokenize_AlternateScreenEnable_ReturnsPrivateModeToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[?1049h");

        var token = TestSeq.Single(result);
        var pmToken = TestSeq.IsType<PrivateModeToken>(token);
        Assert.AreEqual(1049, pmToken.Mode);
        Assert.IsTrue(pmToken.Enable);
    }

    [TestMethod]
    public void Tokenize_AlternateScreenDisable_ReturnsPrivateModeToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[?1049l");

        var token = TestSeq.Single(result);
        var pmToken = TestSeq.IsType<PrivateModeToken>(token);
        Assert.AreEqual(1049, pmToken.Mode);
        Assert.IsFalse(pmToken.Enable);
    }

    [TestMethod]
    public void Tokenize_CursorVisible_ReturnsPrivateModeToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[?25h");

        var token = TestSeq.Single(result);
        var pmToken = TestSeq.IsType<PrivateModeToken>(token);
        Assert.AreEqual(25, pmToken.Mode);
        Assert.IsTrue(pmToken.Enable);
    }

    [TestMethod]
    public void Tokenize_CursorHidden_ReturnsPrivateModeToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[?25l");

        var token = TestSeq.Single(result);
        var pmToken = TestSeq.IsType<PrivateModeToken>(token);
        Assert.AreEqual(25, pmToken.Mode);
        Assert.IsFalse(pmToken.Enable);
    }

    [TestMethod]
    public void Tokenize_MultiplePrivateModesEnable_EmitsTokenPerMode()
    {
        // edit.exe sends this to enable mouse tracking + SGR mouse + bracketed paste
        var result = AnsiTokenizer.Tokenize("\x1b[?1002;1006;2004h");

        Assert.AreEqual(3, result.Count);
        var pm0 = TestSeq.IsType<PrivateModeToken>(result[0]);
        Assert.AreEqual(1002, pm0.Mode);
        Assert.IsTrue(pm0.Enable);
        var pm1 = TestSeq.IsType<PrivateModeToken>(result[1]);
        Assert.AreEqual(1006, pm1.Mode);
        Assert.IsTrue(pm1.Enable);
        var pm2 = TestSeq.IsType<PrivateModeToken>(result[2]);
        Assert.AreEqual(2004, pm2.Mode);
        Assert.IsTrue(pm2.Enable);
    }

    [TestMethod]
    public void Tokenize_MultiplePrivateModesDisable_EmitsTokenPerMode()
    {
        // edit.exe cleanup sequence
        var result = AnsiTokenizer.Tokenize("\x1b[?1002;1006;2004l");

        Assert.AreEqual(3, result.Count);
        var pm0 = TestSeq.IsType<PrivateModeToken>(result[0]);
        Assert.AreEqual(1002, pm0.Mode);
        Assert.IsFalse(pm0.Enable);
        var pm1 = TestSeq.IsType<PrivateModeToken>(result[1]);
        Assert.AreEqual(1006, pm1.Mode);
        Assert.IsFalse(pm1.Enable);
        var pm2 = TestSeq.IsType<PrivateModeToken>(result[2]);
        Assert.AreEqual(2004, pm2.Mode);
        Assert.IsFalse(pm2.Enable);
    }

    [TestMethod]
    public void Tokenize_TwoPrivateModesEnable_EmitsTokenPerMode()
    {
        // Common pattern: alt screen + cursor hide
        var result = AnsiTokenizer.Tokenize("\x1b[?1049;25h");

        Assert.AreEqual(2, result.Count);
        Assert.AreEqual(1049, TestSeq.IsType<PrivateModeToken>(result[0]).Mode);
        Assert.AreEqual(25, TestSeq.IsType<PrivateModeToken>(result[1]).Mode);
    }

    [TestMethod]
    public void Tokenize_MultipleStandardModesEnable_EmitsTokenPerMode()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[4;20h");

        Assert.AreEqual(2, result.Count);
        var sm0 = TestSeq.IsType<StandardModeToken>(result[0]);
        Assert.AreEqual(4, sm0.Mode);
        Assert.IsTrue(sm0.Enable);
        var sm1 = TestSeq.IsType<StandardModeToken>(result[1]);
        Assert.AreEqual(20, sm1.Mode);
        Assert.IsTrue(sm1.Enable);
    }

    [TestMethod]
    public void Tokenize_MouseTrackingModes_AllRecognized()
    {
        // Verify all mouse tracking private modes are correctly tokenized
        var result1000 = AnsiTokenizer.Tokenize("\x1b[?1000h");
        Assert.AreEqual(1000, TestSeq.IsType<PrivateModeToken>(TestSeq.Single(result1000)).Mode);

        var result1002 = AnsiTokenizer.Tokenize("\x1b[?1002h");
        Assert.AreEqual(1002, TestSeq.IsType<PrivateModeToken>(TestSeq.Single(result1002)).Mode);

        var result1003 = AnsiTokenizer.Tokenize("\x1b[?1003h");
        Assert.AreEqual(1003, TestSeq.IsType<PrivateModeToken>(TestSeq.Single(result1003)).Mode);

        var result1006 = AnsiTokenizer.Tokenize("\x1b[?1006h");
        Assert.AreEqual(1006, TestSeq.IsType<PrivateModeToken>(TestSeq.Single(result1006)).Mode);
    }

    #endregion

    #region Cursor Shape Tests

    [TestMethod]
    public void Tokenize_CursorShapeDefault_ReturnsDefaultToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[0q");

        var token = TestSeq.Single(result);
        Assert.AreSame(CursorShapeToken.Default, token);
    }

    [TestMethod]
    public void Tokenize_CursorShapeBlinkingBlock_ReturnsCorrectToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[1q");

        var token = TestSeq.Single(result);
        Assert.AreSame(CursorShapeToken.BlinkingBlock, token);
    }

    [TestMethod]
    public void Tokenize_CursorShapeSteadyBlock_ReturnsCorrectToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[2q");

        var token = TestSeq.Single(result);
        Assert.AreSame(CursorShapeToken.SteadyBlock, token);
    }

    [TestMethod]
    public void Tokenize_CursorShapeBlinkingUnderline_ReturnsCorrectToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[3q");

        var token = TestSeq.Single(result);
        Assert.AreSame(CursorShapeToken.BlinkingUnderline, token);
    }

    [TestMethod]
    public void Tokenize_CursorShapeSteadyUnderline_ReturnsCorrectToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[4q");

        var token = TestSeq.Single(result);
        Assert.AreSame(CursorShapeToken.SteadyUnderline, token);
    }

    [TestMethod]
    public void Tokenize_CursorShapeBlinkingBar_ReturnsCorrectToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[5q");

        var token = TestSeq.Single(result);
        Assert.AreSame(CursorShapeToken.BlinkingBar, token);
    }

    [TestMethod]
    public void Tokenize_CursorShapeSteadyBar_ReturnsCorrectToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[6q");

        var token = TestSeq.Single(result);
        Assert.AreSame(CursorShapeToken.SteadyBar, token);
    }

    [TestMethod]
    [DataRow("\x1b[ q", 0)]
    [DataRow("\x1b[0 q", 0)]
    [DataRow("\x1b[1 q", 1)]
    [DataRow("\x1b[2 q", 2)]
    [DataRow("\x1b[3 q", 3)]
    [DataRow("\x1b[4 q", 4)]
    [DataRow("\x1b[5 q", 5)]
    [DataRow("\x1b[6 q", 6)]
    public void Tokenize_DecscusrWithSpace_ReturnsCursorShapeToken(string input, int expectedShape)
    {
        var result = AnsiTokenizer.Tokenize(input);

        var token = TestSeq.IsType<CursorShapeToken>(TestSeq.Single(result));
        Assert.AreEqual(expectedShape, token.Shape);
    }

    [TestMethod]
    public void Tokenize_PrivateModeCursorShape_ReturnsUnrecognizedToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[?6 q");

        TestSeq.IsType<UnrecognizedSequenceToken>(TestSeq.Single(result));
    }

    #endregion

    #region Scroll Region Tests

    [TestMethod]
    public void Tokenize_ScrollRegionReset_ReturnsResetToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[r");

        var token = TestSeq.Single(result);
        Assert.AreSame(ScrollRegionToken.Reset, token);
    }

    [TestMethod]
    public void Tokenize_ScrollRegionExplicit_ReturnsCorrectRegion()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[5;20r");

        var token = TestSeq.Single(result);
        var scrollToken = TestSeq.IsType<ScrollRegionToken>(token);
        Assert.AreEqual(5, scrollToken.Top);
        Assert.AreEqual(20, scrollToken.Bottom);
    }

    #endregion

    #region Save/Restore Cursor Tests

    [TestMethod]
    public void Tokenize_SaveCursorAnsi_ReturnsAnsiToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[s");

        var token = TestSeq.Single(result);
        Assert.AreSame(SaveCursorToken.Ansi, token);
    }

    [TestMethod]
    public void Tokenize_RestoreCursorAnsi_ReturnsAnsiToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[u");

        var token = TestSeq.Single(result);
        Assert.AreSame(RestoreCursorToken.Ansi, token);
    }

    [TestMethod]
    public void Tokenize_SaveCursorDec_ReturnsDecToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b" + "7");

        var token = TestSeq.Single(result);
        Assert.AreSame(SaveCursorToken.Dec, token);
    }

    [TestMethod]
    public void Tokenize_RestoreCursorDec_ReturnsDecToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b" + "8");

        var token = TestSeq.Single(result);
        Assert.AreSame(RestoreCursorToken.Dec, token);
    }

    #endregion

    #region Kitty Keyboard Protocol Sequence Tests

    [TestMethod]
    public void Tokenize_KittyKeyboardPop_ReturnsSingleUnrecognizedToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[<u");

        var token = TestSeq.IsType<UnrecognizedSequenceToken>(TestSeq.Single(result));
        Assert.AreEqual("\x1b[<u", token.Sequence);
    }

    [TestMethod]
    public void Tokenize_KittyKeyboardPopFollowedByOtherSequences_ReturnsThreeTokens()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[<u\x1b[?25h\x1b[1;1H");

        Assert.HasCount(3, result);
        var pop = TestSeq.IsType<UnrecognizedSequenceToken>(result[0]);
        Assert.AreEqual("\x1b[<u", pop.Sequence);
        var show = TestSeq.IsType<PrivateModeToken>(result[1]);
        Assert.AreEqual(25, show.Mode);
        Assert.IsTrue(show.Enable);
        var move = TestSeq.IsType<CursorPositionToken>(result[2]);
        Assert.AreEqual(1, move.Row);
        Assert.AreEqual(1, move.Column);
    }

    [TestMethod]
    [DataRow("\x1b[>1u")]
    [DataRow("\x1b[?u")]
    [DataRow("\x1b[=1;1u")]
    [DataRow("\x1b[<1u")]
    public void Tokenize_KittyKeyboardPrefixedU_ReturnsUnrecognizedWithExactBytes(string input)
    {
        var result = AnsiTokenizer.Tokenize(input);

        var token = TestSeq.IsType<UnrecognizedSequenceToken>(TestSeq.Single(result));
        Assert.AreEqual(input, token.Sequence);
        Assert.AreEqual(input, AnsiTokenSerializer.Serialize(result));
    }

    [TestMethod]
    [DataRow("\x1b[<0;10")]
    [DataRow("\x1b[<0;10;5")]
    [DataRow("\x1b[<")]
    public void Tokenize_TruncatedSgrMouseReport_ReturnsUnrecognizedWithoutThrowing(string input)
    {
        var result = AnsiTokenizer.Tokenize(input);

        var token = TestSeq.IsType<UnrecognizedSequenceToken>(TestSeq.Single(result));
        Assert.AreEqual(input, token.Sequence);
    }

    [TestMethod]
    [DataRow("\x1b[<")]
    [DataRow("\x1b[<0;10")]
    [DataRow("\x1b[<0;10;5")]
    [DataRow("\x1b[")]
    [DataRow("\x1b[?")]
    [DataRow("\x1b[1;")]
    public void Tokenize_IncompleteCsiFollowedByEscape_PreservesFollowingCommand(string incomplete)
    {
        var input = incomplete + "\x1b[2;3H";
        var result = AnsiTokenizer.Tokenize(input);

        Assert.HasCount(2, result);
        var interrupted = TestSeq.IsType<UnrecognizedSequenceToken>(result[0]);
        Assert.AreEqual(incomplete, interrupted.Sequence);
        var move = TestSeq.IsType<CursorPositionToken>(result[1]);
        Assert.AreEqual(2, move.Row);
        Assert.AreEqual(3, move.Column);
        Assert.AreEqual(input, AnsiTokenSerializer.Serialize(result));
    }

    [TestMethod]
    [DataRow("\x1b[<0;10")]
    [DataRow("\x1b[?")]
    public void Tokenize_IncompleteCsiFollowedByDecEscape_PreservesFollowingCommand(string incomplete)
    {
        var input = incomplete + "\x1b" + "8";
        var result = AnsiTokenizer.Tokenize(input);

        Assert.HasCount(2, result);
        var interrupted = TestSeq.IsType<UnrecognizedSequenceToken>(result[0]);
        Assert.AreEqual(incomplete, interrupted.Sequence);
        Assert.AreSame(RestoreCursorToken.Dec, result[1]);
        Assert.AreEqual(input, AnsiTokenSerializer.Serialize(result));
    }

    [TestMethod]
    [DataRow("\x1b[<0;10")]
    [DataRow("\x1b[?")]
    public void Tokenize_IncompleteCsiFollowedByBareEscape_PreservesTrailingEscape(string incomplete)
    {
        var input = incomplete + "\x1b";
        var result = AnsiTokenizer.Tokenize(input);

        Assert.HasCount(2, result);
        var interrupted = TestSeq.IsType<UnrecognizedSequenceToken>(result[0]);
        Assert.AreEqual(incomplete, interrupted.Sequence);
        var escape = TestSeq.IsType<UnrecognizedSequenceToken>(result[1]);
        Assert.AreEqual("\x1b", escape.Sequence);
        Assert.AreEqual(input, AnsiTokenSerializer.Serialize(result));
    }

    [TestMethod]
    public void Tokenize_SgrMouseReportWithWrongFinalByte_ReturnsUnrecognized()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[<0;10;5uX");

        Assert.HasCount(2, result);
        var token = TestSeq.IsType<UnrecognizedSequenceToken>(result[0]);
        Assert.AreEqual("\x1b[<0;10;5u", token.Sequence);
        TestSeq.IsType<TextToken>(result[1]);
    }

    #endregion

    #region OSC Token Tests

    [TestMethod]
    public void Tokenize_OscHyperlinkWithBel_ReturnsOscToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b]8;;https://example.com\x07");

        var token = TestSeq.Single(result);
        var oscToken = TestSeq.IsType<OscToken>(token);
        Assert.AreEqual("8", oscToken.Command);
        Assert.AreEqual("", oscToken.Parameters);
        Assert.AreEqual("https://example.com", oscToken.Payload);
    }

    [TestMethod]
    public void Tokenize_OscHyperlinkWithST_ReturnsOscToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b]8;;https://example.com\x1b\\");

        var token = TestSeq.Single(result);
        var oscToken = TestSeq.IsType<OscToken>(token);
        Assert.AreEqual("8", oscToken.Command);
        Assert.AreEqual("https://example.com", oscToken.Payload);
    }

    [TestMethod]
    public void Tokenize_OscHyperlinkWithParams_PreservesParams()
    {
        var result = AnsiTokenizer.Tokenize("\x1b]8;id=mylink;https://example.com\x07");

        var token = TestSeq.Single(result);
        var oscToken = TestSeq.IsType<OscToken>(token);
        Assert.AreEqual("8", oscToken.Command);
        Assert.AreEqual("id=mylink", oscToken.Parameters);
        Assert.AreEqual("https://example.com", oscToken.Payload);
    }

    [TestMethod]
    public void Tokenize_OscHyperlinkEnd_ReturnsOscWithEmptyPayload()
    {
        var result = AnsiTokenizer.Tokenize("\x1b]8;;\x07");

        var token = TestSeq.Single(result);
        var oscToken = TestSeq.IsType<OscToken>(token);
        Assert.AreEqual("8", oscToken.Command);
        Assert.AreEqual("", oscToken.Parameters);
        Assert.AreEqual("", oscToken.Payload);
    }

    [TestMethod]
    public void Tokenize_OscWithC1Start_ReturnsOscToken()
    {
        var result = AnsiTokenizer.Tokenize("\x9d" + "8;;https://example.com\x07");

        var token = TestSeq.Single(result);
        var oscToken = TestSeq.IsType<OscToken>(token);
        Assert.AreEqual("8", oscToken.Command);
        Assert.AreEqual("https://example.com", oscToken.Payload);
    }

    [TestMethod]
    public void Tokenize_OscWithC1Terminator_ReturnsOscToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b]8;;https://example.com\x9c");

        var token = TestSeq.Single(result);
        var oscToken = TestSeq.IsType<OscToken>(token);
        Assert.AreEqual("8", oscToken.Command);
        Assert.AreEqual("https://example.com", oscToken.Payload);
    }

    [TestMethod]
    public void Tokenize_OscWindowTitle_ReturnsOscToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b]0;My Window Title\x07");

        var token = TestSeq.Single(result);
        var oscToken = TestSeq.IsType<OscToken>(token);
        Assert.AreEqual("0", oscToken.Command);
        Assert.AreEqual("My Window Title", oscToken.Payload);
    }

    #endregion

    #region DCS Token Tests

    [TestMethod]
    public void Tokenize_DcsSequence_ReturnsDcsToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1bPq#0;2;0;0;0\x1b\\");

        var token = TestSeq.Single(result);
        var dcsToken = TestSeq.IsType<DcsToken>(token);
        Assert.AreEqual("q#0;2;0;0;0", dcsToken.Payload);
    }

    [TestMethod]
    public void Tokenize_DcsWithC1Start_ReturnsDcsToken()
    {
        var result = AnsiTokenizer.Tokenize("\x90q#0;2;0;0;0\x1b\\");

        var token = TestSeq.Single(result);
        var dcsToken = TestSeq.IsType<DcsToken>(token);
        Assert.AreEqual("q#0;2;0;0;0", dcsToken.Payload);
    }

    [TestMethod]
    public void Tokenize_DcsWithC1Terminator_ReturnsDcsToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1bPq#0;2;0;0;0\x9c");

        var token = TestSeq.Single(result);
        var dcsToken = TestSeq.IsType<DcsToken>(token);
        Assert.AreEqual("q#0;2;0;0;0", dcsToken.Payload);
    }

    #endregion

    #region Unrecognized Sequence Tests

    [TestMethod]
    public void Tokenize_UnrecognizedEscapeSequence_ReturnsUnrecognizedToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1bX");

        var token = TestSeq.Single(result);
        var unrecToken = TestSeq.IsType<UnrecognizedSequenceToken>(token);
        Assert.AreEqual("\x1bX", unrecToken.Sequence);
    }

    [TestMethod]
    public void Tokenize_IncompleteEscapeSequence_ReturnsUnrecognizedToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b");

        var token = TestSeq.Single(result);
        var unrecToken = TestSeq.IsType<UnrecognizedSequenceToken>(token);
        Assert.AreEqual("\x1b", unrecToken.Sequence);
    }

    [TestMethod]
    public void Tokenize_UnknownCsiCommand_ReturnsUnrecognizedToken()
    {
        // Use CSI W which is not a standard command
        var result = AnsiTokenizer.Tokenize("\x1b[5W");

        var token = TestSeq.Single(result);
        var unrecToken = TestSeq.IsType<UnrecognizedSequenceToken>(token);
        Assert.AreEqual("\x1b[5W", unrecToken.Sequence);
    }
    
    [TestMethod]
    public void Tokenize_BackTab_ReturnsBackTabToken()
    {
        // CSI Z is Shift+Tab (Backtab)
        var result = AnsiTokenizer.Tokenize("\x1b[Z");

        var token = TestSeq.Single(result);
        Assert.AreSame(BackTabToken.Instance, token);
    }

    #endregion

    #region Complex Sequence Tests

    [TestMethod]
    public void Tokenize_ColoredText_ReturnsCorrectTokenSequence()
    {
        // ESC[31m (red) + "Hello" + ESC[0m (reset)
        var result = AnsiTokenizer.Tokenize("\x1b[31mHello\x1b[0m");

        TestSeq.Collection(result, t => Assert.AreEqual("31", TestSeq.IsType<SgrToken>(t).Parameters), t => Assert.AreEqual("Hello", TestSeq.IsType<TextToken>(t).Text), t => Assert.AreEqual("0", TestSeq.IsType<SgrToken>(t).Parameters));
    }

    [TestMethod]
    public void Tokenize_PositionedText_ReturnsCorrectTokenSequence()
    {
        // ESC[5;10H + "Hello"
        var result = AnsiTokenizer.Tokenize("\x1b[5;10HHello");

        TestSeq.Collection(result, t =>
            {
                var pos = TestSeq.IsType<CursorPositionToken>(t);
                Assert.AreEqual(5, pos.Row);
                Assert.AreEqual(10, pos.Column);
            }, t => Assert.AreEqual("Hello", TestSeq.IsType<TextToken>(t).Text));
    }

    [TestMethod]
    public void Tokenize_MultiLineOutput_ReturnsCorrectSequence()
    {
        var result = AnsiTokenizer.Tokenize("Line 1\r\nLine 2\r\nLine 3");

        TestSeq.Collection(result, t => Assert.AreEqual("Line 1", TestSeq.IsType<TextToken>(t).Text), t => Assert.AreSame(ControlCharacterToken.CarriageReturn, t), t => Assert.AreSame(ControlCharacterToken.LineFeed, t), t => Assert.AreEqual("Line 2", TestSeq.IsType<TextToken>(t).Text), t => Assert.AreSame(ControlCharacterToken.CarriageReturn, t), t => Assert.AreSame(ControlCharacterToken.LineFeed, t), t => Assert.AreEqual("Line 3", TestSeq.IsType<TextToken>(t).Text));
    }

    [TestMethod]
    public void Tokenize_HyperlinkWithText_ReturnsCorrectSequence()
    {
        // Start hyperlink, text, end hyperlink
        var result = AnsiTokenizer.Tokenize("\x1b]8;;https://example.com\x07" + "Click here\x1b]8;;\x07");

        TestSeq.Collection(result, t =>
            {
                var osc = TestSeq.IsType<OscToken>(t);
                Assert.AreEqual("8", osc.Command);
                Assert.AreEqual("https://example.com", osc.Payload);
            }, t => Assert.AreEqual("Click here", TestSeq.IsType<TextToken>(t).Text), t =>
            {
                var osc = TestSeq.IsType<OscToken>(t);
                Assert.AreEqual("8", osc.Command);
                Assert.AreEqual("", osc.Payload);
            });
    }

    [TestMethod]
    public void Tokenize_ClearAndPosition_ReturnsCorrectSequence()
    {
        // Clear screen + position cursor + write text
        var result = AnsiTokenizer.Tokenize("\x1b[2J\x1b[1;1HWelcome");

        TestSeq.Collection(result, t =>
            {
                var clear = TestSeq.IsType<ClearScreenToken>(t);
                Assert.AreEqual(ClearMode.All, clear.Mode);
            }, t =>
            {
                var pos = TestSeq.IsType<CursorPositionToken>(t);
                Assert.AreEqual(1, pos.Row);
                Assert.AreEqual(1, pos.Column);
            }, t => Assert.AreEqual("Welcome", TestSeq.IsType<TextToken>(t).Text));
    }

    [TestMethod]
    public void Tokenize_AlternateScreenSequence_ReturnsCorrectSequence()
    {
        // Enter alternate screen + clear + text + exit alternate screen
        var result = AnsiTokenizer.Tokenize("\x1b[?1049h\x1b[2JHello\x1b[?1049l");

        TestSeq.Collection(result, t =>
            {
                var pm = TestSeq.IsType<PrivateModeToken>(t);
                Assert.AreEqual(1049, pm.Mode);
                Assert.IsTrue(pm.Enable);
            }, t => TestSeq.IsType<ClearScreenToken>(t), t => Assert.AreEqual("Hello", TestSeq.IsType<TextToken>(t).Text), t =>
            {
                var pm = TestSeq.IsType<PrivateModeToken>(t);
                Assert.AreEqual(1049, pm.Mode);
                Assert.IsFalse(pm.Enable);
            });
    }

    [TestMethod]
    public void Tokenize_SaveRestoreCursor_ReturnsCorrectSequence()
    {
        // Save cursor, move, restore cursor
        var result = AnsiTokenizer.Tokenize("\x1b" + "7\x1b[10;20H\x1b" + "8");

        TestSeq.Collection(result, t => Assert.AreSame(SaveCursorToken.Dec, t), t =>
            {
                var pos = TestSeq.IsType<CursorPositionToken>(t);
                Assert.AreEqual(10, pos.Row);
                Assert.AreEqual(20, pos.Column);
            }, t => Assert.AreSame(RestoreCursorToken.Dec, t));
    }

    #endregion

    #region Edge Cases

    [TestMethod]
    public void Tokenize_TrailingEscape_ReturnsUnrecognizedToken()
    {
        var result = AnsiTokenizer.Tokenize("Hello\x1b");

        TestSeq.Collection(result, t => Assert.AreEqual("Hello", TestSeq.IsType<TextToken>(t).Text), t => TestSeq.IsType<UnrecognizedSequenceToken>(t));
    }

    [TestMethod]
    public void Tokenize_IncompleteCsi_ReturnsUnrecognizedToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[123");

        var token = TestSeq.Single(result);
        TestSeq.IsType<UnrecognizedSequenceToken>(token);
    }

    [TestMethod]
    public void Tokenize_IncompleteOsc_ReturnsText()
    {
        // OSC without terminator - should not be parsed as OSC
        // The ESC ] will be treated as an unrecognized escape
        var result = AnsiTokenizer.Tokenize("\x1b]8;;https://example.com");

        // Since there's no terminator, the OSC parsing fails
        // and we get an unrecognized sequence for the ESC ]
        Assert.IsTrue(result.Count >= 1);
    }

    [TestMethod]
    public void Tokenize_EmptyGrapheme_HandledCorrectly()
    {
        var result = AnsiTokenizer.Tokenize("");
        Assert.IsEmpty(result);
    }

    [TestMethod]
    public void Tokenize_MixedSgrAndClear_ReturnsCorrectSequence()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[1;31m\x1b[2K");

        TestSeq.Collection(result, t => Assert.AreEqual("1;31", TestSeq.IsType<SgrToken>(t).Parameters), t =>
            {
                var clear = TestSeq.IsType<ClearLineToken>(t);
                Assert.AreEqual(ClearMode.All, clear.Mode);
            });
    }

    #endregion

    #region DECSLRM Tests

    [TestMethod]
    public void Tokenize_DECSLRM_WithParameters_ReturnsLeftRightMarginToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[91;178s");

        var token = TestSeq.Single(result);
        var lrmToken = TestSeq.IsType<LeftRightMarginToken>(token);
        Assert.AreEqual(91, lrmToken.Left);
        Assert.AreEqual(178, lrmToken.Right);
    }

    [TestMethod]
    public void Tokenize_SaveCursor_WithNoParameters_ReturnsSaveCursorToken()
    {
        var result = AnsiTokenizer.Tokenize("\x1b[s");

        var token = TestSeq.Single(result);
        TestSeq.IsType<SaveCursorToken>(token);
    }

    #endregion

    #region Arrow Key With Modifiers Tests

    [TestMethod]
    [DataRow("\x1b[A", CursorMoveDirection.Up)]
    [DataRow("\x1b[B", CursorMoveDirection.Down)]
    [DataRow("\x1b[C", CursorMoveDirection.Forward)]
    [DataRow("\x1b[D", CursorMoveDirection.Back)]
    public void Tokenize_PlainArrowKey_ReturnsCursorMoveToken(string input, CursorMoveDirection expectedDirection)
    {
        var result = AnsiTokenizer.Tokenize(input);

        var token = TestSeq.Single(result);
        var moveToken = TestSeq.IsType<CursorMoveToken>(token);
        Assert.AreEqual(expectedDirection, moveToken.Direction);
        Assert.AreEqual(1, moveToken.Count);
    }

    [TestMethod]
    [DataRow("\x1b[1;2D", CursorMoveDirection.Back, 2)]   // Shift+Left
    [DataRow("\x1b[1;5D", CursorMoveDirection.Back, 5)]   // Ctrl+Left
    [DataRow("\x1b[1;2C", CursorMoveDirection.Forward, 2)] // Shift+Right
    [DataRow("\x1b[1;5C", CursorMoveDirection.Forward, 5)] // Ctrl+Right
    [DataRow("\x1b[1;3A", CursorMoveDirection.Up, 3)]     // Alt+Up
    [DataRow("\x1b[1;6B", CursorMoveDirection.Down, 6)]   // Shift+Ctrl+Down
    public void Tokenize_ArrowKeyWithModifiers_ReturnsArrowKeyToken(string input, CursorMoveDirection expectedDirection, int expectedModifiers)
    {
        var result = AnsiTokenizer.Tokenize(input);

        var token = TestSeq.Single(result);
        var arrowToken = TestSeq.IsType<ArrowKeyToken>(token);
        Assert.AreEqual(expectedDirection, arrowToken.Direction);
        Assert.AreEqual(expectedModifiers, arrowToken.Modifiers);
    }

    [TestMethod]
    [DataRow("\x1b[5A", CursorMoveDirection.Up, 5)]    // Move up 5 lines (no modifiers)
    [DataRow("\x1b[10C", CursorMoveDirection.Forward, 10)] // Move right 10 columns (no modifiers)
    public void Tokenize_CursorMoveWithCount_ReturnsCursorMoveToken(string input, CursorMoveDirection expectedDirection, int expectedCount)
    {
        var result = AnsiTokenizer.Tokenize(input);

        var token = TestSeq.Single(result);
        var moveToken = TestSeq.IsType<CursorMoveToken>(token);
        Assert.AreEqual(expectedDirection, moveToken.Direction);
        Assert.AreEqual(expectedCount, moveToken.Count);
    }

    #endregion

    #region CSI Parameter Edge Cases

    [TestMethod]
    public void Tokenize_CursorPositionParameters_KeepsValuesAndOriginalText()
    {
        AssertTokens("\x1b[H", new CursorPositionToken(1, 1, ""));
        AssertTokens("\x1b[;H", new CursorPositionToken(1, 1, ";"));
        AssertTokens("\x1b[1;1H", new CursorPositionToken(1, 1, "1;1"));
        AssertTokens("\x1b[5;H", new CursorPositionToken(5, 1, "5;"));
        AssertTokens("\x1b[;7H", new CursorPositionToken(1, 7, ";7"));
        AssertTokens("\x1b[0;0H", new CursorPositionToken(0, 0, "0;0"));
        AssertTokens("\x1b[-2;+3f", new CursorPositionToken(-2, 3, "-2;+3"));
        AssertTokens("\x1b[ 5 ;007H", new CursorPositionToken(5, 7, " 5 ;007"));
        AssertTokens("\x1b[0000000012;4H", new CursorPositionToken(12, 4, "0000000012;4"));
        AssertTokens("\x1b[2147483647;4H", new CursorPositionToken(int.MaxValue, 4, "2147483647;4"));
        AssertTokens("\x1b[2147483648;4H", new CursorPositionToken(1, 4, "2147483648;4"));
        AssertTokens("\x1b[3;4;5H", new CursorPositionToken(3, 4, "3;4;5"));
        AssertTokens("\x1b[3:1;4H", new CursorPositionToken(1, 4, "3:1;4"));
        AssertTokens("\x1b[>3;4H", new CursorPositionToken(1, 4, ">3;4"));
        AssertTokens("\x1b[?3;4H", new CursorPositionToken(3, 4, "3;4"));
    }

    [TestMethod]
    public void Tokenize_CursorMoveParameters_FallBackToOne()
    {
        AssertTokens("\x1b[0C", new CursorMoveToken(CursorMoveDirection.Forward, 1));
        AssertTokens("\x1b[-3C", new CursorMoveToken(CursorMoveDirection.Forward, 1));
        AssertTokens("\x1b[+3C", new CursorMoveToken(CursorMoveDirection.Forward, 3));
        AssertTokens("\x1b[15A", new CursorMoveToken(CursorMoveDirection.Up, 15));
        AssertTokens("\x1b[16A", new CursorMoveToken(CursorMoveDirection.Up, 16));
        AssertTokens("\x1b[99999999999B", new CursorMoveToken(CursorMoveDirection.Down, 1));
        AssertTokens("\x1b[>5D", new CursorMoveToken(CursorMoveDirection.Back, 1));
        AssertTokens("\x1b[?5D", new CursorMoveToken(CursorMoveDirection.Back, 5));
        AssertTokens("\x1b[;C", new CursorMoveToken(CursorMoveDirection.Forward, 1));
        AssertTokens("\x1b[5;C", new CursorMoveToken(CursorMoveDirection.Forward, 5));
        AssertTokens("\x1b[5;1C", new CursorMoveToken(CursorMoveDirection.Forward, 5));
        AssertTokens("\x1b[5;2C", new ArrowKeyToken(CursorMoveDirection.Forward, 2));
        AssertTokens("\x1b[;5C", new ArrowKeyToken(CursorMoveDirection.Forward, 5));
        AssertTokens("\x1b[1;5;9C", new ArrowKeyToken(CursorMoveDirection.Forward, 5));
        AssertTokens("\x1b[E", new CursorMoveToken(CursorMoveDirection.NextLine, 1));
        AssertTokens("\x1b[3E", new CursorMoveToken(CursorMoveDirection.NextLine, 3));
        AssertTokens("\x1b[3;4E", new CursorMoveToken(CursorMoveDirection.NextLine, 1));
        AssertTokens("\x1b[F", new CursorMoveToken(CursorMoveDirection.PreviousLine, 1));
        AssertTokens("\x1b[2F", new CursorMoveToken(CursorMoveDirection.PreviousLine, 2));
        AssertTokens("\x1b[0G", new CursorColumnToken(1));
        AssertTokens("\x1b[80G", new CursorColumnToken(80));
        AssertTokens("\x1b[12d", new CursorRowToken(12));
        AssertTokens("\x1b[;5X", new EraseCharacterToken(1));
        AssertTokens("\x1b[5X", new EraseCharacterToken(5));
        AssertTokens("\x1b[0L", new InsertLinesToken(1));
        AssertTokens("\x1b[0@", new InsertCharacterToken(0));
        AssertTokens("\x1b[-1P", new DeleteCharacterToken(1));
    }

    [TestMethod]
    public void Tokenize_ModifiedFunctionKeys_NeedExactlyTwoParameters()
    {
        AssertTokens("\x1b[1;5P", new SpecialKeyToken(11, 5));
        AssertTokens("\x1b[1;5Q", new SpecialKeyToken(12, 5));
        AssertTokens("\x1b[1;5R", new SpecialKeyToken(13, 5));
        AssertTokens("\x1b[1;16S", new SpecialKeyToken(14, 16));
        AssertTokens("\x1b[1;17S", new ScrollUpToken(1));
        AssertTokens("\x1b[1;1P", new DeleteCharacterToken(1));
        AssertTokens("\x1b[1;5;P", new DeleteCharacterToken(1));
        AssertTokens("\x1b[2;5P", new DeleteCharacterToken(1));
        AssertTokens("\x1b[2Q", new UnrecognizedSequenceToken("\x1b[2Q"));
        AssertTokens("\x1b[24;80R", new UnrecognizedSequenceToken("\x1b[24;80R"));
        AssertTokens("\x1b[1;17F", new SpecialKeyToken(4, 17));
        AssertTokens("\x1b[1;1F", new CursorMoveToken(CursorMoveDirection.PreviousLine, 1));
        AssertTokens("\x1b[1;5;F", new CursorMoveToken(CursorMoveDirection.PreviousLine, 1));
        AssertTokens("\x1b[~", new SpecialKeyToken(0, 1));
        AssertTokens("\x1b[;5~", new SpecialKeyToken(0, 1));
        AssertTokens("\x1b[3;~", new SpecialKeyToken(3, 1));
        AssertTokens("\x1b[3;5;7~", new SpecialKeyToken(3, 5));
    }

    [TestMethod]
    public void Tokenize_ModeParameters_SkipsPartsThatAreNotNumbers()
    {
        AssertTokens("\x1b[?h");
        AssertTokens("\x1b[l");
        AssertTokens("\x1b[?;25;;!;?7;1049;l", new PrivateModeToken(25, false), new PrivateModeToken(1049, false));
        AssertTokens("\x1b[?-5;+6;99999999999h", new PrivateModeToken(-5, true), new PrivateModeToken(6, true));
        AssertTokens("\x1b[4;20h", new StandardModeToken(4, true), new StandardModeToken(20, true));
        AssertTokens("\x1b[>4l");
    }

    [TestMethod]
    public void Tokenize_EraseAndRegionParameters_UseDefaults()
    {
        AssertTokens("\x1b[3J", new ClearScreenToken(ClearMode.AllAndScrollback));
        AssertTokens("\x1b[4J", new ClearScreenToken(ClearMode.ToEnd));
        AssertTokens("\x1b[2;1J", new ClearScreenToken(ClearMode.ToEnd));
        AssertTokens("\x1b[?2J", new ClearScreenToken(ClearMode.All, Selective: true));
        AssertTokens("\x1b[3K", new ClearLineToken(ClearMode.ToEnd));
        AssertTokens("\x1b[-1K", new ClearLineToken(ClearMode.ToEnd));
        AssertTokens("\x1b[?K", new ClearLineToken(ClearMode.ToEnd, Selective: true));
        AssertTokens("\x1b[?1K", new ClearLineToken(ClearMode.ToStart, Selective: true));
        AssertTokens("\x1b[;r", new ScrollRegionToken(0, 0));
        AssertTokens("\x1b[5r", new ScrollRegionToken(5, 0));
        AssertTokens("\x1b[;20r", new ScrollRegionToken(0, 20));
        AssertTokens("\x1b[2;20;9r", new ScrollRegionToken(2, 20));
        AssertTokens("\x1b[;178s", new LeftRightMarginToken(1, 178));
        AssertTokens("\x1b[5;s", new LeftRightMarginToken(5, 0));
        AssertTokens("\x1b[;;5$z", new RectangularEraseToken(1, 1, 5, 1, Selective: false));
        AssertTokens("\x1b[;g", new TabClearToken(0));
    }

    [TestMethod]
    public void Tokenize_IntermediatesAndPrivateMarkers_KeepTheirMeaning()
    {
        AssertTokens("\x1b[!p", SoftResetToken.Instance);
        AssertTokens("\x1b[?!p", new UnrecognizedSequenceToken("\x1b[?!p"));
        AssertTokens("\x1b[0!p", new UnrecognizedSequenceToken("\x1b[0!p"));
        AssertTokens("\x1b[c", new DeviceAttributesQueryToken());
        AssertTokens("\x1b[0c", new DeviceAttributesQueryToken());
        AssertTokens("\x1b[00c", new UnrecognizedSequenceToken("\x1b[00c"));
        AssertTokens("\x1b[>0c", new UnrecognizedSequenceToken("\x1b[>0c"));
        AssertTokens("\x1b[?0c", new UnrecognizedSequenceToken("\x1b[?0c"));
        AssertTokens("\x1b[ 14t", new WindowOperationToken(14));
        AssertTokens("\x1b[14;2t", new UnrecognizedSequenceToken("\x1b[14;2t"));
        AssertTokens("\x1b[?6n", new DeviceStatusReportToken(6));
        AssertTokens("\x1b[;n", new UnrecognizedSequenceToken("\x1b[;n"));
        AssertTokens("\x1b[ 1\" q", new DecscaToken(1));
        AssertTokens("\x1b[\"q", new DecscaToken(0));
        AssertTokens("\x1b[1  q", new UnrecognizedSequenceToken("\x1b[1  q"));
        AssertTokens("\x1b['~", new DeleteColumnsToken(1));
        AssertTokens("\x1b[0'~", new DeleteColumnsToken(0));
        AssertTokens("\x1b[3$y", new UnrecognizedSequenceToken("\x1b[3$y"));
    }

    [TestMethod]
    public void Tokenize_RepeatedCursorAndModeSequences_ReusesTokens()
    {
        var text = string.Concat(Enumerable.Repeat("\x1b[?25l\x1b[12;40H\x1b[K\x1b[C\x1b[J", 100));

        var tokens = AnsiTokenizer.Tokenize(text);

        Assert.HasCount(500, tokens);
        // Tests that run in parallel share the tables, so leave room for replaced tokens.
        var instances = new HashSet<object>(tokens, ReferenceEqualityComparer.Instance);
        Assert.IsTrue(instances.Count < 50, $"Expected reused tokens, but found {instances.Count} instances.");
    }

    [TestMethod]
    public void Tokenize_MorePositionsAndModesThanSharedTokensOnManyThreads_KeepsValues()
    {
        // Many of these share a slot, so they replace each other all the time.
        var positions = (from row in Enumerable.Range(1, 40)
                         from column in Enumerable.Range(1, 100)
                         select (Row: row, Column: column)).ToArray();
        var positionText = string.Concat(positions.Select(p => $"\x1b[{p.Row};{p.Column}H"));
        var modeText = string.Concat(Enumerable.Range(0, 2_100).Select(mode => $"\x1b[?{mode}h\x1b[?{mode}l"));

        Parallel.For(0, 8, _ =>
        {
            var tokens = AnsiTokenizer.Tokenize(positionText);
            Assert.HasCount(positions.Length, tokens);
            for (var i = 0; i < tokens.Count; i++)
            {
                var (row, column) = positions[i];
                Assert.AreEqual(new CursorPositionToken(row, column, $"{row};{column}"), tokens[i]);
            }

            tokens = AnsiTokenizer.Tokenize(modeText);
            Assert.HasCount(4_200, tokens);
            for (var i = 0; i < tokens.Count; i++)
                Assert.AreEqual(new PrivateModeToken(i / 2, i % 2 == 0), tokens[i]);
        });
    }

    private static void AssertTokens(string input, params AnsiToken[] expected)
    {
        var printableInput = input.Replace("\x1b", "ESC");
        TestSeq.AreEqual(expected, AnsiTokenizer.Tokenize(input), $"Input: {printableInput}");
    }

    #endregion
}
