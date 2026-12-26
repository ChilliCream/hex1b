using System.Runtime.InteropServices;
using Hex1b.Theming;

namespace Hex1b;

/// <summary>
/// A scrollback row in a compact form that keeps every value of its cells. Neighboring cells that look the same or were
/// written one after the other share one entry, and blanks after the text take no space.
/// </summary>
internal sealed class PackedScrollbackRow
{
    private const string Blank = " ";
    private const int MaxGraphemes = 0x80;

    // Neighboring rows with the same runs share one array.
    private readonly PenRun[] _pens;

    // The write runs, then the text up to the blanks at the end. A byte of the text is one cell: an ASCII character, or
    // 0x80 plus an index into _graphemes. A row with too many graphemes for that has no text here and one grapheme per
    // cell in _graphemes.
    private readonly byte[] _data;
    private readonly int _writesLength;
    private readonly string[]? _graphemes;

    private PackedScrollbackRow(
        int width, int originalWidth, DateTimeOffset timestamp, LineRendition rendition,
        PenRun[] pens, byte[] data, int writesLength, string[]? graphemes)
    {
        Width = width;
        OriginalWidth = originalWidth;
        Timestamp = timestamp;
        Rendition = rendition;
        _pens = pens;
        _data = data;
        _writesLength = writesLength;
        _graphemes = graphemes;
    }

    /// <summary>The number of cells.</summary>
    public int Width { get; }

    public int OriginalWidth { get; }

    public DateTimeOffset Timestamp { get; }

    public LineRendition Rendition { get; }

    /// <summary>The identity of the row in text coordinates, or zero while it has none.</summary>
    public long TextRowId { get; set; }

    public bool IsSoftWrapped => _pens is [.., { Pen.Cell.IsSoftWrap: true }];

    private ReadOnlySpan<WriteRun> Writes => MemoryMarshal.Cast<byte, WriteRun>(_data.AsSpan(0, _writesLength));

    public TerminalCell CellAt(int column)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Width);
        var pen = 0;
        while (_pens[pen].End <= column)
            pen++;
        var writes = Writes;
        var write = 0;
        while (write < writes.Length && writes[write].End <= column)
            write++;
        return Compose(column, _pens[pen].Pen, write < writes.Length ? writes[write] : default);
    }

    public ScrollbackRow Unpack()
    {
        var cells = new TerminalCell[Width];
        var writes = Writes;
        var pen = 0;
        var write = 0;
        for (var column = 0; column < cells.Length; column++)
        {
            if (_pens[pen].End <= column)
                pen++;
            if (write < writes.Length && writes[write].End <= column)
                write++;
            cells[column] = Compose(column, _pens[pen].Pen, write < writes.Length ? writes[write] : default);
        }
        return new ScrollbackRow(cells, OriginalWidth, Timestamp) { Rendition = Rendition };
    }

    public void AddReferences()
    {
        foreach (ref readonly var run in _pens.AsSpan())
            run.Pen.Cell.TrackedHyperlink?.AddRef();
    }

    public void ReleaseReferences()
    {
        foreach (ref readonly var run in _pens.AsSpan())
            run.Pen.Cell.TrackedHyperlink?.Release();
    }

    private TerminalCell Compose(int column, Pen pen, in WriteRun write) => pen.Cell with
    {
        Character = CharacterAt(column),
        Sequence = write.Sequence + column * write.Step,
        WrittenAt = write.WrittenAt
    };

    private string CharacterAt(int column)
    {
        var text = _data.AsSpan(_writesLength);
        if (column < text.Length)
        {
            var value = text[column];
            return value < MaxGraphemes ? Hex1bTerminal.AsciiGraphemes[value] : _graphemes![value - MaxGraphemes];
        }
        return text.IsEmpty && _graphemes is not null && column < _graphemes.Length ? _graphemes[column] : Blank;
    }

    /// <summary>The look of cells without their text and time of writing. Rows share it.</summary>
    private sealed class Pen(TerminalCell cell)
    {
        public readonly TerminalCell Cell = cell with { Character = Blank, Sequence = 0, WrittenAt = default };
    }

    /// <summary>Cells up to <paramref name="End"/> that differ only in text and time of writing.</summary>
    private readonly record struct PenRun(int End, Pen Pen);

    /// <summary>
    /// Cells up to <paramref name="End"/> written at one time. The sequence number is <paramref name="Sequence"/> plus
    /// the column times <paramref name="Step"/>, which is zero or one. Cells after the last run were never written.
    /// </summary>
    private readonly record struct WriteRun(int End, int Step, long Sequence, DateTimeOffset WrittenAt);

    /// <summary>
    /// Packs rows with reused working memory. Not thread-safe.
    /// </summary>
    internal sealed class Packer
    {
        private readonly List<PenRun> _pens = [];
        private readonly List<WriteRun> _writes = [];
        private readonly List<string> _graphemes = [];

        // Where a grapheme may stand in _graphemes, by its first character. A wrong guess only stores it once more.
        private readonly byte[] _graphemeGuesses = new byte[128];

        // The pens used last, by the hash of their look.
        private readonly Pen?[] _recentPens = new Pen?[256];
        private PenRun[] _lastPens = [];
        private bool _hasLink;

        /// <summary>Packs <paramref name="cells"/> followed by <paramref name="blankCount"/> blanks.</summary>
        public PackedScrollbackRow Pack(
            ReadOnlySpan<TerminalCell> cells, int blankCount, TerminalCell blank,
            int originalWidth, DateTimeOffset timestamp, LineRendition rendition)
        {
            var width = cells.Length + blankCount;
            for (var start = 0; start < cells.Length;)
            {
                ref readonly var first = ref cells[start];
                var end = start + 1;
                while (end < cells.Length && HasSamePen(first, cells[end]))
                    end++;
                _pens.Add(new PenRun(end, PenFor(first)));
                start = end;
            }
            if (blankCount > 0)
            {
                if (_pens is [.., var last] && HasSamePen(last.Pen.Cell, blank))
                    _pens[^1] = last with { End = width };
                else
                    _pens.Add(new PenRun(width, PenFor(blank)));
            }
            var pens = CollectionsMarshal.AsSpan(_pens);
            PenRun[] rowPens;
            // Keeping the array of a row with a link would keep the data of the link after the row is gone.
            if (_hasLink)
                rowPens = pens.ToArray();
            else if (pens.SequenceEqual(_lastPens))
                rowPens = _lastPens;
            else
                rowPens = _lastPens = pens.ToArray();

            for (var start = 0; start < cells.Length;)
            {
                ref readonly var first = ref cells[start];
                var end = start + 1;
                var step = end < cells.Length && cells[end].Sequence == first.Sequence + 1 ? 1 : 0;
                while (end < cells.Length &&
                       cells[end].Sequence == first.Sequence + (end - start) * step &&
                       cells[end].WrittenAt.EqualsExact(first.WrittenAt))
                    end++;
                _writes.Add(new WriteRun(end, step, first.Sequence - start * step, first.WrittenAt));
                start = end;
            }
            if (blankCount > 0)
                _writes.Add(new WriteRun(width, Step: 0, blank.Sequence, blank.WrittenAt));
            while (_writes is [.., { Step: 0, Sequence: 0 } unwritten] && unwritten.WrittenAt.EqualsExact(default))
                _writes.RemoveAt(_writes.Count - 1);

            var text = cells;
            while (text is [.., { Character: Blank }])
                text = text[..^1];
            var writes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_writes));
            var length = writes.Length + text.Length;
            byte[] data = length == 0 ? [] : new byte[length];
            writes.CopyTo(data);
            string[]? graphemes = null;
            if (!TryPackText(text, data.AsSpan(writes.Length)))
            {
                data = writes.ToArray();
                graphemes = CopyGraphemes(text);
            }
            else if (_graphemes.Count > 0)
                graphemes = [.. _graphemes];

            var row = new PackedScrollbackRow(
                width, originalWidth, timestamp, rendition, rowPens, data, writes.Length, graphemes);
            _pens.Clear();
            _writes.Clear();
            _graphemes.Clear();
            _hasLink = false;
            return row;
        }

        private Pen PenFor(in TerminalCell cell)
        {
            // Keeping a linked pen here would keep the data of the link after the last row that shows it is gone.
            if (cell.TrackedHyperlink is not null)
            {
                _hasLink = true;
                return new Pen(cell);
            }
            var hash = HashCode.Combine(ColorKey(cell.Foreground), ColorKey(cell.Background), (int)cell.Attributes);
            ref var recent = ref _recentPens[hash & (_recentPens.Length - 1)];
            if (recent is null || !HasSamePen(recent.Cell, cell))
                recent = new Pen(cell);
            return recent;
        }

        private static int ColorKey(in Hex1bColor? color) =>
            color is { } value ? value.R | value.G << 8 | value.B << 16 | value.AnsiIndex << 24 : -1;

        // Returns false when the row has too many graphemes that are not ASCII for one byte per cell.
        private bool TryPackText(ReadOnlySpan<TerminalCell> cells, Span<byte> text)
        {
            for (var column = 0; column < cells.Length; column++)
            {
                var grapheme = cells[column].Character;
                if (grapheme is [< '\u0080'])
                {
                    text[column] = (byte)grapheme[0];
                    continue;
                }
                ref var guess = ref _graphemeGuesses[grapheme is [var first, ..] ? first % _graphemeGuesses.Length : 0];
                if (guess >= _graphemes.Count || _graphemes[guess] != grapheme)
                {
                    if (_graphemes.Count == MaxGraphemes)
                        return false;
                    guess = (byte)_graphemes.Count;
                    _graphemes.Add(grapheme);
                }
                text[column] = (byte)(MaxGraphemes + guess);
            }
            return true;
        }

        private static string[] CopyGraphemes(ReadOnlySpan<TerminalCell> text)
        {
            var graphemes = new string[text.Length];
            for (var column = 0; column < graphemes.Length; column++)
                graphemes[column] = text[column].Character;
            return graphemes;
        }

        private static bool HasSamePen(in TerminalCell left, in TerminalCell right) =>
            left.Attributes == right.Attributes &&
            left.UnderlineStyle == right.UnderlineStyle &&
            left.IsWideWrapPadding == right.IsWideWrapPadding &&
            left.IsPartOfWideGrapheme == right.IsPartOfWideGrapheme &&
            ReferenceEquals(left.TrackedHyperlink, right.TrackedHyperlink) &&
            IsSameColor(left.Foreground, right.Foreground) &&
            IsSameColor(left.Background, right.Background) &&
            IsSameColor(left.UnderlineColor, right.UnderlineColor);

        // Hex1bColor has no equality of its own, and the default one of a struct is slow.
        private static bool IsSameColor(in Hex1bColor? left, in Hex1bColor? right)
        {
            if (left is not { } one || right is not { } other)
                return left.HasValue == right.HasValue;
            return one.R == other.R && one.G == other.G && one.B == other.B &&
                one.IsDefault == other.IsDefault && one.Kind == other.Kind && one.AnsiIndex == other.AnsiIndex;
        }
    }
}
