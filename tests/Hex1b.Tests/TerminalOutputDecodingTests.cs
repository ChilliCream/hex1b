using System.Text;
using System.Threading.Channels;
using Hex1b.Tokens;

namespace Hex1b.Tests;

[TestClass]
public class TerminalOutputDecodingTests
{
    [TestMethod]
    [DataRow("\x1b]2;caf\u00e9 \U0001f680 end")]
    [DataRow("\u009d8;;https://example.test/\u754c")]
    [DataRow("\x1b_Ga=q,i=1;\u00e9")]
    [DataRow("\x1b[38;5;1")]
    public async Task PendingAnsi_OneByteReads_KeepsEveryUnfinishedByte(string unfinished)
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        var filter = new RecordingFilter();
        await using var terminal = Build(workload, filter);
        var bytes = Encoding.UTF8.GetBytes(unfinished);

        for (var length = 1; length <= bytes.Length; length++)
        {
            Assert.AreEqual(0, (await ReadAsync(workload, filter, [bytes[length - 1]])).Count);
            TestSeq.AreEqual(bytes.Take(length), terminal.CapturePendingAnsiOutput().ToArray(), $"length {length}");
        }
    }

    [TestMethod]
    [DataRow(1000)]
    [DataRow(4096)]
    [DataRow(50000)]
    public async Task Output_SequenceLongerThanRead_KeepsWholePayload(int readSize)
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        var filter = new RecordingFilter();
        await using var terminal = Build(workload, filter);
        var payload = string.Concat(Enumerable.Range(0, 20000).Select(i => $"{i}\u00e9,"));

        var tokens = new List<AnsiToken>();
        foreach (var read in Encoding.UTF8.GetBytes("before\x1b]2;" + payload + "\aafter").Chunk(readSize))
            tokens.AddRange(await ReadAsync(workload, filter, read));

        Assert.AreEqual(payload, TestSeq.Single(tokens.OfType<OscToken>()).Payload);
        Assert.AreEqual("beforeafter", TextOf(tokens));
        Assert.AreEqual(0, terminal.CapturePendingAnsiOutput().Length);
    }

    [TestMethod]
    public async Task Output_LargeReadEndsInsideSequence_ContinuesSequenceAndDropsOldText()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        var filter = new RecordingFilter();
        await using var terminal = Build(workload, filter);
        var text = new string('x', 100_000);

        Assert.AreEqual(text, TextOf(await ReadAsync(workload, filter, Encoding.ASCII.GetBytes(text + "\x1b[3"))));
        TestSeq.AreEqual("\x1b[3"u8.ToArray(), terminal.CapturePendingAnsiOutput().ToArray());

        var continued = await ReadAsync(workload, filter, "1mred"u8.ToArray());
        Assert.AreEqual(2, continued.Count);
        Assert.AreEqual("31", TestSeq.IsType<SgrToken>(continued[0]).Parameters);
        Assert.AreEqual("red", TextOf(continued));
        Assert.AreEqual(0, terminal.CapturePendingAnsiOutput().Length);

        Assert.AreEqual("ok", TextOf(await ReadAsync(workload, filter, "ok"u8.ToArray())));
    }

    [TestMethod]
    public async Task Output_DcsAfterUnfinishedSequence_ReportsSequenceOnceAndForgetsIt()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        var filter = new RecordingFilter();
        await using var terminal = Build(workload, filter);

        Assert.AreEqual("ok", TextOf(await ReadAsync(workload, filter, "ok\x1b[31"u8.ToArray())));
        var tokens = await ReadAsync(workload, filter, "\x1bP1+r544e\x1b\\mX"u8.ToArray());

        Assert.AreEqual(3, tokens.Count);
        Assert.AreEqual("\x1b[31", TestSeq.IsType<UnrecognizedSequenceToken>(tokens[0]).Sequence);
        Assert.AreEqual("1+r544e", TestSeq.IsType<DcsToken>(tokens[1]).Payload);
        Assert.AreEqual("mX", TestSeq.IsType<TextToken>(tokens[2]).Text);
        Assert.AreEqual(0, terminal.CapturePendingAnsiOutput().Length);
    }

    [TestMethod]
    public async Task Output_ProgramStatusPrefix_IsTextUnlessItContinuesAnOsc()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        var filter = new RecordingFilter();
        await using var terminal = Build(workload, filter);

        Assert.AreEqual("7501;text", TextOf(await ReadAsync(workload, filter, "7501;text"u8.ToArray())));
        Assert.AreEqual("a", TextOf(await ReadAsync(workload, filter, "a\x1b]75"u8.ToArray())));
        var tokens = await ReadAsync(workload, filter, "01;state=done\az"u8.ToArray());

        var report = TestSeq.Single(tokens.OfType<OscToken>());
        Assert.AreEqual("7501", report.Command);
        Assert.AreEqual("state=done", report.Payload);
        Assert.AreEqual("z", TextOf(tokens));
    }

    [TestMethod]
    public async Task Output_EscapeEndsDiscardedProgramStatus_KeepsFollowingUnfinishedSequence()
    {
        using var workload = new Hex1bAppWorkloadAdapter();
        var filter = new RecordingFilter();
        await using var terminal = Build(workload, filter);

        // The byte framer holds the second ESC, so the discarded text ends in the first one.
        var oversized = "\x1b]7501;" + new string('a', TerminalProgramStatusCodec.MaximumSequenceBytes + 1);
        Assert.AreEqual(0, (await ReadAsync(workload, filter, Encoding.ASCII.GetBytes(oversized + "\x1b\x1b"))).Count);

        // No backslash follows, so the filter puts the first ESC back and it pairs with the second.
        var aborted = await ReadAsync(workload, filter, "\x1b[3"u8.ToArray());
        Assert.AreEqual("\x1b\x1b", TestSeq.IsType<UnrecognizedSequenceToken>(TestSeq.Single(aborted)).Sequence);
        TestSeq.AreEqual("\x1b[3"u8.ToArray(), terminal.CapturePendingAnsiOutput().ToArray());

        var continued = await ReadAsync(workload, filter, "1mX"u8.ToArray());
        Assert.AreEqual("31", TestSeq.Single(continued.OfType<SgrToken>()).Parameters);
        Assert.AreEqual("X", TextOf(continued));
    }

    private static Hex1bTerminal Build(Hex1bAppWorkloadAdapter workload, RecordingFilter filter)
        => Hex1bTerminal.CreateBuilder().WithWorkload(workload).WithHeadless().AddWorkloadFilter(filter).Build();

    private static async Task<IReadOnlyList<AnsiToken>> ReadAsync(
        Hex1bAppWorkloadAdapter workload, RecordingFilter filter, byte[] bytes)
    {
        workload.Write(bytes);
        return await filter.Reads.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private static string TextOf(IEnumerable<AnsiToken> tokens)
        => string.Concat(tokens.OfType<TextToken>().Select(token => token.Text));

    private sealed class RecordingFilter : IHex1bTerminalWorkloadFilter
    {
        internal Channel<IReadOnlyList<AnsiToken>> Reads { get; } = Channel.CreateUnbounded<IReadOnlyList<AnsiToken>>();
        public ValueTask OnOutputAsync(IReadOnlyList<AnsiToken> tokens, TimeSpan elapsed, CancellationToken ct = default)
        { Reads.Writer.TryWrite([.. tokens]); return ValueTask.CompletedTask; }
        public ValueTask OnSessionStartAsync(int width, int height, DateTimeOffset timestamp, CancellationToken ct = default)
            => ValueTask.CompletedTask;
        public ValueTask OnFrameCompleteAsync(TimeSpan elapsed, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnInputAsync(IReadOnlyList<AnsiToken> tokens, TimeSpan elapsed, CancellationToken ct = default)
            => ValueTask.CompletedTask;
        public ValueTask OnResizeAsync(int width, int height, TimeSpan elapsed, CancellationToken ct = default)
            => ValueTask.CompletedTask;
        public ValueTask OnSessionEndAsync(TimeSpan elapsed, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
