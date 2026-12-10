using System.Runtime.CompilerServices;

namespace Hex1b.Tests;

[TestClass]
[DoNotParallelize]
public class Hex1bTerminalChildProcessUnobservedTaskTests
{
    [TestMethod]
    public async Task StartAsync_FailureWithoutReaders_DoesNotRaiseUnobservedTaskException()
    {
        var sentinel = new InvalidOperationException("sentinel startup failure");
        var observedSentinel = false;

        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.Flatten().InnerExceptions.Any(ex => ReferenceEquals(ex, sentinel)))
            {
                Volatile.Write(ref observedSentinel, true);
                args.SetObserved();
            }
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var processRef = await FailStartAndDisposeAsync(sentinel);
            ForceFullCollection();
            Assert.IsFalse(processRef.TryGetTarget(out _));
            Assert.IsFalse(Volatile.Read(ref observedSentinel));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [TestMethod]
    public async Task DisposeAsync_WithoutStarting_DoesNotRaiseUnobservedTaskException()
    {
        var observedChildProcessDisposed = false;

        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.Flatten().InnerExceptions.Any(ex =>
                ex is ObjectDisposedException ode && ode.ObjectName == nameof(Hex1bTerminalChildProcess)))
            {
                Volatile.Write(ref observedChildProcessDisposed, true);
                args.SetObserved();
            }
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var processRef = await CreateAndDisposeWithoutStartingAsync();
            ForceFullCollection();
            Assert.IsFalse(processRef.TryGetTarget(out _));
            Assert.IsFalse(Volatile.Read(ref observedChildProcessDisposed));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [TestMethod]
    public async Task ReadOutputAndWriteInput_AfterFailedStartAsync_ThrowSameExceptionInstance()
    {
        var sentinel = new InvalidOperationException("sentinel startup failure");
        await using var process = CreateFailingProcess(sentinel);

        var startError = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => process.StartAsync());
        Assert.AreSame(sentinel, startError);

        var readError = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => process.ReadOutputAsync().AsTask());
        var writeError = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => process.WriteInputAsync(new byte[] { 1 }).AsTask());

        Assert.AreSame(sentinel, readError);
        Assert.AreSame(sentinel, writeError);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference<Hex1bTerminalChildProcess>> FailStartAndDisposeAsync(Exception startupError)
    {
        var process = CreateFailingProcess(startupError);
        var weakRef = new WeakReference<Hex1bTerminalChildProcess>(process);
        try
        {
            var startError = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => process.StartAsync());
            Assert.AreSame(startupError, startError);
        }
        finally
        {
            await process.DisposeAsync();
            process = null!;
        }

        return weakRef;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference<Hex1bTerminalChildProcess>> CreateAndDisposeWithoutStartingAsync()
    {
        var process = CreateFailingProcess(new InvalidOperationException("unused"));
        var weakRef = new WeakReference<Hex1bTerminalChildProcess>(process);
        await process.DisposeAsync();
        process = null!;
        return weakRef;
    }

    private static void ForceFullCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static Hex1bTerminalChildProcess CreateFailingProcess(Exception startupError)
        => new("fake", [], null, null, false, 80, 24, _ => new FailingStartPtyHandle(startupError));

    private sealed class FailingStartPtyHandle(Exception startupError) : IPtyHandle
    {
        public int ProcessId => -1;

        public Task StartAsync(
            string fileName,
            string[] arguments,
            string? workingDirectory,
            Dictionary<string, string> environment,
            int width,
            int height,
            CancellationToken ct)
            => Task.FromException(startupError);

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken ct)
            => ValueTask.FromResult<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>.Empty);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
            => ValueTask.CompletedTask;

        public void Resize(int width, int height)
        {
        }

        public void Kill(int signal)
        {
        }

        public Task<int> WaitForExitAsync(CancellationToken ct)
            => Task.FromResult(0);

        public ValueTask DisposeAsync()
            => ValueTask.CompletedTask;
    }
}
