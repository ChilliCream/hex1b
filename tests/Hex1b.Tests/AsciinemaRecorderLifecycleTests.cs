using System.Text;
using Hex1b;
using Hex1b.Input;
using Hex1b.Widgets;

namespace Hex1b.Tests;

[TestClass]
public class AsciinemaRecorderLifecycleTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    private string GetTempRecordingPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hex1b_lifecycle_{Guid.NewGuid():N}.cast");
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try { File.Delete(file); } catch { }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WithAsciinemaRecording_AutoFlushFalse_FlushesAndClosesOnTerminalDispose(bool useSyncDispose)
    {
        var tempFile = GetTempRecordingPath();
        var pattern = new CellPatternSearcher().Find("Lifecycle Output");

        var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.Text("Lifecycle Output"))
            .WithAsciinemaRecording(tempFile, new AsciinemaRecorderOptions
            {
                Title = "AutoFlush Off Test",
                AutoFlush = false,
                CaptureEnvironment = false
            })
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build();

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);

        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.SearchPattern(pattern).HasMatches, TimeSpan.FromSeconds(5))
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);

        await runTask;

        if (useSyncDispose)
        {
            terminal.Dispose();
        }
        else
        {
            await terminal.DisposeAsync();
        }

        Assert.IsTrue(File.Exists(tempFile), "Recording file should exist after terminal disposal");

        string content;
        using (var exclusiveStream = new FileStream(tempFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var reader = new StreamReader(exclusiveStream, Encoding.UTF8))
        {
            content = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        }

        Assert.Contains("\"version\":2", content);
        Assert.Contains("AutoFlush Off Test", content);
        Assert.Contains("Lifecycle Output", content);

        File.Delete(tempFile);
        Assert.IsFalse(File.Exists(tempFile), "Recording file should be deletable immediately after disposal");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WithAsciinemaRecording_CaptureOverload_AutoFlushFalse_FlushesAndDisposesOnTerminalDispose(bool useSyncDispose)
    {
        var tempFile = GetTempRecordingPath();
        AsciinemaRecorder? recorder = null;
        var pattern = new CellPatternSearcher().Find("Captured Lifecycle");

        var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.Text("Captured Lifecycle"))
            .WithAsciinemaRecording(tempFile, r => recorder = r, new AsciinemaRecorderOptions
            {
                Title = "Captured AutoFlush Off",
                AutoFlush = false,
                CaptureEnvironment = false
            })
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build();

        Assert.IsNotNull(recorder);

        var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);

        await new Hex1bTerminalInputSequenceBuilder()
            .WaitUntil(s => s.SearchPattern(pattern).HasMatches, TimeSpan.FromSeconds(5))
            .Ctrl().Key(Hex1bKey.C)
            .Build()
            .ApplyAsync(terminal, TestContext.Current.CancellationToken);

        await runTask;

        Assert.IsTrue(recorder.IsRecording);
        Assert.IsTrue(recorder.PendingEventCount > 0, "Pending events should be buffered before disposal when AutoFlush is false");

        if (useSyncDispose)
        {
            terminal.Dispose();
        }
        else
        {
            await terminal.DisposeAsync();
        }

        Assert.IsFalse(recorder.IsRecording);
        Assert.AreEqual(0, recorder.PendingEventCount);
        Assert.IsTrue(File.Exists(tempFile), "Recording file should exist after terminal disposal");

        string content;
        using (var exclusiveStream = new FileStream(tempFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var reader = new StreamReader(exclusiveStream, Encoding.UTF8))
        {
            content = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        }

        Assert.Contains("\"version\":2", content);
        Assert.Contains("Captured AutoFlush Off", content);
        Assert.Contains("Captured Lifecycle", content);

        File.Delete(tempFile);
        Assert.IsFalse(File.Exists(tempFile), "Recording file should be deletable immediately after disposal");
    }

    [TestMethod]
    public async Task WithAsciinemaRecording_StopRecordingBeforeDispose_IsIdempotent()
    {
        var tempFile = GetTempRecordingPath();
        AsciinemaRecorder? recorder = null;
        var pattern = new CellPatternSearcher().Find("Stopped Early");

        await using (var terminal = Hex1bTerminal.CreateBuilder()
            .WithHex1bApp(ctx => ctx.Text("Stopped Early"))
            .WithAsciinemaRecording(tempFile, r => recorder = r, new AsciinemaRecorderOptions
            {
                Title = "Stop Before Dispose",
                AutoFlush = false,
                CaptureEnvironment = false
            })
            .WithHeadless()
            .WithDimensions(40, 10)
            .Build())
        {
            Assert.IsNotNull(recorder);

            var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);

            await new Hex1bTerminalInputSequenceBuilder()
                .WaitUntil(s => s.SearchPattern(pattern).HasMatches, TimeSpan.FromSeconds(5))
                .Ctrl().Key(Hex1bKey.C)
                .Build()
                .ApplyAsync(terminal, TestContext.Current.CancellationToken);

            await runTask;

            var stoppedPath = await recorder.StopRecordingAsync(TestContext.Current.CancellationToken);
            Assert.AreEqual(tempFile, stoppedPath);
            Assert.IsFalse(recorder.IsRecording);
            Assert.AreEqual(0, recorder.PendingEventCount);
        }

        Assert.IsNotNull(recorder);
        Assert.IsFalse(recorder.IsRecording);
        Assert.AreEqual(0, recorder.PendingEventCount);

        string content;
        using (var exclusiveStream = new FileStream(tempFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var reader = new StreamReader(exclusiveStream, Encoding.UTF8))
        {
            content = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        }

        Assert.Contains("\"version\":2", content);
        Assert.Contains("Stop Before Dispose", content);
        Assert.Contains("Stopped Early", content);

        File.Delete(tempFile);
        Assert.IsFalse(File.Exists(tempFile));
    }

    [TestMethod]
    public async Task AddWorkloadFilter_UserOwnedRecorder_IsNotDisposedByTerminal()
    {
        var tempFile = GetTempRecordingPath();
        var secondFile = GetTempRecordingPath();
        var recorder = new AsciinemaRecorder(tempFile, new AsciinemaRecorderOptions
        {
            AutoFlush = false,
            CaptureEnvironment = false
        });

        try
        {
            var pattern = new CellPatternSearcher().Find("User Owned");

            await using (var terminal = Hex1bTerminal.CreateBuilder()
                .WithHex1bApp(ctx => ctx.Text("User Owned"))
                .AddWorkloadFilter(recorder)
                .WithHeadless()
                .WithDimensions(40, 10)
                .Build())
            {
                var runTask = terminal.RunAsync(TestContext.Current.CancellationToken);

                await new Hex1bTerminalInputSequenceBuilder()
                    .WaitUntil(s => s.SearchPattern(pattern).HasMatches, TimeSpan.FromSeconds(5))
                    .Ctrl().Key(Hex1bKey.C)
                    .Build()
                    .ApplyAsync(terminal, TestContext.Current.CancellationToken);

                await runTask;
            }

            // Terminal disposal must not stop or dispose a user-owned recorder.
            Assert.IsTrue(recorder.IsRecording);
            Assert.IsTrue(recorder.PendingEventCount > 0);

            var stoppedPath = await recorder.StopRecordingAsync(TestContext.Current.CancellationToken);
            Assert.AreEqual(tempFile, stoppedPath);
            Assert.IsFalse(recorder.IsRecording);
            Assert.AreEqual(0, recorder.PendingEventCount);

            // Recorder remains usable after terminal disposal.
            recorder.StartRecording(secondFile, new AsciinemaRecorderOptions { CaptureEnvironment = false });
            Assert.IsTrue(recorder.IsRecording);
            Assert.AreEqual(secondFile, await recorder.StopRecordingAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            await recorder.DisposeAsync();
        }
    }
}
