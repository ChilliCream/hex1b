
namespace Hex1b.Tests;

/// <summary>
/// Tests for the terminal filter system.
/// </summary>
[TestClass]
public class TerminalFilterTests
{
    [TestMethod]
    public async Task WorkloadFilter_ReceivesSessionStart()
    {
        // Arrange
        var filter = new TestWorkloadFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = workload
        };
        options.WorkloadFilters.Add(filter);

        // Act
        using var terminal = new Hex1bTerminal(options);

        // Assert
        Assert.IsTrue(filter.SessionStarted);
        Assert.AreEqual(80, filter.Width);
        Assert.AreEqual(24, filter.Height);
    }

    [TestMethod]
    public async Task WorkloadFilter_ReceivesOutput()
    {
        // Arrange
        var filter = new TestWorkloadFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = workload
        };
        options.WorkloadFilters.Add(filter);
        using var terminal = new Hex1bTerminal(options);

        // Act
        workload.Write("Hello, World!");
        await new Hex1bTerminalInputSequenceBuilder()
            .Wait(TimeSpan.FromMilliseconds(100))
            .Build()
            .ApplyAsync(terminal);

        // Assert
        TestSeq.Single(filter.OutputChunks);
        Assert.Contains("Hello, World!", filter.OutputChunks[0]);
    }

    [TestMethod, Ignore("Frame complete notification currently only fires on channel close, not on drain. See issue with PumpWorkloadOutputAsync design.")]
    public async Task WorkloadFilter_ReceivesFrameComplete()
    {
        // Arrange
        var filter = new TestWorkloadFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = workload
        };
        options.WorkloadFilters.Add(filter);
        using var terminal = new Hex1bTerminal(options);

        // Act
        workload.Write("Frame 1");
        
        // Wait for the text to appear, then wait for the next pump cycle to complete
        // which will trigger OnFrameCompleteAsync when the channel is drained
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Frame 1"), TimeSpan.FromSeconds(5))
            .Build()
            .ApplyAsync(terminal);
        
        // Write another chunk to ensure pump cycles again and triggers frame complete
        workload.Write("Frame 2");
        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Frame 2"), TimeSpan.FromSeconds(5))
            .Build()
            .ApplyAsync(terminal);

        // Assert - FrameComplete should have been called when channel drained after Frame 1
        Assert.IsTrue(filter.FrameCompleteCount > 0, $"Expected FrameCompleteCount > 0, but got {filter.FrameCompleteCount}. OutputChunks: {filter.OutputChunks.Count}");
    }

    [TestMethod]
    public async Task WorkloadFilter_ReceivesSessionEnd()
    {
        // Arrange
        var filter = new TestWorkloadFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = workload
        };
        options.WorkloadFilters.Add(filter);
        var terminal = new Hex1bTerminal(options);

        // Act
        terminal.Dispose();

        // Assert
        Assert.IsTrue(filter.SessionEnded);
    }

    [TestMethod]
    public async Task PresentationFilter_ReceivesSessionStart()
    {
        // Arrange
        var filter = new TestPresentationFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = workload
        };
        options.PresentationFilters.Add(filter);

        // Act
        using var terminal = new Hex1bTerminal(options);

        // Assert
        Assert.IsTrue(filter.SessionStarted);
    }

    [TestMethod]
    public async Task TerminalOptions_ValidatesWorkloadAdapter()
    {
        // Arrange
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = null // Missing required adapter
        };

        // Act & Assert
        Assert.ThrowsExactly<ArgumentNullException>(() => new Hex1bTerminal(options));
    }

    [TestMethod]
    public async Task TerminalOptions_Constructor_SetsDefaults()
    {
        // Act
        var options = new Hex1bTerminalOptions();

        // Assert
        Assert.AreEqual(80, options.Width);
        Assert.AreEqual(24, options.Height);
        Assert.IsNull(options.WorkloadAdapter);
        Assert.IsNull(options.PresentationAdapter);
        Assert.IsEmpty(options.WorkloadFilters);
        Assert.IsEmpty(options.PresentationFilters);
    }

    [TestMethod]
    public async Task MultipleFilters_AllReceiveEvents()
    {
        // Arrange
        var filter1 = new TestWorkloadFilter();
        var filter2 = new TestWorkloadFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = workload
        };
        options.WorkloadFilters.Add(filter1);
        options.WorkloadFilters.Add(filter2);
        using var terminal = new Hex1bTerminal(options);

        // Act
        workload.Write("Test");
        await new Hex1bTerminalInputSequenceBuilder()
            .Wait(TimeSpan.FromMilliseconds(100))
            .Build()
            .ApplyAsync(terminal);

        // Assert
        Assert.IsTrue(filter1.SessionStarted);
        Assert.IsTrue(filter2.SessionStarted);
        TestSeq.Single(filter1.OutputChunks);
        TestSeq.Single(filter2.OutputChunks);
    }

    [TestMethod]
    public async Task TokenBasedFilters_UsesApplyTokensPath()
    {
        // Arrange
        var filter = new TestWorkloadFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        var options = new Hex1bTerminalOptions
        {
            Width = 80,
            Height = 24,
            WorkloadAdapter = workload
        };
        options.WorkloadFilters.Add(filter);
        using var terminal = new Hex1bTerminal(options);

        // Act
        workload.Write("Hello\x1b[31mRed\x1b[0mWorld");
        await new Hex1bTerminalInputSequenceBuilder()
            .Wait(TimeSpan.FromMilliseconds(100))
            .Build()
            .ApplyAsync(terminal);

        // Assert
        TestSeq.Single(filter.OutputChunks);
        Assert.Contains("Hello", filter.OutputChunks[0]);
        Assert.Contains("Red", filter.OutputChunks[0]);
        Assert.Contains("World", filter.OutputChunks[0]);
        
        // Verify terminal buffer was updated correctly
        var snapshot = await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText("Hello") && s.ContainsText("Red") && s.ContainsText("World"), TimeSpan.FromSeconds(5), "HelloRedWorld visible")
            .Capture("final")
            .Build()
            .ApplyWithCaptureAsync(terminal, TestContext.Current.CancellationToken);
        Assert.AreEqual("HelloRedWorld", snapshot.GetLine(0).TrimEnd());
    }

    [TestMethod]
    public async Task WorkloadFilter_KeepsTokenLists_LaterOutputLeavesThemUnchanged()
    {
        var filter = new TestWorkloadFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload).WithHeadless().WithDimensions(80, 24)
            .AddWorkloadFilter(filter).Build();

        await WriteChunksAsync(workload, terminal, "end", "one", "\x1b[31mtwo", "end");

        Assert.AreEqual("one", Hex1b.Tokens.AnsiTokenSerializer.Serialize(filter.OutputTokens[0]));
        Assert.AreEqual("\x1b[31mtwo", Hex1b.Tokens.AnsiTokenSerializer.Serialize(filter.OutputTokens[1]));
    }

    [TestMethod]
    public async Task PresentationFilter_KeepsAppliedTokens_LaterOutputLeavesThemUnchanged()
    {
        var filter = new TestPresentationFilter();
        var workload = new Hex1bAppWorkloadAdapter();
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload).WithHeadless().WithDimensions(80, 24)
            .AddPresentationFilter(filter).Build();

        // Presentation filters run after a chunk is visible, so only the chunks before the last are certain.
        await WriteChunksAsync(workload, terminal, "end", "one", "\x1b[31mtwo", "end");

        Assert.AreEqual("one", Hex1b.Tokens.AnsiTokenSerializer.Serialize(
            filter.OutputTokens[0].Select(applied => applied.Token)));
        Assert.AreEqual("\x1b[31mtwo", Hex1b.Tokens.AnsiTokenSerializer.Serialize(
            filter.OutputTokens[1].Select(applied => applied.Token)));
    }

    [TestMethod]
    public async Task RawOutput_WithoutFilters_AppliesEveryChunkOnce()
    {
        var workload = new Hex1bAppWorkloadAdapter();
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithWorkload(workload).WithHeadless().WithDimensions(80, 24).Build();

        await WriteChunksAsync(workload, terminal, "one two end", "one", " t", "wo\x1b[3", "1m end");
        using (var snapshot = terminal.CreateSnapshot())
            Assert.AreEqual("one two end", snapshot.GetLine(0).TrimEnd());

        // More tokens in one chunk than the terminal keeps room for.
        var lines = string.Concat(Enumerable.Repeat("a\r\n", 4000));
        await WriteChunksAsync(workload, terminal, "tail end", "\r\n" + lines, "tail", " end");
        using (var snapshot = terminal.CreateSnapshot())
        {
            Assert.AreEqual("a", snapshot.GetLine(22).TrimEnd());
            Assert.AreEqual("tail end", snapshot.GetLine(23).TrimEnd());
        }
    }

    // Test helpers

    // Writes the chunks as separate reads and waits until the text of the last one is visible.
    private static async Task WriteChunksAsync(
        Hex1bAppWorkloadAdapter workload, Hex1bTerminal terminal, string visibleText, params string[] chunks)
    {
        foreach (var chunk in chunks)
            workload.Write(chunk);

        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.ContainsText(visibleText), TimeSpan.FromSeconds(5), "last chunk visible")
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);
    }

    private class TestWorkloadFilter : IHex1bTerminalWorkloadFilter
    {
        public bool SessionStarted { get; private set; }
        public bool SessionEnded { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public List<string> OutputChunks { get; } = new();
        public List<IReadOnlyList<Hex1b.Tokens.AnsiToken>> OutputTokens { get; } = new();
        public List<string> InputChunks { get; } = new();
        public int FrameCompleteCount { get; private set; }
        public List<(int Width, int Height)> Resizes { get; } = new();

        public ValueTask OnSessionStartAsync(int width, int height, DateTimeOffset timestamp, CancellationToken ct = default)
        {
            SessionStarted = true;
            Width = width;
            Height = height;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnOutputAsync(IReadOnlyList<Hex1b.Tokens.AnsiToken> tokens, TimeSpan elapsed, CancellationToken ct = default)
        {
            OutputTokens.Add(tokens);
            OutputChunks.Add(Hex1b.Tokens.AnsiTokenSerializer.Serialize(tokens));
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFrameCompleteAsync(TimeSpan elapsed, CancellationToken ct = default)
        {
            FrameCompleteCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnInputAsync(IReadOnlyList<Hex1b.Tokens.AnsiToken> tokens, TimeSpan elapsed, CancellationToken ct = default)
        {
            InputChunks.Add(Hex1b.Tokens.AnsiTokenSerializer.Serialize(tokens));
            return ValueTask.CompletedTask;
        }

        public ValueTask OnResizeAsync(int width, int height, TimeSpan elapsed, CancellationToken ct = default)
        {
            Resizes.Add((width, height));
            return ValueTask.CompletedTask;
        }

        public ValueTask OnSessionEndAsync(TimeSpan elapsed, CancellationToken ct = default)
        {
            SessionEnded = true;
            return ValueTask.CompletedTask;
        }
    }

    private class TestPresentationFilter : IHex1bTerminalPresentationFilter
    {
        public bool SessionStarted { get; private set; }
        public bool SessionEnded { get; private set; }
        public List<string> OutputChunks { get; } = new();
        public List<IReadOnlyList<Hex1b.Tokens.AppliedToken>> OutputTokens { get; } = new();
        public List<string> InputChunks { get; } = new();

        public ValueTask OnSessionStartAsync(int width, int height, DateTimeOffset timestamp, CancellationToken ct = default)
        {
            SessionStarted = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<Hex1b.Tokens.AnsiToken>> OnOutputAsync(IReadOnlyList<Hex1b.Tokens.AppliedToken> appliedTokens, TimeSpan elapsed, CancellationToken ct = default)
        {
            OutputTokens.Add(appliedTokens);
            var tokens = appliedTokens.Select(at => at.Token).ToList();
            OutputChunks.Add(Hex1b.Tokens.AnsiTokenSerializer.Serialize(tokens));
            return ValueTask.FromResult<IReadOnlyList<Hex1b.Tokens.AnsiToken>>(tokens);
        }

        public ValueTask OnInputAsync(IReadOnlyList<Hex1b.Tokens.AnsiToken> tokens, TimeSpan elapsed, CancellationToken ct = default)
        {
            InputChunks.Add(Hex1b.Tokens.AnsiTokenSerializer.Serialize(tokens));
            return ValueTask.CompletedTask;
        }

        public ValueTask OnResizeAsync(int width, int height, TimeSpan elapsed, CancellationToken ct = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnSessionEndAsync(TimeSpan elapsed, CancellationToken ct = default)
        {
            SessionEnded = true;
            return ValueTask.CompletedTask;
        }
    }
}
