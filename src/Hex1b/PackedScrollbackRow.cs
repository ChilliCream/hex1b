using Hex1b.Theming;

namespace Hex1b;

/// <summary>
/// A scrollback row in a compact form that keeps every value of its cells. Neighboring cells that look the same or were
/// written one after the other share one entry, and blanks after the text take no space.
/// </summary>
internal sealed class PackedScrollbackRow
{
    private const string Blank = " ";

    private readonly PenRun[] _pens;
    private readonly WriteRun[] _writes;

    // The text up to the blanks at the end: one byte per cell when all of it is ASCII, otherwise one grapheme per cell.
    private readonly byte[]? _ascii;
    private readonly string[]? _graphemes;

    private PackedScrollbackRow(
        int width, int originalWidth, DateTimeOffset timestamp, LineRendition rendition,
        PenRun[] pens, WriteRun[] writes, byte[]? ascii, string[]? graphemes)
    {
        Width = width;
        OriginalWidth = originalWidth;
        Timestamp = timestamp;
        Rendition = rendition;
        _pens = pens;
        _writes = writes;
        _ascii = ascii;
        _graphemes = graphemes;
    }

    /// <summary>The number of cells.</summary>
    public int Width { get; }

    public int OriginalWidth { get; }

    public DateTimeOffset Timestamp { get; }

    public LineRendition Rendition { get; }

    public bool IsSoftWrapped => _pens is [.., { Cell.IsSoftWrap: true }];

    public TerminalCell CellAt(int column)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Width);
        var pen = 0;
        while (_pens[pen].End <= column)
            pen++;
        var write = 0;
        while (_writes[write].End <= column)
            write++;
        return Compose(column, _pens[pen], _writes[write]);
    }

    public ScrollbackRow Unpack()
    {
        var cells = new TerminalCell[Width];
        var pen = 0;
        var write = 0;
        for (var column = 0; column < cells.Length; column++)
        {
            if (_pens[pen].End <= column)
                pen++;
            if (_writes[write].End <= column)
                write++;
            cells[column] = Compose(column, _pens[pen], _writes[write]);
        }
        return new ScrollbackRow(cells, OriginalWidth, Timestamp) { Rendition = Rendition };
    }

    public void AddReferences()
    {
        foreach (ref readonly var pen in _pens.AsSpan())
            pen.Cell.TrackedHyperlink?.AddRef();
    }

    public void ReleaseReferences()
    {
        foreach (ref readonly var pen in _pens.AsSpan())
            pen.Cell.TrackedHyperlink?.Release();
    }

    private TerminalCell Compose(int column, in PenRun pen, in WriteRun write) => pen.Cell with
    {
        Character = CharacterAt(column),
        Sequence = write.Sequence + (column - write.Start) * write.Step,
        WrittenAt = write.WrittenAt
    };

    private string CharacterAt(int column)
    {
        if (_ascii is not null)
            return column < _ascii.Length ? Hex1bTerminal.AsciiGraphemes[_ascii[column]] : Blank;
        return column < _graphemes!.Length ? _graphemes[column] : Blank;
    }

    /// <summary>Cells up to <paramref name="End"/> that differ only in text and time of writing.</summary>
    private readonly record struct PenRun(int End, TerminalCell Cell);

    /// <summary>Cells written at one time, with sequence numbers that stay the same or go up by one.</summary>
    private readonly record struct WriteRun(int Start, int End, long Sequence, int Step, DateTimeOffset WrittenAt);

    /// <summary>
    /// Packs rows with reused working memory. Not thread-safe.
    /// </summary>
    internal sealed class Packer
    {
        private readonly List<PenRun> _pens = [];
        private readonly List<WriteRun> _writes = [];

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
                _pens.Add(new PenRun(end, first with { Character = Blank, Sequence = 0, WrittenAt = default }));
                start = end;
            }
            if (blankCount > 0)
            {
                if (_pens is [.., var last] && HasSamePen(last.Cell, blank))
                    _pens[^1] = last with { End = width };
                else
                    _pens.Add(new PenRun(width, blank));
            }

            for (var start = 0; start < cells.Length;)
            {
                ref readonly var first = ref cells[start];
                var end = start + 1;
                var step = end < cells.Length && cells[end].Sequence == first.Sequence + 1 ? 1 : 0;
                while (end < cells.Length &&
                       cells[end].Sequence == first.Sequence + (end - start) * step &&
                       cells[end].WrittenAt.EqualsExact(first.WrittenAt))
                    end++;
                _writes.Add(new WriteRun(start, end, first.Sequence, step, first.WrittenAt));
                start = end;
            }
            if (blankCount > 0)
                _writes.Add(new WriteRun(cells.Length, width, blank.Sequence, Step: 0, blank.WrittenAt));

            var text = cells;
            while (text is [.., { Character: Blank }])
                text = text[..^1];
            var ascii = PackAscii(text);
            var row = new PackedScrollbackRow(
                width, originalWidth, timestamp, rendition, [.. _pens], [.. _writes],
                ascii, ascii is null ? CopyGraphemes(text) : null);
            _pens.Clear();
            _writes.Clear();
            return row;
        }

        private static byte[]? PackAscii(ReadOnlySpan<TerminalCell> text)
        {
            foreach (ref readonly var cell in text)
                if (cell.Character is not [< '\u0080'])
                    return null;
            if (text.IsEmpty)
                return [];
            var ascii = new byte[text.Length];
            for (var column = 0; column < ascii.Length; column++)
                ascii[column] = (byte)text[column].Character[0];
            return ascii;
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
