namespace Hex1b;

internal readonly record struct ScrollbackEntry(
    long RowId,
    PackedScrollbackRow Packed)
{
    /// <summary>Unpacks a new copy of the row on every read.</summary>
    public ScrollbackRow Row => Packed.Unpack();
}
