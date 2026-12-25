namespace Hex1b.Tests;

[TestClass]
public class TerminalScreenBufferTests
{
    private static readonly TerminalCell Cell = TerminalCell.Empty with { Character = "x" };

    [TestMethod]
    public void CopyChangedRowsTo_CellWrites_CopiesOnlyTheirRows()
    {
        var screen = new TerminalScreenBuffer(4, 5);
        var reader = new Reader(screen);
        TestSeq.AreEqual(new[] { 0, 1, 2, 3, 4 }, reader.Read());
        TestSeq.AreEqual(Array.Empty<int>(), reader.Read());

        screen[2, 1] = Cell;
        TestSeq.AreEqual(new[] { 2 }, reader.Read());

        screen.Row(3, 2)[1] = Cell;
        TestSeq.AreEqual(new[] { 3 }, reader.Read());

        screen.CopyRow(2, 4, 0, 3);
        Assert.Contains(4, reader.Read());

        _ = screen.Peek(1, 1);
        TestSeq.AreEqual(Array.Empty<int>(), reader.Read());
    }

    [TestMethod]
    public void CopyChangedRowsTo_Scrolls_CopiesEveryMovedRow()
    {
        var screen = new TerminalScreenBuffer(4, 6);
        var reader = new Reader(screen);
        for (var row = 0; row < 6; row++)
            screen[row, 0] = Cell with { Character = row.ToString() };
        reader.Read();

        screen.RotateRows(1, 3, down: false, TerminalCell.Empty);
        TestSeq.AreEqual(new[] { 1, 2, 3 }, reader.Read());

        screen.RotateRows(4, 5, down: true, TerminalCell.Empty);
        screen.RotateRows(0, 1, down: false, TerminalCell.Empty);
        var changed = reader.Read();
        foreach (var row in new[] { 0, 1, 4, 5 })
            Assert.Contains(row, changed);

        // Borrowing the cells restores the stored row order. The rows on the screen stay the same.
        _ = screen.Cells;
        TestSeq.AreEqual(Array.Empty<int>(), reader.Read());
        screen[3, 2] = Cell;
        TestSeq.AreEqual(new[] { 3 }, reader.Read());
    }

    [TestMethod]
    public void CopyChangedRowsTo_LineRenditions_CopiesTheirRows()
    {
        var screen = new TerminalScreenBuffer(4, 3);
        var reader = new Reader(screen);
        reader.Read();

        screen.SetRendition(1, LineRendition.DoubleWidth);
        TestSeq.AreEqual(new[] { 1 }, reader.Read());
        TestSeq.AreEqual(new[] { 1 }, reader.Read(), "A snapshot may erase half of a double-width row in the copy.");

        screen.ResetRenditions();
        Assert.Contains(1, reader.Read());
        TestSeq.AreEqual(Array.Empty<int>(), reader.Read());
    }

    [TestMethod]
    public void CopyChangedRowsTo_ReadersAtDifferentSpeeds_EachGetsEveryChange()
    {
        var screen = new TerminalScreenBuffer(4, 5);
        var fast = new Reader(screen);
        var slow = new Reader(screen);
        fast.Read();
        slow.Read();

        screen[0, 0] = Cell;
        TestSeq.AreEqual(new[] { 0 }, fast.Read());
        screen.RotateRows(2, 4, down: true, TerminalCell.Empty);
        TestSeq.AreEqual(new[] { 2, 3, 4 }, fast.Read());
        screen[1, 3] = Cell;

        TestSeq.AreEqual(new[] { 0, 1, 2, 3, 4 }, slow.Read());
        TestSeq.AreEqual(new[] { 1 }, fast.Read());
        TestSeq.AreEqual(Array.Empty<int>(), slow.Read());
        TestSeq.AreEqual(Array.Empty<int>(), fast.Read());
    }

    private sealed class Reader(TerminalScreenBuffer screen)
    {
        private readonly TerminalCell[,] _cells = new TerminalCell[screen.Height, screen.Width];
        private long _position = -1;

        public int[] Read()
        {
            var changed = new bool[screen.Height];
            _position = screen.CopyChangedRowsTo(_cells, changed, _position);
            Assert.IsTrue(screen.CopyCells().Cast<TerminalCell>().SequenceEqual(_cells.Cast<TerminalCell>()));
            return Enumerable.Range(0, screen.Height).Where(row => changed[row]).ToArray();
        }
    }
}
