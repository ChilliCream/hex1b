using System.Runtime.InteropServices;

namespace Hex1b;

internal sealed partial class NativeUnixPtyIoInterop(int cellPixelWidth = 0, int cellPixelHeight = 0) : IUnixPtyIoInterop
{
    private const short POLLOUT = 0x0004;

    public int PollWrite(int fd, int timeoutMs, out short revents, out int error)
    {
        var pollFd = new PollFd { fd = fd, events = POLLOUT };
        var result = Poll(ref pollFd, 1, timeoutMs);
        error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
        revents = pollFd.revents;
        return result;
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(ref PollFd fds, nuint nfds, int timeoutMs);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint WriteBytes(int fd, byte* buf, nuint count);

    [LibraryImport("hex1binterop", EntryPoint = "hex1b_resize", SetLastError = true)]
    private static partial int PtyResize(int masterFd, int width, int height, int pixelWidth, int pixelHeight);
}
