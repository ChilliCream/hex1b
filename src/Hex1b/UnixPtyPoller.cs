using System.Runtime.InteropServices;

namespace Hex1b;

/// <summary>
/// Multiplexes Unix PTY reads, write readiness and process exit checks on a dedicated background
/// thread using <c>poll()</c> and a self-pipe wakeup, so callers do not hold ThreadPool
/// worker threads while waiting on open pseudo-terminals. It reads ahead into the bounded
/// buffer of each handle, so output keeps flowing while a terminal applies the previous batch.
/// </summary>
internal sealed partial class UnixPtyPoller
{
    private const short POLLIN = 0x0001;
    private const short POLLOUT = 0x0004;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;
    private const short POLLNVAL = 0x0020;

    private static readonly Lazy<UnixPtyPoller> s_shared = new(() => new UnixPtyPoller());

    private readonly object _gate = new();
    private readonly List<UnixPtyHandle> _readers = [];
    private readonly Dictionary<UnixPtyHandle, TaskCompletionSource<bool>> _writers = [];
    private readonly HashSet<UnixPtyHandle> _exitWatchers = [];
    private readonly List<int> _orphanPids = [];
    private readonly int _wakeReadFd;
    private readonly int _wakeWriteFd;
    private readonly Thread _thread;
    private long _cycle;

    public static UnixPtyPoller Shared => s_shared.Value;

    private UnixPtyPoller()
    {
        if (CreateWakeupPipe(out _wakeReadFd, out _wakeWriteFd) < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"Failed to create Unix PTY poller wakeup pipe (errno {errno}).");
        }

        _thread = new Thread(RunLoop)
        {
            Name = "Hex1b Unix PTY Poller",
            IsBackground = true
        };
        _thread.Start();
    }

    public void RegisterReader(UnixPtyHandle owner)
    {
        lock (_gate)
        {
            if (owner.IsDisposedForPoller)
                return;
            _readers.Add(owner);
        }

        Wake();
    }

    public async ValueTask<bool> WaitForWriteAsync(UnixPtyHandle owner, CancellationToken ct)
    {
        if (!owner.TryUsePoller())
            return false;

        var writable = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (owner.IsDisposedForPoller)
                return false;
            _writers.Add(owner, writable);
        }

        Wake();
        try
        {
            // Cancel the async TCS itself so disposal cannot run a writer continuation inline.
            using var registration = ct.UnsafeRegister(static (state, token) =>
                ((TaskCompletionSource<bool>)state!).TrySetCanceled(token), writable);
            return await writable.Task.ConfigureAwait(false);
        }
        finally
        {
            bool removed;
            lock (_gate)
            {
                removed = _writers.Remove(owner);
            }
            if (removed)
                Wake();
        }
    }

    public void RegisterExitWatcher(UnixPtyHandle owner)
    {
        bool added;
        lock (_gate)
        {
            added = !owner.IsDisposedForPoller && _exitWatchers.Add(owner);
        }

        if (added)
            Wake();
    }

    public void RegisterOrphanPid(int pid)
    {
        bool added = false;
        if (pid > 0)
        {
            lock (_gate)
            {
                if (!_orphanPids.Contains(pid))
                {
                    _orphanPids.Add(pid);
                    added = true;
                }
            }
        }

        if (added)
            Wake();
    }

    public void UnregisterHandle(UnixPtyHandle owner)
    {
        var waitForCycle = false;
        long targetCycle = 0;

        lock (_gate)
        {
            _readers.Remove(owner);
            if (_writers.Remove(owner, out var writable))
                writable.TrySetResult(false);
            _exitWatchers.Remove(owner);

            if (Environment.CurrentManagedThreadId != _thread.ManagedThreadId && _thread.IsAlive)
            {
                targetCycle = _cycle + 1;
                waitForCycle = true;
            }
        }

        if (waitForCycle)
        {
            Wake();
            lock (_gate)
            {
                // Wait until the poller completes its current poll() and starts a fresh
                // snapshot that no longer contains owner's descriptors.
                while (_cycle < targetCycle && _thread.IsAlive)
                    Monitor.Wait(_gate);
            }
        }
    }

    public void Wake()
    {
        byte signal = 1;
        unsafe
        {
            while (true)
            {
                var written = WriteBytes(_wakeWriteFd, &signal, 1);
                if (written >= 0)
                    return;

                var errno = Marshal.GetLastPInvokeError();
                if (errno == 4) // EINTR
                    continue;

                return; // EAGAIN means pipe already has pending wakeup byte(s).
            }
        }
    }

    private void RunLoop()
    {
        var pollFds = new PollFd[16];
        var readSnapshot = new UnixPtyHandle[15];
        var writeSnapshot = new KeyValuePair<UnixPtyHandle, TaskCompletionSource<bool>>[16];
        var exitSnapshot = new UnixPtyHandle[16];
        var orphanSnapshot = new int[16];
        var lastChildLivenessCheckTick = Environment.TickCount64;

        while (true)
        {
            int readCount;
            int writeCount;
            int exitCount;
            int orphanCount;
            var drainingAfterExit = false;

            lock (_gate)
            {
                _cycle++;
                Monitor.PulseAll(_gate);

                if (readSnapshot.Length < _readers.Count)
                    readSnapshot = new UnixPtyHandle[Math.Max(_readers.Count, readSnapshot.Length * 2)];
                if (writeSnapshot.Length < _writers.Count)
                    writeSnapshot = new KeyValuePair<UnixPtyHandle, TaskCompletionSource<bool>>[Math.Max(_writers.Count, writeSnapshot.Length * 2)];
                var fdCount = _readers.Count + _writers.Count + 1;
                if (pollFds.Length < fdCount)
                    pollFds = new PollFd[Math.Max(fdCount, pollFds.Length * 2)];
                readCount = 0;
                foreach (var reader in _readers)
                {
                    // A full buffer supplies fd -1: poll ignores it, but we can still reap the child.
                    var fd = reader.PollFileDescriptor;
                    readSnapshot[readCount++] = reader;
                    pollFds[readCount] = new PollFd { fd = fd, events = POLLIN };
                    drainingAfterExit |= fd >= 0 && reader.IsDrainingAfterExit;
                }

                // Write readiness is independent of the read buffer and must work without a reader.
                writeCount = 0;
                foreach (var writer in _writers)
                {
                    writeSnapshot[writeCount++] = writer;
                    pollFds[readCount + writeCount] = new PollFd { fd = writer.Key.MasterFileDescriptor, events = POLLOUT };
                }

                exitCount = _exitWatchers.Count;
                if (exitSnapshot.Length < exitCount)
                    exitSnapshot = new UnixPtyHandle[Math.Max(exitCount, exitSnapshot.Length * 2)];
                _exitWatchers.CopyTo(exitSnapshot, 0);

                orphanCount = _orphanPids.Count;
                if (orphanSnapshot.Length < orphanCount)
                    orphanSnapshot = new int[Math.Max(orphanCount, orphanSnapshot.Length * 2)];
                _orphanPids.CopyTo(orphanSnapshot, 0);
            }

            pollFds[0] = new PollFd { fd = _wakeReadFd, events = POLLIN };

            var timeoutMs = (readCount, exitCount, orphanCount) switch
            {
                (0, 0, 0) => -1,
                (_, > 0, _) => 20,
                (_, _, > 0) => 50,
                _ => 100
            };

            var nowTick = Environment.TickCount64;
            if (readCount > 0 && nowTick - lastChildLivenessCheckTick >= 100)
            {
                lastChildLivenessCheckTick = nowTick;
                // Check exit before polling so the readiness snapshot includes the child's last writes.
                for (var i = 0; i < readCount; i++)
                {
                    var reader = readSnapshot[i];
                    reader.PollChildExitForRead();
                    drainingAfterExit |= pollFds[i + 1].fd >= 0 && reader.IsDrainingAfterExit;
                }
            }

            // Drain queued bytes without waiting for descendants to produce more.
            var pollResult = Poll(ref pollFds[0], (nuint)(readCount + writeCount + 1), drainingAfterExit ? 0 : timeoutMs);
            if (pollResult < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno == 4) // EINTR
                    continue;

                Thread.Sleep(5);
                continue;
            }

            if ((pollFds[0].revents & POLLIN) != 0)
                DrainWakeupPipe();

            for (var i = 0; i < readCount; i++)
            {
                var owner = readSnapshot[i];
                readSnapshot[i] = null!;
                var fd = pollFds[i + 1].fd;
                var revents = pollFds[i + 1].revents;

                if ((revents & POLLNVAL) != 0)
                {
                    owner.EndOutput();
                    RemoveReader(owner);
                    continue;
                }

                // After exit, probe even without POLLIN: a descendant can hold an empty slave open.
                if (fd >= 0 && ((revents & (POLLIN | POLLHUP | POLLERR)) != 0 || owner.IsDrainingAfterExit))
                {
                    var open = owner.ReadReadyFd(fd);
                    if (!open)
                        RemoveReader(owner);

                    if ((!open || (revents & POLLHUP) != 0) && owner.TryPollExitNonBlocking())
                        RemoveExitWatcher(owner);
                }
            }

            for (var i = 0; i < writeCount; i++)
            {
                var (owner, writable) = writeSnapshot[i];
                writeSnapshot[i] = default;
                var revents = pollFds[readCount + i + 1].revents;
                if ((revents & (POLLOUT | POLLHUP | POLLERR | POLLNVAL)) == 0)
                    continue;

                lock (_gate)
                {
                    // A canceled waiter may have been replaced since we took the snapshot.
                    if (_writers.TryGetValue(owner, out var current) && current == writable)
                    {
                        _writers.Remove(owner);
                        writable.TrySetResult((revents & (POLLHUP | POLLERR | POLLNVAL)) == 0);
                    }
                }
            }

            for (var i = 0; i < exitCount; i++)
            {
                var owner = exitSnapshot[i];
                exitSnapshot[i] = null!;
                if (owner.TryPollExitNonBlocking())
                    RemoveExitWatcher(owner);
            }

            for (var i = 0; i < orphanCount; i++)
            {
                var pid = orphanSnapshot[i];
                var result = pty_wait(pid, 0, out _);
                if (result == 0 || (result < 0 && Marshal.GetLastPInvokeError() != 4))
                {
                    lock (_gate)
                    {
                        _orphanPids.Remove(pid);
                    }
                }
            }
        }
    }

    private void RemoveReader(UnixPtyHandle owner)
    {
        lock (_gate)
        {
            _readers.Remove(owner);
        }
    }

    private void RemoveExitWatcher(UnixPtyHandle owner)
    {
        lock (_gate)
        {
            _exitWatchers.Remove(owner);
        }
    }

    private void DrainWakeupPipe()
    {
        Span<byte> sink = stackalloc byte[64];
        unsafe
        {
            fixed (byte* ptr = sink)
            {
                while (true)
                {
                    var count = ReadBytes(_wakeReadFd, ptr, (nuint)sink.Length);
                    if (count <= 0)
                    {
                        if (count < 0 && Marshal.GetLastPInvokeError() == 4) // EINTR
                            continue;
                        return;
                    }
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [LibraryImport("hex1binterop", EntryPoint = "hex1b_create_wakeup_pipe", SetLastError = true)]
    private static partial int CreateWakeupPipe(out int readFd, out int writeFd);

    [LibraryImport("hex1binterop", EntryPoint = "hex1b_wait", SetLastError = true)]
    private static partial int pty_wait(int pid, int timeoutMs, out int status);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(ref PollFd fds, nuint nfds, int timeoutMs);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static unsafe partial nint ReadBytes(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint WriteBytes(int fd, byte* buf, nuint count);
}
