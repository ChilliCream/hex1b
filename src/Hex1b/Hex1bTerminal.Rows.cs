using Hex1b.Tokens;

namespace Hex1b;

public sealed partial class Hex1bTerminal
{
    private void CopyScreenRow(int source, int destination, int left, int right,
        List<CellImpact>? impacts, bool damageSixel)
    {
        if (left == 0 && right == _width - 1)
            _screenBuffer.SetRendition(destination, _screenBuffer.GetRendition(source));
        if (impacts is null && !damageSixel)
        {
            _screenBuffer.CopyRow(source, destination, left, right);
            return;
        }
        for (var column = left; column <= right; column++)
        {
            var cell = _screenBuffer[source, column];
            // The destination acquires ownership before either row is overwritten.
            cell.TrackedHyperlink?.AddRef();
            SetCell(destination, column, cell, impacts, damageSixel);
        }
    }

    private void ClearScreenRow(int row, int left, int right, TerminalCell cell,
        List<CellImpact>? impacts, bool respectProtection = false, bool damageSixel = true)
    {
        if (!respectProtection && left == 0 && right >= LineWidth(row) - 1)
            _screenBuffer.SetRendition(row, LineRendition.SingleWidth);
        FillScreenCells(row, left, right, cell, impacts, respectProtection, damageSixel);
    }

    private void FillScreenCells(int row, int left, int right, TerminalCell cell,
        List<CellImpact>? impacts, bool respectProtection = false, bool damageSixel = true)
    {
        if (left > right)
            return;
        if (!respectProtection && CanWriteCellSpans(impacts, damageSixel))
        {
            _screenBuffer.FillCells(row, left, right, cell);
            return;
        }
        for (var column = left; column <= right; column++)
        {
            if (respectProtection && IsProtectedCell(row, column))
                continue;
            SetCell(row, column, cell, impacts, damageSixel);
        }
    }

    // With nothing to record and no image to damage, SetCell only releases the old hyperlink and stores the cell.
    private bool CanWriteCellSpans(List<CellImpact>? impacts, bool damageSixel = true) =>
        impacts is null && (!damageSixel || _sixelGraphicsState.ActivePlacements.Count == 0);

    /// <summary>
    /// Repeats the last printed cell, which is one column wide, and returns how many copies it wrote. Stops before
    /// the last cell of the row and before half of a wide glyph, which need the general path.
    /// </summary>
    private int RepeatLastCell(int count)
    {
        if (_pendingWrap || _insertMode || _declrmm)
            return 0;
        count = Math.Min(count, LineWidth(_cursorY) - 1 - _cursorX);
        if (count <= 0)
            return 0;
        var row = _screenBuffer.Row(_cursorY, _cursorX + count + 1);
        var end = _cursorX;
        while (end < _cursorX + count && row[end].Character != "")
            end++;
        if (end == _cursorX)
            return 0;
        if (row[end].Character == "" && DisplayWidth.GetGraphemeWidth(row[end - 1].Character) > 1)
            SetCell(_cursorY, end, TerminalCell.Empty);

        var cells = row[_cursorX..end];
        foreach (ref var cell in cells)
        {
            cell.TrackedHyperlink?.Release();
            cell = _lastPrintedCell with { Sequence = ++_writeSequence };
        }
        _lastPrintedCell = cells[^1];
        _lastPrintedCellX = end - 1;
        _cursorX = end;
        return cells.Length;
    }

    private void ShiftScreenRows(int top, int bottom, int left, int right, bool down,
        List<CellImpact>? impacts, bool damageSixel = true)
    {
        damageSixel = damageSixel && _sixelGraphicsState.ActivePlacements.Count != 0;
        if (impacts is null && !damageSixel && left == 0 && right == _width - 1)
        {
            _screenBuffer.RotateRows(top, bottom, down, CreateEraseCell());
            return;
        }
        if (down)
        {
            for (var row = bottom; row > top; row--)
                CopyScreenRow(row - 1, row, left, right, impacts, damageSixel);
        }
        else
        {
            for (var row = top; row < bottom; row++)
                CopyScreenRow(row + 1, row, left, right, impacts, damageSixel);
        }
        ClearScreenRow(down ? top : bottom, left, right, CreateEraseCell(), impacts,
            damageSixel: damageSixel);
    }
}
