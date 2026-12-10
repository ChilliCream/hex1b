using System.Runtime.InteropServices;

namespace Hex1b;

/// <summary>
/// Multiplexes idle Unix PTY reads and process exit checks on a single dedicated background
/// thread using <c>poll()</c> and a self-pipe wakeup, so callers do not hold ThreadPool
/// worker threads while waiting on open pseudo-terminals.
/// </summary>
internal sealed partial class UnixPtyPoller
{
    private const short POLLIN = 0x0001;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;
    private const short POLLNVAL = 0x0020;

    private static readonly Lazy<UnixPtyPoller> s_shared = new(() => new UnixPtyPoller());

    private readonly object _gate = new();
    private readonly List<PendingRead> _reads = [];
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

    public ValueTask<ReadOnlyMemory<byte>> EnqueueReadAsync(UnixPtyHandle owner, int fd, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || fd < 0)
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);

        var pending = new PendingRead(owner, fd);
        bool added = false;

        lock (_gate)
        {
            if (!owner.IsDisposedForPoller && owner.MasterFileDescriptor == fd)
            {
                _reads.Add(pending);
                added = true;
            }
        }

        if (!added)
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);

        if (ct.CanBeCanceled)
        {
            pending.Registration = ct.Register(static state =>
            {
                var (poller, entry) = ((UnixPtyPoller, PendingRead))state!;
                poller.CancelRead(entry);
            }, (this, pending));
        }

        Wake();
        return new ValueTask<ReadOnlyMemory<byte>>(pending.Tcs.Task);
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
        List<PendingRead>? canceled = null;
        var waitForCycle = false;
        long targetCycle = 0;

        lock (_gate)
        {
            for (var i = _reads.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_reads[i].Owner, owner))
                {
                    canceled ??= [];
                    canceled.Add(_reads[i]);
                    _reads.RemoveAt(i);
                }
            }

            _exitWatchers.Remove(owner);

            if (Environment.CurrentManagedThreadId != _thread.ManagedThreadId && _thread.IsAlive)
            {
                targetCycle = _cycle + 1;
                waitForCycle = true;
            }
        }

        if (canceled is not null)
        {
            foreach (var entry in canceled)
            {
                entry.Registration.Dispose();
                entry.Tcs.TrySetResult(ReadOnlyMemory<byte>.Empty);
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

    private void CancelRead(PendingRead entry)
    {
        bool removed;
        lock (_gate)
        {
            removed = _reads.Remove(entry);
        }

        if (removed)
        {
            entry.Registration.Dispose();
            entry.Tcs.TrySetResult(ReadOnlyMemory<byte>.Empty);
            Wake();
        }
    }

    private void RunLoop()
    {
        var pollFds = new PollFd[16];
        var readSnapshot = new PendingRead[15];
        var exitSnapshot = new UnixPtyHandle[16];
        var orphanSnapshot = new int[16];
        var readBuffer = new byte[4096];
        var lastChildLivenessCheckTick = Environment.TickCount64;

        while (true)
        {
            int readCount;
            int exitCount;
            int orphanCount;

            lock (_gate)
            {
                _cycle++;
                Monitor.PulseAll(_gate);

                readCount = _reads.Count;
                if (readSnapshot.Length < readCount)
                    readSnapshot = new PendingRead[Math.Max(readCount, readSnapshot.Length * 2)];
                _reads.CopyTo(readSnapshot, 0);

                exitCount = _exitWatchers.Count;
                if (exitSnapshot.Length < exitCount)
                    exitSnapshot = new UnixPtyHandle[Math.Max(exitCount, exitSnapshot.Length * 2)];
                _exitWatchers.CopyTo(exitSnapshot, 0);

                orphanCount = _orphanPids.Count;
                if (orphanSnapshot.Length < orphanCount)
                    orphanSnapshot = new int[Math.Max(orphanCount, orphanSnapshot.Length * 2)];
                _orphanPids.CopyTo(orphanSnapshot, 0);
            }

            if (pollFds.Length < readCount + 1)
                pollFds = new PollFd[Math.Max(readCount + 1, pollFds.Length * 2)];

            pollFds[0] = new PollFd { fd = _wakeReadFd, events = POLLIN };
            for (var i = 0; i < readCount; i++)
                pollFds[i + 1] = new PollFd { fd = readSnapshot[i].Fd, events = POLLIN };

            var timeoutMs = (readCount, exitCount, orphanCount) switch
            {
                (0, 0, 0) => -1,
                (_, > 0, _) => 20,
                (_, _, > 0) => 50,
                _ => 100
            };

            var pollResult = Poll(ref pollFds[0], (nuint)(readCount + 1), timeoutMs);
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

            var nowTick = Environment.TickCount64;
            var checkChildLiveness = readCount > 0 && nowTick - lastChildLivenessCheckTick >= 100;
            if (checkChildLiveness)
                lastChildLivenessCheckTick = nowTick;

            for (var i = 0; i < readCount; i++)
            {
                var entry = readSnapshot[i];
                readSnapshot[i] = null!;
                var revents = pollFds[i + 1].revents;

                if ((revents & (POLLIN | POLLHUP | POLLERR)) != 0)
                {
                    if (TryRemoveRead(entry))
                    {
                        entry.Registration.Dispose();
                        var data = entry.Owner.ReadReadyFd(entry.Fd, readBuffer);
                        entry.Tcs.TrySetResult(data);

                        if ((data.IsEmpty || (revents & POLLHUP) != 0) && entry.Owner.TryPollExitNonBlocking())
                            RemoveExitWatcher(entry.Owner);
                    }
                }
                else if ((revents & POLLNVAL) != 0)
                {
                    if (TryRemoveRead(entry))
                    {
                        entry.Registration.Dispose();
                        entry.Tcs.TrySetResult(ReadOnlyMemory<byte>.Empty);
                    }
                }
                else if (checkChildLiveness && !entry.Owner.IsChildAliveForRead())
                {
                    if (TryRemoveRead(entry))
                    {
                        entry.Registration.Dispose();
                        entry.Tcs.TrySetResult(ReadOnlyMemory<byte>.Empty);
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

    private bool TryRemoveRead(PendingRead entry)
    {
        lock (_gate)
        {
            return _reads.Remove(entry);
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

    private sealed class PendingRead(UnixPtyHandle owner, int fd)
    {
        public UnixPtyHandle Owner { get; } = owner;
        public int Fd { get; } = fd;
        public TaskCompletionSource<ReadOnlyMemory<byte>> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration;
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
