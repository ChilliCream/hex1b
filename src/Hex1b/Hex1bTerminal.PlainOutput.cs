using System.Text;
using Hex1b.Tokens;

namespace Hex1b;

public sealed partial class Hex1bTerminal
{
    /// <summary>
    /// Returns the length of the plain output at the start of a chunk: printable ASCII, CR and LF. Unless the
    /// whole chunk is plain, it ends after a CR or LF, so that it never cuts the text token or the grapheme
    /// that the rest of the chunk begins with.
    /// </summary>
    /// <param name="data">The raw workload output.</param>
    /// <param name="tokenCount">The number of tokens that the plain output stands for.</param>
    private int MeasurePlainOutput(ReadOnlySpan<byte> data, out int tokenCount)
    {
        tokenCount = 0;

        // An unfinished code point or sequence from an earlier chunk owns the next bytes.
        if (_dcsByteStreamParser.HasPendingInput || _incompleteSequenceLength != 0 ||
            _pendingUtf8OutputLength != 0 || _discardingProgramStatus)
            return 0;

        var length = 0;
        while (length < data.Length)
        {
            var rest = data[length..];
            var textLength = rest.IndexOfAnyExceptInRange((byte)' ', (byte)'~');
            if (textLength < 0)
            {
                tokenCount++;
                return data.Length;
            }
            if (rest[textLength] != '\r' && rest[textLength] != '\n')
                break;
            tokenCount += textLength == 0 ? 1 : 2;
            length += textLength + 1;
        }
        return length;
    }

    /// <summary>
    /// Applies plain output with the functions its tokens lead to, without creating the tokens.
    /// Called under _bufferLock as the first part of a batch.
    /// </summary>
    /// <returns>The tokens of the batch that are still to be applied.</returns>
    private IReadOnlyList<AnsiToken> ApplyPlainOutput(ReadOnlySpan<byte> output, IReadOnlyList<AnsiToken> following)
    {
        if (output.IsEmpty)
            return following;

        // A capture publishes the tokens of the whole batch. It can attach until the lock is taken.
        if (_captures is not null)
        {
            var tokens = new List<AnsiToken>();
            AnsiTokenizer.TokenizeWithoutDcs(Encoding.ASCII.GetString(output), tokens);
            tokens.AddRange(following);
            return tokens;
        }

        Span<char> buffer = stackalloc char[256];
        while (!output.IsEmpty)
        {
            if (_disposed)
                return [];

            var cursorXBefore = _cursorX;
            var cursorYBefore = _cursorY;
            var chunk = output[..Math.Min(output.Length, buffer.Length)];
            var length = chunk.IndexOfAny((byte)'\r', (byte)'\n');
            bool applied;
            if (length == 0)
            {
                length = 1;
                applied = ApplyControlCharacter(output[0] == '\n'
                    ? ControlCharacterToken.LineFeed : ControlCharacterToken.CarriageReturn, impacts: null);
            }
            else
            {
                length = length < 0 ? chunk.Length : length;
                var text = chunk[..length];
                applied = CanWritePlainText()
                    ? WritePlainText(buffer[..Encoding.ASCII.GetChars(text, buffer)])
                    : ApplyTextToken(new TextToken(Encoding.ASCII.GetString(text)), impacts: null);
            }

            if (!applied)
            {
                RestoreValidCursorAfterAbortedScroll(cursorXBefore, cursorYBefore);
                return [];
            }
            output = output[length..];
        }
        return following;
    }
}
