using System.Text;
using Microsoft.Extensions.Time.Testing;

namespace Hex1b.Tests;

[TestClass]
public class UnixPtyWriteResizeDisposeTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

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
        var polledTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        io.OnPollWrite = (fd, count) =>
        {
            Assert.AreEqual(FakeStartupInterop.MasterFdValue, fd);
            if (count >= 2)
                polledTwice.TrySetResult();
            return (0, 0, 0);
        };

        await using var handle = await StartHandleAsync(startup, io);

        var writeTask = handle.WriteAsync("blocked-payload"u8.ToArray(), CancellationToken.None).AsTask();
        await polledTwice.Task.WaitAsync(Deadline);
        Assert.IsFalse(writeTask.IsCompleted);

        await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
        await writeTask.WaitAsync(Deadline);

        Assert.AreEqual(1, startup.AbortCount);
        Assert.AreEqual(0, io.CallsAfterAbort);
    }

    [TestMethod]
    public async Task WriteAsync_FullBufferWaiting_CallerCancellationThrowsWithoutLeakingFdUser()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        var polledTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        io.OnPollWrite = (fd, count) =>
        {
            Assert.AreEqual(FakeStartupInterop.MasterFdValue, fd);
            if (count >= 2)
                polledTwice.TrySetResult();
            return (0, 0, 0);
        };

        await using var handle = await StartHandleAsync(startup, io);
        using var cts = new CancellationTokenSource();

        var writeTask = handle.WriteAsync("canceled-payload"u8.ToArray(), cts.Token).AsTask();
        await polledTwice.Task.WaitAsync(Deadline);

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
        Assert.AreEqual(0, io.PollWriteCount);
        Assert.AreEqual(0, io.WriteCount);

        await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.AreEqual(1, startup.AbortCount);
    }

    [TestMethod]
    public async Task WriteAsync_EagainThenWritable_RetriesInSlowPathWithoutDroppingBytes()
    {
        var startup = new FakeStartupInterop();
        var io = new FakeIoInterop();
        var eagain = OperatingSystem.IsMacOS() ? 35 : 11;
        var attempts = 0;

        io.OnWrite = (fd, data) =>
        {
            Assert.AreEqual(FakeStartupInterop.MasterFdValue, fd);
            attempts++;
            if (attempts == 1)
                return (-1, eagain);
            return (data.Length, 0);
        };

        await using var handle = await StartHandleAsync(startup, io);
        await handle.WriteAsync("retry-bytes"u8.ToArray(), CancellationToken.None).AsTask().WaitAsync(Deadline);

        Assert.AreEqual(2, attempts);
        Assert.AreEqual("retry-bytes", Encoding.UTF8.GetString(io.WrittenBytes.ToArray()));
    }

    [TestMethod]
    [TestCategory("Unix")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WriteAsync_BackpressuredRealPty_ResumesOrCancels(bool cancelWrite)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires a Unix PTY.");

        var handle = new UnixPtyHandle();
        var release = Path.Combine(Path.GetTempPath(), $"hex1b-pty-{Guid.NewGuid():N}");
        var payload = Enumerable.Range(0, 65536).Select(i => (byte)(i % 251)).ToArray();
        using var cancellation = new CancellationTokenSource();
        try
        {
            await handle.StartAsync("/bin/sh", ["-c", "stty raw -echo; printf R; " +
                "while [ ! -f \"$1\" ]; do sleep 0.01; done; head -c 65536", "fixture", release],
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
                File.WriteAllText(release, "");
                using var output = new MemoryStream();
                while (true)
                {
                    var bytes = await handle.ReadAsync(CancellationToken.None).AsTask().WaitAsync(Deadline);
                    if (bytes.IsEmpty)
                        break;
                    output.Write(bytes.Span);
                    Assert.IsLessThanOrEqualTo(payload.Length, output.Length);
                }
                await write.WaitAsync(Deadline);
                TestSeq.AreEqual(payload, output.ToArray());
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
        private const short PollOut = 0x0004;
        private readonly object _gate = new();
        private volatile bool _aborted;

        public List<byte> WrittenBytes { get; } = [];
        public int PollWriteCount { get; private set; }
        public int WriteCount { get; private set; }
        public int ResizeCount { get; private set; }
        public int CallsAfterAbort { get; private set; }

        public Func<int, int, (int Result, short Revents, int Error)>? OnPollWrite { get; set; }
        public Func<int, byte[], (nint Result, int Error)>? OnWrite { get; set; }
        public Action<int>? OnResize { get; set; }

        public void MarkAborted() => _aborted = true;

        public int PollWrite(int fd, int timeoutMs, out short revents, out int error)
        {
            int count;
            lock (_gate)
            {
                PollWriteCount++;
                count = PollWriteCount;
                if (_aborted)
                    CallsAfterAbort++;
            }

            if (OnPollWrite is not null)
            {
                var (result, re, err) = OnPollWrite(fd, count);
                revents = re;
                error = err;
                return result;
            }

            revents = PollOut;
            error = 0;
            return 1;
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
