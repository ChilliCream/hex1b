using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Hex1b.Tests;

[TestClass]
public class UnixPtyStartupAbortTests
{
    private const int F_GETFD = 1;
    private const int FD_CLOEXEC = 1;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task DisposeAsync_WhenAbortThrows_CompletesWaitForExitAsync()
    {
        var native = new FakeStartupInterop
        {
            AbortFailure = new IOException("controlled abort failure")
        };
        var handle = new UnixPtyHandle(TimeSpan.FromSeconds(5), TimeProvider.System, native);
        await handle.StartAsync("/bin/sh", ["-c", "exit 0"], null, new(), 80, 24, CancellationToken.None)
            .WaitAsync(Deadline);

        await Assert.ThrowsExactlyAsync<IOException>(() => handle.DisposeAsync().AsTask().WaitAsync(Deadline));
        Assert.AreEqual(1, native.AbortCount);

        var exitCode = await handle.WaitForExitAsync(CancellationToken.None).WaitAsync(Deadline);
        Assert.AreEqual(-1, exitCode);
    }

    [TestMethod]
    public async Task DisposeAsync_WhenAbortTimesOut_DoesNotHangOrThrow()
    {
        var timeoutErrno = OperatingSystem.IsMacOS() ? 60 : 110;
        var native = new FakeStartupInterop
        {
            AbortFailure = new Win32Exception(timeoutErrno, "timed out reaping child")
        };
        await using var handle = new UnixPtyHandle(TimeSpan.FromSeconds(5), TimeProvider.System, native);
        await handle.StartAsync("/bin/sh", ["-c", "exit 0"], null, new(), 80, 24, CancellationToken.None)
            .WaitAsync(Deadline);

        await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.AreEqual(1, native.AbortCount);

        var exitCode = await handle.WaitForExitAsync(CancellationToken.None).WaitAsync(Deadline);
        Assert.AreEqual(-1, exitCode);
    }

    [TestMethod]
    [TestCategory("Unix")]
    public async Task StartAsync_MasterFdHasCloseOnExecFlag()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var handle = new UnixPtyHandle();
        await handle.StartAsync("/bin/sh", ["-c", "sleep 2"], null, new(), 80, 24, CancellationToken.None)
            .WaitAsync(Deadline);

        var masterFd = handle.MasterFileDescriptor;
        Assert.IsGreaterThanOrEqualTo(0, masterFd);

        var flags = FcntlGetFd(masterFd, F_GETFD);
        var error = Marshal.GetLastPInvokeError();
        Assert.IsGreaterThanOrEqualTo(0, flags, $"fcntl(F_GETFD) failed with errno {error}.");
        Assert.AreNotEqual(0, flags & FD_CLOEXEC, "Master PTY file descriptor must have FD_CLOEXEC set.");
    }

    [TestMethod]
    [TestCategory("Unix")]
    public async Task DisposeAsync_ChildWithGrandchildAndFloodedOutput_CompletesPromptly()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var handle = new UnixPtyHandle();
        await handle.StartAsync(
            "/bin/sh",
            ["-c", "(/bin/sleep 60 &); while true; do echo flooding_output_line; done"],
            null,
            new(),
            80,
            24,
            CancellationToken.None).WaitAsync(Deadline);

        await Task.Delay(75);

        var sw = Stopwatch.StartNew();
        await handle.DisposeAsync().AsTask().WaitAsync(Deadline);
        sw.Stop();

        Assert.IsLessThan(Deadline, sw.Elapsed, $"DisposeAsync took {sw.Elapsed}, expected well within {Deadline}.");

        var exitCode = await handle.WaitForExitAsync(CancellationToken.None).WaitAsync(Deadline);
        Assert.AreEqual(-1, exitCode);
    }

    [TestMethod]
    [TestCategory("Unix")]
    public async Task ConcurrentStartCancelAndDispose_Stress_DoesNotHang()
    {
        if (OperatingSystem.IsWindows())
            return;

        var stressDeadline = TimeSpan.FromSeconds(15);
        var tasks = Enumerable.Range(0, 16).Select(async iteration =>
        {
            var handle = new UnixPtyHandle();
            using var cts = new CancellationTokenSource();
            try
            {
                var startTask = handle.StartAsync(
                    "/bin/sh",
                    ["-c", "sleep 10"],
                    null,
                    new(),
                    80,
                    24,
                    cts.Token);

                if (iteration % 3 == 0)
                {
                    cts.Cancel();
                }
                else if (iteration % 3 == 1)
                {
                    await Task.Delay(2);
                    cts.Cancel();
                }
                else
                {
                    await Task.Delay(5);
                }

                var disposeTask = handle.DisposeAsync().AsTask();
                try
                {
                    await startTask;
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }

                await disposeTask;
            }
            finally
            {
                await handle.DisposeAsync();
            }
        }).ToArray();

        await Task.WhenAll(tasks).WaitAsync(stressDeadline);
    }

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlGetFd(int fd, int cmd);

    private sealed class FakeStartupInterop : IUnixPtyStartupInterop
    {
        public Exception? AbortFailure { get; set; }
        public int AbortCount { get; private set; }

        public void ValidateLibrary()
        {
        }

        public UnixPtyStartupHandles Begin(string executable, string[] arguments, string workingDirectory,
            string[] environment, int width, int height)
            => new(100, 200, 300);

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
            if (AbortFailure is not null)
                throw AbortFailure;
        }
    }
}
