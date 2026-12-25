using System.Globalization;
using System.Text;

namespace Hex1b.Tests;

[TestClass]
public class SharedCharacterTests
{
    // At least one character of every class that the segmentation knows, and an unpaired surrogate.
    private static readonly string[] Neighbors =
    [
        "a", "\u4E2D", "\u00AD", "\r", "\n", "\u0301", "\uFE0F", "\u200D", "\u0903", "\u094D", "\u0915", "\u0600",
        "\u1100", "\u1161", "\u11A8", "\uAC00", "\uAC01", "\u2764", "\U0001F469", "\U0001F3FB", "\U0001F1E6", "\uD800"
    ];

    [TestMethod]
    public void At_NextToAnyNeighbor_AgreesWithSegmentation()
    {
        Span<char> text = stackalloc char[4];
        foreach (var codePoint in Enumerable.Range(0, 0x20000).Concat(Enumerable.Range(0xE0000, 0x1000)))
        {
            if (!Rune.TryCreate(codePoint, out var rune))
                continue;
            foreach (var neighbor in Neighbors)
            {
                var length = rune.EncodeToUtf16(text);
                neighbor.CopyTo(text[length..]);
                AssertAgreesWithSegmentation(text[..(length + neighbor.Length)]);

                neighbor.CopyTo(text);
                rune.EncodeToUtf16(text[neighbor.Length..]);
                AssertAgreesWithSegmentation(text[..(length + neighbor.Length)]);
            }
        }
    }

    [TestMethod]
    [DataRow("a", 1)]
    [DataRow("\u00E9", 1)]
    [DataRow("\u2026", 1)]
    [DataRow("\u2500", 1)]
    [DataRow("\uE0B0", 1)]
    [DataRow("\uFFFD", 1)]
    [DataRow("\u2705", 2)]
    [DataRow("\u4E2D", 2)]
    [DataRow("\uAC00", 2)]
    public void At_CommonCharacter_ReturnsSameInstanceBetweenOthers(string text, int width)
    {
        var first = SharedCharacter.At(text + "\u4E2D", 0, cluster: true);
        var second = SharedCharacter.At("x" + text, 1, cluster: true);

        Assert.IsNotNull(first);
        Assert.AreEqual(text, first.Text);
        Assert.AreEqual(width, first.Width);
        Assert.AreSame(first, second);
    }

    [TestMethod]
    [DataRow("e\u0301")]
    [DataRow("\u2764\uFE0F")]
    [DataRow("\U0001F469\u200D\U0001F466")]
    [DataRow("\U0001F1FA\U0001F1F8")]
    [DataRow("\U0001F44D\U0001F3FD")]
    [DataRow("\u1112\u1161")]
    [DataRow("\uAC00\u11A8")]
    [DataRow("\u0E01\u0E33")]
    [DataRow("\u0600\u0661")]
    [DataRow("\r\n")]
    public void At_StartOfLongerCluster_ReturnsNull(string text)
    {
        Assert.IsNull(SharedCharacter.At(text, 0, cluster: true));
    }

    [TestMethod]
    public void At_WithoutClusters_ReturnsEachCharacter()
    {
        var letter = SharedCharacter.At("e\u0301", 0, cluster: false);
        var mark = SharedCharacter.At("e\u0301", 1, cluster: false);

        Assert.IsNotNull(letter);
        Assert.AreEqual("e", letter.Text);
        Assert.AreEqual(1, letter.Width);
        Assert.IsNotNull(mark);
        Assert.AreEqual("\u0301", mark.Text);
        Assert.AreEqual(0, mark.Width);
    }

    [TestMethod]
    public void At_UnpairedSurrogate_ReturnsNull()
    {
        Assert.IsNull(SharedCharacter.At("\uD83Dx", 0, cluster: true));
        Assert.IsNull(SharedCharacter.At("\uD83Dx", 0, cluster: false));
        Assert.IsNull(SharedCharacter.At("\uDE00", 0, cluster: true));
        Assert.IsNull(SharedCharacter.At("x\uD83D", 0, cluster: true));
    }

    [TestMethod]
    public void Get_CharactersOfOneSlotFromManyThreads_AlwaysReturnsRequestedCharacter()
    {
        var failures = 0;

        Parallel.For(0, 16, worker =>
        {
            for (var i = 0; i < 20000; i++)
            {
                // The code points of all planes in this loop share their slots.
                var rune = new Rune(0x1F600 + (i + worker) % 3 * 0x10000 + i % 8);
                var character = SharedCharacter.Get(rune);
                if (character.Text != rune.ToString() || character.Width != DisplayWidth.GetGraphemeWidth(character.Text))
                    Interlocked.Increment(ref failures);
            }
        });

        Assert.AreEqual(0, failures);
    }

    private static void AssertAgreesWithSegmentation(ReadOnlySpan<char> text)
    {
        if (SharedCharacter.At(text, 0, cluster: true) is not { } character)
            return;
        if (character.Text.Length != StringInfo.GetNextTextElementLength(text) ||
            !text.StartsWith(character.Text.AsSpan()))
            Assert.Fail($"Wrong grapheme at the start of {string.Join(' ', text.ToArray().Select(c => $"U+{(int)c:X4}"))}.");
    }
}
