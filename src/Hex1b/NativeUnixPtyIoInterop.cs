using System.Runtime.InteropServices;

namespace Hex1b;

internal sealed partial class NativeUnixPtyIoInterop(int cellPixelWidth = 0, int cellPixelHeight = 0) : IUnixPtyIoInterop
{
    public ValueTask<bool> WaitForWriteAsync(UnixPtyHandle owner, CancellationToken ct)
        => UnixPtyPoller.Shared.WaitForWriteAsync(owner, ct);

    public nint Write(int fd, ReadOnlySpan<byte> data, out int error)
    {
        if (data.IsEmpty)
        {
            error = 0;
            return 0;
        }

        unsafe
        {
            fixed (byte* ptr = data)
            {
                var written = WriteBytes(fd, ptr, (nuint)data.Length);
                error = written < 0 ? Marshal.GetLastPInvokeError() : 0;
                return written;
            }
        }
    }

    public int Resize(int fd, int width, int height)
        => PtyResize(fd, width, height, width * cellPixelWidth, height * cellPixelHeight);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint WriteBytes(int fd, byte* buf, nuint count);

    [LibraryImport("hex1binterop", EntryPoint = "hex1b_resize", SetLastError = true)]
    private static partial int PtyResize(int masterFd, int width, int height, int pixelWidth, int pixelHeight);
}
