using System.Text;
using System.Threading.Channels;
using Hex1b.Events;
using Hex1b.Input;
using Hex1b.Tokens;
using Hex1b.Widgets;

namespace Hex1b.Tests;

[TestClass]
public class PasteIdentityTests
{
    [TestMethod]
    public async Task PasteContext_Id_IsPositiveAndStrictlyUniqueAcrossPastes()
    {
        const int count = 10;
        var contexts = new List<PasteContext>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                contexts.Add(new PasteContext());
            }

            var ids = contexts.Select(c => c.Id).ToList();
            Assert.IsTrue(ids.All(id => id > 0), "All PasteContext.Id values must be positive.");
            Assert.AreEqual(count, ids.Distinct().Count(), "All PasteContext.Id values must be unique.");

            for (var i = 1; i < ids.Count; i++)
            {
                Assert.IsTrue(ids[i] > ids[i - 1], $"Expected strictly increasing IDs, got {ids[i - 1]} then {ids[i]}.");
            }
        }
        finally
        {
            foreach (var context in contexts)
            {
                await context.DisposeAsync();
            }
        }
    }

    [TestMethod]
    public async Task WorkloadFilter_OnPasteStartAsync_ReceivesSameReferenceAndIdStrictlyBeforeHandler()
    {
        var timeline = new List<string>();
        var timelineLock = new object();
        var filterRecords = new List<(PasteContext Context, long Id)>();
        var handlerRecords = new List<(PasteContext Context, long Id, string Text)>();
        var handlerCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var filter = new PasteRecordingWorkloadFilter(async (paste, _, ct) =>
        {
            lock (timelineLock)
            {
                timeline.Add("filter-start");
                filterRecords.Add((paste, paste.Id));
            }

            // Delay briefly so any premature dispatch before awaiting OnPasteStartAsync would race ahead.
            await Task.Delay(30, ct);

            lock (timelineLock)
            {
                timeline.Add("filter-end");
            }
        });

        await using var presentation = new QueuedInputPresentationAdapter();
        using var workload = new Hex1bAppWorkloadAdapter();
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithPresentation(presentation)
            .WithWorkload(workload)
            .AddWorkloadFilter(filter)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.Pastable(ctx.Button("Paste target"))
                    .OnPaste(async e =>
                    {
                        lock (timelineLock)
                        {
                            timeline.Add("handler-start");
                        }

                        var text = await e.Paste.ReadToEndAsync();
                        lock (timelineLock)
                        {
                            handlerRecords.Add((e.Paste, e.Paste.Id, text));
                        }
                        handlerCompleted.TrySetResult();
                    })),
            new Hex1bAppOptions { WorkloadAdapter = workload });

        var ct = TestContext.Current.CancellationToken;
        var runTask = app.RunAsync(ct);

        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.InAlternateScreen && s.ContainsText("Paste target"), TimeSpan.FromSeconds(5))
            .Build()
            .ApplyAsync(terminal, ct);

        presentation.EnqueueInput("\x1b[200~hello paste\x1b[201~");
        await handlerCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        app.RequestStop();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var filterRecord = TestSeq.Single(filterRecords);
        var handlerRecord = TestSeq.Single(handlerRecords);

        Assert.IsTrue(filterRecord.Id > 0);
        Assert.AreSame(filterRecord.Context, handlerRecord.Context);
        Assert.AreEqual(filterRecord.Id, handlerRecord.Id);
        Assert.AreEqual("hello paste", handlerRecord.Text);

        CollectionAssert.AreEqual(
            new[] { "filter-start", "filter-end", "handler-start" },
            timeline);
    }

    [TestMethod]
    public async Task BackToBackPastes_DeliverDistinctIdsMatchingOneToOneBetweenFilterAndHandler()
    {
        var filterRecords = new List<(PasteContext Context, long Id)>();
        var handlerRecords = new List<(PasteContext Context, long Id, string Text)>();
        var sync = new object();
        var twoHandlersCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var filter = new PasteRecordingWorkloadFilter((paste, _, _) =>
        {
            lock (sync)
            {
                filterRecords.Add((paste, paste.Id));
            }
            return ValueTask.CompletedTask;
        });

        await using var presentation = new QueuedInputPresentationAdapter();
        using var workload = new Hex1bAppWorkloadAdapter();
        await using var terminal = Hex1bTerminal.CreateBuilder()
            .WithPresentation(presentation)
            .WithWorkload(workload)
            .AddWorkloadFilter(filter)
            .Build();

        using var app = new Hex1bApp(
            ctx => Task.FromResult<Hex1bWidget>(
                ctx.Pastable(ctx.Button("Paste target"))
                    .OnPaste(async e =>
                    {
                        var text = await e.Paste.ReadToEndAsync();
                        int count;
                        lock (sync)
                        {
                            handlerRecords.Add((e.Paste, e.Paste.Id, text));
                            count = handlerRecords.Count;
                        }
                        if (count >= 2)
                        {
                            twoHandlersCompleted.TrySetResult();
                        }
                    })),
            new Hex1bAppOptions { WorkloadAdapter = workload });

        var ct = TestContext.Current.CancellationToken;
        var runTask = app.RunAsync(ct);

        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.InAlternateScreen && s.ContainsText("Paste target"), TimeSpan.FromSeconds(5))
            .Build()
            .ApplyAsync(terminal, ct);

        presentation.EnqueueInput("\x1b[200~first\x1b[201~\x1b[200~second\x1b[201~");
        await twoHandlersCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        app.RequestStop();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.AreEqual(2, filterRecords.Count);
        Assert.AreEqual(2, handlerRecords.Count);

        Assert.AreNotEqual(filterRecords[0].Id, filterRecords[1].Id);
        Assert.IsTrue(filterRecords[1].Id > filterRecords[0].Id);

        for (var i = 0; i < 2; i++)
        {
            Assert.AreSame(filterRecords[i].Context, handlerRecords[i].Context);
            Assert.AreEqual(filterRecords[i].Id, handlerRecords[i].Id);
        }

        Assert.AreEqual("first", handlerRecords[0].Text);
        Assert.AreEqual("second", handlerRecords[1].Text);
    }

    private sealed class PasteRecordingWorkloadFilter(
        Func<PasteContext, TimeSpan, CancellationToken, ValueTask> onPasteStart) : IHex1bTerminalWorkloadFilter
    {
        public ValueTask OnSessionStartAsync(int width, int height, DateTimeOffset timestamp, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask OnOutputAsync(IReadOnlyList<AnsiToken> tokens, TimeSpan elapsed, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask OnFrameCompleteAsync(TimeSpan elapsed, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask OnInputAsync(IReadOnlyList<AnsiToken> tokens, TimeSpan elapsed, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask OnPasteStartAsync(PasteContext paste, TimeSpan elapsed, CancellationToken ct = default)
            => onPasteStart(paste, elapsed, ct);

        public ValueTask OnResizeAsync(int width, int height, TimeSpan elapsed, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask OnSessionEndAsync(TimeSpan elapsed, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    private sealed class QueuedInputPresentationAdapter : IHex1bTerminalPresentationAdapter
    {
        private readonly Channel<ReadOnlyMemory<byte>> _input = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();

        public int Width => 80;
        public int Height => 24;
        public TerminalCapabilities Capabilities => new()
        {
            SupportsMouse = true,
            Supports256Colors = true,
            SupportsTrueColor = true
        };

        public event Action<int, int>? Resized
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public void EnqueueInput(string text)
            => _input.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public ValueTask WriteOutputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public async ValueTask<ReadOnlyMemory<byte>> ReadInputAsync(CancellationToken ct = default)
        {
            while (await _input.Reader.WaitToReadAsync(ct))
            {
                if (_input.Reader.TryRead(out var data))
                    return data;
            }

            return ReadOnlyMemory<byte>.Empty;
        }

        public ValueTask FlushAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask EnterRawModeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ExitRawModeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public (int Row, int Column) GetCursorPosition() => (0, 0);

        public ValueTask DisposeAsync()
        {
            _input.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
