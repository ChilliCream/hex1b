using Hex1b.Tokens;

namespace Hex1b;

public sealed partial class Hex1bTerminal
{
    internal static readonly string[] AsciiGraphemes =
        [.. Enumerable.Range(0, 128).Select(value => ((char)value).ToString())];

    private bool CanWritePlainText() =>
        !_insertMode && !_pendingGraphemeCombine && _currentHyperlink is null &&
        GetActiveCharset() != '0' && _sixelGraphicsState.ActivePlacements.Count == 0;

    /// <summary>
    /// Writes printable ASCII as plain overwrites of row segments. The first or last cell of a segment takes the
    /// general path when a wrap is pending, margins are active or the text starts or ends inside a wide glyph.
    /// </summary>
    private bool WritePlainText(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            var right = PrintRightMargin(_cursorY, _cursorX);
            if (_pendingWrap || _declrmm || _cursorX > right || _screenBuffer[_cursorY, _cursorX].Character == "")
            {
                if (!WriteGrapheme(AsciiGraphemes[text[0]], 1, impacts: null))
                    return false;
                text = text[1..];
                if (_pendingWrap || text.IsEmpty)
                    continue;
                right = PrintRightMargin(_cursorY, _cursorX);
            }

            var count = Math.Min(text.Length, right - _cursorX + 1);
            var row = _screenBuffer.Row(_cursorY, Math.Min(_cursorX + count, right) + 1);
            if ((_declrmm || row[_cursorX + count - 1].Character == "") && --count == 0)
                continue;
            var end = _cursorX + count;
            if (end <= right && IsGraphemeContinuation(in row[end - 1], in row[end]))
                SetCell(_cursorY, end, TerminalCell.Empty);

            var writtenAt = _outputTime;
            var attributes = _cursorProtected ? _currentAttributes | CellAttributes.Protected : _currentAttributes;
            var style = new TerminalCell(
                " ", _currentForeground, _currentBackground, attributes, Sequence: 0, writtenAt,
                TrackedHyperlink: null, _currentUnderlineColor, _currentUnderlineStyle);
            var sequence = _writeSequence;
            var cells = row.Slice(_cursorX, count);
            for (var offset = 0; offset < cells.Length; offset++)
            {
                ref var cell = ref cells[offset];
                cell.TrackedHyperlink?.Release();
                cell = style with { Character = AsciiGraphemes[text[offset]], Sequence = ++sequence };
            }
            _writeSequence = sequence;

            _lastPrintedCell = cells[^1];
            _hasLastPrintedCell = true;
            _lastPrintedCellX = end - 1;
            _lastPrintedCellY = _cursorY;
            _lastPrintedCellWidth = 1;
            _cursorX = Math.Min(end, right);
            _pendingWrap = end > right;
            text = text[count..];
        }
        return true;
    }

    // Matching sequences handle adjusted widths. A margin scroll can leave a wide head
    // beside a continuation from a different glyph, so also check the head's measured width.
    private static bool IsGraphemeContinuation(in TerminalCell head, in TerminalCell next) =>
        next.Character == "" && head.Character is not (null or "" or " ") &&
        (head.Sequence == next.Sequence || DisplayWidth.GetGraphemeWidth(head.Character) > 1);

    private int PrintRightMargin(int row, int column) =>
        _declrmm && column >= _marginLeft && column <= _marginRight
            ? _marginRight : LineWidth(row) - 1;

    private bool AdvancePrintRow(List<CellImpact>? impacts)
    {
        var oldX = _cursorX;
        var oldY = _cursorY;
        if (_cursorY == _scrollBottom)
        {
            if (!ScrollUp(impacts))
            {
                RestoreValidCursorAfterAbortedScroll(oldX, oldY);
                return false;
            }
        }
        else if (_cursorY < _height - 1)
        {
            _cursorY++;
        }
        _cursorX = _declrmm ? _marginLeft : 0;
        return true;
    }

    private bool WriteGrapheme(string grapheme, int graphemeWidth, List<CellImpact>? impacts, TerminalCell? source = null)
    {
        var textWrapRowId = _pendingWrap && _wraparoundMode ? CaptureTextWrapRow(_cursorY) : null;
        var textWrapColumn = LineWidth(_cursorY);
        var hyperlink = source.HasValue ? source.Value.TrackedHyperlink : _currentHyperlink;

        if (_pendingWrap)
        {
            _pendingWrap = false;
            if (_wraparoundMode)
            {
                // SoftWrap remains stored at the physical row edge until row
                // metadata owns paragraph boundaries throughout the buffer.
                var wrapColumn = _declrmm ? _marginRight : _width - 1;
                ref var wrapCell = ref _screenBuffer[_cursorY, wrapColumn];
                wrapCell = wrapCell with { Attributes = wrapCell.Attributes | CellAttributes.SoftWrap };
                if (!AdvancePrintRow(impacts))
                    return false;
            }
        }

        var rightMargin = PrintRightMargin(_cursorY, _cursorX);
        var availableWidth = rightMargin - (_declrmm ? _marginLeft : 0) + 1;
        if (graphemeWidth > 1 && availableWidth < graphemeWidth)
        {
            // Preserve the existing narrow-terminal policy: discard an
            // unrepresentable glyph and defer wrapping until the next print.
            MoveTextAnchorsForWrap(textWrapRowId, textWrapColumn, _cursorY);
            _pendingWrap = true;
            return true;
        }

        if (graphemeWidth > 1 && _cursorX + graphemeWidth - 1 > rightMargin)
        {
            if (!_wraparoundMode)
                return true;
            textWrapRowId = CaptureTextWrapRow(_cursorY);
            textWrapColumn = rightMargin;
            if (!_declrmm)
            {
                var spacer = _screenBuffer[_cursorY, rightMargin];
                hyperlink?.AddRef();
                SetCell(_cursorY, rightMargin, spacer with
                {
                    Character = " ",
                    IsWideWrapPadding = true,
                    TrackedHyperlink = hyperlink,
                    Attributes = spacer.Attributes | CellAttributes.SoftWrap
                }, impacts);
                ref var physicalEdge = ref _screenBuffer[_cursorY, _width - 1];
                physicalEdge = physicalEdge with { Attributes = physicalEdge.Attributes | CellAttributes.SoftWrap };
            }
            if (!AdvancePrintRow(impacts))
                return false;
            rightMargin = PrintRightMargin(_cursorY, _cursorX);
            if (_cursorX + graphemeWidth - 1 > rightMargin)
            {
                MoveTextAnchorsForWrap(textWrapRowId, textWrapColumn, _cursorY);
                _pendingWrap = true;
                return true;
            }
        }

        if (_insertMode)
            InsertCharacters(graphemeWidth, impacts, printing: true);
        MoveTextAnchorsForWrap(textWrapRowId, textWrapColumn, _cursorY);

        if (_cursorX > 0 && _screenBuffer[_cursorY, _cursorX].Character == "")
        {
            var leadingCell = _screenBuffer[_cursorY, _cursorX - 1];
            if (leadingCell.Character.Length > 0 && leadingCell.Character != " ")
                SetCell(_cursorY, _cursorX - 1, TerminalCell.Empty, impacts);
        }
        var endColumn = _cursorX + graphemeWidth;
        if (graphemeWidth > 0 && endColumn <= rightMargin)
        {
            var row = _screenBuffer.Row(_cursorY, endColumn + 1);
            if (IsGraphemeContinuation(in row[endColumn - 1], in row[endColumn]))
                SetCell(_cursorY, endColumn, TerminalCell.Empty, impacts);
        }

        var sequence = ++_writeSequence;
        var writtenAt = _outputTime;
        var attributes = source.HasValue ? source.Value.Attributes :
            _cursorProtected ? _currentAttributes | CellAttributes.Protected : _currentAttributes;
        hyperlink?.AddRef();
        var cell = new TerminalCell(
            grapheme,
            source.HasValue ? source.Value.Foreground : _currentForeground,
            source.HasValue ? source.Value.Background : _currentBackground,
            attributes, sequence, writtenAt, hyperlink,
            source.HasValue ? source.Value.UnderlineColor : _currentUnderlineColor,
            source.HasValue ? source.Value.UnderlineStyle : _currentUnderlineStyle);
        SetCell(_cursorY, _cursorX, cell, impacts);

        _lastPrintedCell = cell;
        _hasLastPrintedCell = true;
        _lastPrintedCellX = _cursorX;
        _lastPrintedCellY = _cursorY;
        _lastPrintedCellWidth = graphemeWidth;
        for (var offset = 1; offset < graphemeWidth; offset++)
        {
            hyperlink?.AddRef();
            SetCell(_cursorY, _cursorX + offset, cell with
            {
                Character = "",
                Attributes = source.HasValue ? cell.Attributes : _currentAttributes
            }, impacts);
        }

        _cursorX += graphemeWidth;
        if (_cursorX > rightMargin)
        {
            _cursorX = rightMargin;
            _pendingWrap = true;
        }
        _pendingGraphemeCombine = _graphemeClusterMode && grapheme.EndsWith('\u200D');
        return true;
    }
}
