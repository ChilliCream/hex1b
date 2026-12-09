using System.Runtime.InteropServices;
using System.Globalization;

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

    public UnixPtyHandle(TimeSpan? startupTimeout = null)
        : this(startupTimeout ?? UnixPtyStartupOptions.DefaultTimeout, TimeProvider.System, new NativeUnixPtyStartupInterop())
    {
    }

    internal UnixPtyHandle(TimeSpan startupTimeout, TimeProvider timeProvider, IUnixPtyStartupInterop startupInterop)
    {
        _startupTimeout = UnixPtyStartupOptions.ValidateTimeout(startupTimeout);
        _timeProvider = timeProvider;
        _startupInterop = startupInterop;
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
        if (_masterFd < 0 || _disposed || data.IsEmpty)
            return ValueTask.CompletedTask;
        
        try
        {
            var buffer = data.ToArray();
            nint remaining = buffer.Length;
            nint offset = 0;
            
            while (remaining > 0)
            {
                nint written = write(_masterFd, buffer, offset, remaining);
                if (written < 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    if (errno == 4) continue; // EINTR
                    break;
                }
                offset += written;
                remaining -= written;
            }
        }
        catch
        {
            // Write error - ignore
        }
        
        return ValueTask.CompletedTask;
    }
    
    public void Resize(int width, int height)
    {
        if (_masterFd < 0 || _disposed)
            return;
        
        pty_resize(_masterFd, width, height);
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

            if (handles.MasterFd >= 0 || handles.ChildPid > 0)
                _startupInterop.Abort(handles);

            _exitTcs.TrySetResult(-1);
        }
        finally
        {
            _lifetimeCancellation.Dispose();
        }
    }

    // === P/Invoke declarations ===
    
    [LibraryImport("hex1binterop", EntryPoint = "hex1b_wait", SetLastError = true)]
    private static partial int pty_wait(int pid, int timeoutMs, out int status);
    
    [LibraryImport("hex1binterop", EntryPoint = "hex1b_resize", SetLastError = true)]
    private static partial int pty_resize(int masterFd, int width, int height);
    
    private const short POLLIN = 0x0001;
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
    
    private static nint write(int fd, byte[] buf, nint offset, nint count)
    {
        unsafe
        {
            fixed (byte* ptr = buf)
            {
                return writePtr(fd, ptr + offset, (nuint)count);
            }
        }
    }
    
    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint writePtr(int fd, byte* buf, nuint count);
    
    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int KillProcess(int pid, int sig);
}
