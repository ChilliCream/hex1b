using System.Text;
using Hex1b.Input;
using Hex1b.Surfaces;
using Hex1b.Widgets;

namespace Hex1b.Tests;

/// <summary>
/// A frame that is rendered as a "first frame" must not assume a blank terminal unless
/// the screen was cleared. These tests replay the raw output bytes into a plain character
/// grid so that a glyph the app never overwrites stays visible.
/// </summary>
[TestClass]
public class Hex1bAppFullRepaintTests
{
    private const int Width = 20;
    private const int Height = 4;

    [TestMethod]
    public async Task RequestFullRepaint_CellBecameBlank_BlanksCellOnTerminal()
    {
        await RunScenarioAsync(
            trigger: (workload, _) =>
            {
                workload.RequestFullRepaint();
                return Task.CompletedTask;
            });
    }

    [TestMethod]
    public async Task Resize_FinalSizeEqualsCurrentSize_BlanksCellOnTerminal()
    {
        await RunScenarioAsync(
            trigger: (workload, _) =>
            {
                // The same observable result as a resize A, B, A drained in one loop pass:
                // the app sees a resize event while the adapter already reports the old size.
                Assert.IsTrue(workload.TryWriteInputEvent(new Hex1bResizeEvent(Width, Height)));
                return Task.CompletedTask;
            });
    }

    [TestMethod]
    public async Task RequestFullRepaint_CellStillWritten_RedrawsContent()
    {
        var grid = await RunScenarioCoreAsync(
            movedGlyph: false,
            trigger: (workload, _) =>
            {
                workload.RequestFullRepaint();
                return Task.CompletedTask;
            });

        Assert.AreEqual('X', grid[0, 0]);
        Assert.AreEqual('Y', grid[0, 1]);
    }

    [TestMethod]
    public async Task RequestFullRepaint_KgpImageOnScreen_KeepsPlacement()
    {
        await RunKgpScenarioAsync(
            trigger: workload => workload.RequestFullRepaint());
    }

    [TestMethod]
    public async Task Resize_FinalSizeEqualsCurrentSize_KgpImageOnScreen_KeepsPlacement()
    {
        await RunKgpScenarioAsync(
            trigger: workload => Assert.IsTrue(workload.TryWriteInputEvent(new Hex1bResizeEvent(20, 6))));
    }

    [TestMethod]
    public async Task EmitFullDirtyRows_RowChanges_WritesAllCellsOnDirtyRowAndLeavesUnchangedRowsUntouched()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        await workload.ResizeAsync(Width, Height);

        var row0Text = "  medium  ";
        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.VStack(v => [
                    v.Text(row0Text),
                    v.Text("unchanged"),
                ])),
            new Hex1bAppOptions
            {
                WorkloadAdapter = workload,
                EnableInputCoalescing = false,
                FrameRateLimitMs = 1,
                EmitFullDirtyRows = true,
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var captured = new StringBuilder();
        var outputPump = PumpOutputAsync(workload, captured, cts.Token);
        var runTask = app.RunAsync(cts.Token);

        int frame2Offset;
        try
        {
            await WaitForAsync(captured, "unchanged", cts.Token);
            await Task.Delay(50, cts.Token);

            frame2Offset = Length(captured);
            row0Text = "   low    ";
            app.Invalidate();

            await WaitForSubstringAfterAsync(captured, frame2Offset, "   low    ", cts.Token);
            await Task.Delay(100, cts.Token);
        }
        finally
        {
            app.RequestStop();
            await runTask;
            cts.Cancel();
            await outputPump;
        }

        string raw;
        lock (captured)
        {
            raw = captured.ToString();
        }

        var frame2Raw = raw[frame2Offset..];

        // Seed every cell with '#' to represent stale glyphs left by terminal drift.
        // Replaying frame 2 without ED 2 proves every cell on the dirty row (including
        // unchanged leading/trailing spaces) was explicitly written, while unchanged rows
        // emitted zero cells.
        var grid = CreateSeededGrid('#');
        ReplayInto(frame2Raw, grid, applyEd2: false);

        var expectedRow0 = "   low    ".PadRight(Width);
        for (var x = 0; x < Width; x++)
        {
            Assert.AreEqual(expectedRow0[x], grid[0, x], $"Dirty row cell ({x}, 0) should be explicitly rewritten.");
        }

        for (var y = 1; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                Assert.AreEqual('#', grid[y, x], $"Unchanged row cell ({x}, {y}) should not be emitted.");
            }
        }
    }

    [TestMethod]
    public async Task EmitFullDirtyRows_FirstFrameAndRequestFullRepaint_ExplicitlyWritesBlankCells()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        await workload.ResizeAsync(Width, Height);

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(ctx.Text("hi")),
            new Hex1bAppOptions
            {
                WorkloadAdapter = workload,
                EnableInputCoalescing = false,
                FrameRateLimitMs = 1,
                EmitFullDirtyRows = true,
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var captured = new StringBuilder();
        var outputPump = PumpOutputAsync(workload, captured, cts.Token);
        var runTask = app.RunAsync(cts.Token);

        int repaintOffset;
        try
        {
            await WaitForAsync(captured, "hi", cts.Token);
            await Task.Delay(50, cts.Token);

            repaintOffset = Length(captured);
            workload.RequestFullRepaint();

            await WaitForSubstringAfterAsync(captured, repaintOffset, "hi", cts.Token);
            await Task.Delay(100, cts.Token);
        }
        finally
        {
            app.RequestStop();
            await runTask;
            cts.Cancel();
            await outputPump;
        }

        string raw;
        lock (captured)
        {
            raw = captured.ToString();
        }

        AssertAllCellsExplicitlyWritten(raw[..repaintOffset], "hi");
        AssertAllCellsExplicitlyWritten(raw[repaintOffset..], "hi");

        static void AssertAllCellsExplicitlyWritten(string frameRaw, string expectedPrefix)
        {
            // Ignore ED 2 so a cell transitions from '\0' only if the emitter actually writes it.
            var grid = new char[Height, Width];
            ReplayInto(frameRaw, grid, applyEd2: false);

            var expectedRow0 = expectedPrefix.PadRight(Width);
            for (var x = 0; x < Width; x++)
            {
                Assert.AreEqual(expectedRow0[x], grid[0, x], $"Cell ({x}, 0) must be explicitly written.");
            }

            for (var y = 1; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    Assert.AreEqual(' ', grid[y, x], $"Blank cell ({x}, {y}) must not be CUP-skipped.");
                }
            }
        }
    }

    [TestMethod]
    public void SurfaceComparer_EmitFullDirtyRows_True_EmitsWholeDirtyRowsAndFullDiff()
    {
        var prev = new Surface(Width, Height);
        var curr = new Surface(Width, Height);

        prev.WriteText(0, 0, "  medium  ");
        prev.WriteText(0, 1, "unchanged");

        curr.WriteText(0, 0, "   low    ");
        curr.WriteText(0, 1, "unchanged");

        var diff = new SurfaceDiff();
        var fastPath = SurfaceComparer.CompareInto(prev, curr, diff, emitFullDirtyRows: true);
        Assert.IsTrue(fastPath);
        Assert.AreEqual(Width, diff.Count);
        for (var x = 0; x < Width; x++)
        {
            Assert.AreEqual(x, diff.ChangedCells[x].X);
            Assert.AreEqual(0, diff.ChangedCells[x].Y);
        }

        // Slow-path verification (complex cell disables fast path)
        curr[3, 0] = curr[3, 0] with { UnderlineStyle = UnderlineStyle.Single };
        var slowPath = SurfaceComparer.CompareInto(prev, curr, diff, emitFullDirtyRows: true);
        Assert.IsFalse(slowPath);
        Assert.AreEqual(Width, diff.Count);
        for (var x = 0; x < Width; x++)
        {
            Assert.AreEqual(x, diff.ChangedCells[x].X);
            Assert.AreEqual(0, diff.ChangedCells[x].Y);
        }

        // Same instance still produces empty diff
        Assert.IsTrue(SurfaceComparer.CompareInto(curr, curr, diff, emitFullDirtyRows: true));
        Assert.IsTrue(diff.IsEmpty);

        // FillFullDiffInto emits every cell in row-major order
        Assert.IsTrue(SurfaceComparer.FillFullDiffInto(prev, diff));
        Assert.AreEqual(Width * Height, diff.Count);
        var idx = 0;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                Assert.AreEqual(x, diff.ChangedCells[idx].X);
                Assert.AreEqual(y, diff.ChangedCells[idx].Y);
                idx++;
            }
        }
    }

    [TestMethod]
    public void SurfaceComparer_EmitFullDirtyRows_False_SkipsUnchangedDefaultSpaces()
    {
        var prev = new Surface(Width, Height);
        var curr = new Surface(Width, Height);

        prev.WriteText(0, 0, "  medium  ");
        prev.WriteText(0, 1, "unchanged");

        curr.WriteText(0, 0, "   low    ");
        curr.WriteText(0, 1, "unchanged");

        var diff = new SurfaceDiff();
        var fastPath = SurfaceComparer.CompareInto(prev, curr, diff);

        Assert.IsTrue(fastPath);
        // Only columns 2..7 changed ("medium" -> " low  "); leading spaces (0,1), trailing spaces (8,9),
        // and unwritten cells (10..Width-1) on row 0, plus all of rows 1..Height-1, are skipped.
        CollectionAssert.AreEqual(
            new[] { (2, 0), (3, 0), (4, 0), (5, 0), (6, 0), (7, 0) },
            diff.ChangedCells.Select(static c => (c.X, c.Y)).ToArray());
    }

    /// <summary>
    /// A full repaint without a resize clears the screen with ED 2. That removes the visible
    /// KGP placements and frees their image data in the terminal, so the repaint frame has to
    /// send the image and its placement again.
    /// </summary>
    private static async Task RunKgpScenarioAsync(Action<Hex1bAppWorkloadAdapter> trigger)
    {
        var imageBytes = KgpTestHelper.CreatePixelData(4, 4, fillByte: 0x5A);
        var capabilities = new TerminalCapabilities
        {
            SupportsKgp = true,
            SupportsTrueColor = true,
            Supports256Colors = true,
            CellPixelWidth = 10,
            CellPixelHeight = 20,
        };

        using var workload = new Hex1bAppWorkloadAdapter(capabilities);
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless(capabilities)
            .WithDimensions(20, 6)
            .Build();

        var repainted = false;
        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.VStack(v => [
                    v.Text(repainted ? "after" : "before"),
                    new KgpImageWidget(imageBytes, 4, 4, new TextBlockWidget("[fallback]"))
                        .Width(4)
                        .Height(2),
                ])),
            new Hex1bAppOptions { WorkloadAdapter = workload, EnableInputCoalescing = false });

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);

        try
        {
            await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(
                    s => s.ContainsText("before") && s.KgpPlacements.Count == 1,
                    TimeSpan.FromSeconds(5),
                    "first frame showed the image")
                .Build()
                .ApplyAsync(terminal, TestContext.Current.CancellationToken);

            // "after" is only written by the repaint frame, after its ED 2, so once it is visible
            // the clear has been applied and the placement must be back by the end of that frame.
            repainted = true;
            trigger(workload);

            using var snapshot = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(
                    s => s.ContainsText("after"),
                    TimeSpan.FromSeconds(5),
                    "repaint frame was rendered")
                .WaitUntil(
                    s => s.KgpPlacements.Count == 1
                        && s.KgpImages.TryGetValue(s.KgpPlacements[0].ImageId, out var image)
                        && image.Data.AsSpan().SequenceEqual(imageBytes),
                    TimeSpan.FromSeconds(5),
                    "image and placement were sent again after the clear")
                .Capture("kgp-after-repaint")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            var placement = TestSeq.Single(snapshot.KgpPlacements);
            CollectionAssert.AreEqual(imageBytes, snapshot.KgpImages[placement.ImageId].Data);
            Assert.AreEqual(1, placement.Row);
            Assert.AreEqual(0, placement.Column);
        }
        finally
        {
            app.RequestStop();
            await runTask;
        }
    }

    private static async Task RunScenarioAsync(Func<Hex1bAppWorkloadAdapter, CancellationToken, Task> trigger)
    {
        var grid = await RunScenarioCoreAsync(movedGlyph: true, trigger);

        // Frame 1 wrote "XY" at the top-left. Frame 2 only writes "Y" at column 1, so column 0
        // is unwritten and must read as blank. Frame 1's "X" must not survive.
        Assert.AreEqual(' ', grid[0, 0], "The glyph from the first frame survived in a cell that became blank.");
        Assert.AreEqual('Y', grid[0, 1]);
    }

    private static async Task<char[,]> RunScenarioCoreAsync(
        bool movedGlyph,
        Func<Hex1bAppWorkloadAdapter, CancellationToken, Task> trigger)
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        await workload.ResizeAsync(Width, Height);

        var showBoth = true;
        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                showBoth
                    ? ctx.Text("XY")
                    : ctx.Padding(1, 0, 0, 0, p => p.Text("Y"))),
            new Hex1bAppOptions
            {
                WorkloadAdapter = workload,
                EnableInputCoalescing = false,
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var captured = new StringBuilder();
        var outputPump = PumpOutputAsync(workload, captured, cts.Token);
        var runTask = app.RunAsync(cts.Token);

        try
        {
            await WaitForAsync(captured, "XY", cts.Token);

            // The cell at column 0 held "X" in frame 1. From here on the app no longer writes it.
            // Both variants keep "Y" at column 1 so the redraw is observable.
            if (movedGlyph)
            {
                showBoth = false;
            }

            var before = Length(captured);
            await trigger(workload, cts.Token);
            await WaitForGrowthAsync(captured, before, cts.Token);
            await Task.Delay(100, cts.Token);
        }
        finally
        {
            app.RequestStop();
            await runTask;
            cts.Cancel();
            await outputPump;
        }

        string raw;
        lock (captured)
        {
            raw = captured.ToString();
        }

        return Replay(raw);
    }

    private static async Task PumpOutputAsync(Hex1bAppWorkloadAdapter workload, StringBuilder captured, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var data = await workload.ReadOutputAsync(ct);
                if (data.IsEmpty)
                {
                    if (ct.IsCancellationRequested)
                        return;
                    await Task.Delay(5, CancellationToken.None);
                    continue;
                }

                lock (captured)
                {
                    captured.Append(Encoding.UTF8.GetString(data.Span));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static int Length(StringBuilder captured)
    {
        lock (captured)
        {
            return captured.Length;
        }
    }

    private static async Task WaitForAsync(StringBuilder captured, string text, CancellationToken ct)
    {
        while (true)
        {
            lock (captured)
            {
                if (captured.ToString().Contains(text, StringComparison.Ordinal))
                    return;
            }

            await Task.Delay(10, ct);
        }
    }

    private static async Task WaitForGrowthAsync(StringBuilder captured, int previousLength, CancellationToken ct)
    {
        while (Length(captured) <= previousLength)
        {
            await Task.Delay(10, ct);
        }
    }

    private static async Task WaitForSubstringAfterAsync(StringBuilder captured, int startIndex, string text, CancellationToken ct)
    {
        while (true)
        {
            lock (captured)
            {
                if (captured.Length > startIndex &&
                    captured.ToString(startIndex, captured.Length - startIndex).Contains(text, StringComparison.Ordinal))
                {
                    return;
                }
            }

            await Task.Delay(10, ct);
        }
    }

    private static char[,] CreateSeededGrid(char seed)
    {
        var grid = new char[Height, Width];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
                grid[y, x] = seed;
        }
        return grid;
    }

    /// <summary>
    /// Applies the subset of ANSI the renderer emits (CUP, ED 2, printable text, CR/LF) to a
    /// character grid. Everything else is ignored. A cell that was never written nor cleared stays '\0'.
    /// </summary>
    private static char[,] Replay(string raw)
    {
        var grid = new char[Height, Width];
        ReplayInto(raw, grid, applyEd2: true);
        return grid;
    }

    private static void ReplayInto(string raw, char[,] grid, bool applyEd2)
    {
        int row = 0, col = 0;

        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\x1b')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '[')
                {
                    var start = i + 2;
                    var end = start;
                    while (end < raw.Length && raw[end] < '@')
                        end++;
                    if (end >= raw.Length)
                        break;

                    var parameters = raw[start..end];
                    var final = raw[end];
                    if (final == 'H' && !parameters.StartsWith('?'))
                    {
                        var parts = parameters.Split(';');
                        row = parts.Length > 0 && int.TryParse(parts[0], out var r) ? r - 1 : 0;
                        col = parts.Length > 1 && int.TryParse(parts[1], out var cc) ? cc - 1 : 0;
                    }
                    else if (final == 'J' && parameters == "2" && applyEd2)
                    {
                        for (var y = 0; y < Height; y++)
                        {
                            for (var x = 0; x < Width; x++)
                                grid[y, x] = ' ';
                        }
                    }

                    i = end;
                }
                else if (i + 1 < raw.Length && (raw[i + 1] == ']' || raw[i + 1] == '_'))
                {
                    // OSC / APC strings end at BEL or ST.
                    var end = raw.IndexOfAny(['\a', '\\'], i + 2);
                    if (end < 0)
                        break;
                    i = end;
                }
                else
                {
                    i++;
                }

                continue;
            }

            if (c == '\r')
            {
                col = 0;
            }
            else if (c == '\n')
            {
                row++;
            }
            else if (c >= ' ' && row >= 0 && row < Height && col >= 0 && col < Width)
            {
                grid[row, col++] = c;
            }
        }
    }
}
