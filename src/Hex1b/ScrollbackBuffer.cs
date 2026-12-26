using System.Collections;
using Hex1b.Reflow;

namespace Hex1b;

/// <summary>
/// A fixed-capacity circular buffer that stores terminal rows scrolled off screen.
/// </summary>
/// <remarks>
/// <para>
/// Rows are stored in insertion order. When the buffer is full, the oldest row is
/// evicted to make room for the new one. Tracked objects (Sixel data, hyperlinks)
/// are reference-counted: <see cref="TrackedObject{T}.AddRef"/> is called when a
/// row enters the buffer, and <see cref="TrackedObject{T}.Release"/> when it is
/// evicted or the buffer is cleared.
/// </para>
/// <para>
/// As a list it shows the retained rows, oldest first, without copying them. A reader must hold the terminal lock
/// for as long as it uses the list.
/// </para>
/// </remarks>
internal sealed class ScrollbackBuffer : IReadOnlyList<ScrollbackEntry>
{
    private readonly PackedScrollbackRow[] _rows;
    private readonly PackedScrollbackRow.Packer _packer = new();
    private readonly long[] _rowIds;
    private readonly Action<ScrollbackPrunedRow>? _rowPruned;
    private int _head; // Next write position
    private int _count;
    private long _nextRowId = 1;

    /// <summary>
    /// Creates a scrollback buffer with the specified maximum line capacity.
    /// </summary>
    /// <param name="capacity">Maximum number of rows to retain.</param>
    public ScrollbackBuffer(int capacity)
        : this(capacity, rowPruned: null)
    {
    }

    internal ScrollbackBuffer(
        int capacity,
        Action<ScrollbackPrunedRow>? rowPruned)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");

        _rows = new PackedScrollbackRow[capacity];
        _rowIds = new long[capacity];
        _rowPruned = rowPruned;
        Capacity = capacity;
    }

    /// <summary>
    /// Maximum number of rows this buffer can hold.
    /// </summary>
    public int Capacity { get; }

    /// <summary>
    /// Number of rows currently stored.
    /// </summary>
    public int Count => _count;

    /// <summary>
    /// The identity of the first retained row, or of the next row to be added when the buffer is empty.
    /// </summary>
    internal long FirstRowId => _nextRowId - _count;

    /// <summary>
    /// Whether the last row that left the buffer soft-wraps into the first retained one, or null when unknown.
    /// </summary>
    internal bool? FirstRowContinues { get; set; } = false;

    /// <summary>
    /// Adds a row to the buffer. If the buffer is full, the oldest row is evicted
    /// and its tracked object references are released.
    /// </summary>
    /// <param name="cells">The cell data for the row. The buffer keeps its own copy.</param>
    /// <param name="originalWidth">The terminal width when this row was captured.</param>
    /// <param name="timestamp">When the row was scrolled off screen.</param>
    /// <returns>The evicted row if the buffer was full; otherwise <c>null</c>.</returns>
    public ScrollbackRow? Push(TerminalCell[] cells, int originalWidth, DateTimeOffset timestamp)
        => PushWithIdentity(cells, originalWidth, timestamp).EvictedRow?.Unpack();

    internal ScrollbackPushResult PushWithIdentity(
        ReadOnlySpan<TerminalCell> cells,
        int originalWidth,
        DateTimeOffset timestamp,
        LineRendition rendition = LineRendition.SingleWidth) =>
        PushWithIdentity(cells, blankCount: 0, blank: default, originalWidth, timestamp, rendition);

    internal ScrollbackPushResult PushWithIdentity(
        ReadOnlySpan<TerminalCell> cells,
        int blankCount,
        TerminalCell blank,
        int originalWidth,
        DateTimeOffset timestamp,
        LineRendition rendition,
        long textRowId = 0)
    {
        PackedScrollbackRow? evicted = null;
        long? evictedRowId = null;

        // Evict oldest row if full
        if (_count == Capacity)
        {
            evicted = _rows[_head];
            evictedRowId = _rowIds[_head];
            evicted.ReleaseReferences();
            FirstRowContinues = evicted.IsSoftWrapped;
        }
        else
        {
            _count++;
        }

        var row = _packer.Pack(cells, blankCount, blank, originalWidth, timestamp, rendition);
        row.TextRowId = textRowId;
        row.AddReferences();

        var rowId = _nextRowId;
        _nextRowId = checked(_nextRowId + 1);
        _rows[_head] = row;
        _rowIds[_head] = rowId;
        _head = (_head + 1) % Capacity;

        long? successorRowId = null;
        if (evictedRowId.HasValue)
        {
            successorRowId = _rowIds[_head];
            _rowPruned?.Invoke(new ScrollbackPrunedRow(
                evictedRowId.Value,
                successorRowId,
                ScrollbackPruneReason.Capacity,
                evicted!.TextRowId));
        }

        return new ScrollbackPushResult(
            rowId,
            evicted,
            evictedRowId,
            successorRowId);
    }

    /// <summary>
    /// Returns up to <paramref name="count"/> most recent rows, ordered oldest to newest.
    /// </summary>
    public ScrollbackRow[] GetLines(int count)
    {
        var entries = GetEntries(count);
        var result = new ScrollbackRow[entries.Length];
        for (var i = 0; i < entries.Length; i++)
            result[i] = entries[i].Row;
        return result;
    }

    internal ScrollbackEntry[] GetEntries(int count)
    {
        if (count <= 0)
            return [];

        var actual = Math.Min(count, _count);
        var result = new ScrollbackEntry[actual];

        // Start index: oldest of the requested lines
        // _head points to the next write slot. The newest row is at (_head - 1).
        // The oldest row in the buffer is at (_head) when full, or at index 0 when not full.
        var startIndex = _count == Capacity
            ? (_head - actual + Capacity) % Capacity
            : _count - actual;

        for (var i = 0; i < actual; i++)
        {
            var index = (startIndex + i) % Capacity;
            result[i] = new ScrollbackEntry(_rowIds[index], _rows[index]);
        }

        return result;
    }

    public ScrollbackEntry this[int index] => GetEntryAt(index);

    public IEnumerator<ScrollbackEntry> GetEnumerator()
    {
        for (var index = 0; index < _count; index++)
            yield return GetEntryAt(index);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal ScrollbackEntry GetEntryAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);
        // Runs for every cell of history that a frame shows, so it wraps around without a division.
        var slot = (_count == Capacity ? _head : 0) + index;
        if (slot >= Capacity)
            slot -= Capacity;
        return new ScrollbackEntry(_rowIds[slot], _rows[slot]);
    }

    /// <summary>Takes the identity in text coordinates away from all rows.</summary>
    internal void ResetTextRowIds()
    {
        for (var index = 0; index < _count; index++)
            GetEntryAt(index).Packed.TextRowId = 0;
    }

    /// <summary>
    /// Removes all rows from the buffer, releasing tracked object references.
    /// </summary>
    public void Clear()
    {
        if (_count == 0)
            return;

        int startIndex = _count == Capacity ? _head : 0;
        FirstRowContinues = GetEntryAt(_count - 1).Packed.IsSoftWrapped;

        for (int i = 0; i < _count; i++)
        {
            int idx = (startIndex + i) % Capacity;
            _rows[idx].ReleaseReferences();
            var rowId = _rowIds[idx];
            var textRowId = _rows[idx].TextRowId;
            _rows[idx] = null!;
            _rowIds[idx] = 0;
            _rowPruned?.Invoke(new ScrollbackPrunedRow(
                rowId,
                SuccessorRowId: null,
                ScrollbackPruneReason.Clear,
                textRowId));
        }

        _head = 0;
        _count = 0;
    }

    internal ScrollbackReplacementResult ReplaceRows(
        IReadOnlyList<ReflowScrollbackRow> rows,
        DateTimeOffset timestamp)
    {
        var startIndex = _count == Capacity ? _head : 0;
        for (var i = 0; i < _count; i++)
        {
            var index = (startIndex + i) % Capacity;
            _rows[index].ReleaseReferences();
            _rows[index] = null!;
            _rowIds[index] = 0;
        }

        _head = 0;
        _count = 0;

        var discarded = Math.Max(0, rows.Count - Capacity);
        if (discarded > 0)
            FirstRowContinues = rows[discarded - 1].Cells is [.., { IsSoftWrap: true }];
        for (var rowIndex = discarded; rowIndex < rows.Count; rowIndex++)
        {
            var source = rows[rowIndex];
            var row = _packer.Pack(
                source.Cells, blankCount: 0, blank: default, source.OriginalWidth, timestamp, source.Rendition);
            row.AddReferences();

            var id = _nextRowId;
            _nextRowId = checked(_nextRowId + 1);
            _rows[_head] = row;
            _rowIds[_head] = id;
            _head = (_head + 1) % Capacity;
            _count++;
        }

        return new ScrollbackReplacementResult(
            GetEntries(_count),
            discarded);
    }
}
