using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Hex1b;

/// <summary>
/// Unix (Linux/macOS) PTY implementation using native library.
/// Uses proper setsid/TIOCSCTTY for controlling terminal setup,
/// which is required for programs like tmux and screen to work correctly.
/// </summary>
internal sealed partial class UnixPtyHandle : IPtyHandle
{
    private volatile int _masterFd = -1;
    private volatile int _childPid = -1;
    private volatile bool _disposed;
    private readonly object _lifecycleLock = new();
    private readonly object _readLock = new();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly TimeSpan _startupTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly IUnixPtyStartupInterop _startupInterop;
    private readonly IUnixPtyIoInterop _ioInterop;
    private int _activeFdUsers;
    private Task? _startupTask;
    private Task? _disposeTask;
    private int? _exitStatus;
    private bool _childReaped;
    private volatile bool _pollerUsed;
    private readonly TaskCompletionSource<int> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] _readBuffer = new byte[4096];
    
    public int ProcessId => _childPid;
    internal int MasterFileDescriptor => _masterFd;
    internal bool IsDisposedForPoller => _disposed;

    public UnixPtyHandle(TimeSpan? startupTimeout = null, int cellPixelWidth = 0, int cellPixelHeight = 0)
        : this(startupTimeout ?? UnixPtyStartupOptions.DefaultTimeout, TimeProvider.System,
            new NativeUnixPtyStartupInterop(cellPixelWidth, cellPixelHeight),
            new NativeUnixPtyIoInterop(cellPixelWidth, cellPixelHeight))
    {
    }

    internal UnixPtyHandle(TimeSpan startupTimeout, TimeProvider timeProvider, IUnixPtyStartupInterop startupInterop)
        : this(startupTimeout, timeProvider, startupInterop, new NativeUnixPtyIoInterop())
    {
    }

    internal UnixPtyHandle(
        TimeSpan startupTimeout,
        TimeProvider timeProvider,
        IUnixPtyStartupInterop startupInterop,
        IUnixPtyIoInterop ioInterop)
    {
        _startupTimeout = UnixPtyStartupOptions.ValidateTimeout(startupTimeout);
        _timeProvider = timeProvider;
        _startupInterop = startupInterop;
        _ioInterop = ioInterop;
    }
    
    public Task StartAsync(
        string fileName,
        string[] arguments,
        string? workingDirectory,
        Dictionary<string, string> environment,
        int width,
        int height,
        CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_startupTask is not null)
                throw new InvalidOperationException("The Unix PTY has already been started.");
            return _startupTask = StartCoreAsync(fileName, arguments, workingDirectory, environment, width, height, ct);
        }
    }

    private async Task StartCoreAsync(string fileName, string[] arguments, string? workingDirectory,
        Dictionary<string, string> environment, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCancellation.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        _startupInterop.ValidateLibrary();
        string resolvedPath = ResolveExecutablePath(fileName);
        var cwd = workingDirectory ?? Environment.CurrentDirectory;
        if (cwd.Contains('\0'))
            throw new ArgumentException("The working directory must not contain a NUL character.", nameof(workingDirectory));
        
        // Pass a complete, null-terminated environment without mutating the hosting process.
        var envp = new string[environment.Count + 1];
        var environmentIndex = 0;
        foreach (var (key, value) in environment)
        {
            if (key.Length == 0 || key.Contains('=') || key.Contains('\0') || value.Contains('\0'))
                throw new ArgumentException("Environment names and values must be valid execve strings.", nameof(environment));
            envp[environmentIndex++] = $"{key}={value}";
        }

        try
        {
            await Task.Run(() => StartAndConfirm(resolvedPath, arguments, cwd, envp, width, height, cancellation.Token),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    private void StartAndConfirm(string executable, string[] arguments, string cwd, string[] environment,
        int width, int height, CancellationToken ct)
    {
        UnixPtyStartupHandles? pending = null;
        var state = new UnixPtyStartupState();
        var startedAt = _timeProvider.GetTimestamp();
        try
        {
            ct.ThrowIfCancellationRequested();
            pending = _startupInterop.Begin(executable, arguments, cwd, environment, width, height);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var elapsed = _timeProvider.GetElapsedTime(startedAt);
                ThrowIfStartupExpired(executable, cwd, elapsed, state);
                var pollMilliseconds = _startupTimeout == Timeout.InfiniteTimeSpan
                    ? 50
                    : (int)Math.Min(50, Math.Ceiling((_startupTimeout - elapsed).TotalMilliseconds));
                var result = _startupInterop.Poll(pending.Value.StartupFd, pollMilliseconds, ref state, out var stage, out var error);
                if (result < 0)
                    throw NativeUnixPtyStartupInterop.CreateStartupException(executable, cwd, stage, error);

                if (result != 0)
                    continue;

                ct.ThrowIfCancellationRequested();
                ThrowIfStartupExpired(executable, cwd, _timeProvider.GetElapsedTime(startedAt), state);
                var startupFd = pending.Value.StartupFd;
                pending = pending.Value with { StartupFd = -1 };
                _startupInterop.CloseStartup(startupFd);
                lock (_lifecycleLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    ct.ThrowIfCancellationRequested();
                    _masterFd = pending.Value.MasterFd;
                    _childPid = pending.Value.ChildPid;
                    pending = null;
                }
                return;
            }
        }
        catch (Exception failure)
        {
            if (pending is { } handles)
            {
                try
                {
                    _startupInterop.Abort(handles);
                }
                catch (Exception cleanupFailure)
                {
                    if (cleanupFailure is Win32Exception ex &&
                        handles.ChildPid > 0 &&
                        IsTimeoutError(ex) &&
                        !OperatingSystem.IsWindows())
                    {
                        UnixPtyPoller.Shared.RegisterOrphanPid(handles.ChildPid);
                    }

                    throw new AggregateException("Unix PTY startup failed and child cleanup also failed.", failure, cleanupFailure);
                }
                if (failure is TimeoutException)
                {
                    throw new TimeoutException(
                        failure.Message + " The child was terminated if still running and reaped.", failure);
                }
            }
            throw;
        }
    }

    private void ThrowIfStartupExpired(string executable, string cwd, TimeSpan elapsed, UnixPtyStartupState state)
    {
        if (_startupTimeout == Timeout.InfiniteTimeSpan || elapsed < _startupTimeout)
            return;
        var checkpoint = state.Ready == 0
            ? "No pre-exec confirmation was received."
            : "Pre-exec confirmation was received, but exec completion was not confirmed.";
        throw new TimeoutException(
            $"Unix PTY startup handshake for '{executable}' in working directory '{cwd}' exceeded the configured timeout " +
            $"of {_startupTimeout.TotalSeconds.ToString("G", CultureInfo.InvariantCulture)} seconds " +
            $"(elapsed {elapsed.TotalSeconds.ToString("G", CultureInfo.InvariantCulture)} seconds). {checkpoint} " +
            "Configure UnixPtyStartupTimeout to change this limit.");
    }
    
    private static string ResolveExecutablePath(string fileName)
    {
        if (fileName.Contains('/'))
        {
            return Path.GetFullPath(fileName);
        }
        
        var pathEnv = System.Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(':'))
        {
            var fullPath = Path.Combine(dir, fileName);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }
        
        return fileName;
    }
    
    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);

        int fd;
        lock (_readLock)
        {
            fd = _masterFd;
            if (fd < 0 || _disposed)
                return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);

            // Non-blocking check avoids bouncing ready PTY data through the background poller.
            var pollFd = new PollFd { fd = fd, events = POLLIN };
            int result = poll(ref pollFd, 1, 0);
            if (result < 0)
            {
                if (Marshal.GetLastPInvokeError() != 4) // !EINTR
                    return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
            }
            else if (result > 0)
            {
                if ((pollFd.revents & (POLLIN | POLLHUP | POLLERR)) != 0)
                    return ValueTask.FromResult(ReadReadyFdLocked(fd, _readBuffer));

                // POLLNVAL: the descriptor is not open.
                return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
            }
            else if (!IsChildRunning(_childPid))
            {
                return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
            }

            _pollerUsed = true;
        }

        return UnixPtyPoller.Shared.EnqueueReadAsync(this, fd, ct);
    }

    internal ReadOnlyMemory<byte> ReadReadyFd(int expectedFd, byte[] buffer)
    {
        lock (_readLock)
        {
            if (_disposed || _masterFd != expectedFd || expectedFd < 0)
                return ReadOnlyMemory<byte>.Empty;

            return ReadReadyFdLocked(expectedFd, buffer);
        }
    }

    internal bool IsChildAliveForRead()
        => !_disposed && IsChildRunning(_childPid);

    private static ReadOnlyMemory<byte> ReadReadyFdLocked(int fd, byte[] buffer)
    {
        while (true)
        {
            nint bytesRead = read(fd, buffer, (nuint)buffer.Length);
            if (bytesRead < 0)
            {
                if (Marshal.GetLastPInvokeError() == 4) // EINTR
                    continue;
                return ReadOnlyMemory<byte>.Empty;
            }

            if (bytesRead == 0)
                return ReadOnlyMemory<byte>.Empty;

            var resultBuf = new byte[bytesRead];
            Array.Copy(buffer, resultBuf, (int)bytesRead);
            return new ReadOnlyMemory<byte>(resultBuf);
        }
    }
    
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromCanceled(ct);

        if (data.IsEmpty || _disposed || _masterFd < 0)
            return ValueTask.CompletedTask;

        if (!TryAcquireMasterFd(out var fd))
            return ValueTask.CompletedTask;

        var offset = 0;
        bool stop;
        try
        {
            stop = TryWriteAvailable(fd, data.Span, ref offset, ct);
        }
        finally
        {
            ReleaseMasterFd();
        }

        if (ct.IsCancellationRequested && offset < data.Length)
            return ValueTask.FromCanceled(ct);

        if (stop || offset >= data.Length || _disposed)
            return ValueTask.CompletedTask;

        return new ValueTask(WriteSlowAsync(data, offset, ct));
    }

    private bool TryWriteAvailable(int fd, ReadOnlySpan<byte> data, ref int offset, CancellationToken ct)
    {
        while (offset < data.Length && !_disposed && !ct.IsCancellationRequested)
        {
            var pollResult = _ioInterop.PollWrite(fd, 0, out var revents, out var pollErr);
            if (pollResult < 0)
            {
                if (pollErr == 4) // EINTR
                    continue;
                return true;
            }

            if (pollResult == 0)
                return false;

            if ((revents & POLLOUT) == 0)
                return true;

            var written = _ioInterop.Write(fd, data[offset..], out var writeErr);
            if (written < 0)
            {
                if (writeErr == 4) // EINTR
                    continue;
                if (IsWouldBlock(writeErr))
                    return false;
                return true;
            }

            if (written == 0)
                return true;

            offset += (int)written;
        }

        return true;
    }

    private async Task WriteSlowAsync(ReadOnlyMemory<byte> data, int offset, CancellationToken ct)
    {
        CancellationTokenSource? linked = null;
        try
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            if (_disposed)
                return;

            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCancellation.Token);

            while (offset < data.Length && !_disposed)
            {
                try
                {
                    await Task.Delay(5, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (OperationCanceledException) when (_disposed || _lifetimeCancellation.IsCancellationRequested)
                {
                    return;
                }

                if (!TryAcquireMasterFd(out var fd))
                    return;

                bool stop;
                try
                {
                    stop = TryWriteAvailable(fd, data.Span, ref offset, ct);
                }
                finally
                {
                    ReleaseMasterFd();
                }

                if (ct.IsCancellationRequested && offset < data.Length)
                    throw new OperationCanceledException(ct);

                if (stop)
                    return;
            }
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // _lifetimeCancellation was already disposed during teardown.
        }
        finally
        {
            linked?.Dispose();
        }
    }

    private static bool IsWouldBlock(int error)
        => error == (OperatingSystem.IsMacOS() ? 35 : 11);

    public void Resize(int width, int height)
    {
        if (!TryAcquireMasterFd(out var fd))
            return;

        try
        {
            _ioInterop.Resize(fd, width, height);
        }
        finally
        {
            ReleaseMasterFd();
        }
    }

    private bool TryAcquireMasterFd(out int fd)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _masterFd < 0)
            {
                fd = -1;
                return false;
            }

            fd = _masterFd;
            _activeFdUsers++;
            return true;
        }
    }

    private void ReleaseMasterFd()
    {
        lock (_lifecycleLock)
        {
            _activeFdUsers--;
            if (_activeFdUsers == 0 && _disposed)
                Monitor.PulseAll(_lifecycleLock);
        }
    }
    
    public void Kill(int signal = 15)
    {
        bool wakePoller;
        lock (_lifecycleLock)
        {
            if (_childPid > 0 && !_childReaped)
                _ = KillProcess(_childPid, signal);
            wakePoller = _pollerUsed;
        }

        if (wakePoller)
            UnixPtyPoller.Shared.Wake();
    }
    
    private static bool IsChildRunning(int pid)
    {
        return pid > 0 && KillProcess(pid, 0) == 0;
    }
    
    public async Task<int> WaitForExitAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return -1;

        if (TryPollExitNonBlocking() || _exitTcs.Task.IsCompleted)
            return await _exitTcs.Task.ConfigureAwait(false);

        lock (_lifecycleLock)
        {
            _pollerUsed = true;
        }

        UnixPtyPoller.Shared.RegisterExitWatcher(this);
        return await _exitTcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    internal bool TryPollExitNonBlocking()
    {
        lock (_lifecycleLock)
        {
            if (_exitStatus is { } exitStatus)
            {
                _exitTcs.TrySetResult(exitStatus);
                return true;
            }

            if (_childPid <= 0)
            {
                _exitTcs.TrySetResult(-1);
                return true;
            }

            var result = pty_wait(_childPid, 0, out var status);
            if (result == 0)
            {
                _childReaped = true;
                _exitStatus = status;
                _exitTcs.TrySetResult(status);
                return true;
            }

            if (result < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 4) // EINTR
                    return false;
                if (error == 10) // ECHILD: another owner has already reaped it.
                    _childReaped = true;
                _exitTcs.TrySetResult(-1);
                return true;
            }

            return false;
        }
    }
    
    public ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                _disposeTask = Task.Run(DisposeCoreAsync);
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            _lifetimeCancellation.Cancel();
            if (_startupTask is not null)
                await _startupTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            UnixPtyStartupHandles handles;
            bool pollerUsed;
            lock (_lifecycleLock)
            {
                handles = new(_masterFd, _childReaped ? -1 : _childPid, -1);
                _masterFd = -1;
                _childPid = -1;
                pollerUsed = _pollerUsed;
            }

            // Wait for any in-flight non-blocking fast-path read to exit before checking
            // _pollerUsed again or closing masterFd.
            lock (_readLock)
            {
                pollerUsed = pollerUsed || _pollerUsed;
            }

            if (pollerUsed)
                UnixPtyPoller.Shared.UnregisterHandle(this);

            lock (_lifecycleLock)
            {
                while (_activeFdUsers > 0)
                    Monitor.Wait(_lifecycleLock);
            }

            if (handles.MasterFd >= 0 || handles.ChildPid > 0)
            {
                try
                {
                    _startupInterop.Abort(handles);
                }
                catch (Win32Exception ex) when (handles.ChildPid > 0 && IsTimeoutError(ex))
                {
                    if (!OperatingSystem.IsWindows())
                        UnixPtyPoller.Shared.RegisterOrphanPid(handles.ChildPid);
                }
            }
        }
        finally
        {
            _exitTcs.TrySetResult(-1);
            _lifetimeCancellation.Dispose();
        }
    }

    private static bool IsTimeoutError(Win32Exception ex)
        => ex.NativeErrorCode == (OperatingSystem.IsMacOS() ? 60 : 110);

    // === P/Invoke declarations ===
    
    [LibraryImport("hex1binterop", EntryPoint = "hex1b_wait", SetLastError = true)]
    private static partial int pty_wait(int pid, int timeoutMs, out int status);

    private const short POLLIN = 0x0001;
    private const short POLLOUT = 0x0004;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int poll(ref PollFd fds, nuint nfds, int timeoutMs);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint read(int fd, byte[] buf, nuint count);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int KillProcess(int pid, int sig);
}
