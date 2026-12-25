using System.Text;
using Hex1b.Tokens;

namespace Hex1b.Tests;

[TestClass]
public class SgrTokenFastPathTests
{
    [TestMethod]
    public void GetSgrTokenFromBytes_EmptySpan_ReturnsReset()
    {
        var token = AnsiTokenCache.GetSgrTokenFromBytes(ReadOnlySpan<byte>.Empty);
        Assert.AreSame(SgrToken.Reset, token);
    }

    [TestMethod]
    public void GetSgrTokenFromBytes_RoundTripsParameters()
    {
        ReadOnlySpan<byte> bytes = "38;2;255;128;64"u8;
        var token = AnsiTokenCache.GetSgrTokenFromBytes(bytes);

        Assert.AreEqual("38;2;255;128;64", token.Parameters);
        Assert.IsNotNull(token.PreformattedBytes);
        TestSeq.AreEqual(bytes.ToArray(), token.PreformattedBytes!);
    }

    [TestMethod]
    public void GetSgrTokenFromBytes_SecondCallReturnsCachedInstance()
    {
        ReadOnlySpan<byte> bytes = "1;31"u8;
        var first = AnsiTokenCache.GetSgrTokenFromBytes(bytes);
        var second = AnsiTokenCache.GetSgrTokenFromBytes(bytes);
        Assert.AreSame(first, second);
    }

    [TestMethod]
    public void Tokenize_RepeatedSgr_ReusesTokens()
    {
        var text = string.Concat(Enumerable.Repeat("\x1b[1;4;38;5;201m", 100));

        var tokens = AnsiTokenizer.Tokenize(text);

        Assert.HasCount(100, tokens);
        foreach (var token in tokens)
            Assert.AreEqual("1;4;38;5;201", TestSeq.IsType<SgrToken>(token).Parameters);
        // Tests that run in parallel share the slots, so leave room for a replaced token.
        var instances = new HashSet<object>(tokens, ReferenceEqualityComparer.Instance);
        Assert.IsTrue(instances.Count < 10, $"Expected reused tokens, but found {instances.Count} instances.");
    }

    [TestMethod]
    public void Tokenize_MoreSgrCodesThanSlotsOnManyThreads_KeepsParameters()
    {
        // Far more codes than the cache has slots, so codes replace each other all the time.
        var codes = Enumerable.Range(0, 5_000)
            .Select(i => $"38;2;{i % 256};{i / 256};7")
            .ToArray();
        // Each code comes twice in a row, which is what lets it replace another token.
        var text = string.Concat(codes.Select(code => $"\x1b[{code}m\x1b[{code}m"));

        Parallel.For(0, 8, _ =>
        {
            var tokens = AnsiTokenizer.Tokenize(text);
            Assert.HasCount(codes.Length * 2, tokens);
            for (var i = 0; i < tokens.Count; i++)
                Assert.AreEqual(codes[i / 2], ((SgrToken)tokens[i]).Parameters);
        });
    }

    [TestMethod]
    public void Tokenize_SgrLongerThanCachedLength_KeepsParameters()
    {
        for (var length = 38; length <= 42; length++)
        {
            var parameters = new string('1', length);
            for (var i = 0; i < 3; i++)
            {
                var token = TestSeq.Single(AnsiTokenizer.Tokenize($"\x1b[{parameters}m"));
                Assert.AreEqual(parameters, TestSeq.IsType<SgrToken>(token).Parameters);
            }
        }
    }

    [TestMethod]
    public void SgrToken_EqualityIgnoresPreformattedBytes()
    {
        var plain = new SgrToken("31");
        var withBytes = new SgrToken("31") { PreformattedBytes = "31"u8.ToArray() };
        Assert.AreEqual(plain, withBytes);
        Assert.AreEqual(plain.GetHashCode(), withBytes.GetHashCode());
    }

    [TestMethod]
    public void Serialize_UsesPreformattedBytes_WhenAvailable()
    {
        var token = new SgrToken("ignored-on-fast-path") { PreformattedBytes = "31"u8.ToArray() };
        var bytes = AnsiTokenUtf8Serializer.Serialize(new[] { token });
        // Should emit "\x1b[31m" using the PreformattedBytes, not the Parameters string.
        Assert.AreEqual("\x1b[31m", Encoding.UTF8.GetString(bytes.Span));
    }

    [TestMethod]
    public void Serialize_FallsBackToParameters_WhenPreformattedBytesNull()
    {
        var token = new SgrToken("1;38;2;255;0;0");
        var bytes = AnsiTokenUtf8Serializer.Serialize(new[] { token });
        Assert.AreEqual("\x1b[1;38;2;255;0;0m", Encoding.UTF8.GetString(bytes.Span));
    }
}
