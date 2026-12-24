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
    private readonly LineRendition[] _renditions;

    public TerminalScreenBuffer(int width, int height)
    {
        Width = width;
        Height = height;
        _cells = new TerminalCell[height, width];
        _renditions = new LineRendition[height];
        _rowMap = new int[height];
        for (var row = 0; row < height; row++)
            _rowMap[row] = row;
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
                for (var row = 0; row < Height; row++)
                    _rowMap[row] = row;
                _isRotated = false;
            }
            return _cells;
        }
    }
    public IReadOnlyList<LineRendition> Renditions => _renditions;
    public ref TerminalCell this[int row, int column] => ref _cells[_rowMap[row], column];
    public LineRendition GetRendition(int row) => _renditions[row];
    public void SetRendition(int row, LineRendition rendition) => _renditions[row] = rendition;
    public void ResetRenditions() => Array.Clear(_renditions);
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

    public Span<TerminalCell> Row(int row) =>
        MemoryMarshal.CreateSpan(ref _cells[_rowMap[row], 0], Width);

    /// <summary>
    /// Scrolls full-width rows by one. The row that leaves the region is reused for the blank row that enters it.
    /// </summary>
    public void RotateRows(int top, int bottom, bool down, TerminalCell blank)
    {
        var (from, to) = down ? (bottom, top) : (top, bottom);
        foreach (ref var cell in Row(from))
        {
            cell.TrackedHyperlink?.Release();
            cell = blank;
        }
        var recycled = _rowMap[from];
        var length = bottom - top;
        Array.Copy(_rowMap, down ? top : top + 1, _rowMap, down ? top + 1 : top, length);
        Array.Copy(_renditions, down ? top : top + 1, _renditions, down ? top + 1 : top, length);
        _rowMap[to] = recycled;
        _renditions[to] = LineRendition.SingleWidth;
        _isRotated = true;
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

    // A saved screen is an independent owner, unlike a borrowed cell export.
    public TerminalScreenBuffer Clone()
    {
        var copy = new TerminalScreenBuffer(Width, Height);
        Array.Copy(_renditions, copy._renditions, Height);
        CopyCellsTo(copy._cells);
        for (var row = 0; row < Height; row++)
            for (var column = 0; column < Width; column++)
                copy[row, column].TrackedHyperlink?.AddRef();
        return copy;
    }

    public void ReleaseHyperlinks()
    {
        for (var row = 0; row < Height; row++)
            for (var column = 0; column < Width; column++)
                _cells[row, column].TrackedHyperlink?.Release();
    }
}
