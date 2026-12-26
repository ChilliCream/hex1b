using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hex1b.Tests;

[TestClass]
[TestCategory("Unix")]
[DoNotParallelize]
public class UnixPtyReadTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdlePeriod = TimeSpan.FromMilliseconds(250);
    private const string InteractiveScript =
        "stty -echo; printf ready; while IFS= read -r line; do " +
        "[ \"$line\" = quit ] && exit 0; printf '<%s>' \"$line\"; done";

    [TestInitialize]
    public void RequireUnix()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires a Unix PTY.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadOutputAsync_LiveChildAtOrdinaryOrHighDescriptor_ReturnsExactMarker(bool highDescriptor)
    {
        var descriptors = new List<SafeFileHandle>();
        var handle = new UnixPtyHandle();
        var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", InteractiveScript],
            workingDirectory: null, environment: null, inheritEnvironment: true,
            initialWidth: 80, initialHeight: 24, ptyHandleFactory: _ => handle);
        using var cancellation = new CancellationTokenSource(Deadline);
        try
        {
            if (highDescriptor)
            {
                // Stop at a measured descriptor, not an assumed number of open handles.
                do
                {
                    try
                    {
                        descriptors.Add(File.OpenHandle("/dev/null"));
                    }
                    catch (IOException error) when ((error.HResult & 0xffff) == 24)
                    {
                        Assert.Inconclusive("The process descriptor limit prevents exercising a PTY above 1023.");
                    }
                } while (descriptors[^1].DangerousGetHandle().ToInt64() < 1100);
            }

            await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
            Assert.IsGreaterThanOrEqualTo(0, handle.MasterFileDescriptor);
            if (highDescriptor)
                Assert.IsGreaterThanOrEqualTo(1024, handle.MasterFileDescriptor,
                    "The actual PTY master must exercise poll beyond select's descriptor limit.");
            await ReadExactAsync(process, "ready", cancellation.Token);
            var pending = process.ReadOutputAsync(cancellation.Token).AsTask();
            await AssertIdleAsync(pending);
            Assert.IsFalse(process.HasExited);
            await WriteAsync(process, "probe\n", cancellation.Token);
            await ReadExactAsync(process, "<probe>", cancellation.Token, pending);
            await WriteAsync(process, "quit\n", cancellation.Token);
            Assert.IsTrue((await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline)).IsEmpty);
            Assert.AreEqual(0, await Task.Run(() => process.WaitForExitAsync(cancellation.Token)).WaitAsync(Deadline));
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await DisposeAsync(process);
            }
            finally
            {
                foreach (var descriptor in descriptors)
                    descriptor.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_RepeatedIdleInputHandshakes_PreservesExactOutput()
    {
        var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", InteractiveScript]);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
            var actual = new StringBuilder(await ReadExactAsync(process, "ready", cancellation.Token));
            var expected = new StringBuilder("ready");
            for (var i = 0; i < 12; i++)
            {
                var pending = process.ReadOutputAsync(cancellation.Token).AsTask();
                await AssertIdleAsync(pending);
                var marker = $"marker-{i:D2}";
                await WriteAsync(process, marker + "\n", cancellation.Token);
                actual.Append(await ReadExactAsync(process, $"<{marker}>", cancellation.Token, pending));
                expected.Append($"<{marker}>");
            }
            await WriteAsync(process, "quit\n", cancellation.Token);
            Assert.IsTrue((await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline)).IsEmpty,
                "There must be no trailing echo or duplicated marker.");
            Assert.AreEqual(expected.ToString(), actual.ToString());
            Assert.AreEqual(0, await Task.Run(() => process.WaitForExitAsync(cancellation.Token)).WaitAsync(Deadline));
        }
        finally
        {
            cancellation.Cancel();
            await DisposeAsync(process);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadOutputAsync_LargePayloadAcrossChildExit_DrainsEveryByteAndReturnsEof(bool reapConcurrently)
    {
        var block = new string(Enumerable.Range(0, 256).Select(i => (char)('A' + i % 26)).ToArray());
        var expected = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(block, 256)));
        Assert.AreEqual(65536, expected.Length);
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var process = new Hex1bTerminalChildProcess("/bin/sh",
                ["-c", "stty -echo; printf ready; read line; " +
                    "i=0; while [ \"$i\" -lt 256 ]; do printf '%s' \"$1\"; i=$((i+1)); done",
                    "fixture", block]);
            using var cancellation = new CancellationTokenSource(Deadline);
            try
            {
                await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
                await ReadExactAsync(process, "ready", cancellation.Token);
                var drain = DrainAsync(process, cancellation.Token);
                var exit = reapConcurrently
                    ? Task.Run(() => process.WaitForExitAsync(cancellation.Token))
                    : null;
                await WriteAsync(process, "go\n", cancellation.Token);
                var output = await drain.WaitAsync(Deadline);
                TestSeq.AreEqual(expected, output);
                Assert.AreEqual(0, await (exit ?? Task.Run(() => process.WaitForExitAsync(cancellation.Token))).WaitAsync(Deadline));
                for (var read = 0; read < 3; read++)
                    Assert.IsTrue((await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline)).IsEmpty);
            }
            finally
            {
                cancellation.Cancel();
                await DisposeAsync(process);
            }
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_OutputWhileConsumerIsBusy_ReturnsItAsOneBatch()
    {
        var written = Path.Combine(Path.GetTempPath(), $"hex1b-pty-{Guid.NewGuid():N}");
        var process = new Hex1bTerminalChildProcess("/bin/sh",
            ["-c", "stty -echo; printf ready; read line; " +
                "i=0; while [ \"$i\" -lt 80 ]; do printf '%s' \"$1\"; i=$((i+1)); done; : > \"$2\"; read line",
                "fixture", new string('a', 100), written]);
        using var cancellation = new CancellationTokenSource(Deadline);
        try
        {
            await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
            await ReadExactAsync(process, "ready", cancellation.Token);
            await WriteAsync(process, "go\n", cancellation.Token);
            while (!File.Exists(written))
                await Task.Delay(10, cancellation.Token);

            // The kernel can still hold the last writes; everything before them must arrive at once.
            var length = (await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline)).Length;
            Assert.IsGreaterThan(4096, length);
            while (length < 8000)
            {
                var bytes = await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline);
                Assert.IsFalse(bytes.IsEmpty, $"Unexpected EOF after {length} bytes.");
                length += bytes.Length;
            }
            Assert.AreEqual(8000, length);
        }
        finally
        {
            cancellation.Cancel();
            await DisposeAsync(process);
            File.Delete(written);
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_ConsumerStopsReading_BlocksChildUntilReadingContinues()
    {
        const int total = 1024 * 1024;
        var written = Path.Combine(Path.GetTempPath(), $"hex1b-pty-{Guid.NewGuid():N}");
        var process = new Hex1bTerminalChildProcess("/bin/sh",
            ["-c", $"stty -echo; printf ready; read line; head -c {total} /dev/zero; : > \"$1\"; read line",
                "fixture", written]);
        using var cancellation = new CancellationTokenSource(Deadline);
        try
        {
            await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
            await ReadExactAsync(process, "ready", cancellation.Token);
            await WriteAsync(process, "go\n", cancellation.Token);
            var length = (await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline)).Length;
            await Task.Delay(IdlePeriod, cancellation.Token);
            Assert.IsFalse(File.Exists(written), "The child must not write everything while nobody reads.");

            while (length < total)
            {
                var bytes = await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline);
                Assert.IsFalse(bytes.IsEmpty, $"Unexpected EOF after {length} bytes.");
                Assert.IsLessThanOrEqualTo(8192, bytes.Length, "A batch must stay bounded.");
                length += bytes.Length;
            }
            Assert.AreEqual(total, length);
            while (!File.Exists(written))
                await Task.Delay(10, cancellation.Token);
        }
        finally
        {
            cancellation.Cancel();
            await DisposeAsync(process);
            File.Delete(written);
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_ChildReapedBeforeRead_ReturnsAllOutputThenEof()
    {
        var expected = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(1000, 1500)));
        Assert.AreEqual(6000, expected.Length);
        var process = new Hex1bTerminalChildProcess("/bin/sh",
            ["-c", "stty -echo; printf ready; read line; printf '%s' \"$1\"", "fixture", Encoding.ASCII.GetString(expected)]);
        using var cancellation = new CancellationTokenSource(Deadline);
        try
        {
            await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
            await ReadExactAsync(process, "ready", cancellation.Token);
            await WriteAsync(process, "go\n", cancellation.Token);
            Assert.AreEqual(0, await Task.Run(() => process.WaitForExitAsync(cancellation.Token)).WaitAsync(Deadline));
            TestSeq.AreEqual(expected, await DrainAsync(process, cancellation.Token));
        }
        finally
        {
            cancellation.Cancel();
            await DisposeAsync(process);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadReadyFd_SlaveFlushAfterReadiness_KeepsPtyOpen(bool useCtrlC)
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires macOS, where slave output flush can empty the master's read queue.");

        var handle = new UnixPtyHandle();
        var process = new Hex1bTerminalChildProcess("/bin/sh",
            ["-c", "trap ':' INT; stty -echo isig -noflsh intr '^C'; printf discarded; " +
                "while :; do if IFS= read -r line; then printf '%s' \"$line\"; fi; done"],
            workingDirectory: null, environment: null, inheritEnvironment: true,
            initialWidth: 80, initialHeight: 24, ptyHandleFactory: _ => handle);
        try
        {
            await process.StartAsync().WaitAsync(Deadline);
            var fd = handle.MasterFileDescriptor;
            var poll = new PollFd { Fd = fd, Events = 1 }; // POLLIN
            Assert.AreEqual(1, Poll(ref poll, 1, (int)Deadline.TotalMilliseconds));
            Assert.AreEqual(1, poll.ReturnedEvents);

            if (useCtrlC)
            {
                await WriteAsync(process, "\u0003", CancellationToken.None);
            }
            else
            {
                var slaveName = new byte[256];
                Assert.AreEqual(0, GetSlaveName(fd, slaveName, (nuint)slaveName.Length));
                using var slave = File.OpenHandle(Encoding.UTF8.GetString(slaveName, 0, Array.IndexOf(slaveName, (byte)0)),
                    access: FileAccess.ReadWrite);
                Assert.AreEqual(0, Flush(slave, 2)); // macOS TCOFLUSH
            }

            // Reproduce the poll/read race without relying on thread timing. The stale
            // notification must neither block nor end the stream before fresh output.
            var staleRead = Task.Run(() => handle.ReadReadyFd(fd));
            Assert.IsTrue(await staleRead.WaitAsync(TimeSpan.FromSeconds(2)));
            var pending = process.ReadOutputAsync().AsTask();
            Assert.IsFalse(pending.IsCompleted);
            await WriteAsync(process, "fresh\n", CancellationToken.None);
            await ReadExactAsync(process, "fresh", CancellationToken.None, pending);
        }
        finally
        {
            // A blocking implementation must be released before trying to dispose it.
            process.Kill(9);
            await DisposeAsync(process);
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_ExitedChildWithIdleDescendant_ReapsBeforeEofWithoutWaiter()
    {
        var process = new Hex1bTerminalChildProcess("/bin/sh",
            ["-c", "trap '' HUP; printf tail; sleep 6 & exit 23"]);
        try
        {
            await process.StartAsync().WaitAsync(Deadline);
            TestSeq.AreEqual("tail"u8.ToArray(),
                await DrainAsync(process, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)));
            // Match the terminal's ordering: wait for the child only after EOF.
            Assert.AreEqual(23, await process.WaitForExitAsync().WaitAsync(Deadline));
        }
        finally
        {
            await DisposeAsync(process);
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_ExitedChildWithSustainedOutput_BoundsDrainWithoutDelayingOtherTerminal()
    {
        var noisy = new Hex1bTerminalChildProcess("/bin/sh",
            ["-c", "trap '' HUP; stty -echo; printf ready; read line; printf tail; cat /dev/zero & exit 42"]);
        var interactive = new Hex1bTerminalChildProcess("/bin/sh", ["-c", InteractiveScript]);
        using var cancellation = new CancellationTokenSource(Deadline);
        try
        {
            await noisy.StartAsync(cancellation.Token).WaitAsync(Deadline);
            await interactive.StartAsync(cancellation.Token).WaitAsync(Deadline);
            await ReadExactAsync(noisy, "ready", cancellation.Token);
            await ReadExactAsync(interactive, "ready", cancellation.Token);
            var exit = noisy.WaitForExitAsync(cancellation.Token);
            await WriteAsync(noisy, "go\n", cancellation.Token);
            var prefix = new StringBuilder();
            while (prefix.Length < 4)
            {
                var bytes = await noisy.ReadOutputAsync().AsTask().WaitAsync(Deadline);
                Assert.IsFalse(bytes.IsEmpty);
                prefix.Append(Encoding.ASCII.GetString(bytes.Span[..Math.Min(4 - prefix.Length, bytes.Length)]));
            }
            Assert.AreEqual("tail", prefix.ToString());

            // Slow consumption keeps output queued on the noisy PTY and exercises
            // independent reads on the same poller while the drain is in progress.
            var drain = DrainSustainedOutputAsync(noisy, cancellation.Token);
            await WriteAsync(interactive, "probe\n", cancellation.Token);
            await ReadExactAsync(interactive, "<probe>", cancellation.Token);
            Assert.IsFalse(interactive.HasExited);
            Assert.AreEqual(42, await exit.WaitAsync(Deadline));
            await drain.WaitAsync(TimeSpan.FromSeconds(4));
            await WriteAsync(interactive, "quit\n", cancellation.Token);
            Assert.IsTrue((await interactive.ReadOutputAsync().AsTask().WaitAsync(Deadline)).IsEmpty);
            Assert.AreEqual(0, await interactive.WaitForExitAsync().WaitAsync(Deadline));
        }
        finally
        {
            cancellation.Cancel();
            await Task.WhenAll(DisposeAsync(noisy), DisposeAsync(interactive));
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_ChildExitWhileItsProcessKeepsPrinting_ReturnsEof()
    {
        // The process stops by itself after at least 10 seconds, or when the terminal is closed.
        var process = new Hex1bTerminalChildProcess("/bin/sh",
            ["-c", "trap '' HUP; (i=0; while [ \"$i\" -lt 500 ] && printf tick; " +
                "do sleep 0.02; i=$((i+1)); done) & exit 0"]);
        using var cancellation = new CancellationTokenSource(Deadline);
        try
        {
            await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
            // Reap while reading: on macOS the child cannot finish its exit before its output is read.
            var exit = Task.Run(() => process.WaitForExitAsync(cancellation.Token));
            // A canceled read is empty too, so the time limit must not cancel the reads.
            await DrainAsync(process, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, await exit.WaitAsync(Deadline));
        }
        finally
        {
            cancellation.Cancel();
            await DisposeAsync(process);
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_EmptyChildExit_RepeatedReadsReturnPromptEof()
    {
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", "exit 0"]);
            using var cancellation = new CancellationTokenSource(Deadline);
            try
            {
                await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
                for (var read = 0; read < 4; read++)
                    Assert.IsTrue((await process.ReadOutputAsync(cancellation.Token).AsTask().WaitAsync(Deadline)).IsEmpty);
                Assert.AreEqual(0, await Task.Run(() => process.WaitForExitAsync(cancellation.Token)).WaitAsync(Deadline));
            }
            finally
            {
                cancellation.Cancel();
                await DisposeAsync(process);
            }
        }
    }

    [TestMethod]
    public async Task ReadOutputAsync_CanceledIdleRead_SubsequentReadStillReceivesOutput()
    {
        var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", InteractiveScript]);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.StartAsync(lifetime.Token).WaitAsync(Deadline);
            await ReadExactAsync(process, "ready", lifetime.Token);
            for (var iteration = 0; iteration < 10; iteration++)
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var pending = process.ReadOutputAsync(cancellation.Token).AsTask();
                await AssertIdleAsync(pending);
                cancellation.Cancel();
                Assert.IsTrue((await pending.WaitAsync(Deadline)).IsEmpty,
                    "The existing workload cancellation contract returns empty output.");
                var next = process.ReadOutputAsync(lifetime.Token).AsTask();
                await WriteAsync(process, $"after-{iteration}\n", lifetime.Token);
                await ReadExactAsync(process, $"<after-{iteration}>", lifetime.Token, next);
            }
            await WriteAsync(process, "quit\n", lifetime.Token);
            Assert.IsTrue((await process.ReadOutputAsync(lifetime.Token).AsTask().WaitAsync(Deadline)).IsEmpty);
            Assert.AreEqual(0, await Task.Run(() => process.WaitForExitAsync(lifetime.Token)).WaitAsync(Deadline));
        }
        finally
        {
            lifetime.Cancel();
            await DisposeAsync(process);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposeAsync_PendingIdleRead_CompletesReadAndDisposal(bool waitThroughPollTimeouts)
    {
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", InteractiveScript]);
            using var startup = new CancellationTokenSource(Deadline);
            try
            {
                await process.StartAsync(startup.Token).WaitAsync(Deadline);
                await ReadExactAsync(process, "ready", startup.Token);
                // No read cancellation: disposal itself must unblock the native wait.
                var pending = process.ReadOutputAsync().AsTask();
                if (waitThroughPollTimeouts)
                    await AssertIdleAsync(pending);
                await DisposeAsync(process);
                Assert.IsTrue((await pending.WaitAsync(Deadline)).IsEmpty);
                Assert.IsTrue((await process.ReadOutputAsync().AsTask().WaitAsync(Deadline)).IsEmpty);
            }
            finally
            {
                await DisposeAsync(process);
            }
        }
    }

    [TestMethod]
    public async Task DisposeAsync_ChildOutputNeverDrained_CompletesWithoutHanging()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var process = new Hex1bTerminalChildProcess("/bin/bash",
                ["--norc", "--noprofile", "-c",
                    "printf 'ready\\n'; while true; do printf 'tick\\n'; sleep 0.25; done"]);
            using var cancellation = new CancellationTokenSource(Deadline);
            try
            {
                await process.StartAsync(cancellation.Token).WaitAsync(Deadline);
                // Match a consumer that starts then immediately tears down without
                // ever draining the slave's output, including a prior SIGTERM.
                process.Kill();
                await DisposeAsync(process);
            }
            finally
            {
                await DisposeAsync(process);
            }
        }
    }

    private static async Task AssertIdleAsync(Task<ReadOnlyMemory<byte>> read)
    {
        // This is an intentional idle interval across multiple 100 ms poll timeouts,
        // not a sleep used to guess whether the child's marker has been written.
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => read.WaitAsync(IdlePeriod));
        Assert.IsFalse(read.IsCompleted, "An idle live PTY must not report EOF.");
    }

    private static async Task<string> ReadExactAsync(Hex1bTerminalChildProcess process, string expected,
        CancellationToken ct, Task<ReadOnlyMemory<byte>>? firstRead = null)
    {
        var output = new StringBuilder();
        while (output.Length < expected.Length)
        {
            var bytes = await (firstRead ?? process.ReadOutputAsync(ct).AsTask()).WaitAsync(Deadline);
            firstRead = null;
            Assert.IsFalse(bytes.IsEmpty, $"Unexpected EOF after '{output}', expecting '{expected}'.");
            output.Append(Encoding.ASCII.GetString(bytes.Span));
        }
        Assert.AreEqual(expected, output.ToString());
        return output.ToString();
    }

    private static async Task<byte[]> DrainAsync(Hex1bTerminalChildProcess process, CancellationToken ct)
    {
        using var output = new MemoryStream();
        while (true)
        {
            var bytes = await process.ReadOutputAsync(ct).AsTask().WaitAsync(Deadline);
            if (bytes.IsEmpty)
                return output.ToArray();
            Assert.IsLessThanOrEqualTo(65536L, output.Length + bytes.Length, "Unexpected surplus output.");
            output.Write(bytes.Span);
        }
    }

    private static async Task DrainSustainedOutputAsync(Hex1bTerminalChildProcess process, CancellationToken ct)
    {
        while (!(await process.ReadOutputAsync().AsTask().WaitAsync(ct)).IsEmpty)
            await Task.Delay(5, ct);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short ReturnedEvents;
    }

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollFd fd, nuint count, int timeout);

    [DllImport("libc", EntryPoint = "ptsname_r", SetLastError = true)]
    private static extern int GetSlaveName(int fd, [Out] byte[] buffer, nuint count);

    [DllImport("libc", EntryPoint = "tcflush", SetLastError = true)]
    private static extern int Flush(SafeFileHandle fd, int queue);

    // Put potentially synchronous native operations on a worker so the watchdog
    // can fail independently even if cancellation cannot interrupt the syscall.
    private static Task WriteAsync(Hex1bTerminalChildProcess process, string text, CancellationToken ct)
        => Task.Run(async () => await process.WriteInputAsync(Encoding.ASCII.GetBytes(text), ct)).WaitAsync(Deadline);

    private static Task DisposeAsync(Hex1bTerminalChildProcess process)
        => Task.Run(async () => await process.DisposeAsync()).WaitAsync(Deadline);
}
