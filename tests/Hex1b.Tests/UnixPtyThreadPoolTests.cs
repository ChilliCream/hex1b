using System.Diagnostics;
using System.Text;

namespace Hex1b.Tests;

[TestClass]
[TestCategory("Unix")]
[DoNotParallelize]
public class UnixPtyThreadPoolTests
{
    private const int SessionCount = 32;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RoundTripLimit = TimeSpan.FromMilliseconds(100);

    [TestInitialize]
    public void RequireUnix()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires a Unix PTY.");
    }

    [TestMethod]
    public async Task OpenSessions_DoNotBlockThreadPoolWorkers_WhenManyShellsAreIdle()
    {
        using var bound = new CancellationTokenSource(TestTimeout);
        var processes = new List<Hex1bTerminalChildProcess>(SessionCount);
        var exitWaits = new List<Task<int>>(SessionCount);
        var pendingReads = new List<Task<ReadOnlyMemory<byte>>>(SessionCount);
        var slowRoundTrips = new List<double>();
        var opening = Stopwatch.StartNew();

        try
        {
            for (var i = 0; i < SessionCount; i++)
            {
                var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", "printf ready; read -r line"]);
                await process.StartAsync(bound.Token);
                processes.Add(process);

                var initial = await ReadExactAsync(process, "ready", bound.Token);
                Assert.AreEqual("ready", initial);

                // Keep both an active exit wait and an active idle read open for each shell.
                exitWaits.Add(process.WaitForExitAsync(bound.Token));
                pendingReads.Add(process.ReadOutputAsync(bound.Token).AsTask());

                var roundTrip = Stopwatch.StartNew();
                await Task.Run(() => { }, bound.Token);
                roundTrip.Stop();
                if (roundTrip.Elapsed > RoundTripLimit)
                    slowRoundTrips.Add(roundTrip.Elapsed.TotalMilliseconds);
            }

            opening.Stop();
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Kill(9);
                await process.DisposeAsync();
            }

            foreach (var read in pendingReads)
            {
                try
                {
                    await read;
                }
                catch (OperationCanceledException)
                {
                }
            }

            foreach (var exitWait in exitWaits)
            {
                try
                {
                    await exitWait;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        Assert.IsEmpty(slowRoundTrips, $"ThreadPool round-trips exceeded {RoundTripLimit.TotalMilliseconds}ms: {string.Join(", ", slowRoundTrips)}");
        Assert.IsTrue(opening.Elapsed < OpenLimit, $"Opening {SessionCount} shells took {opening.Elapsed.TotalSeconds:F2}s");
    }

    [TestMethod]
    public async Task WaitForExitAsync_CancellationThrowsAndSubsequentWaitObservesExitCode()
    {
        using var bound = new CancellationTokenSource(TestTimeout);
        await using var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", "stty -echo; printf ready; read -r line; exit 42"]);
        await process.StartAsync(bound.Token);
        await ReadExactAsync(process, "ready", bound.Token);

        using var cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(bound.Token);
        var firstWait = process.WaitForExitAsync(cancelFirst.Token);
        cancelFirst.CancelAfter(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAsync<OperationCanceledException>(() => firstWait);

        var secondWait = process.WaitForExitAsync(bound.Token);
        await process.WriteInputAsync("go\n"u8.ToArray(), bound.Token);
        var exitCode = await secondWait;
        Assert.AreEqual(42, exitCode);
    }

    [TestMethod]
    public async Task DisposeAsync_PendingWaitForExitAndRead_CompletesBothPromptly()
    {
        using var bound = new CancellationTokenSource(TestTimeout);
        var process = new Hex1bTerminalChildProcess("/bin/sh", ["-c", "stty -echo; printf ready; read -r line"]);
        await process.StartAsync(bound.Token);
        await ReadExactAsync(process, "ready", bound.Token);

        var pendingRead = process.ReadOutputAsync(bound.Token).AsTask();
        var pendingExit = process.WaitForExitAsync(bound.Token);

        await process.DisposeAsync().AsTask().WaitAsync(bound.Token);

        var bytes = await pendingRead.WaitAsync(bound.Token);
        var exitStatus = await pendingExit.WaitAsync(bound.Token);
        Assert.IsTrue(bytes.IsEmpty);
        Assert.IsTrue(exitStatus == -1 || exitStatus >= 0);
    }

    private static async Task<string> ReadExactAsync(Hex1bTerminalChildProcess process, string expected, CancellationToken ct)
    {
        var output = new StringBuilder();
        while (output.Length < expected.Length)
        {
            var chunk = await process.ReadOutputAsync(ct).AsTask().WaitAsync(ct);
            Assert.IsFalse(chunk.IsEmpty, $"Unexpected EOF after '{output}', expecting '{expected}'.");
            output.Append(Encoding.ASCII.GetString(chunk.Span));
        }

        return output.ToString();
    }
}
