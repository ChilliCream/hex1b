using System.Text;
using Hex1b.Sixel;
using Hex1b.Theming;
using Hex1b.Tokens;

namespace Hex1b.Tests.Sixel;

[TestClass]
public class SixelTerminalSemanticsTests
{
    private static readonly SixelFixture SingleBand = SixelFixture.Load(
        "single-band",
        "One-band cursor and lifecycle probe.");

    private static SixelCellMetrics PixelCellMetrics() => new(
        1,
        6,
        SixelCellMetricsSource.Direct,
        SixelCellMetricsReliability.Authoritative);

    [TestMethod]
    public async Task DecsdmEnabled_SequenceEndsWithCursorBelowGraphic()
    {
        await using var terminal = SixelTestTerminal.Create();
        var bytes = Encoding.ASCII.GetBytes("\x1b[?80h\x1b[3;4H")
            .Concat(SingleBand.StandardBytes)
            .ToArray();

        await terminal.FeedAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsSixelData(),
            "DECSDM cursor movement",
            TestContext.Current.CancellationToken);

        var observation = terminal.Observe();
        var placement = TestSeq.Single(observation.Placements);

        // The fixture omits P1, so the default 2:1 aspect renders one six-pixel
        // band as twelve device pixels — two rows at the harness's six-pixel cells.
        Assert.AreEqual(2, placement.OriginRow);
        Assert.AreEqual(2, placement.HeightInCells);

        // Mode 8452 is reset, so the cursor returns to the column the sequence
        // started in, one row below the last row the graphic occupies.
        Assert.AreEqual(3, observation.CursorX);
        Assert.AreEqual(placement.OriginRow + placement.HeightInCells, observation.CursorY);
    }

    [TestMethod]
    public async Task OriginMode_WithMargins_AnchorsGraphicAtMarginRelativeCursor()
    {
        await using var terminal = SixelTestTerminal.Create(width: 12, height: 8);
        var prefix = Encoding.ASCII.GetBytes("\x1b[?69h\x1b[3;10s\x1b[2;7r\x1b[?6h\x1b[1;1H");
        var bytes = prefix.Concat(SingleBand.StandardBytes).ToArray();

        await terminal.FeedAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsSixelData(),
            "margin-relative Sixel origin",
            TestContext.Current.CancellationToken);

        var placement = TestSeq.Single(terminal.Observe().Placements);
        Assert.AreEqual(2, placement.OriginColumn);
        Assert.AreEqual(1, placement.OriginRow);
    }

    [TestMethod]
    public async Task TextWrittenOverGraphic_DamagesOnlyOverlappedGraphicArea()
    {
        var wide = new SixelFixture(
            "wide-red",
            "Four red columns provide damaged and undamaged regions.",
            "q#1;2;100;0;0#1!4~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(cellMetrics: PixelCellMetrics());
        var bytes = wide.StandardBytes.Concat(Encoding.ASCII.GetBytes("\x1b[1;2HX")).ToArray();

        await terminal.FeedAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsText("X"),
            "text overlapping Sixel",
            TestContext.Current.CancellationToken);

        Assert.StartsWith(
            "A.AA\nA.AA\nA.AA\nA.AA\nA.AA\nA.AA",
            terminal.Observe().CompositePixelGrid());
    }

    [TestMethod]
    public async Task TextWrittenBeforeGraphic_PreservesAdjacentGraphicCell()
    {
        var band = new SixelFixture(
            "adjacent-red",
            "A red band spanning two rows so its lower-left cell is not the origin.",
            "q#1;2;100;0;0#1!2~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(cellMetrics: PixelCellMetrics());
        var setup = "\x1b[2;1HA\x1b[1;2H"u8.ToArray().Concat(band.StandardBytes).ToArray();

        await terminal.FeedAsync(setup, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsSixelData(),
            "Sixel next to existing text",
            TestContext.Current.CancellationToken);
        Assert.IsNotNull(terminal.Terminal.GetSixelDataAt(1, 1));

        await terminal.FeedAsync("\x1b[2;1HX"u8.ToArray(), cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsText("X"),
            "text overwritten next to Sixel",
            TestContext.Current.CancellationToken);

        Assert.IsNotNull(terminal.Terminal.GetSixelDataAt(1, 1));
    }

    [TestMethod]
    [DataRow("X", 1, DisplayName = "plain text")]
    [DataRow("X\x1b[2b", 3, DisplayName = "repeat character")]
    public async Task BulkPrint_BeforeCellsLeftByDeletedSixel_PreservesAdjacentCell(string output, int length)
    {
        var band = new SixelFixture(
            "two-bands-red",
            "The second band leaves colored cells behind when the first row is deleted.",
            "q#1;2;100;0;0#1!3~-!3~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(width: 12, height: 4, cellMetrics: PixelCellMetrics());
        var cancellationToken = TestContext.Current.CancellationToken;
        var setup = Encoding.ASCII.GetBytes($"\x1b[2;1H{new string('A', length)}\x1b[48;2;0;0;255m\x1b[1;{length + 1}H");
        await terminal.FeedChunkAsync(setup.Concat(band.StandardBytes).ToArray(), cancellationToken);
        await terminal.WaitForAsync(snapshot => snapshot.ContainsSixelData(), "Sixel before DL", cancellationToken);

        await terminal.FeedChunkAsync("\x1b[0m\x1b[1;1H\x1b[M\x1b[1;1H"u8.ToArray(), cancellationToken);
        await terminal.WaitForAsync(snapshot => !snapshot.ContainsSixelData(), "DL removes Sixel placement", cancellationToken);
        using var before = terminal.Terminal.CreateSnapshot();
        var adjacent = before.GetCell(length, 0);
        Assert.AreEqual("", adjacent.Character);
        Assert.AreEqual(Hex1bColor.FromRgb(0, 0, 255), adjacent.Background);

        var expectedText = new string('X', length);
        await terminal.FeedChunkAsync(Encoding.ASCII.GetBytes(output), cancellationToken);
        await terminal.WaitForAsync(snapshot => snapshot.GetLine(0).StartsWith(expectedText, StringComparison.Ordinal),
            "printed text", cancellationToken);

        using var after = terminal.Terminal.CreateSnapshot();
        Assert.AreEqual(adjacent.Background, after.GetCell(length, 0).Background);
        Assert.AreEqual(adjacent.Character, after.GetCell(length, 0).Character);
    }

    [TestMethod]
    [DataRow(false, "X", DisplayName = "ASCII overwrite, active placement")]
    [DataRow(false, "\u00e9", DisplayName = "per-cell overwrite, active placement")]
    [DataRow(true, "X", DisplayName = "bulk overwrite, deleted placement")]
    [DataRow(true, "\u00e9", DisplayName = "per-cell overwrite, deleted placement")]
    [DataRow(false, null, DisplayName = "Sixel redraw, active placement")]
    [DataRow(true, null, DisplayName = "Sixel redraw, deleted placement")]
    public void Repeat_BeforeSixel_KeepsTextAndSixelIndependent(bool deletePlacement, string? replacement)
    {
        const string grapheme = "\u0E01\u0E33";
        const string graphic = "\x1b[48;2;0;0;255m\x1b[1;5H\x1bPq#1;2;100;0;0#1!3~-!3~\x1b\\\x1b[0m";
        const int textColumn = 3;
        const int sixelColumn = 4;
        var blue = Hex1bColor.FromRgb(0, 0, 255);
        using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithHeadless().WithDimensions(20, 6).Build();
        terminal.SetSixelCellMetrics(PixelCellMetrics());
        terminal.ApplyTokens(AnsiTokenizer.Tokenize(graphic + "\x1b[2;2H" + grapheme + "\x1b[b"));
        if (deletePlacement)
            terminal.ApplyTokens(AnsiTokenizer.Tokenize("\x1b[1;1H\x1b[M"));
        var row = deletePlacement ? 0 : 1;
        using (var before = terminal.CreateSnapshot())
        {
            // REP stores this cluster in one cell, immediately before the Sixel placeholder.
            Assert.AreEqual(grapheme, before.GetCell(textColumn, row).Character);
            Assert.AreEqual("", before.GetCell(sixelColumn, row).Character);
            Assert.AreEqual(blue, before.GetCell(sixelColumn, row).Background);
            Assert.AreNotEqual(before.GetCell(textColumn, row).Sequence, before.GetCell(sixelColumn, row).Sequence);
            Assert.AreEqual(!deletePlacement, terminal.GetSixelDataAt(sixelColumn, row) is not null);
        }

        var output = replacement is null ? graphic : $"\x1b[{row + 1};4H{replacement}";
        terminal.ApplyTokens(AnsiTokenizer.Tokenize(output));

        using var after = terminal.CreateSnapshot();
        Assert.AreEqual(replacement ?? grapheme, after.GetCell(textColumn, row).Character);
        Assert.AreEqual(replacement is null && deletePlacement ? " " : "", after.GetCell(sixelColumn, row).Character);
        Assert.AreEqual(blue, after.GetCell(sixelColumn, row).Background);
        Assert.AreEqual(replacement is null || !deletePlacement, terminal.GetSixelDataAt(sixelColumn, row) is not null);
    }

    [TestMethod]
    public async Task EraseDisplay_ClearsOverlappingGraphic()
    {
        await using var terminal = SixelTestTerminal.Create();
        await terminal.FeedAsync(
            SingleBand.StandardBytes,
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsSixelData(),
            "Sixel before ED",
            TestContext.Current.CancellationToken);
        await terminal.FeedAsync(
            Encoding.ASCII.GetBytes("\x1b[2JX"),
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsText("X"),
            "ED clearing Sixel state",
            TestContext.Current.CancellationToken);

        Assert.IsEmpty(terminal.Observe().Placements);
    }

    [TestMethod]
    public async Task TransparentSixelOverExistingSixel_PreservesUnpaintedPixels()
    {
        var baseImage = new SixelFixture(
            "red-pair",
            "Two red top pixels provide an underlying raster.",
            "q#1;2;100;0;0#1@@"u8.ToArray());
        var transparent = new SixelFixture(
            "transparent-green",
            "Paints green at the left while preserving the right pixel.",
            "0;1q#2;2;0;100;0#2A?"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(cellMetrics: PixelCellMetrics());
        var bytes = baseImage.StandardBytes
            .Concat(Encoding.ASCII.GetBytes("\x1b[1;1H"))
            .Concat(transparent.StandardBytes)
            .Concat("X"u8.ToArray())
            .ToArray();

        await terminal.FeedAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsText("X"),
            "overlapping transparent Sixel",
            TestContext.Current.CancellationToken);

        var composite = terminal.Observe().CompositePixelGrid();
        Assert.StartsWith("AA\nB", composite);
    }

    [TestMethod]
    public async Task Ris_ClearsGraphicsAndResetsPalette()
    {
        var defineRegister = new SixelFixture(
            "define-register",
            "Defines register 5 as red before reset.",
            "q#5;2;100;0;0#5@"u8.ToArray());
        var selectAfterReset = new SixelFixture(
            "select-after-reset",
            "Selects register 5 after reset without redefining it.",
            "q#5@"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create();
        await using var freshTerminal = SixelTestTerminal.Create();

        await terminal.FeedAsync(
            defineRegister.StandardBytes,
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsSixelData(),
            "graphic before RIS",
            TestContext.Current.CancellationToken);

        await terminal.FeedAsync(
            Encoding.ASCII.GetBytes("\x1b" + "c"),
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.FeedAsync(
            selectAfterReset.StandardBytes.Concat("X"u8.ToArray()).ToArray(),
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsText("X"),
            "RIS clearing Sixel state",
            TestContext.Current.CancellationToken);

        var freshBytes = selectAfterReset.StandardBytes.Concat("X"u8.ToArray()).ToArray();
        await freshTerminal.FeedAsync(
            freshBytes,
            cancellationToken: TestContext.Current.CancellationToken);
        await freshTerminal.WaitForAsync(
            snapshot => snapshot.ContainsText("X"),
            "fresh default palette register",
            TestContext.Current.CancellationToken);

        var afterReset = TestSeq.Single(terminal.Observe().Placements).PixelGrid;
        var freshDefault = TestSeq.Single(freshTerminal.Observe().Placements).PixelGrid;
        Assert.AreEqual(freshDefault, afterReset);
        Assert.DoesNotContain("#FF0000FF", afterReset);
    }

    [TestMethod]
    public async Task Ris_WezTermProfile_RestoresPinnedInitialPalette()
    {
        var defineRegister = new SixelFixture(
            "define-register",
            "Defines WezTerm register 6 as red before reset.",
            "7;1q#6;2;100;0;0#6~"u8.ToArray());
        var selectAfterReset = new SixelFixture(
            "select-after-reset",
            "Selects untouched WezTerm register 6 after reset.",
            "7;1q#6~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(
            policy: SixelCompatibilityPolicy.WezTerm20240203);

        await terminal.FeedAsync(
            defineRegister.StandardBytes,
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsSixelData(),
            "graphic before RIS",
            TestContext.Current.CancellationToken);

        await terminal.FeedAsync(
            Encoding.ASCII.GetBytes("\x1b" + "c"),
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.FeedAsync(
            selectAfterReset.StandardBytes.Concat("X"u8.ToArray()).ToArray(),
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => snapshot.ContainsText("X"),
            "WezTerm palette after RIS",
            TestContext.Current.CancellationToken);

        var afterReset = TestSeq.Single(terminal.Observe().Placements).PixelGrid;
        Assert.Contains("#CCCCCCFF", afterReset);
        Assert.DoesNotContain("#FF0000FF", afterReset);
    }

    [TestMethod]
    public async Task EraseCharacter_DestructivelyDamagesOnlyErasedCells()
    {
        var wide = new SixelFixture(
            "ech-wide-red",
            "Four red columns provide damaged and undamaged regions.",
            "q#1;2;100;0;0#1!30~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(cellMetrics: PixelCellMetrics());

        await terminal.FeedAsync(
            wide.StandardBytes.Concat(Encoding.ASCII.GetBytes("\x1b[1;2H\x1b[2X")).ToArray(),
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            _ => terminal.Terminal.SixelPlacementCount == 1,
            "ECH leaves partially damaged Sixel placement",
            TestContext.Current.CancellationToken);

        Assert.StartsWith("....", terminal.Observe().CompositePixelGrid());
    }

    [TestMethod]
    public async Task SelectiveRectangularErase_PreservesProtectedCoveredCells()
    {
        var wide = new SixelFixture(
            "protected-rect-red",
            "Four red columns for selective rectangular erase.",
            "q#1;2;100;0;0#1!30~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(cellMetrics: PixelCellMetrics());

        var bytes = Encoding.ASCII.GetBytes("\x1b[1\"q")
            .Concat(wide.StandardBytes)
            .Concat(Encoding.ASCII.GetBytes("\x1b[0\"q"))
            .Concat(Encoding.ASCII.GetBytes("\x1b[1;1;1;4${"))
            .ToArray();
        await terminal.FeedAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            _ => terminal.Terminal.SixelPlacementCount == 1,
            "DECSERA preserves protected Sixel placement",
            TestContext.Current.CancellationToken);

        Assert.StartsWith("AAAAAAAA", terminal.Observe().CompositePixelGrid());
    }

    [TestMethod]
    public async Task RectangularErase_DamagesAllCoveredCellsRegardlessOfProtection()
    {
        var wide = new SixelFixture(
            "rect-red",
            "Four red columns for rectangular erase.",
            "q#1;2;100;0;0#1!30~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(cellMetrics: PixelCellMetrics());

        var bytes = Encoding.ASCII.GetBytes("\x1b[1\"q")
            .Concat(wide.StandardBytes)
            .Concat(Encoding.ASCII.GetBytes("\x1b[0\"q"))
            .Concat(Encoding.ASCII.GetBytes("\x1b[1;1;1;4$z"))
            .ToArray();
        await terminal.FeedAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            _ => terminal.Terminal.SixelPlacementCount == 1,
            "DECERA leaves partially damaged Sixel placement",
            TestContext.Current.CancellationToken);

        Assert.StartsWith("....", terminal.Observe().CompositePixelGrid());
    }

    [TestMethod]
    public async Task PresentationImpacts_ReportSixelAddAndTextDamageWithoutRelyingOnCellDiffs()
    {
        var wide = new SixelFixture(
            "impact-red",
            "Two red cells for graphics impact reporting.",
            "q#1;2;100;0;0#1!2~"u8.ToArray());
        await using var terminal = SixelTestTerminal.Create(impactAware: true, cellMetrics: PixelCellMetrics());

        await terminal.FeedAsync(
            wide.StandardBytes.Concat(Encoding.ASCII.GetBytes("\x1b[1;2H ")).ToArray(),
            cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            _ => terminal.AppliedTokens.Any(token => token.HasGraphicsImpacts),
            "graphics impacts",
            TestContext.Current.CancellationToken);

        var impactKinds = terminal.AppliedTokens
            .SelectMany(applied => applied.GraphicsImpacts)
            .Select(impact => impact.Kind)
            .ToArray();
        TestSeq.AreEqual(
            [TerminalGraphicsImpactKind.SixelAdded, TerminalGraphicsImpactKind.SixelDamaged],
            impactKinds);

        using var snapshot = terminal.Terminal.CreateSnapshot();
        var placement = TestSeq.Single(snapshot.SixelPlacements);
        var image = TestSeq.Single(snapshot.SixelImages.Values);
        Assert.AreSame(image, placement.Image);
        Assert.IsTrue(placement.IsCellDamaged(0, 1));
    }

    [TestMethod]
    public async Task AlternateScreenExit_RestoresMainScreenGraphic()
    {
        await using var terminal = SixelTestTerminal.Create();
        var bytes = SingleBand.StandardBytes
            .Concat(Encoding.ASCII.GetBytes("\x1b[?1049hALT\x1b[?1049lMAIN"))
            .ToArray();

        await terminal.FeedAsync(bytes, cancellationToken: TestContext.Current.CancellationToken);
        await terminal.WaitForAsync(
            snapshot => !snapshot.InAlternateScreen && snapshot.ContainsText("MAIN"),
            "return to main screen",
            TestContext.Current.CancellationToken);

        Assert.HasCount(1, terminal.Observe().Placements);
    }
}
