namespace Hex1b;

/// <summary>
/// The live screen as one browser view captured it last. The next capture copies only the rows that changed since then.
/// </summary>
/// <remarks>
/// A snapshot of these cells borrows them until the next capture. The cells own no references to their hyperlinks,
/// because the link data that a frame reads stays valid without them. Exactly one projection may read the captures
/// of a view, because it clears <see cref="ChangedRows"/>.
/// </remarks>
internal sealed class Hwt1ScreenCapture
{
    private TerminalScreenBuffer? _source;
    private long _lastCapture;

    internal TerminalCell[,] Cells { get; private set; } = new TerminalCell[0, 0];

    /// <summary>
    /// The rows that were copied since a frame last contained them. The projection clears the entries, not the next
    /// capture, because a cancelled read can drop a capture before it becomes a frame.
    /// </summary>
    internal bool[] ChangedRows { get; private set; } = [];

    /// <summary>Captures the screen. The caller holds the terminal lock.</summary>
    internal void Update(TerminalScreenBuffer source)
    {
        if (!ReferenceEquals(_source, source))
        {
            if (Cells.GetLength(0) != source.Height || Cells.GetLength(1) != source.Width)
            {
                Cells = new TerminalCell[source.Height, source.Width];
                ChangedRows = new bool[source.Height];
            }
            _source = source;
            _lastCapture = -1;
        }
        _lastCapture = source.CopyChangedRowsTo(Cells, ChangedRows, _lastCapture);
    }

    /// <summary>Drops the captured screen of a disconnected view. The caller holds the terminal lock.</summary>
    internal void Clear()
    {
        _source = null;
        Cells = new TerminalCell[0, 0];
        ChangedRows = [];
    }
}
