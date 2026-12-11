namespace Hex1b;

/// <summary>
/// Describes a hardware terminal cursor request for the current frame.
/// </summary>
/// <param name="X">0-based screen column.</param>
/// <param name="Y">0-based screen row.</param>
/// <param name="Visible">Whether the hardware cursor should be shown.</param>
/// <param name="Shape">Desired cursor shape.</param>
public readonly record struct HardwareCursorRequest(
    int X,
    int Y,
    bool Visible = true,
    CursorShape Shape = CursorShape.Default);
