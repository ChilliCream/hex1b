using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hex1b.Reflow;
using Hex1b.Tokens;

namespace Hex1b.Tests;

/// <summary>
/// Compares the frames of views that keep their captured rows with frames made from full copies of the same screen.
/// </summary>
[TestClass]
public class Hwt1FrameCaptureTests
{
    private const string Link = "\x1b]8;;https://example.com/a\x1b\\link\x1b]8;;\x1b\\";

    private static readonly TerminalCapabilities Capabilities = new()
    {
        SupportsSixel = true, SupportsKgp = true, SupportsTrueColor = true,
        CellPixelWidth = 10, CellPixelHeight = 20
    };

    [TestMethod]
    public void Encode_ViewsAtDifferentSpeeds_SendTheBytesOfAFullCopy()
    {
        using var terminal = CreateTerminal();
        View[] views = [new(terminal), new(terminal), new(terminal)];
        string[] steps =
        [
            "",
            "$ ls",
            "\x1b[31mred\x1b[0m \x1b[48;5;20mblue\x1b[0m",
            "\r\n" + Link + " text",
            "\x1b[1;2H",
            "\x1b[4;1H\u4f60\u597d",
            "\x1b[4;2Hx",
            "\x1b[6;1Hone\r\ntwo\r\nthree\r\nfour\r\nfive",
            "\n",
            "\x1b[2;4r\x1b[4;1H\n\x1b[r",
            "\x1b[1;1H\x1bM",
            "\x1b[3;1H\x1b[2L",
            "\x1b[2;1H\x1b[M",
            "\x1b[2;2H\x1b[3@\x1b[P",
            "\x1b[5;2H\x1b[2X\x1b[6;3H\x1b[K",
            "\x1b[3;1H" + new string('w', 45),
            "\x1b[6;1He",
            "\u0301",
            "\x1b[5;1H\x1b#6double " + Link,
            "\x1b[5;1H\x1b#5",
            "\x1b[5;1H\x1b#3\x1b[?69h",
            "\x1b[3;8s\x1b[2;5r\x1b[5;3H\n\x1b[r\x1b[?69l",
            "\x1b[2;3H" + KgpTestHelper.BuildCommand("a=T,f=32,s=1,v=1,i=1,C=1,q=2", [1, 0, 0, 255]),
            "\x1b[4;4H\x1bP7;1q\"1;1;2;6#1;2;0;100;0#1BB\x1b\\",
            "\x1b[8;1H\n\n",
            KgpTestHelper.BuildCommand("a=T,U=1,f=32,s=1,v=1,i=2,p=1,c=1,r=1,q=2", [2, 0, 0, 255]) +
                "\x1b[1;1H\x1b[38;5;2m\U0010EEEE\u0305\u0305\x1b[39m",
            "\x1b[8;1Hbelow",
            KgpTestHelper.BuildCommand("a=d,d=A,q=2"),
            "typed",
            "\x1b[?1049h",
            "\x1b[2;2Halternate " + Link,
            "\x1b[?1049l",
            "\x1b[2J",
            "\x1b[3J",
            "\u001bc",
            "end"
        ];

        for (var step = 0; step < steps.Length; step++)
        {
            Write(terminal, steps[step]);
            for (var view = 0; view < views.Length; view++)
                if (step % (view * 2 + 1) == 0)
                    views[view].AssertNextFrame($"step {step}, view {view}");
        }
        foreach (var view in views)
            view.AssertNextFrame("end");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Encode_ReplacedScreens_SendsTheBytesOfAFullCopy(bool reflow)
    {
        await using var presentation = new Hwt1PresentationAdapter(20, 8);
        if (reflow)
            presentation.WithReflow(GhosttyReflowStrategy.Instance);
        await using var terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithPresentation(presentation).WithDimensions(20, 8).WithScrollback(50).Build();
        var view = new View(terminal);
        Write(terminal, string.Concat(Enumerable.Range(0, 6).Select(line => $"{line} {new string('x', 24)}\r\n")) + Link);
        view.AssertNextFrame("initial");

        terminal.Resize(20, 8);
        view.AssertNextFrame("same size");
        terminal.Resize(12, 8);
        Write(terminal, "narrow");
        view.AssertNextFrame("narrow");
        // Two sizes with the same number of cells.
        terminal.Resize(8, 12);
        view.AssertNextFrame("tall");
        terminal.Resize(20, 8);
        view.AssertNextFrame("wide");

        Write(terminal, "\x1b[?1049h\x1b[Hother");
        view.AssertNextFrame("alternate");
        terminal.Resize(14, 6);
        view.AssertNextFrame("alternate resized");
        Write(terminal, "\x1b[?1049l");
        view.AssertNextFrame("main");
        Write(terminal, "!");
        view.AssertNextFrame("typing");
    }

    [TestMethod]
    public void Encode_HistoryAndBack_SendsTheBytesOfAFullCopy()
    {
        using var terminal = CreateTerminal();
        var view = new View(terminal);
        Write(terminal, string.Concat(Enumerable.Range(0, 20).Select(line => $"line {line}\r\n")));
        view.AssertNextFrame("live");

        Send(terminal, view.State, new { type = "viewport", requestId = 1, delta = -4 });
        view.AssertNextFrame("history");
        Write(terminal, "\x1b[1;1Hchanged");
        view.AssertNextFrame("history during output");
        Send(terminal, view.State, new { type = "viewport", requestId = 2, live = true });
        view.AssertNextFrame("live again");
        Write(terminal, "\x1b[8;1Hx");
        Assert.AreEqual(1, view.AssertNextFrame("typing"));

        Send(terminal, view.State, new { type = "find", requestId = 3, text = "line 10", direction = "next" });
        view.AssertNextFrame("find");
        Assert.IsTrue(terminal.ResetBrowserView(view.State));
        view.AssertNextFrame("after find");
    }

    [TestMethod]
    public void Encode_CaptureWithoutAFrame_KeepsItsChangesForTheNextFrame()
    {
        using var terminal = CreateTerminal();
        var view = new View(terminal);
        view.AssertNextFrame("initial");
        Write(terminal, "\x1b[2;1Hdropped");
        Assert.IsTrue(terminal.TryCaptureBrowserSnapshot(view.State, out var dropped, out _, out _, out _));
        dropped.Dispose();
        Write(terminal, "\x1b[4;1Hlast");

        Assert.AreEqual("dropped".Length + "last".Length, view.AssertNextFrame("both changes"));
        Assert.AreEqual(0, view.AssertNextFrame("no change"));
    }

    [TestMethod]
    public void TryCaptureBrowserSnapshot_WriteToOneRow_MarksOnlyThatRow()
    {
        using var terminal = CreateTerminal();
        var view = new View(terminal);
        view.AssertNextFrame("initial");

        Write(terminal, "\x1b[3;1Hx");
        Assert.IsTrue(terminal.TryCaptureBrowserSnapshot(view.State, out var snapshot, out _, out _, out _));
        snapshot.Dispose();

        TestSeq.AreEqual([false, false, true, false, false, false, false, false], view.State.Screen.ChangedRows);
    }

    [TestMethod]
    public void Encode_RowWithoutAMark_LeavesItOut()
    {
        using var terminal = CreateTerminal();
        var view = new View(terminal);
        view.AssertNextFrame("initial");

        Write(terminal, "\x1b[2;1Hab\x1b[4;1Hcde");
        Assert.IsTrue(terminal.TryCaptureBrowserSnapshot(view.State, out var snapshot, out _, out _, out _));
        using var captured = snapshot;
        // Only a test removes a mark of a changed row. This shows that the projection does not read such a row.
        view.State.Screen.ChangedRows[1] = false;

        Assert.AreEqual("cde".Length, view.CountCells(captured));
    }

    [TestMethod]
    public void Encode_FullFrames_ContainUnchangedRows()
    {
        using var terminal = CreateTerminal();
        var view = new View(terminal);
        Write(terminal, "\x1b[32mgreen\x1b[0m " + Link);
        view.AssertNextFrame("initial");

        Assert.AreEqual(20 * 8, view.AssertNextFrame("resync", forceFull: true));
        Assert.AreEqual(20 * 8, view.AssertNextFrame("indexed colors", indexedColors: true));
        Write(terminal, "x");
        Assert.AreEqual(1, view.AssertNextFrame("typing", indexedColors: true));
    }

    [TestMethod]
    public void TryCaptureBrowserSnapshot_Hyperlinks_LeavesTheirReferenceCounts()
    {
        using var terminal = CreateTerminal();
        var view = new View(terminal);
        Write(terminal, Link);
        var references = terminal.GetTrackedHyperlinkAt(0, 0)!.RefCount;
        view.AssertNextFrame("link");
        view.AssertNextFrame("link again");
        Assert.AreEqual(references, terminal.GetTrackedHyperlinkAt(0, 0)!.RefCount);

        Write(terminal, "\x1b[1;1HXXXX");
        Assert.AreEqual(0, terminal.TrackedHyperlinkCount, "A view does not keep a link that left the screen.");
        view.AssertNextFrame("overwritten");
        Assert.AreEqual(0, terminal.TrackedHyperlinkCount);
    }

    private static Hex1bTerminal CreateTerminal()
        => Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithHeadless(Capabilities).WithDimensions(20, 8).WithScrollback(12).Build();

    private static void Write(Hex1bTerminal terminal, string output)
        => terminal.ApplyTokens(AnsiTokenizer.Tokenize(output));

    private static void Send(Hex1bTerminal terminal, Hwt1ViewState view, object message)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(message));
        terminal.HandleBrowserHistoryMessage(view, document.RootElement);
    }

    // The statistics contain the time that the frame took.
    private static (string Metadata, byte[] Cells) Split(byte[] frame)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4));
        var metadata = JsonNode.Parse(frame.AsSpan(8, length))!.AsObject();
        Assert.IsTrue(metadata.Remove("stats"));
        return (metadata.ToJsonString(), frame[(8 + length)..]);
    }

    private sealed class View(Hex1bTerminal terminal)
    {
        private readonly Hwt1RenderProjection _projection = new();
        private readonly Hwt1RenderProjection _reference = new();

        public Hwt1ViewState State { get; } = new();

        /// <returns>The number of cells in the frame of the view for a capture.</returns>
        public int CountCells(Hex1bTerminalSnapshot snapshot)
            => BinaryPrimitives.ReadInt32LittleEndian(Split(_projection.Encode(snapshot, Capabilities, 0, 0, 0)).Cells);

        /// <returns>The number of cells in the frame.</returns>
        public int AssertNextFrame(string step, bool forceFull = false, bool indexedColors = false)
        {
            Assert.IsTrue(terminal.TryCaptureBrowserSnapshot(State, out var snapshot, out var history, out _, out _), step);
            using var captured = snapshot;
            using var copied = new Hex1bTerminalSnapshot(terminal,
                terminal.CaptureSnapshotState(0, ScrollbackWidth.CurrentTerminal,
                    history.Following ? (int?)null : history.Top),
                ScrollbackWidth.CurrentTerminal, TerminalCell.Empty);
            var expected = Split(_reference.Encode(copied, Capabilities, 0, 0, 0, forceFull,
                history: history, indexedColors: indexedColors));
            var actual = Split(_projection.Encode(captured, Capabilities, 0, 0, 0, forceFull,
                history: history, indexedColors: indexedColors));
            Assert.AreEqual(expected.Metadata, actual.Metadata, step);
            TestSeq.AreEqual(expected.Cells, actual.Cells, step);
            return BinaryPrimitives.ReadInt32LittleEndian(actual.Cells);
        }
    }
}
