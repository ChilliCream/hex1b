using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Hex1b.Automation;

namespace Hex1b;

public sealed partial class Hex1bTerminal
{
    private long _textGeneration = 1;
    private long _nextTextRowId;
    private long[] _textScreenRowIds = [];
    private readonly Dictionary<long, long> _knownTextRows = [];

    internal event Action? PresentationInvalidated;

    private void NotifyPresentationInvalidated()
    {
        _presentation.InvalidatePresentation();
        PresentationInvalidated?.Invoke();
    }

    private void EnsureTextRows()
    {
        if (_textScreenRowIds.Length == _height)
            return;
        _textScreenRowIds = new long[_height];
        for (var row = 0; row < _height; row++)
            _textScreenRowIds[row] = checked(++_nextTextRowId);
    }

    private void InvalidateTextCoordinates()
    {
        _textGeneration = checked(_textGeneration + 1);
        _textScreenRowIds = [];
        _knownTextRows.Clear();
        // The alternate screen shows no history. The main screen finds its rows unchanged when it returns.
        if (!_inAlternateScreen)
            _scrollbackBuffer?.ResetTextRowIds();
    }

    private long HistoryTextRowId(PackedScrollbackRow row)
    {
        if (row.TextRowId == 0)
            row.TextRowId = checked(++_nextTextRowId);
        return row.TextRowId;
    }

    private void InvalidateTextRows(int first, int last)
    {
        InvalidateTextAnchorRetention();
        EnsureTextRows();
        for (var row = Math.Max(0, first); row <= Math.Min(last, _height - 1); row++)
            _textScreenRowIds[row] = checked(++_nextTextRowId);
    }

    private void AdvanceTextRowsForScroll(int left, int right)
    {
        EnsureTextRows();
        if (_scrollTop != 0 || _scrollBottom != _height - 1 || left != 0 || right != _width - 1)
        {
            InvalidateTextRows(_scrollTop, _scrollBottom);
            return;
        }
        // A row that moved to history kept its anchors.
        if (_inAlternateScreen || _scrollbackBuffer is null)
            InvalidateTextAnchorRetention();
        Array.Copy(_textScreenRowIds, 1, _textScreenRowIds, 0, _height - 1);
        _textScreenRowIds[^1] = checked(++_nextTextRowId);
    }

    private TerminalTextBuffer GetTextBuffer()
    {
        EnsureTextRows();
        var historyCount = _inAlternateScreen ? 0 : _scrollbackBuffer?.Count ?? 0;
        return new TerminalTextBuffer(_textGeneration, _inAlternateScreen, _width, _height, historyCount,
            row => row >= historyCount ? _textScreenRowIds[row - historyCount] :
                HistoryTextRowId(_scrollbackBuffer!.GetEntryAt(row).Packed),
            (row, column) =>
            {
                if (row >= historyCount)
                    return _screenBuffer.Peek(row - historyCount, column);
                var packed = _scrollbackBuffer!.GetEntryAt(row).Packed;
                return column < packed.Width ? packed.CellAt(column) : TerminalCell.Empty;
            },
            row => row >= historyCount ? LineWidth(row - historyCount) :
                Math.Max(1, _scrollbackBuffer!.GetEntryAt(row).Packed.Width /
                    (_scrollbackBuffer.GetEntryAt(row).Packed.Rendition == LineRendition.SingleWidth ? 1 : 2)),
            row => row >= historyCount ? _screenBuffer.GetRendition(row - historyCount) :
                _scrollbackBuffer!.GetEntryAt(row).Packed.Rendition,
            row => row >= historyCount ? _screenBuffer.Peek(row - historyCount, _width - 1).IsSoftWrap :
                _scrollbackBuffer!.GetEntryAt(row).Packed.IsSoftWrapped,
            _inAlternateScreen ? null : _scrollbackBuffer?.FirstRowContinues,
            _inAlternateScreen ? 0 : _scrollbackBuffer?.FirstRowId ?? 0, _knownTextRows);
    }

    internal void HandleBrowserHistoryMessage(Hwt1ViewState view, JsonElement command)
    {
        lock (_bufferLock)
        {
            var buffer = GetTextBuffer();
            if (command.GetProperty("type").GetString() == "marker")
                HandleMarkerMessage(view, command, buffer);
            else
                view.Handle(command, buffer);
        }
    }

    internal bool ResetBrowserView(Hwt1ViewState view)
    {
        lock (_bufferLock)
            return view.GoLive();
    }

    internal bool TryCaptureBrowserSnapshot(Hwt1ViewState view,
        [NotNullWhen(true)] out Hex1bTerminalSnapshot? snapshot,
        [NotNullWhen(true)] out Hwt1History? history,
        out Hmp1TerminalState? remoteState,
        [NotNullWhen(false)] out Task? pendingUpdate)
    {
        lock (_bufferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            pendingUpdate = _synchronizedOutputCompletion?.Task;
            if (pendingUpdate is not null)
            {
                snapshot = null;
                history = null;
                remoteState = null;
                return false;
            }

            // Checking the mode and capturing must be atomic: another begin marker
            // may arrive after a waiter wakes but before it acquires the buffer lock.
            remoteState = _hmp1State;
            var buffer = GetTextBuffer();
            history = view.Capture(buffer) with { Markers = CaptureMarkers(view, buffer) };
            snapshot = new Hex1bTerminalSnapshot(this,
                history.Following
                    ? CaptureSnapshotState(0, ScrollbackWidth.CurrentTerminal, screenCapture: view.Screen)
                    : CaptureSnapshotState(0, ScrollbackWidth.CurrentTerminal, history.Top),
                ScrollbackWidth.CurrentTerminal, TerminalCell.Empty);
            return true;
        }
    }
}
