namespace VDStream.VirtualDisplay;

public sealed class VddException : Exception
{
    public VddException(string message) : base(message) { }
}

/// <summary>
/// Owns the VDD device handle: keeps virtual monitors alive with a 100 ms heartbeat,
/// watches driver status and exposes add/remove operations.
/// </summary>
public sealed class VddSession : IAsyncDisposable
{
    private readonly AppLog _log;
    private readonly object _sync = new();
    private IntPtr _handle;
    private volatile VddDriverStatus _status = VddDriverStatus.Inaccessible;
    private volatile string? _version;
    private CancellationTokenSource? _cts;
    private Task? _statusTask;
    private Task? _keepAliveTask;
    private int _activeOps;
    private bool _pendingClose;
    private bool _disposed;

    public VddSession(AppLog log)
    {
        _log = log;
    }

    public VddDriverStatus Status => _status;
    public string? Version => _version;

    public void Start()
    {
        lock (_sync)
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
        }

        RefreshStatus(logChanges: true);
        _statusTask = Task.Run(() => StatusLoopAsync(_cts.Token));
        _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(_cts.Token));
    }

    public void RefreshStatus(bool logChanges = false)
    {
        var previous = _status;
        VddDriverStatus current;
        uint problem;
        try
        {
            current = ParsecVdd.QueryDriverStatus(out problem);
        }
        catch (Exception ex)
        {
            _log.Warn($"查询虚拟显示驱动状态失败: {ex.Message}");
            return;
        }

        _status = current;

        if (current == VddDriverStatus.Ok)
        {
            lock (_sync)
            {
                if (!_disposed && !ParsecVdd.IsValidHandle(_handle))
                    OpenHandleLocked();
            }
        }
        else
        {
            lock (_sync)
            {
                _pendingClose = false;
                CloseHandleLocked();
            }
        }

        if (logChanges && current != previous)
        {
            switch (current)
            {
                case VddDriverStatus.Ok:
                    _log.Info($"虚拟显示驱动已就绪{(string.IsNullOrEmpty(_version) ? "" : $" (v{_version})")}");
                    break;
                case VddDriverStatus.NotInstalled:
                    _log.Warn("未检测到虚拟显示驱动（Parsec VDD）。可在控制台点击“安装驱动”，或运行 scripts\\install-driver.bat");
                    break;
                case VddDriverStatus.Disabled:
                    _log.Warn($"虚拟显示驱动已被禁用（问题代码 {problem}），请在设备管理器中启用它");
                    break;
                case VddDriverStatus.DisabledService:
                    _log.Warn("虚拟显示驱动服务被禁用，请在服务中启用 ParsecVDA 相关服务");
                    break;
                case VddDriverStatus.RestartRequired:
                    _log.Warn("虚拟显示驱动已安装，但需要重启 Windows 后才能使用");
                    break;
                default:
                    _log.Warn($"虚拟显示驱动状态异常: {current} (问题代码 {problem})");
                    break;
            }
        }
    }

    public int AddDisplay()
    {
        var handle = AcquireHandleForOperation();
        try
        {
            var index = ParsecVdd.AddDisplay(handle);
            if (index is not int idx || idx < 0 || idx >= 16)
                throw new VddException("虚拟显示驱动没有返回有效的显示器索引（可能已达到数量上限或驱动正忙）");
            _log.Info($"驱动已创建虚拟显示器（index {idx}），等待 Windows 挂载…");
            return idx;
        }
        finally
        {
            ReleaseHandleForOperation();
        }
    }

    public bool RemoveDisplay(int index)
    {
        var handle = AcquireHandleForOperation();
        try
        {
            var ok = ParsecVdd.RemoveDisplay(handle, index);
            if (ok) _log.Info($"驱动已移除虚拟显示器（index {index}）");
            else _log.Warn($"移除虚拟显示器失败（index {index}）");
            return ok;
        }
        finally
        {
            ReleaseHandleForOperation();
        }
    }

    private IntPtr AcquireHandleForOperation()
    {
        lock (_sync)
        {
            if (!_disposed && !_pendingClose && !ParsecVdd.IsValidHandle(_handle) && _status == VddDriverStatus.Ok)
                OpenHandleLocked();

            if (_disposed || _pendingClose || !ParsecVdd.IsValidHandle(_handle))
                throw new VddException(DescribeUnavailable());

            _activeOps++;
            return _handle;
        }
    }

    private void ReleaseHandleForOperation()
    {
        lock (_sync)
        {
            _activeOps = Math.Max(0, _activeOps - 1);
            if (_activeOps == 0 && _pendingClose)
            {
                _pendingClose = false;
                CloseHandleLocked();
            }
        }
    }

    private void OpenHandleLocked()
    {
        var handle = ParsecVdd.OpenDeviceHandle();
        if (!ParsecVdd.IsValidHandle(handle))
        {
            _version = null;
            return;
        }

        _handle = handle;
        try
        {
            _version = ParsecVdd.QueryVersion(handle);
        }
        catch
        {
            _version = null;
        }
    }

    private void CloseHandleLocked()
    {
        if (ParsecVdd.IsValidHandle(_handle) && _activeOps == 0)
        {
            ParsecVdd.CloseDeviceHandle(_handle);
            _handle = IntPtr.Zero;
            _version = null;
        }
        else if (ParsecVdd.IsValidHandle(_handle))
        {
            _pendingClose = true;
        }
    }

    private string DescribeUnavailable() => _status switch
    {
        VddDriverStatus.NotInstalled => "未安装虚拟显示驱动，请先安装 Parsec VDD 驱动",
        VddDriverStatus.Disabled => "虚拟显示驱动已被禁用，请在设备管理器中启用",
        VddDriverStatus.DisabledService => "虚拟显示驱动服务被禁用",
        VddDriverStatus.RestartRequired => "虚拟显示驱动需要重启系统后才能使用",
        VddDriverStatus.Ok => "无法打开虚拟显示驱动设备，请稍后重试",
        _ => $"虚拟显示驱动当前不可用（{_status}）",
    };

    private async Task StatusLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1500, ct).ConfigureAwait(false);
                RefreshStatus(logChanges: true);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                lock (_sync)
                {
                    if (ParsecVdd.IsValidHandle(_handle))
                    {
                        // The driver unplugs all monitors about one second after the last ping.
                        ParsecVdd.Update(_handle);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _cts;
        }

        cts?.Cancel();
        foreach (var task in new[] { _statusTask, _keepAliveTask })
        {
            if (task == null) continue;
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Timed out or cancelled: continue closing the handle.
            }
        }

        lock (_sync)
        {
            _pendingClose = false;
            if (ParsecVdd.IsValidHandle(_handle))
            {
                ParsecVdd.CloseDeviceHandle(_handle);
                _handle = IntPtr.Zero;
            }
            _version = null;
            cts?.Dispose();
            _cts = null;
        }
    }
}
