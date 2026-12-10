using Hex1b.Input;
using Hex1b.Nodes;
using Hex1b.Widgets;

namespace Hex1b.Tests;

[TestClass]
public class HardwareCursorTests
{
    [TestMethod]
    public async Task SurfaceSetHardwareCursor_TranslatesToScreenCoordinatesAndShape()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(30, 8)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.VStack(v => [
                    v.Text("header"),
                    v.HStack(h => [
                        h.Text("AB"),
                        h.Surface(s =>
                        {
                            s.SetHardwareCursor(3, 0, CursorShape.SteadyBar);
                            return [
                                s.Layer(surface => surface.WriteText(0, 0, "surface"))
                            ];
                        }).Size(10, 3),
                    ]),
                ])),
            new Hex1bAppOptions { WorkloadAdapter = workload, EnableInputCoalescing = false });

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        try
        {
            using var snapshot = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("surface") && s.CursorVisible, TimeSpan.FromSeconds(5), "surface cursor rendered")
                .Capture("surface-cursor")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsTrue(snapshot.CursorVisible);
            Assert.AreEqual(5, snapshot.CursorX); // HStack "AB" (2 cols) + col 3
            Assert.AreEqual(1, snapshot.CursorY); // VStack "header" (1 row) + row 0
            Assert.AreEqual((int)CursorShape.SteadyBar, snapshot.CursorShape);
        }
        finally
        {
            app.RequestStop();
            await runTask;
        }
    }

    [TestMethod]
    public async Task SurfaceStopsCallingSetHardwareCursor_HidesCursorOnNextFrame()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(30, 8)
            .Build();

        var requestCursor = true;
        var label = "frame1";

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.VStack(v => [
                    v.Text(label),
                    v.Surface(s =>
                    {
                        if (requestCursor)
                        {
                            s.SetHardwareCursor(4, 0, CursorShape.SteadyBar);
                        }
                        return [
                            s.Layer(surface => surface.WriteText(0, 0, "canvas"))
                        ];
                    }).Size(10, 3),
                ])),
            new Hex1bAppOptions { WorkloadAdapter = workload, EnableInputCoalescing = false });

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        try
        {
            using var snapshot1 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("frame1") && s.CursorVisible, TimeSpan.FromSeconds(5), "initial cursor visible")
                .Capture("cursor-visible")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsTrue(snapshot1.CursorVisible);
            Assert.AreEqual(4, snapshot1.CursorX);
            Assert.AreEqual(1, snapshot1.CursorY);

            requestCursor = false;
            label = "frame2";
            app.Invalidate();

            using var snapshot2 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("frame2") && !s.CursorVisible, TimeSpan.FromSeconds(5), "cursor hidden when omitted")
                .Capture("cursor-hidden")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsFalse(snapshot2.CursorVisible);
        }
        finally
        {
            app.RequestStop();
            await runTask;
        }
    }

    [TestMethod]
    public async Task SurfaceSetHardwareCursor_VisibleFalse_HidesCursor()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(30, 8)
            .Build();

        var cursorVisible = true;
        var label = "shown";

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.VStack(v => [
                    v.Text(label),
                    v.Surface(s =>
                    {
                        s.SetHardwareCursor(2, 1, CursorShape.SteadyBlock, visible: cursorVisible);
                        return [
                            s.Layer(surface => surface.WriteText(0, 0, "canvas"))
                        ];
                    }).Size(10, 3),
                ])),
            new Hex1bAppOptions { WorkloadAdapter = workload, EnableInputCoalescing = false });

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        try
        {
            using var snapshot1 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("shown") && s.CursorVisible, TimeSpan.FromSeconds(5), "cursor shown")
                .Capture("shown")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsTrue(snapshot1.CursorVisible);
            Assert.AreEqual(2, snapshot1.CursorX);
            Assert.AreEqual(2, snapshot1.CursorY);

            cursorVisible = false;
            label = "hidden";
            app.Invalidate();

            using var snapshot2 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("hidden") && !s.CursorVisible, TimeSpan.FromSeconds(5), "cursor hidden by visible=false")
                .Capture("hidden")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsFalse(snapshot2.CursorVisible);
        }
        finally
        {
            app.RequestStop();
            await runTask;
        }
    }

    [TestMethod]
    public async Task SurfaceSetHardwareCursor_OutOfBounds_HidesCursor()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(30, 8)
            .Build();

        var cursorX = 2;
        var cursorY = 1;
        var label = "in-bounds";

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.VStack(v => [
                    v.Text(label),
                    v.HStack(h => [
                        h.Surface(s =>
                        {
                            s.SetHardwareCursor(cursorX, cursorY, CursorShape.SteadyBar);
                            return [
                                s.Layer(surface => surface.WriteText(0, 0, "canvas"))
                            ];
                        }).Size(10, 3),
                    ]),
                ])),
            new Hex1bAppOptions { WorkloadAdapter = workload, EnableInputCoalescing = false });

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        try
        {
            using var snapshot1 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("in-bounds") && s.CursorVisible, TimeSpan.FromSeconds(5), "in-bounds cursor visible")
                .Capture("in-bounds")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsTrue(snapshot1.CursorVisible);

            cursorX = 10; // Out of bounds for width 10 (0..9)
            cursorY = 0;
            label = "oob-right";
            app.Invalidate();

            using var snapshot2 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("oob-right") && !s.CursorVisible, TimeSpan.FromSeconds(5), "out-of-bounds cursor hidden")
                .Capture("oob-right")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsFalse(snapshot2.CursorVisible);

            cursorX = -1;
            cursorY = 0;
            label = "oob-left";
            app.Invalidate();

            using var snapshot3 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("oob-left") && !s.CursorVisible, TimeSpan.FromSeconds(5), "negative cursor hidden")
                .Capture("oob-left")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsFalse(snapshot3.CursorVisible);
        }
        finally
        {
            app.RequestStop();
            await runTask;
        }
    }

    [TestMethod]
    public async Task AppSetAndClearHardwareCursor_PositionsShapesShowsAndHidesCursor()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(30, 8)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(ctx.Text("hello")),
            new Hex1bAppOptions { WorkloadAdapter = workload, EnableInputCoalescing = false });

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        try
        {
            await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("hello"), TimeSpan.FromSeconds(5), "initial render")
                .Build()
                .ApplyAsync(terminal, TestContext.Current.CancellationToken);

            app.SetHardwareCursor(4, 2, visible: true, shape: CursorShape.BlinkingUnderline);
            app.Invalidate();

            using var snapshot1 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(
                    s => s.CursorVisible && s.CursorX == 4 && s.CursorY == 2 && s.CursorShape == (int)CursorShape.BlinkingUnderline,
                    TimeSpan.FromSeconds(5),
                    "app hardware cursor applied")
                .Capture("app-cursor-shown")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsTrue(snapshot1.CursorVisible);
            Assert.AreEqual(4, snapshot1.CursorX);
            Assert.AreEqual(2, snapshot1.CursorY);
            Assert.AreEqual((int)CursorShape.BlinkingUnderline, snapshot1.CursorShape);

            app.ClearHardwareCursor();
            app.Invalidate();

            using var snapshot2 = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => !s.CursorVisible, TimeSpan.FromSeconds(5), "app hardware cursor cleared")
                .Capture("app-cursor-cleared")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            Assert.IsFalse(snapshot2.CursorVisible);
        }
        finally
        {
            app.RequestStop();
            await runTask;
        }
    }

    [TestMethod]
    public async Task FocusedTextBoxNode_TakesPrecedenceOverCustomHardwareCursor()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload)
            .WithHeadless()
            .WithDimensions(30, 8)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.VStack(v => [
                    v.TextBox("hi"),
                    v.Surface(s =>
                    {
                        s.SetHardwareCursor(5, 1, CursorShape.BlinkingBlock);
                        return [
                            s.Layer(surface => surface.WriteText(0, 0, "surface"))
                        ];
                    }).Size(10, 3),
                ])),
            new Hex1bAppOptions { WorkloadAdapter = workload, EnableInputCoalescing = false });

        app.SetHardwareCursor(12, 4, visible: true, shape: CursorShape.SteadyUnderline);

        var runTask = app.RunAsync(TestContext.Current.CancellationToken);
        try
        {
            using var snapshot = await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.ContainsText("surface") && s.CursorVisible, TimeSpan.FromSeconds(5), "textbox and surface rendered")
                .Capture("textbox-precedence")
                .Build()
                .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);

            var focusedTextBox = app.FocusedNode as TextBoxNode;
            Assert.IsNotNull(focusedTextBox);
            Assert.IsTrue(snapshot.CursorVisible);
            Assert.AreEqual(focusedTextBox.ScreenCursorX, snapshot.CursorX);
            Assert.AreEqual(focusedTextBox.ScreenCursorY, snapshot.CursorY);
            Assert.AreEqual(0, snapshot.CursorY);
            Assert.AreEqual((int)CursorShape.SteadyBar, snapshot.CursorShape);
        }
        finally
        {
            app.RequestStop();
            await runTask;
        }
    }
}
