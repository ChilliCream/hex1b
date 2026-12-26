using System.Buffers;
using System.Text;

namespace Hex1b;

/// <summary>
/// A single character with one string for all its cells and its display width, so that printing it again needs no new
/// string, no width lookup and mostly no segmentation of the text around it.
/// </summary>
/// <remarks>
/// The instances never change and are shared by all threads. Their number is bounded for any input: a character of the
/// basic plane has its own place and keeps its instance, and all others share a fixed number of slots.
/// </remarks>
internal sealed class SharedCharacter
{
    private const int PageSize = 256;

    // Enough for U+1F000 to U+1FFFF, where the emoji are, to not replace each other.
    private const int SupplementarySlots = 4096;

    private static readonly SharedCharacter?[]?[] BasicPages = new SharedCharacter?[(char.MaxValue + 1) / PageSize][];
    private static readonly SharedCharacter?[] Supplementary = new SharedCharacter?[SupplementarySlots];

    private readonly int _codePoint;

    // Two neighbors that both stand alone are never one grapheme.
    private readonly bool _standsAlone;

    private SharedCharacter(Rune rune)
    {
        _codePoint = rune.Value;
        Text = rune.ToString();
        Width = DisplayWidth.GetGraphemeWidth(Text);

        // The segmentation joins characters by their class. One that joins neither a letter before or after it nor a
        // copy of itself is no mark, joiner, prefix, regional indicator or Hangul jamo. No two of the remaining classes
        // join, except CR and LF.
        _standsAlone = rune.Value >= ' ' && GraphemeHelper.GetClusterCount($"a{Text}{Text}a") == 4;
    }

    public string Text { get; }

    public int Width { get; }

    /// <summary>
    /// Returns the character at <paramref name="index"/> if it is a grapheme of its own. Returns null if only the
    /// segmentation of the text can tell, or if there is an unpaired surrogate.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="index">The start of a grapheme.</param>
    /// <param name="cluster">Whether characters combine at all. If not, each one is a grapheme of its own.</param>
    public static SharedCharacter? At(ReadOnlySpan<char> text, int index, bool cluster)
    {
        var rest = text[index..];
        if (Rune.DecodeFromUtf16(rest, out var rune, out var length) != OperationStatus.Done)
            return null;
        var character = Get(rune);
        if (!cluster)
            return character;
        if (!character._standsAlone)
            return null;
        if (length == rest.Length)
            return character;
        return Rune.DecodeFromUtf16(rest[length..], out var next, out _) == OperationStatus.Done &&
               Get(next)._standsAlone ? character : null;
    }

    public static SharedCharacter Get(Rune rune)
    {
        var codePoint = rune.Value;
        if (rune.IsBmp)
        {
            var page = BasicPages[codePoint / PageSize] ??
                Publish(ref BasicPages[codePoint / PageSize], new SharedCharacter?[PageSize]);
            return page[codePoint % PageSize] ??
                Publish(ref page[codePoint % PageSize], new SharedCharacter(rune));
        }

        var slot = codePoint % SupplementarySlots;
        var character = Supplementary[slot];
        if (character is null || character._codePoint != codePoint)
            Supplementary[slot] = character = new SharedCharacter(rune);
        return character;
    }

    // When threads race, the first value stays and all of them use it.
    private static T Publish<T>(ref T? place, T value) where T : class =>
        Interlocked.CompareExchange(ref place, value, null) ?? value;
}
