namespace Hex1b;

// A bounded, lock-scoped view of producer text. Never retain this beyond the buffer lock.
internal sealed class TerminalTextBuffer(
    long generation, bool alternate, int width, int height, int historyCount,
    Func<int, long> rowId, Func<int, int, TerminalCell> getCell, Func<int, int> rowWidth,
    Func<int, LineRendition>? lineRendition = null, Func<int, bool>? softWrap = null,
    bool? firstRowContinues = null,
    // The number of row 0, and the numbers of rows found earlier by identity. A row keeps its number when it scrolls.
    long firstRowNumber = 0, Dictionary<long, long>? knownRows = null)
{
    private Dictionary<long, int>? _rowIndex;
    internal long Generation => generation;
    internal bool Alternate => alternate;
    internal int Width => width;
    internal int Height => height;
    internal int HistoryCount => historyCount;
    internal int TotalRows => historyCount + height;
    internal long RowId(int row) => rowId(row);
    internal TerminalCell Cell(int row, int column) => getCell(row, column);
    internal int RowWidth(int row) => rowWidth(row);
    internal LineRendition LineRendition(int row) => lineRendition?.Invoke(row) ?? Hex1b.LineRendition.SingleWidth;
    internal bool SoftWrap(int row) => row >= 0 && row < TotalRows &&
        (softWrap?.Invoke(row) ?? Cell(row, rowWidth(row) - 1).IsSoftWrap);

    // Null when the row above the first one was not retained and nothing recorded how it ended.
    internal bool? Continues(int row) => row > 0 ? SoftWrap(row - 1) : firstRowContinues;

    internal int FindRow(long id)
    {
        // Runs for every marker and selection of every frame, so a row that was found before costs no search.
        if (knownRows is not null && knownRows.TryGetValue(id, out var number) &&
            number >= firstRowNumber && number < firstRowNumber + TotalRows &&
            rowId((int)(number - firstRowNumber)) == id)
            return (int)(number - firstRowNumber);
        if (_rowIndex is null)
        {
            _rowIndex = new(TotalRows);
            for (var row = 0; row < TotalRows; row++)
                _rowIndex[rowId(row)] = row;
            if (knownRows?.Count > TotalRows)
                knownRows.Clear();
        }
        if (!_rowIndex.TryGetValue(id, out var found))
            return -1;
        if (knownRows is not null)
            knownRows[id] = firstRowNumber + found;
        return found;
    }
}
