using System.Text;
using Microsoft.Extensions.Time.Testing;

namespace Hex1b.Tests;

[TestClass]
public class UnixPtyWriteResizeDisposeTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly int WouldBlock = OperatingSystem.IsMacOS() ? 35 : 11;

    [TestMethod]
    public async Task DisposeAsync_WaitsForInFlightResizeBeforeAbort_AndSubsequentResizeDoesNotTouchClosedFd()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();

        io.OnResize = fd =>
        {
            Assert.AreEqual(FakeStartupInterop.MasterFdValue, fd);
            entered.TrySetResult();
            if (!release.Wait(Deadline))
                throw new TimeoutException("Test did not release the Resize barrier.");
        };

        await using var handle = await StartHandleAsync(startup, io);

        var resizeTask = Task.Run(() => handle.Resize(120, 40));
        try
        {
            await entered.Task.WaitAsync(Deadline);

            var disposeTask = handle.DisposeAsync().AsTask();
            WaitUntilMasterFdCleared(handle);

            Assert.AreEqual(0, startup.AbortCount, "Abort must wait until in-flight Resize exits.");
            Assert.IsFalse(disposeTask.IsCompleted, "DisposeAsync must not finish while Resize is still active.");

            release.Set();
            await resizeTask.WaitAsync(Deadline);
            await disposeTask.WaitAsync(Deadline);

            Assert.AreEqual(1, startup.AbortCount);

            handle.Resize(100, 30);
            Assert.AreEqual(1, io.ResizeCount);
            Assert.AreEqual(0, io.CallsAfterAbort);
        }
        finally
        {
            release.Set();
            await resizeTask.WaitAsync(Deadline);
        }
    }

    [TestMethod]
    public async Task DisposeAsync_WaitsForInFlightWriteBeforeAbort_AndSubsequentWriteDoesNotTouchClosedFd()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();

        io.OnWrite = (fd, data) =>
        {
            Assert.AreEqual(FakeStartupInterop.MasterFdValue, fd);
            entered.TrySetResult();
            if (!release.Wait(Deadline))
                throw new TimeoutException("Test did not release the Write barrier.");
            return (data.Length, 0);
        };

        await using var handle = await StartHandleAsync(startup, io);

        var payload = "hello-pty"u8.ToArray();
        var writeTask = Task.Run(() => handle.WriteAsync(payload, CancellationToken.None).AsTask());
        try
        {
            await entered.Task.WaitAsync(Deadline);

            var disposeTask = handle.DisposeAsync().AsTask();
            WaitUntilMasterFdCleared(handle);

            Assert.AreEqual(0, startup.AbortCount, "Abort must wait until in-flight Write exits.");
            Assert.IsFalse(disposeTask.IsCompleted, "DisposeAsync must not finish while Write is still active.");

            release.Set();
            await writeTask.WaitAsync(Deadline);
            await disposeTask.WaitAsync(Deadline);

            Assert.AreEqual(1, startup.AbortCount);
            Assert.AreEqual("hello-pty", Encoding.UTF8.GetString(io.WrittenBytes.ToArray()));

            await handle.WriteAsync("after-dispose"u8.ToArray(), CancellationToken.None).AsTask().WaitAsync(Deadline);
            Assert.AreEqual(1, io.WriteCount);
            Assert.AreEqual(0, io.CallsAfterAbort);
        }
        finally
        {
            release.Set();
            await writeTask.WaitAsync(Deadline);
        }
    }

    [TestMethod]
    public async Task WriteAsync_FullBufferWaiting_DisposeCancelsWaitCleanlyWithoutHanging()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writable = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OnWrite = (_, _) => (-1, WouldBlock);
        io.OnWaitForWrite = ct =>
        {
            waiting.TrySetResult();
            return new ValueTask<bool>(writable.Task.WaitAsync(ct));
        };

        await using var handle = await StartHandleAsync(startup, io);

        var writeTask = handle.WriteAsync("blocked-payload"u8.ToArray(), CancellationToken.None).AsTask();
        await waiting.Task.WaitAsync(Deadline);
        var queuedWrite = handle.WriteAsync("queued-payload"u8.ToArray(), CancellationToken.None).AsTask();
        Assert.IsFalse(writeTask.IsCompleted);
        Assert.IsFalse(queuedWrite.IsCompleted);

        await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
        await Task.WhenAll(writeTask, queuedWrite).WaitAsync(Deadline);
        Assert.AreEqual(1, io.WriteCount, "Disposal must not let the queued write touch the descriptor.");

        Assert.AreEqual(1, startup.AbortCount);
        Assert.AreEqual(0, io.CallsAfterAbort);
    }

    [TestMethod]
    public async Task WriteAsync_FullBufferWaiting_CallerCancellationThrowsWithoutLeakingFdUser()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writable = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OnWrite = (_, _) => (-1, WouldBlock);
        io.OnWaitForWrite = ct =>
        {
            waiting.TrySetResult();
            return new ValueTask<bool>(writable.Task.WaitAsync(ct));
        };

        await using var handle = await StartHandleAsync(startup, io);
        using var cts = new CancellationTokenSource();

        var writeTask = handle.WriteAsync("canceled-payload"u8.ToArray(), cts.Token).AsTask();
        await waiting.Task.WaitAsync(Deadline);

        cts.Cancel();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => writeTask.WaitAsync(Deadline));
        Assert.AreEqual(cts.Token, ex.CancellationToken);

        await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.AreEqual(1, startup.AbortCount);
    }

    [TestMethod]
    public async Task WriteAsync_PreCanceledToken_ThrowsWithoutTouchingFdOrLeakingFdUser()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        await using var handle = await StartHandleAsync(startup, io);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(
            () => handle.WriteAsync("ignored"u8.ToArray(), cts.Token).AsTask().WaitAsync(Deadline));
        Assert.AreEqual(cts.Token, ex.CancellationToken);
        Assert.AreEqual(0, io.WaitForWriteCount);
        Assert.AreEqual(0, io.WriteCount);

        await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.AreEqual(1, startup.AbortCount);
    }

    [TestMethod]
    public async Task WriteAsync_PartialWriteAndQueuedCancellation_ResumesOnReadiness()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        var writable = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        io.OnWaitForWrite = ct => new ValueTask<bool>(writable.Task.WaitAsync(ct));
        io.OnWrite = (fd, data) =>
        {
            Assert.AreEqual(FakeStartupInterop.MasterFdValue, fd);
            return io.WriteCount switch
            {
                1 => (3, 0),
                2 => (-1, WouldBlock),
                _ => (data.Length, 0)
            };
        };

        await using var handle = await StartHandleAsync(startup, io);
        using var cancellation = new CancellationTokenSource();
        var first = handle.WriteAsync("first"u8.ToArray(), CancellationToken.None).AsTask();
        var canceled = handle.WriteAsync("discard"u8.ToArray(), cancellation.Token).AsTask();
        Assert.IsFalse(canceled.IsCompleted);
        cancellation.Cancel();
        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(Deadline));
        Assert.AreEqual(cancellation.Token, ex.CancellationToken);

        Assert.IsFalse(first.IsCompleted, "The first write must wait for a readiness notification.");
        Assert.AreEqual(1, io.WaitForWriteCount);
        Assert.AreEqual(2, io.WriteCount);
        Assert.AreEqual("fir", Encoding.UTF8.GetString(io.WrittenBytes.ToArray()));

        var last = handle.WriteAsync("last"u8.ToArray(), CancellationToken.None).AsTask();
        writable.SetResult(true);
        await Task.WhenAll(first, last).WaitAsync(Deadline);
        Assert.AreEqual("firstlast", Encoding.UTF8.GetString(io.WrittenBytes.ToArray()));
    }

    [TestMethod]
    [TestCategory("Unix")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WriteAsync_BackpressuredRealPty_ResumesInOrderOrCancels(bool cancelWrite)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires a Unix PTY.");

        var handle = new UnixPtyHandle();
        var release = Path.Combine(Path.GetTempPath(), $"hex1b-pty-{Guid.NewGuid():N}");
        var payload = new byte[1024 * 1024];
        Array.Fill(payload, (byte)'A');
        var trailer = "BBBB"u8.ToArray();
        var expectedLength = payload.Length + trailer.Length;
        using var cancellation = new CancellationTokenSource();
        try
        {
            await handle.StartAsync("/bin/sh", ["-c", "stty raw -echo; printf R; " +
                $"while [ ! -f \"$1\" ]; do sleep 0.01; done; exec head -c {expectedLength}", "fixture", release],
                null, new() { ["PATH"] = "/usr/bin:/bin" }, 80, 24, CancellationToken.None).WaitAsync(Deadline);
            var ready = await handle.ReadAsync(CancellationToken.None).AsTask().WaitAsync(Deadline);
            TestSeq.AreEqual("R"u8.ToArray(), ready.ToArray());

            // Check that the call itself returns while the slave is not reading.
            var write = (await Task.Run(() => handle.WriteAsync(payload, cancellation.Token)).WaitAsync(Deadline)).AsTask();
            Assert.IsFalse(write.IsCompleted);
            if (cancelWrite)
            {
                cancellation.Cancel();
                var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => write.WaitAsync(Deadline));
                Assert.AreEqual(cancellation.Token, ex.CancellationToken);
            }
            else
            {
                var secondWrite = (await Task.Run(() => handle.WriteAsync(trailer, cancellation.Token)).WaitAsync(Deadline)).AsTask();
                File.WriteAllText(release, "");
                using var output = new MemoryStream();
                while (true)
                {
                    var bytes = await handle.ReadAsync(CancellationToken.None).AsTask().WaitAsync(Deadline);
                    if (bytes.IsEmpty)
                        break;
                    output.Write(bytes.Span);
                    Assert.IsLessThanOrEqualTo(expectedLength, output.Length);
                }
                await Task.WhenAll(write, secondWrite).WaitAsync(Deadline);
                var bytesReceived = output.ToArray();
                Assert.AreEqual(expectedLength, bytesReceived.Length);
                Assert.AreEqual(payload.Length, Array.IndexOf(bytesReceived, (byte)'B'),
                    "The second writer must not splice its payload into the first write.");
                Assert.IsTrue(bytesReceived.AsSpan(0, payload.Length).SequenceEqual(payload));
                TestSeq.AreEqual(trailer, bytesReceived[payload.Length..]);
                Assert.AreEqual(0, await handle.WaitForExitAsync(CancellationToken.None).WaitAsync(Deadline));
            }
        }
        finally
        {
            handle.Kill(9);
            await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
            File.Delete(release);
        }
    }

    [TestMethod]
    [TestCategory("Unix")]
    [DataRow(0, 0)]
    [DataRow(10, 20)]
    public async Task StartAndResize_WithCellPixelSize_ReportTerminalSizeInPixels(int cellWidth, int cellHeight)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Requires a Unix PTY.");
            return;
        }

        await using var handle = new UnixPtyHandle(cellPixelWidth: cellWidth, cellPixelHeight: cellHeight);
        await handle.StartAsync("/bin/sh", ["-c", "sleep 60"], null, new(), 80, 24, CancellationToken.None).WaitAsync(Deadline);

        Assert.AreEqual(0, UnixTerminalInterop.GetWindowPixelSize(handle.MasterFileDescriptor, out var width, out var height));
        Assert.AreEqual((80 * cellWidth, 24 * cellHeight), (width, height));

        handle.Resize(100, 30);

        Assert.AreEqual(0, UnixTerminalInterop.GetWindowPixelSize(handle.MasterFileDescriptor, out width, out height));
        Assert.AreEqual((100 * cellWidth, 30 * cellHeight), (width, height));
    }

    [TestMethod]
    [TestCategory("Unix")]
    public async Task ConcurrentWriteResizeAndDispose_RealUnixPty_CompletesWithoutExceptionsOrHangs()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Requires a Unix PTY.");
            return;
        }

        var testTimeout = TimeSpan.FromSeconds(30);
        using var overallCts = new CancellationTokenSource(testTimeout);
        var payload = Encoding.ASCII.GetBytes(new string('x', 512) + "\n");

        for (var iteration = 0; iteration < 20; iteration++)
        {
            var handle = new UnixPtyHandle();
            try
            {
                await handle.StartAsync(
                    "/bin/sh",
                    ["-c", "stty -echo; while IFS= read -r line; do :; done"],
                    null,
                    new(),
                    80,
                    24,
                    overallCts.Token).WaitAsync(Deadline);

                using var stopWorkers = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
                var writeLoop = Task.Run(async () =>
                {
                    while (!stopWorkers.IsCancellationRequested)
                        await handle.WriteAsync(payload, CancellationToken.None);
                });

                var resizeLoop = Task.Run(() =>
                {
                    for (var step = 0; !stopWorkers.IsCancellationRequested; step++)
                        handle.Resize(80 + (step % 20), 24 + (step % 10));
                });

                var readLoop = Task.Run(async () =>
                {
                    while (!stopWorkers.IsCancellationRequested)
                    {
                        var chunk = await handle.ReadAsync(stopWorkers.Token);
                        if (chunk.IsEmpty)
                            break;
                    }
                });

                await Task.Delay(10, overallCts.Token);
                await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
                stopWorkers.Cancel();

                await Task.WhenAll(writeLoop, resizeLoop, readLoop).WaitAsync(Deadline);
            }
            finally
            {
                await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
            }
        }
    }

    private static async Task<UnixPtyHandle> StartHandleAsync(FakeStartupInterop startup, FakeIoInterop io)
    {
        var handle = new UnixPtyHandle(TimeSpan.FromSeconds(5), startup.Clock, startup, io);
        startup.ConnectIo(io);
        await handle.StartAsync("/bin/sh", [], "/tmp", new(), 80, 24, CancellationToken.None).WaitAsync(Deadline);
        return handle;
    }

    private static void WaitUntilMasterFdCleared(UnixPtyHandle handle)
    {
        if (!SpinWait.SpinUntil(() => handle.MasterFileDescriptor == -1, Deadline))
            Assert.Fail("Timed out waiting for DisposeCoreAsync to clear MasterFileDescriptor.");
    }

    private sealed class FakeStartupInterop : IUnixPtyStartupInterop
    {
        public const int MasterFdValue = 100;
        public const int ChildPidValue = 200;
        public const int StartupFdValue = 300;

        private FakeIoInterop? _io;

        public FakeTimeProvider Clock { get; } = new();
        public int AbortCount { get; private set; }

        public void ConnectIo(FakeIoInterop io) => _io = io;

        public void ValidateLibrary()
        {
        }

        public UnixPtyStartupHandles Begin(
            string executable,
            string[] arguments,
            string workingDirectory,
            string[] environment,
            int width,
            int height)
            => new(MasterFdValue, ChildPidValue, StartupFdValue);

        public int Poll(int startupFd, int timeoutMilliseconds, ref UnixPtyStartupState state, out int stage, out int error)
        {
            state.Ready = 1;
            stage = 0;
            error = 0;
            return 0;
        }

        public void CloseStartup(int startupFd)
        {
        }

        public void Abort(UnixPtyStartupHandles handles)
        {
            AbortCount++;
            _io?.MarkAborted();
        }
    }

    private sealed class FakeIoInterop : IUnixPtyIoInterop
    {
        private readonly object _gate = new();
        private volatile bool _aborted;

        public List<byte> WrittenBytes { get; } = [];
        public int WaitForWriteCount { get; private set; }
        public int WriteCount { get; private set; }
        public int ResizeCount { get; private set; }
        public int CallsAfterAbort { get; private set; }

        public Func<CancellationToken, ValueTask<bool>>? OnWaitForWrite { get; set; }
        public Func<int, byte[], (nint Result, int Error)>? OnWrite { get; set; }
        public Action<int>? OnResize { get; set; }

        public void MarkAborted() => _aborted = true;

        public ValueTask<bool> WaitForWriteAsync(UnixPtyHandle owner, CancellationToken ct)
        {
            lock (_gate)
            {
                WaitForWriteCount++;
                if (_aborted)
                    CallsAfterAbort++;
            }

            return OnWaitForWrite?.Invoke(ct) ?? ValueTask.FromResult(true);
        }

        public nint Write(int fd, ReadOnlySpan<byte> data, out int error)
        {
            lock (_gate)
            {
                WriteCount++;
                if (_aborted)
                    CallsAfterAbort++;
            }

            if (OnWrite is not null)
            {
                var copy = data.ToArray();
                var (written, err) = OnWrite(fd, copy);
                error = err;
                if (written > 0)
                {
                    lock (_gate)
                        WrittenBytes.AddRange(copy.AsSpan(0, (int)written));
                }
                return written;
            }

            lock (_gate)
                WrittenBytes.AddRange(data);
            error = 0;
            return data.Length;
        }

        public int Resize(int fd, int width, int height)
        {
            lock (_gate)
            {
                ResizeCount++;
                if (_aborted)
                    CallsAfterAbort++;
            }

            OnResize?.Invoke(fd);
            return 0;
        }
    }
}
