namespace Hex1b.Tokens;

/// <summary>
/// Parses ANSI text into a list of tokens.
/// </summary>
public static class AnsiTokenizer
{
    private static readonly TokenizerOptions s_defaultOptions = new();
    private static readonly TokenizerOptions s_withoutDcsOptions = new()
    {
        RecognizeDcs = false,
    };

    /// <summary>
    /// Tokenizes the given text into a list of ANSI tokens.
    /// </summary>
    /// <param name="text">The text to tokenize, which may contain ANSI escape sequences.</param>
    /// <returns>A read-only list of tokens representing the parsed text.</returns>
    public static IReadOnlyList<AnsiToken> Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var tokens = new List<AnsiToken>();
        Tokenize(text, s_defaultOptions, tokens);
        return tokens;
    }

    /// <summary>
    /// Appends the tokens of the given text to <paramref name="tokens"/>, without recognizing DCS sequences.
    /// </summary>
    internal static void TokenizeWithoutDcs(string text, List<AnsiToken> tokens) =>
        Tokenize(text, s_withoutDcsOptions, tokens);

    private static void Tokenize(string text, TokenizerOptions options, List<AnsiToken> tokens)
    {
        int i = 0;
        int textStart = -1;

        while (i < text.Length)
        {
            var textLength = ControlFreeLength(text, i);
            if (textLength > 0)
            {
                if (textStart < 0)
                    textStart = i;
                i += textLength;
                continue;
            }

            // Check for OSC sequence (ESC ] or 0x9D)
            if (TryParseOscSequence(text, i, out var oscConsumed, out var oscCommand, out var oscParams, out var oscPayload, out var oscUseEscBackslash))
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new OscToken(oscCommand, oscParams, oscPayload, oscUseEscBackslash)
                {
                    OriginalSequenceByteCount = oscCommand == "7501"
                        ? System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(i, oscConsumed)) : null
                });
                i += oscConsumed;
            }
            // Check for APC sequence (ESC _ or 0x9F)
            else if (TryParseApcSequence(text, i, out var apcConsumed, out var apcContent))
            {
                FlushTextToken(text, ref textStart, i, tokens);
                // KGP (Kitty Graphics Protocol): APC content starts with 'G'
                if (apcContent.Length > 0 && apcContent[0] == 'G')
                {
                    var semicolonIndex = apcContent.IndexOf(';');
                    string controlData;
                    string payload;
                    if (semicolonIndex >= 0)
                    {
                        controlData = apcContent.Substring(1, semicolonIndex - 1);
                        payload = apcContent.Substring(semicolonIndex + 1);
                    }
                    else
                    {
                        controlData = apcContent.Substring(1);
                        payload = "";
                    }
                    tokens.Add(new KgpToken(controlData, payload));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken($"\x1b_{apcContent}\x1b\\"));
                }
                i += apcConsumed;
            }
            // Check for DCS sequence (ESC P or 0x90) - Sixel starts with ESC P q
            else if (options.RecognizeDcs &&
                TryParseDcsSequence(text, i, out var dcsConsumed, out var dcsPayload))
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new DcsToken(dcsPayload));
                i += dcsConsumed;
            }
            // Check for CSI sequence (ESC [)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                i = ParseCsiSequence(text, i, tokens);
            }
            // Check for SS3 sequence (ESC O) - function keys F1-F4 and arrow keys in application mode
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == 'O' && i + 2 < text.Length)
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new Ss3Token(text[i + 2]));
                i += 3;
            }
            // Check for RIS (ESC c) — full terminal reset
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == 'c')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(RisToken.Instance);
                i += 2;
            }
            else if (text[i] == '\x1b' && i + 2 < text.Length && text[i + 1] == '#' &&
                     text[i + 2] is >= '3' and <= '6')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new LineRenditionToken(text[i + 2] switch
                {
                    '3' => LineRendition.DoubleHeightTop,
                    '4' => LineRendition.DoubleHeightBottom,
                    '5' => LineRendition.SingleWidth,
                    _ => LineRendition.DoubleWidth
                }));
                i += 3;
            }
            // Check for DECALN (ESC # 8) — screen alignment test
            else if (text[i] == '\x1b' && i + 2 < text.Length && text[i + 1] == '#' && text[i + 2] == '8')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(DecalnToken.Instance);
                i += 3;
            }
            // Check for DEC save cursor (ESC 7)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '7')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(SaveCursorToken.Dec);
                i += 2;
            }
            // Check for DEC restore cursor (ESC 8)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '8')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(RestoreCursorToken.Dec);
                i += 2;
            }
            // Check for Index (ESC D) - move cursor down, scroll if at bottom
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == 'D')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(IndexToken.Instance);
                i += 2;
            }
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == 'H')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(TabSetToken.Instance);
                i += 2;
            }
            // Check for Reverse Index (ESC M) - move cursor up, scroll if at top
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == 'M')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(ReverseIndexToken.Instance);
                i += 2;
            }
            // Check for G0 character set designation (ESC ( X)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '(' && i + 2 < text.Length)
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new CharacterSetToken(0, text[i + 2]));
                i += 3;
            }
            // Check for G1 character set designation (ESC ) X)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == ')' && i + 2 < text.Length)
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new CharacterSetToken(1, text[i + 2]));
                i += 3;
            }
            // Check for G2 character set designation (ESC * X)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '*' && i + 2 < text.Length)
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new CharacterSetToken(2, text[i + 2]));
                i += 3;
            }
            // Check for G3 character set designation (ESC + X)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '+' && i + 2 < text.Length)
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new CharacterSetToken(3, text[i + 2]));
                i += 3;
            }
            // Check for Application Keypad Mode (ESC =)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '=')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(KeypadModeToken.ApplicationMode);
                i += 2;
            }
            // Check for Normal Keypad Mode (ESC >)
            else if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '>')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(KeypadModeToken.NormalMode);
                i += 2;
            }
            // Check for control characters
            else if (text[i] == '\n')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(ControlCharacterToken.LineFeed);
                i++;
            }
            else if (text[i] == '\r')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(ControlCharacterToken.CarriageReturn);
                i++;
            }
            else if (text[i] == '\t')
            {
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(ControlCharacterToken.Tab);
                i++;
            }
            else if (text[i] == '\b')
            {
                // Backspace (0x08) - moves cursor left
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(ControlCharacterToken.Backspace);
                i++;
            }
            else if (text[i] == '\x0E')
            {
                // SO (Shift Out) — invoke G1 into GL
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new ControlCharacterToken('\x0E'));
                i++;
            }
            else if (text[i] == '\x0F')
            {
                // SI (Shift In) — invoke G0 into GL
                FlushTextToken(text, ref textStart, i, tokens);
                tokens.Add(new ControlCharacterToken('\x0F'));
                i++;
            }
            else if (text[i] == '\x1b')
            {
                // Unrecognized escape sequence - capture the ESC and following character if any
                FlushTextToken(text, ref textStart, i, tokens);
                if (i + 1 < text.Length)
                {
                    tokens.Add(new UnrecognizedSequenceToken(text.Substring(i, 2)));
                    i += 2;
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken("\x1b"));
                    i++;
                }
            }
            else
            {
                // A control character without a token of its own stays part of the text
                if (textStart < 0)
                    textStart = i;
                i++;
            }
        }

        // Flush any remaining text
        FlushTextToken(text, ref textStart, i, tokens);
    }

    private static void FlushTextToken(string text, ref int textStart, int currentPos, List<AnsiToken> tokens)
    {
        if (textStart >= 0)
        {
            tokens.Add(new TextToken(text[textStart..currentPos]));
            textStart = -1;
        }
    }

    private static int ParseCsiSequence(string text, int start, List<AnsiToken> tokens)
    {
        // Find the CSI final byte after ESC [.
        int end = start + 2;
        
        // Check for private mode indicator (?)
        bool isPrivateMode = end < text.Length && text[end] == '?';
        if (isPrivateMode)
            end++;

        // Read parameters/intermediates until we hit a CSI final byte (0x40-0x7E).
        // Parameter bytes are 0x30-0x3F and intermediate bytes are 0x20-0x2F.
        while (end < text.Length && (text[end] < '\x40' || text[end] > '\x7e'))
        {
            // A new ESC interrupts this CSI; leave it for the outer tokenizer.
            if (text[end] == '\x1b')
            {
                tokens.Add(new UnrecognizedSequenceToken(text[start..end]));
                return end;
            }

            end++;
        }

        if (end >= text.Length)
        {
            // Incomplete sequence
            tokens.Add(new UnrecognizedSequenceToken(text[start..]));
            return text.Length;
        }

        if (text[start + 2] == '<')
        {
            return ParseSgrMouseSequence(text, start, end, tokens);
        }

        var command = text[end];
        var paramStart = start + 2 + (isPrivateMode ? 1 : 0);
        if (command == 'm')
        {
            // SGR - Select Graphic Rendition. Programs repeat a small set of codes,
            // so look for an existing token before creating the parameter string.
            tokens.Add(AnsiTokenCache.GetSgrToken(text.AsSpan(paramStart, end - paramStart)));
            return end + 1;
        }

        var parameters = text.AsSpan(paramStart, end - paramStart);

        switch (command)
        {
            case 'H':
            case 'f':
                // Cursor position (CUP/HVP)
                ParseCursorPosition(parameters, tokens);
                break;

            case 'g':
                // Tab Clear (TBC): CSI Ps g
                {
                    var mode = parameters.IsEmpty ? 0 : (int.TryParse(parameters, out var m) ? m : 0);
                    tokens.Add(new TabClearToken(mode));
                }
                break;

            case 'J':
                // Clear screen (ED) or Selective Erase in Display (DECSED)
                ParseClearScreen(parameters, isPrivateMode, tokens);
                break;

            case 'K':
                // Clear line (EL) or Selective Erase in Line (DECSEL)
                ParseClearLine(parameters, isPrivateMode, tokens);
                break;

            case 'h':
            case 'l':
                // Set/reset mode — may contain multiple semicolon-separated parameters
                // e.g., CSI ? 1002;1006;2004 h (sets modes 1002, 1006, and 2004 at once)
                {
                    var position = 0;
                    while (TryReadPart(parameters, ref position, out var part))
                    {
                        if (!TryParseNumber(part, out var modeValue))
                            continue;

                        if (isPrivateMode)
                            tokens.Add(AnsiTokenCache.GetPrivateModeToken(modeValue, command == 'h'));
                        else
                            tokens.Add(new StandardModeToken(modeValue, command == 'h'));
                    }
                }
                break;

            case 'n':
                // Device Status Report (DSR)
                // We parse it as DSR token so we can respond with cursor position
                if (int.TryParse(parameters, out var dsrType))
                {
                    tokens.Add(new DeviceStatusReportToken(dsrType));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;

            case 'q':
                // DECSCA (CSI Ps " q) or DECSCUSR (CSI Ps SP q)
                if (parameters.Contains('"'))
                {
                    // DECSCA — Select Character Protection Attribute
                    var decscaParam = parameters.ToString().Replace("\"", "").Trim();
                    var decscaMode = string.IsNullOrEmpty(decscaParam) ? 0 : int.TryParse(decscaParam, out var dp) ? dp : 0;
                    tokens.Add(new DecscaToken(decscaMode));
                }
                else if (isPrivateMode)
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                else if (parameters.EndsWith(' '))
                {
                    // DECSCUSR — ESC [ n SP q format
                    var shapeParams = parameters[..^1];
                    if (shapeParams.Contains(' '))
                    {
                        tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                    }
                    else
                    {
                        ParseCursorShape(shapeParams, tokens, text, start, end);
                    }
                }
                else if (parameters.Contains(' '))
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                else
                {
                    ParseCursorShape(parameters, tokens, text, start, end);
                }
                break;

            case 'r':
                // Scroll region (DECSTBM)
                ParseScrollRegion(parameters, tokens);
                break;

            case 's':
                // CSI s with no parameters = ANSI save cursor (SCOSC)
                // CSI left ; right s = DECSLRM (Set Left Right Margins) when DECLRMM is enabled
                // We emit LeftRightMarginToken when parameters are present; the terminal
                // decides whether to interpret it based on DECLRMM state
                if (parameters.IsEmpty)
                {
                    tokens.Add(SaveCursorToken.Ansi);
                }
                else
                {
                    // Parse as potential DECSLRM
                    var (left, right) = ParseTwoNumbers(parameters, 1, 0);
                    tokens.Add(new LeftRightMarginToken(left, right));
                }
                break;

            case 'u':
                // CSI u with no prefix is ANSI restore cursor. The prefixed forms belong to the
                // kitty keyboard protocol (CSI ? u query, CSI > flags u push, CSI = flags;mode u
                // set) and must pass through verbatim instead of moving the cursor.
                if (isPrivateMode || (parameters.Length > 0 && parameters[0] is '>' or '=' or '<'))
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                else
                {
                    tokens.Add(RestoreCursorToken.Ansi);
                }
                break;

            case 'A':
                // Cursor Up (CUU) or Up Arrow with modifiers
                tokens.Add(ParseArrowOrCursorMove(parameters, CursorMoveDirection.Up));
                break;
                
            case 'B':
                // Cursor Down (CUD) or Down Arrow with modifiers
                tokens.Add(ParseArrowOrCursorMove(parameters, CursorMoveDirection.Down));
                break;
                
            case 'C':
                // Cursor Forward (CUF) or Right Arrow with modifiers
                tokens.Add(ParseArrowOrCursorMove(parameters, CursorMoveDirection.Forward));
                break;
                
            case 'D':
                // Cursor Back (CUB) or Left Arrow with modifiers
                tokens.Add(ParseArrowOrCursorMove(parameters, CursorMoveDirection.Back));
                break;
                
            case 'E':
                // Cursor Next Line (CNL)
                tokens.Add(AnsiTokenCache.GetCursorMoveToken(CursorMoveDirection.NextLine, ParseMoveCount(parameters)));
                break;

            case 'F':
                // CSI 1;m F = End key with modifiers (xterm), CSI n F = Cursor Previous Line (CPL)
                if (TryParseFunctionKeyWithModifier(parameters, out var fMod, maxModifier: int.MaxValue))
                {
                    tokens.Add(new SpecialKeyToken(4, fMod));
                }
                else
                {
                    tokens.Add(AnsiTokenCache.GetCursorMoveToken(CursorMoveDirection.PreviousLine, ParseMoveCount(parameters)));
                }
                break;
                
            case 'G':
                // Cursor Horizontal Absolute (CHA)
                tokens.Add(new CursorColumnToken(ParseMoveCount(parameters)));
                break;
            
            case 'd':
                // Vertical Position Absolute (VPA) - move cursor to absolute row
                tokens.Add(new CursorRowToken(ParseMoveCount(parameters)));
                break;
                
            case 'S':
                // CSI 1;m S = F4 with modifiers (xterm); otherwise CSI Ps S = Scroll Up (SU)
                if (TryParseFunctionKeyWithModifier(parameters, out var sMod))
                {
                    tokens.Add(new SpecialKeyToken(14, sMod));
                }
                else
                {
                    tokens.Add(new ScrollUpToken(ParseMoveCount(parameters)));
                }
                break;
                
            case 'T':
                // Scroll Down (SD) - scroll content down n lines
                tokens.Add(new ScrollDownToken(ParseMoveCount(parameters)));
                break;
                
            case 'L':
                // Insert Lines (IL) - insert n blank lines at cursor
                tokens.Add(new InsertLinesToken(ParseMoveCount(parameters)));
                break;
                
            case 'M':
                // Delete Lines (DL) - delete n lines at cursor
                tokens.Add(new DeleteLinesToken(ParseMoveCount(parameters)));
                break;
                
            case 'p':
                // CSI ! p = DECSTR (Soft Terminal Reset). Other 'p' finals (DECSCL,
                // DECRQM, xterm pointer modes) stay unrecognized so raw passthrough
                // keeps forwarding them unchanged.
                if (!isPrivateMode && parameters is "!")
                {
                    tokens.Add(SoftResetToken.Instance);
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;

            case 'P':
                // CSI 1;m P = F1 with modifiers (xterm); otherwise CSI Ps P = Delete Character (DCH)
                if (TryParseFunctionKeyWithModifier(parameters, out var pMod))
                {
                    tokens.Add(new SpecialKeyToken(11, pMod));
                }
                else
                {
                    // Preserve 0 so downstream can decide if DCH(0) is no-op
                    tokens.Add(new DeleteCharacterToken(ParseMoveCountAllowZero(parameters)));
                }
                break;
                
            case 'Q':
                // CSI 1;m Q = F2 with modifiers (xterm); otherwise unrecognized
                if (TryParseFunctionKeyWithModifier(parameters, out var qMod))
                {
                    tokens.Add(new SpecialKeyToken(12, qMod));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;
                
            case 'R':
                // CSI 1;m R = F3 with modifiers (xterm). Note: plain CSI {row};{col} R is the
                // Cursor Position Report response (DSR). The narrow "1;mod" with mod in 2..16
                // pattern only collides with CPR for row=1, col=2..16, which is highly unlikely
                // to coincide with a modifier-key press (CPR is only emitted in response to a
                // DSR query).
                if (TryParseFunctionKeyWithModifier(parameters, out var rMod))
                {
                    tokens.Add(new SpecialKeyToken(13, rMod));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;
                
            case '@':
                // Insert Character (ICH) - insert n blank characters at cursor
                // ICH 0 is a no-op (unlike most CSI commands where 0 = 1)
                tokens.Add(new InsertCharacterToken(ParseMoveCountAllowZero(parameters)));
                break;
                
            case 'X':
                // Erase Character (ECH) - erase n characters at cursor
                tokens.Add(new EraseCharacterToken(ParseMoveCount(parameters)));
                break;
                
            case 'b':
                // Repeat Character (REP) - repeat last graphic character n times
                tokens.Add(new RepeatCharacterToken(ParseMoveCount(parameters)));
                break;
            
            case 'Z':
                // Backtab (CBT) - Shift+Tab
                tokens.Add(BackTabToken.Instance);
                break;
                
            case '~':
                if (parameters.Contains('\''))
                {
                    // DECDC - Delete Columns: CSI Ps ' ~
                    tokens.Add(new DeleteColumnsToken(ParseMoveCountAllowZero(parameters.ToString().Replace("'", ""))));
                }
                else
                {
                    // Special key sequence (ESC [ n ~ or ESC [ n ; m ~)
                    ParseSpecialKey(parameters, tokens);
                }
                break;

            case '}':
                if (parameters.Contains('\''))
                {
                    // DECIC - Insert Columns: CSI Ps ' }
                    tokens.Add(new InsertColumnsToken(ParseMoveCountAllowZero(parameters.ToString().Replace("'", ""))));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;

            case 'z':
                if (parameters.Contains('$'))
                {
                    // DECERA - Erase Rectangular Area: CSI Pt;Pl;Pb;Pr $ z
                    tokens.Add(ParseRectangularErase(parameters.ToString(), selective: false));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;

            case '{':
                if (parameters.Contains('$'))
                {
                    // DECSERA - Selective Erase Rectangular Area: CSI Pt;Pl;Pb;Pr $ {
                    tokens.Add(ParseRectangularErase(parameters.ToString(), selective: true));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;

            case 'c':
                // Primary Device Attributes (DA1): CSI c or CSI 0 c. The query carries
                // no parameter prefix; CSI > c (Secondary DA) and other prefixed
                // variants are deliberately left unrecognized — only Primary DA drives
                // Sixel support discovery (#455).
                if (!isPrivateMode && parameters is "" or "0")
                {
                    tokens.Add(new DeviceAttributesQueryToken());
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;

            case 't':
                // XTWINOPS window operation: CSI Ps t. Only the report operations
                // relevant to Sixel cell-metrics discovery are modeled (#455); all
                // other window operations stay unrecognized.
                if (!isPrivateMode && int.TryParse(parameters, out var winOp) &&
                    winOp is 14 or 16 or 18)
                {
                    tokens.Add(new WindowOperationToken(winOp));
                }
                else
                {
                    tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                }
                break;

            default:
                // Unrecognized CSI sequence
                tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
                break;
        }

        return end + 1;
    }

    private static RectangularEraseToken ParseRectangularErase(string parameters, bool selective)
    {
        var normalized = parameters.Replace("$", "");
        var parts = normalized.Split(';');
        var top = ParseRectCoordinate(parts, 0, 1);
        var left = ParseRectCoordinate(parts, 1, 1);
        var bottom = ParseRectCoordinate(parts, 2, top);
        var right = ParseRectCoordinate(parts, 3, left);
        return new RectangularEraseToken(top, left, bottom, right, selective);
    }

    private static int ParseRectCoordinate(string[] parts, int index, int defaultValue)
    {
        if (index >= parts.Length || string.IsNullOrEmpty(parts[index]))
            return defaultValue;

        return int.TryParse(parts[index], out var value) && value > 0
            ? value
            : defaultValue;
    }
    
    private static int ParseSgrMouseSequence(string text, int start, int finalIndex, List<AnsiToken> tokens)
    {
        // SGR mouse format: ESC [ < Cb ; Cx ; Cy M (press) or ESC [ < Cb ; Cx ; Cy m (release)
        // start points to ESC, start+2 points to '<'
        int pos = start + 3; // Skip ESC [ <

        var parts = text[pos..finalIndex].Split(';');

        if ((text[finalIndex] != 'M' && text[finalIndex] != 'm')
            || parts.Length != 3
            || !int.TryParse(parts[0], out var buttonCode)
            || !int.TryParse(parts[1], out var x)
            || !int.TryParse(parts[2], out var y))
        {
            tokens.Add(new UnrecognizedSequenceToken(text[start..(finalIndex + 1)]));
            return finalIndex + 1;
        }

        char terminator = text[finalIndex];
        
        // Decode button and modifiers from buttonCode
        var modifiers = Input.Hex1bModifiers.None;
        if ((buttonCode & 4) != 0) modifiers |= Input.Hex1bModifiers.Shift;
        if ((buttonCode & 8) != 0) modifiers |= Input.Hex1bModifiers.Alt;
        if ((buttonCode & 16) != 0) modifiers |= Input.Hex1bModifiers.Control;
        
        var baseButton = buttonCode & ~(4 | 8 | 16 | 32); // Remove modifier and motion bits
        var isMotion = (buttonCode & 32) != 0;
        var isRelease = terminator == 'm';
        
        var button = baseButton switch
        {
            0 => Input.MouseButton.Left,
            1 => Input.MouseButton.Middle,
            2 => Input.MouseButton.Right,
            3 => Input.MouseButton.None, // Release with no button
            64 => Input.MouseButton.ScrollUp,
            65 => Input.MouseButton.ScrollDown,
            _ => Input.MouseButton.None
        };
        
        var action = isRelease ? Input.MouseAction.Up 
            : isMotion ? (button == Input.MouseButton.None ? Input.MouseAction.Move : Input.MouseAction.Drag)
            : Input.MouseAction.Down;
        
        // Convert to 0-based coordinates
        tokens.Add(new SgrMouseToken(button, action, x - 1, y - 1, modifiers, buttonCode));
        
        return finalIndex + 1;
    }
    
    /// <summary>
    /// Detects the xterm-style "modified F1-F4" CSI parameter pattern: <c>1;mod</c> where
    /// <c>mod</c> is a valid xterm modifier code (2..16). When matched, the caller emits a
    /// <see cref="SpecialKeyToken"/> with the appropriate F-key code (11=F1, 12=F2, 13=F3, 14=F4).
    /// </summary>
    private static bool TryParseFunctionKeyWithModifier(ReadOnlySpan<char> parameters, out int modifier, int maxModifier = 16)
    {
        modifier = 0;
        var position = 0;
        if (TryReadPart(parameters, ref position, out var firstPart)
            && TryReadPart(parameters, ref position, out var secondPart)
            && position > parameters.Length // No third part
            && TryParseNumber(firstPart, out var first) && first == 1
            && TryParseNumber(secondPart, out var mod) && mod >= 2 && mod <= maxModifier)
        {
            modifier = mod;
            return true;
        }
        return false;
    }

    private static void ParseSpecialKey(ReadOnlySpan<char> parameters, List<AnsiToken> tokens)
    {
        // Format: n or n;m where n is key code and m is modifier
        var position = 0;

        if (!TryReadPart(parameters, ref position, out var keyPart) || !TryParseNumber(keyPart, out var keyCode))
        {
            tokens.Add(new SpecialKeyToken(0, 1));
            return;
        }

        int modifiers = 1;
        if (TryReadPart(parameters, ref position, out var modifierPart) && TryParseNumber(modifierPart, out var m))
        {
            modifiers = m;
        }

        tokens.Add(new SpecialKeyToken(keyCode, modifiers));
    }

    /// <summary>
    /// Reads the part at <paramref name="position"/> and moves the position past its semicolon.
    /// The parts are those of <c>Split(';')</c>, so empty parts count, also a trailing one.
    /// </summary>
    private static bool TryReadPart(ReadOnlySpan<char> parameters, ref int position, out ReadOnlySpan<char> part)
    {
        if (position > parameters.Length)
        {
            part = default;
            return false;
        }

        var end = position;
        while (end < parameters.Length && parameters[end] != ';')
            end++;

        part = parameters[position..end];
        position = end + 1;
        return true;
    }

    /// <summary>
    /// Parses a number with the result of <c>int.TryParse</c>, which also accepts signs and
    /// surrounding whitespace. Plain digits skip its culture lookup.
    /// </summary>
    private static bool TryParseNumber(ReadOnlySpan<char> text, out int value)
    {
        // Nine digits cannot overflow.
        if (text.Length is 0 or > 9)
            return int.TryParse(text, out value);

        var number = 0;
        foreach (var ch in text)
        {
            if (!char.IsAsciiDigit(ch))
                return int.TryParse(text, out value);
            number = number * 10 + (ch - '0');
        }

        value = number;
        return true;
    }

    /// <summary>
    /// Parses the first two parts. A part that is missing or not a number gives its default.
    /// </summary>
    private static (int First, int Second) ParseTwoNumbers(ReadOnlySpan<char> parameters, int defaultFirst, int defaultSecond)
    {
        var position = 0;
        var first = TryReadPart(parameters, ref position, out var firstPart) && TryParseNumber(firstPart, out var f)
            ? f : defaultFirst;
        var second = TryReadPart(parameters, ref position, out var secondPart) && TryParseNumber(secondPart, out var s)
            ? s : defaultSecond;
        return (first, second);
    }

    private static int ParseMoveCount(ReadOnlySpan<char> parameters)
    {
        if (parameters.IsEmpty)
            return 1;
        return TryParseNumber(parameters, out var count) && count > 0 ? count : 1;
    }

    private static int ParseMoveCountAllowZero(ReadOnlySpan<char> parameters)
    {
        if (parameters.IsEmpty)
            return 1;
        return TryParseNumber(parameters, out var count) && count >= 0 ? count : 1;
    }

    /// <summary>
    /// Parses arrow key parameters, distinguishing between cursor moves and arrow key inputs with modifiers.
    /// Format: empty, "n", or "1;m" where n is count and m is modifier code.
    /// </summary>
    private static AnsiToken ParseArrowOrCursorMove(ReadOnlySpan<char> parameters, CursorMoveDirection direction)
    {
        if (parameters.IsEmpty)
        {
            // Plain arrow key - use CursorMoveToken for backwards compatibility
            return AnsiTokenCache.GetCursorMoveToken(direction, 1);
        }

        var (count, modifiers) = ParseTwoNumbers(parameters, 1, 1);

        // Check for modifier format: "1;m" where m >= 2 indicates modifiers
        if (modifiers >= 2)
        {
            // This is an arrow key with modifiers (Shift, Ctrl, Alt, or combinations)
            return new ArrowKeyToken(direction, modifiers);
        }

        // Plain cursor move with count (e.g., "5" for move 5 cells)
        return AnsiTokenCache.GetCursorMoveToken(direction, count > 0 ? count : 1);
    }

    /// <summary>
    /// Checks if parameters indicate a modifier key format: "1;m" where m >= 2.
    /// This distinguishes key inputs (with modifiers) from cursor commands.
    /// </summary>
    private static bool HasModifierParams(string parameters)
    {
        if (string.IsNullOrEmpty(parameters))
            return false;
        
        var parts = parameters.Split(';');
        return parts.Length >= 2 && int.TryParse(parts[1], out var m) && m >= 2;
    }

    /// <summary>
    /// Extracts the modifier code from parameters in format "1;m".
    /// </summary>
    private static int ParseModifierParam(string parameters)
    {
        if (string.IsNullOrEmpty(parameters))
            return 1;
        
        var parts = parameters.Split(';');
        if (parts.Length >= 2 && int.TryParse(parts[1], out var m))
            return m;
        return 1;
    }

    private static void ParseCursorPosition(ReadOnlySpan<char> parameters, List<AnsiToken> tokens)
    {
        var (row, col) = ParseTwoNumbers(parameters, 1, 1);
        tokens.Add(AnsiTokenCache.GetCursorPositionToken(row, col, parameters));
    }

    private static void ParseClearScreen(ReadOnlySpan<char> parameters, bool selective, List<AnsiToken> tokens)
    {
        var mode = parameters.IsEmpty ? 0 :
                   TryParseNumber(parameters, out var m) ? m : 0;

        var clearMode = mode switch
        {
            0 => ClearMode.ToEnd,
            1 => ClearMode.ToStart,
            2 => ClearMode.All,
            3 => ClearMode.AllAndScrollback,
            _ => ClearMode.ToEnd
        };

        tokens.Add(AnsiTokenCache.GetClearScreenToken(clearMode, selective));
    }

    private static void ParseClearLine(ReadOnlySpan<char> parameters, bool selective, List<AnsiToken> tokens)
    {
        var mode = parameters.IsEmpty ? 0 :
                   TryParseNumber(parameters, out var m) ? m : 0;

        var clearMode = mode switch
        {
            0 => ClearMode.ToEnd,
            1 => ClearMode.ToStart,
            2 => ClearMode.All,
            _ => ClearMode.ToEnd
        };

        tokens.Add(AnsiTokenCache.GetClearLineToken(clearMode, selective));
    }

    private static void ParseCursorShape(ReadOnlySpan<char> parameters, List<AnsiToken> tokens, string text, int start, int end)
    {
        if (parameters.IsEmpty)
        {
            tokens.Add(CursorShapeToken.Default);
            return;
        }

        if (!int.TryParse(parameters, out var shape))
        {
            tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
            return;
        }

        var token = shape switch
        {
            0 => CursorShapeToken.Default,
            1 => CursorShapeToken.BlinkingBlock,
            2 => CursorShapeToken.SteadyBlock,
            3 => CursorShapeToken.BlinkingUnderline,
            4 => CursorShapeToken.SteadyUnderline,
            5 => CursorShapeToken.BlinkingBar,
            6 => CursorShapeToken.SteadyBar,
            _ => null
        };

        if (token is not null)
            tokens.Add(token);
        else
            tokens.Add(new UnrecognizedSequenceToken(text[start..(end + 1)]));
    }

    private static void ParseScrollRegion(ReadOnlySpan<char> parameters, List<AnsiToken> tokens)
    {
        if (parameters.IsEmpty)
        {
            // Reset scroll region
            tokens.Add(ScrollRegionToken.Reset);
            return;
        }

        var (top, bottom) = ParseTwoNumbers(parameters, 0, 0);
        tokens.Add(new ScrollRegionToken(top, bottom));
    }

    private static bool TryParseOscSequence(string text, int start, out int consumed, out string command, out string parameters, out string payload, out bool useEscBackslash)
    {
        consumed = 0;
        command = "";
        parameters = "";
        payload = "";
        useEscBackslash = false;

        // Check for OSC start: ESC ] (0x1b 0x5d) or 0x9D
        bool isOscStart = false;
        int dataStart = start;

        if (start + 1 < text.Length && text[start] == '\x1b' && text[start + 1] == ']')
        {
            isOscStart = true;
            dataStart = start + 2;
        }
        else if (start < text.Length && text[start] == '\x9d')
        {
            isOscStart = true;
            dataStart = start + 1;
        }

        if (!isOscStart)
            return false;

        // Find the ST (String Terminator): ESC \ (0x1b 0x5c), BEL (\x07), or 0x9C
        int dataEnd = -1;
        int stLength = 0;
        var programStatus = text.AsSpan(dataStart).StartsWith("7501;", StringComparison.Ordinal);
        for (int j = dataStart; j < text.Length; j++)
        {
            if (programStatus && (text[j] is '\x18' or '\x1a' ||
                text[j] == '\x1b' && (j + 1 == text.Length || text[j + 1] != '\\')))
            {
                command = "7501";
                consumed = (text[j] == '\x1b' ? j : j + 1) - start;
                return true;
            }
            if (j + 1 < text.Length && text[j] == '\x1b' && text[j + 1] == '\\')
            {
                dataEnd = j;
                stLength = 2; // ESC \
                useEscBackslash = true;
                break;
            }
            else if (text[j] == '\x07')
            {
                dataEnd = j;
                stLength = 1; // BEL
                break;
            }
            else if (text[j] == '\x9c')
            {
                dataEnd = j;
                stLength = 1; // 0x9C
                break;
            }
        }

        if (dataEnd < 0)
        {
            if (programStatus)
            {
                command = "7501";
                consumed = text.Length - start;
                return true;
            }
            return false; // No terminator found
        }

        consumed = dataEnd + stLength - start;

        // Extract the OSC data (between ESC ] and ST)
        var oscData = text.Substring(dataStart, dataEnd - dataStart);

        // Parse OSC data: command ; params ; payload
        var firstSemicolon = oscData.IndexOf(';');
        if (firstSemicolon < 0)
        {
            // No semicolons - entire thing is command
            command = oscData;
            return true;
        }

        command = oscData[..firstSemicolon];

        // Title commands have one text payload; semicolons are literal title text,
        // unlike OSC 8's separate hyperlink parameters.
        if (command is "0" or "1" or "2" or "22" or "23" or "7501")
        {
            payload = oscData[(firstSemicolon + 1)..];
            return true;
        }

        var secondSemicolon = oscData.IndexOf(';', firstSemicolon + 1);
        if (command == "133" && secondSemicolon == firstSemicolon + 1)
        {
            // Keep an empty marker invalid, including after filtered-output serialization.
            // Otherwise 133;;A and 133;A collapse to the same token.
            payload = oscData[(firstSemicolon + 1)..];
            return true;
        }
        if (secondSemicolon < 0)
        {
            // Only one semicolon - rest is payload
            payload = oscData[(firstSemicolon + 1)..];
            return true;
        }

        parameters = oscData[(firstSemicolon + 1)..secondSemicolon];
        payload = oscData[(secondSemicolon + 1)..];

        return true;
    }

    private static bool TryParseDcsSequence(string text, int start, out int consumed, out string payload)
    {
        consumed = 0;
        payload = "";

        // Check for DCS start: ESC P (0x1b 0x50) or 0x90
        bool isDcsStart = false;
        int dataStart = start;

        if (start + 1 < text.Length && text[start] == '\x1b' && text[start + 1] == 'P')
        {
            isDcsStart = true;
            dataStart = start + 2;
        }
        else if (start < text.Length && text[start] == '\x90')
        {
            isDcsStart = true;
            dataStart = start + 1;
        }

        if (!isDcsStart)
            return false;

        // Find the ST (String Terminator): ESC \ (0x1b 0x5c) or 0x9C
        int dataEnd = -1;
        for (int j = dataStart; j < text.Length; j++)
        {
            if (j + 1 < text.Length && text[j] == '\x1b' && text[j + 1] == '\\')
            {
                dataEnd = j;
                consumed = j + 2 - start; // Include ESC \
                break;
            }
            else if (text[j] == '\x9c')
            {
                dataEnd = j;
                consumed = j + 1 - start; // Include 0x9C
                break;
            }
        }

        if (dataEnd < 0)
            return false; // No terminator found

        // Extract the full DCS payload (between DCS header and ST)
        payload = text.Substring(dataStart, dataEnd - dataStart);
        return true;
    }

    private static bool TryParseApcSequence(string text, int start, out int consumed, out string content)
    {
        consumed = 0;
        content = "";

        // Check for APC start: ESC _ (0x1b 0x5f) or 0x9F
        bool isApcStart = false;
        int dataStart = start;

        if (start + 1 < text.Length && text[start] == '\x1b' && text[start + 1] == '_')
        {
            isApcStart = true;
            dataStart = start + 2;
        }
        else if (start < text.Length && text[start] == '\x9f')
        {
            isApcStart = true;
            dataStart = start + 1;
        }

        if (!isApcStart)
            return false;

        // Find the ST (String Terminator): ESC \ (0x1b 0x5c) or 0x9C
        int dataEnd = -1;
        for (int j = dataStart; j < text.Length; j++)
        {
            if (j + 1 < text.Length && text[j] == '\x1b' && text[j + 1] == '\\')
            {
                dataEnd = j;
                consumed = j + 2 - start; // Include ESC \
                break;
            }
            else if (text[j] == '\x9c')
            {
                dataEnd = j;
                consumed = j + 1 - start; // Include 0x9C
                break;
            }
        }

        if (dataEnd < 0)
            return false; // No terminator found

        // Extract the APC content (between APC header and ST)
        content = text.Substring(dataStart, dataEnd - dataStart);
        return true;
    }

    /// <summary>
    /// Counts the printable ASCII characters at a position that are each a complete grapheme cluster.
    /// The last one is left out when a non-ASCII character follows, because that character may combine with it.
    /// </summary>
    internal static int PlainAsciiLength(string text, int index)
    {
        var rest = text.AsSpan(index);
        var length = rest.IndexOfAnyExceptInRange(' ', '~');
        if (length < 0)
            return rest.Length;
        return length > 0 && rest[length] > '\x7f' ? length - 1 : length;
    }

    /// <summary>
    /// Gets the length of the text before the next C0, DEL or C1 control character. Only these
    /// start a sequence, and no grapheme cluster spans one, so the text needs no segmentation.
    /// </summary>
    private static int ControlFreeLength(string text, int index)
    {
        var rest = text.AsSpan(index);
        var length = 0;
        while (length < rest.Length)
        {
            var next = rest[length..];
            int run;
            if (next[0] is >= ' ' and <= '~')
                run = next.IndexOfAnyExceptInRange(' ', '~');
            else if (next[0] >= '\u00a0')
                run = next.IndexOfAnyExceptInRange('\u00a0', '\uffff');
            else
                break;

            if (run < 0)
                return rest.Length;
            length += run;
        }
        return length;
    }

    private sealed class TokenizerOptions
    {
        public bool RecognizeDcs { get; init; } = true;
    }
}
