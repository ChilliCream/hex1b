using System.Buffers;
using Hex1b.Layout;
using Hex1b.Widgets;

namespace Hex1b.Nodes;

/// <summary>
/// Provides common clipping logic for layout providers.
/// Handles intersection with parent layout providers automatically.
/// </summary>
public static class LayoutProviderHelper
{
    /// <summary>
    /// Returns true if <paramref name="provider"/> is one of Hex1b's built-in layout providers
    /// whose <c>ClipString</c> delegates directly to <see cref="ClipString"/>.
    /// </summary>
    internal static bool UsesStandardClipping(ILayoutProvider provider)
    {
        if (provider is RectLayoutProvider
            or LayoutNode
            or VStackNode
            or HStackNode
            or ZStackNode
            or BorderNode
            or ScrollPanelNode
            or GridNode
            or WrapPanelNode
            or WindowNode
            or WindowPanelNode
            or DrawerNode
            or AccordionNode
            or MenuNode
            or MenuBarNode
            or MenuPopupNode
            or TabPanelNode
            or RescueNode)
        {
            return true;
        }

        var type = provider.GetType();
        if (type.IsGenericType && type.Assembly == typeof(LayoutProviderHelper).Assembly)
        {
            var definition = type.GetGenericTypeDefinition();
            return definition == typeof(TableNode<>) || definition == typeof(ListNode<>);
        }

        return false;
    }
    /// <summary>
    /// Computes the effective clip rect by intersecting this provider's clip rect
    /// with its parent's clip rect (if any).
    /// </summary>
    public static Rect GetEffectiveClipRect(ILayoutProvider provider)
    {
        var clipRect = provider.ClipRect;

        if (provider.ParentLayoutProvider != null)
        {
            var parentRect = GetEffectiveClipRect(provider.ParentLayoutProvider);
            clipRect = IntersectRects(clipRect, parentRect);
        }

        return clipRect;
    }

    /// <summary>
    /// Determines if a character at the given absolute position should be rendered,
    /// considering both this provider's clip rect and any parent's.
    /// </summary>
    public static bool ShouldRenderAt(ILayoutProvider provider, int x, int y)
    {
        if (provider.ClipMode == ClipMode.Overflow &&
            (provider.ParentLayoutProvider == null || provider.ParentLayoutProvider.ClipMode == ClipMode.Overflow))
            return true;

        var effectiveRect = GetEffectiveClipRect(provider);

        return x >= effectiveRect.X &&
               x < effectiveRect.X + effectiveRect.Width &&
               y >= effectiveRect.Y &&
               y < effectiveRect.Y + effectiveRect.Height;
    }

    /// <summary>
    /// Clips a string to the effective clip rect (intersection of this provider and parent).
    /// </summary>
    public static (int adjustedX, string clippedText) ClipString(ILayoutProvider provider, int x, int y, string text)
    {
        Span<char> scratch = stackalloc char[512];
        char[]? rented = null;
        try
        {
            if (!TryClipToSpan(provider, x, y, text, scratch, out var adjustedX, out var clippedSpan, out rented, out var isUnchanged))
                return (x, "");

            if (isUnchanged)
                return (adjustedX, text);

            return (adjustedX, new string(clippedSpan));
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Clips <paramref name="text"/> into a span without heap allocations whenever possible.
    /// Callers must return <paramref name="rentedBuffer"/> (if non-null) to <see cref="ArrayPool{T}.Shared"/>
    /// after consuming <paramref name="clippedSpan"/>.
    /// </summary>
    internal static bool TryClipToSpan(
        ILayoutProvider provider,
        int x,
        int y,
        string text,
        Span<char> scratchBuffer,
        out int adjustedX,
        out ReadOnlySpan<char> clippedSpan,
        out char[]? rentedBuffer,
        out bool isUnchanged)
    {
        rentedBuffer = null;

        if (provider.ClipMode == ClipMode.Overflow &&
            (provider.ParentLayoutProvider == null || provider.ParentLayoutProvider.ClipMode == ClipMode.Overflow))
        {
            adjustedX = x;
            clippedSpan = text.AsSpan();
            isUnchanged = true;
            return true;
        }

        var effectiveRect = GetEffectiveClipRect(provider);

        // If entire line is outside vertical bounds, return empty
        if (y < effectiveRect.Y || y >= effectiveRect.Y + effectiveRect.Height)
        {
            adjustedX = x;
            clippedSpan = ReadOnlySpan<char>.Empty;
            isUnchanged = false;
            return false;
        }

        var clipLeft = effectiveRect.X;
        var clipRight = effectiveRect.X + effectiveRect.Width;

        // Entirely outside horizontal bounds (based on starting X)
        if (x >= clipRight)
        {
            adjustedX = x;
            clippedSpan = ReadOnlySpan<char>.Empty;
            isUnchanged = false;
            return false;
        }

        // Clip by visible columns (ANSI-aware) so we never cut escape sequences.
        var visibleLength = AnsiString.MeasureVisible(text, out var isPlainAscii);
        if (visibleLength <= 0)
        {
            adjustedX = x;
            clippedSpan = ReadOnlySpan<char>.Empty;
            isUnchanged = false;
            return false;
        }

        var startColumn = Math.Max(0, clipLeft - x);
        var endColumnExclusive = Math.Min(visibleLength, clipRight - x);

        // Entirely left of the clip region, or zero-width slice.
        if (endColumnExclusive <= 0 || endColumnExclusive <= startColumn)
        {
            adjustedX = x;
            clippedSpan = ReadOnlySpan<char>.Empty;
            isUnchanged = false;
            return false;
        }

        // Plain ASCII with complete escape sequences that lies wholly inside the clip region comes
        // back from the slicer exactly as it went in, so skip the slicing and return it as is.
        if (isPlainAscii && startColumn == 0 && endColumnExclusive == visibleLength)
        {
            adjustedX = x;
            clippedSpan = text.AsSpan();
            isUnchanged = true;
            return true;
        }

        var sliceLength = endColumnExclusive - startColumn;

        // Reserve room for paddingBefore (at most 1 column per wide grapheme) + slice + paddingAfter + suffix.
        var trailingSuffix = endColumnExclusive < visibleLength
            ? AnsiString.TrailingEscapeSuffixSpan(text.AsSpan())
            : ReadOnlySpan<char>.Empty;

        var neededCapacity = text.Length + 4 + trailingSuffix.Length;
        Span<char> target = neededCapacity <= scratchBuffer.Length
            ? scratchBuffer
            : (rentedBuffer = ArrayPool<char>.Shared.Rent(neededCapacity));

        DisplayWidth.SliceByDisplayWidthWithAnsiCore(
            text,
            startColumn,
            sliceLength,
            target,
            out var written,
            out _,
            out var paddingBefore,
            out var paddingAfter,
            out var sliceIsUnchanged);

        if (written == 0 && paddingBefore == 0)
        {
            if (rentedBuffer is not null)
            {
                ArrayPool<char>.Shared.Return(rentedBuffer);
                rentedBuffer = null;
            }
            adjustedX = x;
            clippedSpan = ReadOnlySpan<char>.Empty;
            isUnchanged = false;
            return false;
        }

        var suffixToAppend = ReadOnlySpan<char>.Empty;
        if (!trailingSuffix.IsEmpty)
        {
            // Only preserve suffix if the output (including any trailing padding spaces) doesn't already end with it.
            var alreadyEndsWithSuffix = paddingAfter == 0
                && paddingBefore + written >= trailingSuffix.Length
                && target[..written].EndsWith(trailingSuffix, StringComparison.Ordinal);
            if (!alreadyEndsWithSuffix)
                suffixToAppend = trailingSuffix;
        }

        adjustedX = x + startColumn;

        if (sliceIsUnchanged && paddingBefore == 0 && paddingAfter == 0 && suffixToAppend.IsEmpty)
        {
            if (rentedBuffer is not null)
            {
                ArrayPool<char>.Shared.Return(rentedBuffer);
                rentedBuffer = null;
            }
            clippedSpan = text.AsSpan();
            isUnchanged = true;
            return true;
        }

        var totalLength = paddingBefore + written + paddingAfter + suffixToAppend.Length;
        if (totalLength > target.Length)
        {
            var larger = ArrayPool<char>.Shared.Rent(totalLength);
            target[..written].CopyTo(larger.AsSpan(paddingBefore));
            if (rentedBuffer is not null)
                ArrayPool<char>.Shared.Return(rentedBuffer);
            rentedBuffer = larger;
            target = larger;
        }
        else if (paddingBefore > 0)
        {
            target[..written].CopyTo(target.Slice(paddingBefore));
        }

        if (paddingBefore > 0)
            target[..paddingBefore].Fill(' ');

        if (paddingAfter > 0)
            target.Slice(paddingBefore + written, paddingAfter).Fill(' ');

        if (!suffixToAppend.IsEmpty)
            suffixToAppend.CopyTo(target.Slice(paddingBefore + written + paddingAfter));

        clippedSpan = target[..totalLength];
        isUnchanged = false;
        return true;
    }

    /// <summary>
    /// Computes the intersection of two rectangles.
    /// Returns a zero-sized rect if they don't overlap.
    /// </summary>
    private static Rect IntersectRects(Rect a, Rect b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width);
        var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);

        var width = Math.Max(0, right - left);
        var height = Math.Max(0, bottom - top);

        return new Rect(left, top, width, height);
    }
}
