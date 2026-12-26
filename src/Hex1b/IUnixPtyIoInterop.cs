namespace Hex1b;

internal interface IUnixPtyIoInterop
{
    ValueTask<bool> WaitForWriteAsync(UnixPtyHandle owner, CancellationToken ct);
    nint Write(int fd, ReadOnlySpan<byte> data, out int error);
    int Resize(int fd, int width, int height);
}
