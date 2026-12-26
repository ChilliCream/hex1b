using System.Text;

namespace Hex1b;

internal static class TerminalTextSearch
{
    /// <summary>
    /// Finds literal text without regard to case, in reading order. Matches can span soft-wrapped rows and do not
    /// overlap. Both ends of a match are inclusive.
    /// </summary>
    internal static List<(BufferPosition Start, BufferPosition End)> FindAll(TerminalTextBuffer buffer, string text)
    {
        var matches = new List<(BufferPosition Start, BufferPosition End)>();
        var line = new StringBuilder();
        // The cell that each UTF-16 unit of the line came from.
        var positions = new List<BufferPosition>();
        for (var row = 0; row < buffer.TotalRows; row++)
        {
            for (var column = 0; column < buffer.RowWidth(row); column++)
            {
                var cell = buffer.Cell(row, column);
                if (cell.IsWideWrapPadding)
                    continue;
                var character = cell.Character is null or "\0" or "\uE000" ? " " : cell.Character;
                line.Append(character);
                for (var unit = 0; unit < character.Length; unit++)
                    positions.Add(new(row, column));
            }
            if (row < buffer.TotalRows - 1 && buffer.SoftWrap(row))
                continue;
            var content = line.ToString();
            for (var index = content.IndexOf(text, StringComparison.OrdinalIgnoreCase);
                 index >= 0;
                 index = content.IndexOf(text, index + text.Length, StringComparison.OrdinalIgnoreCase))
                matches.Add((positions[index], positions[index + text.Length - 1]));
            line.Clear();
            positions.Clear();
        }
        return matches;
    }
}
