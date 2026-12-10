namespace Hex1b;

internal interface IUnixPtyIoInterop
{
    int PollWrite(int fd, int timeoutMs, out short revents, out int error);
    nint Write(int fd, ReadOnlySpan<byte> data, out int error);
    int Resize(int fd, int width, int height);
}
