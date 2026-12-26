using BenchmarkDotNet.Attributes;

namespace Hex1b.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Terminal", "Text")]
public class TerminalLongLineBenchmarks
{
    private Hex1bTerminal _terminal = null!;
    private byte[] _line = null!;

    [Params(1, 4, 8)]
    public int Mebibytes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _terminal = Hex1bTerminal.CreateBuilder().WithWorkload(new Hex1bAppWorkloadAdapter())
            .WithHeadless().WithDimensions(80, 5).Build();
        _line = new byte[Mebibytes * 1024 * 1024];
        Array.Fill(_line, (byte)'x');
    }

    [GlobalCleanup]
    public void Cleanup() => _terminal.Dispose();

    [Benchmark]
    public void RawPlainOutput() => _terminal.ApplyTokens([], plainOutput: _line);
}
