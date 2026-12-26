namespace Hex1b;

/// <summary>The result of the last find command. Index is -1 when nothing matches.</summary>
internal sealed record Hwt1FindState(long RequestId, int Index, int Count);
