using System.IO.Pipelines;
using System.Text;
using Hex1b.Automation;
using Hex1b.Input;
using Hex1b.Tokens;
using WebTerminalDemo;

namespace Hex1b.Tests.Hmp1;

[TestClass]
public class Hmp1ClearTests
{
    private const string History = "SECRET-1\r\nSECRET-2\r\nSECRET-3\r\nSECRET-4\r\nSECRET-5\r\nSECRET-6";
    private const string EnterAlternate = "\x1b[?1049h";
    private const string ExitAlternate = "\x1b[?1049l";

    [TestMethod]
    [DataRow(History)]
    [DataRow(History + EnterAlternate + "SECRET-ALT")]
    [DataRow(History + "\x1b]0;SECRET-TITLE")]
    [DataRow(History + "\x1b_Ga=T,f=32;SECRET")]
    [DataRow(History + "\x1bPqSECRET")]
    [DataRow(History + "\x1b[1;2")]
    public async Task ClearAsync_ProgramEnded_ErasesBothScreensAndScrollback(string output)
    {
        await using var muxer = new Hmp1PresentationAdapter(20, 4);
        await using var producer = CreateProducer(muxer, new MemoryStream(Encoding.UTF8.GetBytes(output)));
        await producer.OutputPumpCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(producer.ScrollbackCount > 0);

        await muxer.ClearAsync();

        AssertCleared(producer);
        producer.ApplyTokens(AnsiTokenizer.Tokenize(ExitAlternate));
        AssertCleared(producer);
    }

    [TestMethod]
    public async Task ClearAsync_AlternateScreen_KeepsTheProgramOnItWithItsKeyboardMode()
    {
        await using var muxer = new Hmp1PresentationAdapter(20, 4);
        await using var producer = CreateProducer(muxer,
            new MemoryStream(Encoding.UTF8.GetBytes(History + EnterAlternate + "\x1b[>1u")));
        await producer.OutputPumpCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        await muxer.ClearAsync();

        Assert.IsTrue(producer.InAlternateScreen);
        using var snapshot = producer.CreateSnapshot();
        Assert.AreEqual(KittyKeyboardFlags.DisambiguateEscapeCodes, snapshot.KittyKeyboardFlags);
    }

    [TestMethod]
    public async Task ClearAsync_UnfinishedSequence_ShowsLaterOutput()
    {
        var output = new Pipe();
        await using var muxer = new Hmp1PresentationAdapter(20, 4);
        await using var producer = CreateProducer(muxer, output.Reader.AsStream());
        await output.Writer.WriteAsync(Encoding.UTF8.GetBytes("SECRET\x1b]0;title"));
        await WaitForAsync(producer, snapshot => snapshot.ContainsText("SECRET"));

        await muxer.ClearAsync();
        await output.Writer.WriteAsync("AFTER"u8.ToArray());

        await WaitForAsync(producer, snapshot => snapshot.ContainsText("AFTER"));
        using var snapshot = producer.CreateSnapshot();
        Assert.AreEqual("AFTER", snapshot.GetText().Trim());
        await output.Writer.CompleteAsync();
    }

    [TestMethod]
    public async Task ClearAsync_ConnectedViewer_ReceivesTheSameClear()
    {
        var (serverStream, clientStream) = DuplexPipeStream.CreatePair();
        await using var muxer = new Hmp1PresentationAdapter(20, 4);
        await using var producer = CreateProducer(muxer,
            new MemoryStream(Encoding.UTF8.GetBytes(History + EnterAlternate + "SECRET-ALT")));
        await producer.OutputPumpCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        await using var client = Hmp1TestHelpers.NewClient(clientStream);
        var accept = muxer.AddClient(serverStream);
        await client.ConnectAsync(CancellationToken.None);
        await using var handle = await accept;
        await using var viewer = Hex1bTerminal.CreateBuilder().WithWorkload(client).WithHeadless()
            .WithDimensions(20, 4).WithScrollback(100).Build();
        await WaitForAsync(viewer, snapshot => snapshot.ContainsText("SECRET-ALT"));

        await muxer.ClearAsync();

        await WaitForAsync(viewer, snapshot => !snapshot.ContainsText("SECRET"));
        Assert.IsTrue(viewer.InAlternateScreen);
        viewer.ApplyTokens(AnsiTokenizer.Tokenize(ExitAlternate));
        AssertCleared(viewer);
    }

    [TestMethod]
    public async Task ClearAsync_WithoutProducer_Throws()
    {
        await using var muxer = new Hmp1PresentationAdapter();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => muxer.ClearAsync());
    }

    private static Hex1bTerminal CreateProducer(Hmp1PresentationAdapter muxer, Stream output)
        => Hex1bTerminal.CreateBuilder().WithWorkload(new StreamWorkloadAdapter(output, Stream.Null))
            .WithPresentation(muxer).WithDimensions(20, 4).WithScrollback(100).Build();

    private static void AssertCleared(Hex1bTerminal terminal)
    {
        using var snapshot = terminal.CreateSnapshot(scrollbackLines: 100);
        Assert.AreEqual("", snapshot.GetText().Trim());
        Assert.AreEqual(0, terminal.ScrollbackCount);
        Assert.AreEqual((0, 0), (snapshot.CursorX, snapshot.CursorY));
    }

    private static async Task WaitForAsync(Hex1bTerminal terminal, Func<Hex1bTerminalSnapshot, bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            using (var snapshot = terminal.CreateSnapshot())
            {
                if (condition(snapshot))
                    return;
            }

            await Task.Delay(10, timeout.Token);
        }
    }
}