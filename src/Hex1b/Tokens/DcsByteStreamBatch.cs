using System.Buffers;
using System.Security.Cryptography;
using Hex1b.Sixel;

namespace Hex1b.Tokens;

/// <summary>
/// The text and the DCS frames of one chunk. The text can be a slice of the processed input,
/// so this is a ref struct: it cannot be kept after the owner reuses that input.
/// </summary>
internal readonly ref struct DcsByteStreamBatch(
    ReadOnlySpan<byte> textBytes,
    IReadOnlyList<DcsFrameBoundary> frames)
{
    public static DcsByteStreamBatch Empty => new(
        ReadOnlySpan<byte>.Empty,
        Array.Empty<DcsFrameBoundary>());

    public ReadOnlySpan<byte> TextBytes { get; } = textBytes;

    public IReadOnlyList<DcsFrameBoundary> Frames { get; } = frames;
}
