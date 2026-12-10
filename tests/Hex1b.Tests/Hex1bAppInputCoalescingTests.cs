using System.Threading.Channels;
using Hex1b.Input;
using Hex1b.Widgets;

namespace Hex1b.Tests;

[TestClass]
public class Hex1bAppInputCoalescingTests
{
    [TestMethod]
    [DataRow(5, 100, -1, 5)]
    [DataRow(5, 100, -100, 5)]
    [DataRow(5, 100, int.MinValue, 5)]
    [DataRow(0, 100, -1, 0)]
    [DataRow(5, 100, int.MaxValue, 100)]
    [DataRow(5, int.MaxValue, int.MaxValue, int.MaxValue)]
    [DataRow(-5, 100, 0, 0)]
    [DataRow(-5, 100, 1, 5)]
    [DataRow(5, -1, 0, 0)]
    [DataRow(5, -100, 10, 0)]
    [DataRow(-10, -5, -1, 0)]
    [DataRow(int.MinValue, 100, 0, 0)]
    [DataRow(int.MinValue, 100, 10, 0)]
    [DataRow(5, 100, 3, 35)]
    [DataRow(5, 100, 10, 100)]
    public void ComputeInputCoalescingDelayMs_ClampsNegativeAndOverflowingInputs(
        int initialDelayMs,
        int maxDelayMs,
        int outputBacklog,
        int expectedDelayMs)
    {
        var actual = Hex1bApp.ComputeInputCoalescingDelayMs(initialDelayMs, maxDelayMs, outputBacklog);
        Assert.AreEqual(expectedDelayMs, actual);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(-10)]
    public async Task RunAsync_WithNegativeOutputQueueDepthAndCoalescingEnabled_DoesNotThrowAndStopsCleanly(
        int reportedQueueDepth)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var workload = new NegativeQueueDepthWorkloadAdapter(reportedQueueDepth);

        var initialRenderCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keyHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var app = new Hex1bApp(
            _ => new VStackWidget([
                    new ButtonWidget("Focus"),
                    new TestWidget().OnRender(_ => initialRenderCompleted.TrySetResult()),
                ])
                .InputBindings(bindings =>
                {
                    bindings.Key(Hex1bKey.A).Action(_ => keyHandled.TrySetResult());
                }),
            new Hex1bAppOptions
            {
                WorkloadAdapter = workload,
                EnableInputCoalescing = true,
                InputCoalescingInitialDelayMs = 5,
                InputCoalescingMaxDelayMs = 100,
                EnableRescue = false,
            });

        var runTask = app.RunAsync(cancellation.Token);
        try
        {
            await initialRenderCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            workload.SendKey(Hex1bKey.A);
            await keyHandled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            app.RequestStop();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            cancellation.Cancel();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        Assert.IsGreaterThan(0, workload.OutputQueueDepthReadCount);
    }

    [TestMethod]
    public async Task OutputQueueDepth_ConcurrentWriteAndRead_IsNeverNegative()
    {
        using var adapter = new Hex1bAppWorkloadAdapter();
        const int totalWrites = 20_000;
        var negativeObserved = 0;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var writerDone = 0;

        var writerTask = Task.Run(() =>
        {
            for (var i = 0; i < totalWrites; i++)
            {
                adapter.Write("x");
                if (adapter.OutputQueueDepth < 0)
                    Interlocked.Increment(ref negativeObserved);
            }
            Volatile.Write(ref writerDone, 1);
        }, cts.Token);

        var readerTask = Task.Run(async () =>
        {
            var reads = 0;
            while (reads < totalWrites)
            {
                if (adapter.TryReadOutput(out _))
                {
                    reads++;
                    if (adapter.OutputQueueDepth < 0)
                        Interlocked.Increment(ref negativeObserved);
                }
                else
                {
                    if (Volatile.Read(ref writerDone) == 1 && adapter.OutputQueueDepth == 0)
                        await Task.Yield();
                    else
                        Thread.SpinWait(10);
                }
            }
        }, cts.Token);

        var observerTask = Task.Run(() =>
        {
            while (Volatile.Read(ref writerDone) == 0 && !cts.IsCancellationRequested)
            {
                if (adapter.OutputQueueDepth < 0)
                    Interlocked.Increment(ref negativeObserved);
            }
        }, cts.Token);

        await Task.WhenAll(writerTask, readerTask, observerTask);

        Assert.AreEqual(0, negativeObserved, "OutputQueueDepth must never observe a negative value.");
        Assert.AreEqual(0, adapter.OutputQueueDepth);
    }

    private sealed class NegativeQueueDepthWorkloadAdapter(int queueDepth) : IHex1bAppTerminalWorkloadAdapter
    {
        private readonly Channel<Hex1bEvent> _input = Channel.CreateUnbounded<Hex1bEvent>();
        private int _outputQueueDepthReadCount;

        public int OutputQueueDepthReadCount => Volatile.Read(ref _outputQueueDepthReadCount);

        public ChannelReader<Hex1bEvent> InputEvents => _input.Reader;

        public int Width => 40;

        public int Height => 10;

        public TerminalCapabilities Capabilities => TerminalCapabilities.Modern;

        public int OutputQueueDepth
        {
            get
            {
                Interlocked.Increment(ref _outputQueueDepthReadCount);
                return queueDepth;
            }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public void Write(string text)
        {
        }

        public void Write(ReadOnlySpan<byte> data)
        {
        }

        public void Flush()
        {
        }

        public void EnterTuiMode()
        {
        }

        public void ExitTuiMode()
        {
        }

        public void Clear()
        {
        }

        public void SetCursorPosition(int left, int top)
        {
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadOutputAsync(CancellationToken ct = default)
            => ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);

        public ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask ResizeAsync(int width, int height, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public void SendKey(Hex1bKey key, char keyChar = '\0')
        {
            _input.Writer.TryWrite(new Hex1bKeyEvent(key, keyChar, Hex1bModifiers.None));
        }

        public ValueTask DisposeAsync()
        {
            _input.Writer.TryComplete();
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }
    }
}
