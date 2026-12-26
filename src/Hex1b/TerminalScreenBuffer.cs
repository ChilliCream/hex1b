using System.Runtime.InteropServices;

namespace Hex1b;

/// <summary>
/// Owns the rectangular cells and rendition metadata for one terminal screen.
/// </summary>
internal sealed class TerminalScreenBuffer
{
    private TerminalCell[,] _cells;
    // Maps a screen row to its row in _cells, so a full-width scroll moves indices instead of cells.
    private readonly int[] _rowMap;
    private bool _isRotated;
    // How many leading cells of a row in _cells may differ from the blank the row was filled with.
    private int[] _written;
    private TerminalCell[] _blanks;
    private readonly LineRendition[] _renditions;
    // The capture that was next when a screen row last changed. Handing out a writable cell counts as a change.
    private readonly long[] _rowChanges;
    private long _nextCapture = 1;
    // The rows that scrolls moved since the last capture.
    private int _movedTop = int.MaxValue;
    private int _movedBottom = -1;

    public TerminalScreenBuffer(int width, int height)
    {
        Width = width;
        Height = height;
        _cells = new TerminalCell[height, width];
        _renditions = new LineRendition[height];
        _rowChanges = new long[height];
        _rowMap = new int[height];
        for (var row = 0; row < height; row++)
            _rowMap[row] = row;
        _written = new int[height];
        _blanks = new TerminalCell[height];
        Array.Fill(_blanks, TerminalCell.Empty);
        for (var row = 0; row < height; row++)
            for (var column = 0; column < width; column++)
                _cells[row, column] = TerminalCell.Empty;
    }

    public int Width { get; }
    public int Height { get; }
    // Borrowed by graphics projection; row mutations go through the terminal's row operations.
    public TerminalCell[,] Cells
    {
        get
        {
            if (_isRotated)
            {
                _cells = CopyCells();
                _written = [.. _rowMap.Select(row => _written[row])];
                _blanks = [.. _rowMap.Select(row => _blanks[row])];
                for (var row = 0; row < Height; row++)
                    _rowMap[row] = row;
                _isRotated = false;
            }
            return _cells;
        }
    }
    public IReadOnlyList<LineRendition> Renditions => _renditions;
    public ref TerminalCell this[int row, int column]
    {
        get
        {
            var stored = _rowMap[row];
            ref var cell = ref _cells[stored, column];
            _written[stored] = Math.Max(_written[stored], column + 1);
            _rowChanges[row] = _nextCapture;
            return ref cell;
        }
    }

    /// <summary>Reads a cell without marking it as written.</summary>
    public TerminalCell Peek(int row, int column) => _cells[_rowMap[row], column];

    public LineRendition GetRendition(int row) => _renditions[row];
    public void SetRendition(int row, LineRendition rendition)
    {
        _renditions[row] = rendition;
        _rowChanges[row] = _nextCapture;
    }
    public void ResetRenditions()
    {
        Array.Clear(_renditions);
        Array.Fill(_rowChanges, _nextCapture);
    }
    public int LogicalWidth(int row) =>
        _renditions[row] == LineRendition.SingleWidth ? Width : Math.Max(1, Width / 2);

    public LineRendition[] CopyRenditions() => (LineRendition[])_renditions.Clone();
    public TerminalCell[,] CopyCells()
    {
        var copy = new TerminalCell[Height, Width];
        CopyCellsTo(copy);
        return copy;
    }

    public void CopyCellsTo(TerminalCell[,] destination)
    {
        if (!_isRotated)
        {
            Array.Copy(_cells, destination, _cells.Length);
            return;
        }
        for (var row = 0; row < Height; row++)
            Array.Copy(_cells, _rowMap[row] * Width, destination, row * Width, Width);
    }

    /// <summary>
    /// Updates an earlier copy of the cells. Copies only the rows that may have changed since then and sets their
    /// entries in <paramref name="changed"/>. Every reader keeps its own copy and position.
    /// </summary>
    /// <param name="destination">The earlier copy, with the size of this buffer.</param>
    /// <param name="changed">One entry per row. Entries of rows that are not copied keep their value.</param>
    /// <param name="since">The result of the previous call for the same copy, or -1 to copy every row.</param>
    public long CopyChangedRowsTo(TerminalCell[,] destination, bool[] changed, long since)
    {
        for (var row = _movedTop; row <= _movedBottom; row++)
            _rowChanges[row] = _nextCapture;
        _movedTop = int.MaxValue;
        _movedBottom = -1;
        for (var row = 0; row < Height; row++)
        {
            // A snapshot erases the unused half of a double-width row in its copy, so that copy is not the original.
            if (_rowChanges[row] <= since && _renditions[row] == LineRendition.SingleWidth)
                continue;
            Array.Copy(_cells, _rowMap[row] * Width, destination, row * Width, Width);
            changed[row] = true;
        }
        return _nextCapture++;
    }

    public Span<TerminalCell> Row(int row) => Row(row, Width);

    /// <summary>Returns the first cells of a row for writing.</summary>
    public Span<TerminalCell> Row(int row, int length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Width);
        var stored = _rowMap[row];
        _written[stored] = Math.Max(_written[stored], length);
        _rowChanges[row] = _nextCapture;
        return MemoryMarshal.CreateSpan(ref _cells[stored, 0], length);
    }

    /// <summary>
    /// Returns the cells of a row up to the last one that was written. All cells after them equal <paramref name="blank"/>.
    /// </summary>
    public ReadOnlySpan<TerminalCell> WrittenCells(int row, out TerminalCell blank)
    {
        var stored = _rowMap[row];
        blank = _blanks[stored];
        return MemoryMarshal.CreateReadOnlySpan(ref _cells[stored, 0], _written[stored]);
    }

    /// <summary>
    /// Scrolls full-width rows by one. The row that leaves the region is reused for the blank row that enters it.
    /// </summary>
    public void RotateRows(int top, int bottom, bool down, TerminalCell blank)
    {
        var (from, to) = down ? (bottom, top) : (top, bottom);
        var recycled = _rowMap[from];
        var length = _blanks[recycled] == blank ? _written[recycled] : Width;
        foreach (ref var cell in Row(from, length))
        {
            cell.TrackedHyperlink?.Release();
            cell = blank;
        }
        _written[recycled] = 0;
        _blanks[recycled] = blank;
        var moved = bottom - top;
        Array.Copy(_rowMap, down ? top : top + 1, _rowMap, down ? top + 1 : top, moved);
        Array.Copy(_renditions, down ? top : top + 1, _renditions, down ? top + 1 : top, moved);
        _rowMap[to] = recycled;
        _renditions[to] = LineRendition.SingleWidth;
        _isRotated = true;
        _movedTop = Math.Min(_movedTop, top);
        _movedBottom = Math.Max(_movedBottom, bottom);
    }

    public void CopyRow(int source, int destination, int left, int right)
    {
        var from = Row(source)[left..(right + 1)];
        var to = Row(destination)[left..(right + 1)];
        foreach (ref readonly var cell in from)
            cell.TrackedHyperlink?.AddRef();
        foreach (ref readonly var cell in to)
            cell.TrackedHyperlink?.Release();
        from.CopyTo(to);
    }

    /// <summary>
    /// Overwrites the cells of a row from <paramref name="left"/> to <paramref name="right"/>, both included.
    /// Cells after the written ones are skipped when they equal <paramref name="cell"/> already.
    /// </summary>
    public void FillCells(int row, int left, int right, TerminalCell cell)
    {
        var stored = _rowMap[row];
        var written = _written[stored];
        // Comparing two backgrounds can take longer than writing the cells.
        var isBlank = cell.Background is null && _blanks[stored] == cell;
        var end = isBlank ? Math.Min(right + 1, written) : right + 1;
        if (left < end)
        {
            var cells = Row(row, end)[left..];
            foreach (ref readonly var old in cells)
                old.TrackedHyperlink?.Release();
            cells.Fill(cell);
        }
        if (isBlank)
        {
            if (right + 1 >= written)
                _written[stored] = Math.Min(written, left);
        }
        else if (left == 0 && right == Width - 1 && cell.Character == " ")
        {
            _blanks[stored] = cell;
            _written[stored] = 0;
        }
    }

    /// <summary>
    /// Moves the cells of a row between <paramref name="left"/> and <paramref name="end"/> by
    /// <paramref name="count"/> columns. Cells that leave the range are lost, the gap is filled with
    /// <paramref name="blank"/>.
    /// </summary>
    public void ShiftCells(int row, int left, int end, int count, bool toRight, TerminalCell blank)
    {
        var cells = Row(row, end)[left..];
        foreach (ref readonly var lost in toRight ? cells[^count..] : cells[..count])
            lost.TrackedHyperlink?.Release();
        if (toRight)
        {
            cells[..^count].CopyTo(cells[count..]);
            cells[..count].Fill(blank);
        }
        else
        {
            cells[count..].CopyTo(cells);
            cells[^count..].Fill(blank);
        }
    }

    public void ReleaseHyperlinks()
    {
        for (var row = 0; row < Height; row++)
            for (var column = 0; column < Width; column++)
                _cells[row, column].TrackedHyperlink?.Release();
    }
}
