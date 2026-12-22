using System.Buffers.Binary;
using System.Text.Json;
using VDStream.Streaming;
using VDStream.VirtualDisplay;
using VDStream.Web;

namespace VDStream;

/// <summary>
/// Orchestrates the virtual display lifecycle, the capture pipeline and connected viewers.
/// All mutating operations are serialized through <see cref="_gate"/>; event handlers from
/// the ffmpeg reader thread never block on it.
/// </summary>
public sealed class StreamCoordinator : IAsyncDisposable
{
    private const int IdleStopDelayMs = 8000;

    private readonly AppLog _log;
    private readonly ConfigStore _configStore;
    private readonly DisplayService _displays;
    private readonly VddSession _vdd;
    private readonly FfmpegInfo _ffmpeg;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AppSettings Settings { get; }
    public int Port => Settings.Port;
    public AccessControl Access { get; } = new();
    /// <summary>Current stream target (virtual display or a physical display in test mode), or null.</summary>
    public DisplayInfo? CurrentTarget => _target;
    public ViewerHub Hub { get; }

    private CapturePipeline? _pipeline;
    private DisplayInfo? _target;
    private string? _targetDevice;
    private string _targetKind = "none";
    private volatile string _lifecycle = "idle";
    private volatile string? _streamError;
    private volatile string _streamMessage = "";
    private DateTime? _pipelineStartedUtc;
    private int _restartAttempts;
    private int? _createdIndex;
    private CancellationTokenSource? _idleCts;
    private volatile bool _disposed;

    private readonly object _statsLock = new();
    private long _statFrames;
    private long _statBytes;
    private DateTime _statWindowStart = DateTime.UtcNow;
    private double _statFps;
    private double _statMbps;

    public StreamCoordinator(AppLog log, ConfigStore configStore, AppSettings settings, DisplayService displays,
        VddSession vdd, FfmpegInfo ffmpeg)
    {
        _log = log;
        _configStore = configStore;
        Settings = settings;
        _displays = displays;
        _vdd = vdd;
        _ffmpeg = ffmpeg;
        Hub = new ViewerHub(log);
        Hub.ViewerCountChanged += OnViewerCountChanged;
    }

    // ---------------------------------------------------------------------
    // Public operations
    // ---------------------------------------------------------------------

    public async Task<object> AddVirtualDisplayAsync(int? width, int? height, int? hz)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) throw new InvalidOperationException("服务正在关闭");

            var status = _vdd.Status;
            if (status != VddDriverStatus.Ok)
            {
                // The driver may have just been installed by the user.
                _vdd.RefreshStatus(false);
                status = _vdd.Status;
            }
            if (status != VddDriverStatus.Ok)
                throw new VddException(DriverHint(status));

            var wantW = width ?? Settings.VirtualDisplay.Width;
            var wantH = height ?? Settings.VirtualDisplay.Height;
            var wantHz = hz ?? Settings.VirtualDisplay.Hz;
            Settings.VirtualDisplay.Width = wantW;
            Settings.VirtualDisplay.Height = wantH;
            Settings.VirtualDisplay.Hz = wantHz;
            Settings.Normalize();
            wantW = Settings.VirtualDisplay.Width;
            wantH = Settings.VirtualDisplay.Height;
            wantHz = Settings.VirtualDisplay.Hz;
            _configStore.Save(Settings);

            // Changing display topology/mode while ffmpeg is capturing kills the DXGI
            // duplication stream. Stop the pipeline cleanly first; it is restarted below
            // once the new display layout is in place.
            var wasStreaming = Volatile.Read(ref _pipeline) != null;
            if (wasStreaming)
                await StopPipelineLockedAsync(null).ConfigureAwait(false);

            var existing = _displays.GetVirtualDisplays();
            DisplayInfo? virtualDisplay = null;
            var addedIndex = -1;

            if (existing.Count == 0)
            {
                addedIndex = _vdd.AddDisplay();
                _createdIndex = addedIndex;
                virtualDisplay = await WaitForVirtualDisplayAsync(addedIndex, TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                if (virtualDisplay == null)
                    throw new VddException("虚拟显示器已创建，但 Windows 没有把它挂载到桌面。请打开设备管理器检查显示适配器，或重启程序后重试");

                // Windows 10 can make a freshly attached indirect display the only active
                // screen. Explicitly switch to "extend" so existing monitors stay on.
                if (DisplayNative.TryExtendTopology(out var sdcError))
                {
                    _log.Info("已切换到扩展桌面模式（保留现有显示器）");
                }
                else
                {
                    _log.Warn($"切换扩展桌面模式失败 (SetDisplayConfig={sdcError})，将使用 Windows 的默认显示布局");
                }
                await Task.Delay(600).ConfigureAwait(false);
                _displays.InvalidateModes();
                virtualDisplay = await WaitForVirtualDisplayAsync(addedIndex, TimeSpan.FromSeconds(4)).ConfigureAwait(false)
                                 ?? throw new VddException("虚拟显示器创建后未能保持在桌面上，请重启程序后重试");
            }
            else
            {
                virtualDisplay = existing.FirstOrDefault()!;
            }

            // Let the new monitor settle before applying the mode.
            await Task.Delay(300).ConfigureAwait(false);
            _displays.InvalidateModes(virtualDisplay!.DeviceName);
            var current = _displays.FindByDeviceName(virtualDisplay.DeviceName) ?? virtualDisplay;
            virtualDisplay = current;

            var modeOk = _displays.TrySetMode(current, wantW, wantH, wantHz, out var modeDetail);
            if (!modeOk)
            {
                // A freshly attached monitor occasionally rejects the first mode request
                // while Windows is still registering its display path; retry once.
                await Task.Delay(450).ConfigureAwait(false);
                _displays.InvalidateModes(current.DeviceName);
                current = _displays.FindByDeviceName(current.DeviceName) ?? current;
                modeOk = _displays.TrySetMode(current, wantW, wantH, wantHz, out modeDetail);
            }
            if (!modeOk)
                _log.Warn($"设置虚拟显示器模式 {wantW}×{wantH}@{wantHz} 失败: {modeDetail}，将使用当前模式");
            await Task.Delay(350).ConfigureAwait(false);

            var final = _displays.FindByDeviceName(current.DeviceName) ?? current;
            virtualDisplay = final;

            var targetChanged = !string.Equals(_targetDevice, final.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                                _targetKind != "virtual";
            _target = final;
            _targetDevice = final.DeviceName;
            _targetKind = "virtual";
            _restartAttempts = 0;

            _log.Info($"虚拟显示器已就绪: {final.DeviceName}，当前模式 {final.Width}×{final.Height}@{final.Hz}" +
                      (modeOk ? "" : $"（请求 {wantW}×{wantH}@{wantHz} 未生效）"));

            if ((targetChanged || wasStreaming) && Hub.Count > 0)
                await StartPipelineLockedAsync().ConfigureAwait(false);

            return new
            {
                ok = true,
                message = modeOk
                    ? $"虚拟显示器已开启：{final.Width}×{final.Height}@{final.Hz}"
                    : $"虚拟显示器已开启，但未能切换到 {wantW}×{wantH}@{wantHz}（{modeDetail}）",
                deviceName = final.DeviceName,
                width = final.Width,
                height = final.Height,
                hz = final.Hz,
                modeOk,
                modeDetail,
            };
        }
        catch (VddException ex)
        {
            _log.Error($"开启虚拟显示器失败: {ex.Message}");
            // If a running pipeline was stopped for this operation and the previous
            // target is still valid, bring it back so connected viewers keep working.
            if (!_disposed && Hub.Count > 0 && _target != null && Volatile.Read(ref _pipeline) == null)
                await StartPipelineLockedAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<object> RemoveVirtualDisplayAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) throw new InvalidOperationException("服务正在关闭");

            await StopPipelineLockedAsync("移除虚拟显示器").ConfigureAwait(false);
            if (_targetKind == "virtual" || string.IsNullOrEmpty(_targetDevice))
            {
                _target = null;
                _targetDevice = null;
                _targetKind = "none";
            }

            var removed = await RemoveAllVirtualDisplaysLockedAsync("移除虚拟显示器").ConfigureAwait(false);
            return new { ok = true, removed, message = removed > 0 ? "虚拟显示器已关闭" : "当前没有虚拟显示器" };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<object> SetTargetDisplayAsync(string? deviceName)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) throw new InvalidOperationException("服务正在关闭");

            if (string.IsNullOrWhiteSpace(deviceName))
            {
                await StopPipelineLockedAsync("停止串流").ConfigureAwait(false);
                _target = null;
                _targetDevice = null;
                _targetKind = "none";
                _log.Info("已停止串流并清除串流目标");
                return new { ok = true, message = "已停止串流" };
            }

            var display = _displays.FindByDeviceName(deviceName)
                          ?? throw new InvalidOperationException($"找不到显示器 {deviceName}");

            await StopPipelineLockedAsync(null).ConfigureAwait(false);
            _target = display;
            _targetDevice = display.DeviceName;
            _targetKind = display.IsVirtual ? "virtual" : (display.Primary ? "primary" : "display");
            _restartAttempts = 0;
            _log.Info($"串流目标已设为 {display.DeviceName} ({display.Width}×{display.Height}@{display.Hz})" +
                      (display.IsVirtual ? " [虚拟屏]" : display.Primary ? " [主屏]" : ""));

            if (Hub.Count > 0)
                await StartPipelineLockedAsync().ConfigureAwait(false);

            return
                new
                {
                    ok = true,
                    message = display.IsVirtual || display.Primary
                        ? $"已切换到 {display.DeviceName}"
                        : $"已将 {display.DeviceName} 设为串流目标",
                };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<object> UpdateSettingsAsync(AppSettings incoming)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) throw new InvalidOperationException("服务正在关闭");
            incoming.Normalize();

            var streamChanged = JsonSerializer.Serialize(incoming.Stream) != JsonSerializer.Serialize(Settings.Stream);
            Settings.Stream = incoming.Stream;
            Settings.VirtualDisplay = incoming.VirtualDisplay;
            Settings.OpenBrowser = incoming.OpenBrowser;
            Settings.Normalize();
            _configStore.Save(Settings);

            if (streamChanged)
            {
                _log.Info($"串流参数已更新: {QualityPreset.Find(Settings.Stream.Quality).Name} · 编码器 {Settings.Stream.Encoder} · 采集 {Settings.Stream.Capture} · 鼠标 {(Settings.Stream.DrawMouse ? "开" : "关")}");
                if (_pipeline != null)
                {
                    await StopPipelineLockedAsync(null).ConfigureAwait(false);
                    if (Hub.Count > 0) await StartPipelineLockedAsync().ConfigureAwait(false);
                }
            }

            return new { ok = true, restarting = streamChanged && _pipeline != null };
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------------
    // Pipeline control (call only while holding _gate)
    // ---------------------------------------------------------------------

    private async Task EnsureStreamingAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            if (Hub.Count == 0 || _target == null)
            {
                if (_pipeline == null && _lifecycle == "starting")
                {
                    _lifecycle = "idle";
                    _streamMessage = "";
                    _streamError = null;
                }
                return;
            }
            if (_pipeline != null) return;
            await StartPipelineLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> StartPipelineLockedAsync()
    {
        if (_target == null)
        {
            _lifecycle = "idle";
            _streamMessage = "尚未选择串流目标";
            return false;
        }
        if (_pipeline != null) return true;

        var displays = _displays.GetAll();
        var fresh = displays.FirstOrDefault(d => string.Equals(d.DeviceName, _target.DeviceName, StringComparison.OrdinalIgnoreCase));
        if (fresh == null)
        {
            _lifecycle = "error";
            _streamError = $"目标显示器 {_target.DeviceName} 已不存在";
            _streamMessage = "目标显示器已断开";
            _log.Warn(_streamError);
            return false;
        }
        _target = fresh;

        var quality = QualityPreset.Find(Settings.Stream.Quality);
        _lifecycle = "starting";
        _streamError = null;
        _streamMessage = "正在启动采集与编码…";

        try
        {
            _log.Info($"正在启动串流: 目标 {fresh.DeviceName} ({fresh.Width}×{fresh.Height}@{fresh.Hz})");
            var pipeline = await CapturePipeline.StartAsync(_ffmpeg, fresh, displays, quality, Settings.Stream, _log, CancellationToken.None)
                .ConfigureAwait(false);

            if (_disposed)
            {
                await pipeline.DisposeAsync().ConfigureAwait(false);
                return false;
            }

            Volatile.Write(ref _pipeline, pipeline);
            pipeline.ConfigChanged += OnPipelineConfig;
            pipeline.FrameReady += OnPipelineFrame;
            pipeline.Exited += OnPipelineExited;

            _pipelineStartedUtc = DateTime.UtcNow;
            _lifecycle = "live";
            _streamError = null;
            _streamMessage = "";
            lock (_statsLock)
            {
                _statFrames = 0;
                _statBytes = 0;
                _statFps = 0;
                _statMbps = 0;
                _statWindowStart = DateTime.UtcNow;
            }

            if (pipeline.CurrentConfig != null)
            {
                // Subscribed and _pipeline is visible: publish config before any frame.
                pipeline.Activate();
            }

            StartRestartResetTimer(pipeline);
            return true;
        }
        catch (Exception ex)
        {
            _lifecycle = "error";
            _streamError = ex.Message;
            _streamMessage = "启动串流失败";
            _log.Error("启动串流失败: " + ex.Message.Replace("\r", " ").Replace("\n", " | "));
            return false;
        }
    }

    private async Task StopPipelineLockedAsync(string? reason)
    {
        var pipeline = Volatile.Read(ref _pipeline);
        Volatile.Write(ref _pipeline, null);
        if (pipeline != null)
        {
            pipeline.ConfigChanged -= OnPipelineConfig;
            pipeline.FrameReady -= OnPipelineFrame;
            pipeline.Exited -= OnPipelineExited;
            await pipeline.DisposeAsync().ConfigureAwait(false);
            if (reason != null) _log.Info($"串流已停止: {reason}");
        }

        var wasBusy = _lifecycle is "live" or "starting";
        if (wasBusy || pipeline != null)
        {
            _lifecycle = "idle";
            _streamError = null;
            _streamMessage = "";
        }
        _pipelineStartedUtc = null;
        lock (_statsLock)
        {
            _statFrames = 0;
            _statBytes = 0;
            _statFps = 0;
            _statMbps = 0;
            _statWindowStart = DateTime.UtcNow;
        }
        Hub.ClearConfig();
    }

    // ---------------------------------------------------------------------
    // Pipeline events (reader thread / background)
    // ---------------------------------------------------------------------

    private void OnPipelineConfig(CapturePipeline pipeline, H264Config config)
    {
        if (!ReferenceEquals(Volatile.Read(ref _pipeline), pipeline)) return;
        Hub.UpdateConfig(new StreamConfigMessage
        {
            Codec = config.Codec,
            Description = Convert.ToBase64String(config.Description),
            Width = pipeline.OutputWidth,
            Height = pipeline.OutputHeight,
            Fps = pipeline.OutputFps,
        });
    }

    private void OnPipelineFrame(CapturePipeline pipeline, EncodedFrame frame)
    {
        if (!ReferenceEquals(Volatile.Read(ref _pipeline), pipeline)) return;

        // Wire format: [flags:1][timestampMs:8 little-endian double][AVCC samples...]
        var wire = new byte[9 + frame.Avcc.Length];
        wire[0] = frame.IsKeyframe ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteDoubleLittleEndian(wire.AsSpan(1, 8), frame.TimestampMs);
        Buffer.BlockCopy(frame.Avcc, 0, wire, 9, frame.Avcc.Length);

        lock (_statsLock)
        {
            _statFrames++;
            _statBytes += wire.Length;
        }
        Hub.BroadcastFrame(wire, frame.IsKeyframe);
    }

    private void OnPipelineExited(CapturePipeline pipeline, string reason)
    {
        if (!ReferenceEquals(Volatile.Read(ref _pipeline), pipeline)) return;
        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(Volatile.Read(ref _pipeline), pipeline)) return;
                pipeline.ConfigChanged -= OnPipelineConfig;
                pipeline.FrameReady -= OnPipelineFrame;
                pipeline.Exited -= OnPipelineExited;
                Volatile.Write(ref _pipeline, null);
                await pipeline.DisposeAsync().ConfigureAwait(false);
                _pipelineStartedUtc = null;

                if (_disposed) return;

                _lifecycle = "error";
                _streamError = reason;
                _streamMessage = "串流已中断";
                Hub.ClearConfig();

                if (Hub.Count > 0 && _target != null && _restartAttempts < 3)
                {
                    _restartAttempts++;
                    _lifecycle = "starting";
                    _streamMessage = $"串流中断，正在自动重连（第 {_restartAttempts} 次）…";
                    _log.Warn($"串流中断，1.5 秒后自动重试（{_restartAttempts}/3）: {reason}");
                    _ = Task.Run(async () =>
                    {
                        try { await Task.Delay(1500).ConfigureAwait(false); } catch { /* ignore */ }
                        await EnsureStreamingAsync().ConfigureAwait(false);
                    });
                }
                else
                {
                    _log.Error($"串流已停止: {reason}");
                }
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    private void StartRestartResetTimer(CapturePipeline pipeline)
    {
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(15000).ConfigureAwait(false); } catch { /* ignore */ }
            if (ReferenceEquals(Volatile.Read(ref _pipeline), pipeline))
                _restartAttempts = 0;
        });
    }

    // ---------------------------------------------------------------------
    // Viewer count / idle stop
    // ---------------------------------------------------------------------

    private void OnViewerCountChanged()
    {
        if (Hub.Count > 0)
        {
            CancelIdleStop();
            _ = Task.Run(EnsureStreamingAsync);
        }
        else
        {
            ScheduleIdleStop();
        }
    }

    private void CancelIdleStop()
    {
        var cts = Interlocked.Exchange(ref _idleCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch { /* ignore */ }
        cts.Dispose();
    }

    private void ScheduleIdleStop()
    {
        CancelIdleStop();
        if (_disposed) return;
        var cts = new CancellationTokenSource();
        _idleCts = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(IdleStopDelayMs, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || Hub.Count > 0) return;
                if (Volatile.Read(ref _pipeline) != null)
                    await StopPipelineLockedAsync("没有观看端连接，已释放编码资源").ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    // ---------------------------------------------------------------------
    // Virtual display helpers (call only while holding _gate)
    // ---------------------------------------------------------------------

    private async Task<DisplayInfo?> WaitForVirtualDisplayAsync(int index, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var vds = _displays.GetVirtualDisplays();
            var match = vds.FirstOrDefault(d => d.VirtualIndex == index) ?? (vds.Count == 1 ? vds[0] : null);
            if (match != null && match.Active && match.Width > 0 && match.Height > 0)
                return match;
            await Task.Delay(120).ConfigureAwait(false);
        }

        var remaining = _displays.GetVirtualDisplays();
        return remaining.FirstOrDefault(d => d.VirtualIndex == index) ?? (remaining.Count == 1 ? remaining[0] : null);
    }

    private async Task<int> RemoveAllVirtualDisplaysLockedAsync(string reason)
    {
        var vds = _displays.GetVirtualDisplays()
            .OrderByDescending(d => d.VirtualIndex ?? int.MaxValue)
            .ToList();
        if (vds.Count == 0)
        {
            _createdIndex = null;
            return 0;
        }

        var removed = 0;
        var used = new HashSet<int>();
        foreach (var display in vds)
        {
            var index = display.VirtualIndex;
            if (index == null && _createdIndex is int created && !used.Contains(created))
                index = created;
            if (index is not int idx)
            {
                _log.Warn($"无法确定虚拟显示器 {display.DeviceName} 的驱动索引，跳过移除");
                continue;
            }
            used.Add(idx);
            try
            {
                if (_vdd.RemoveDisplay(idx)) removed++;
            }
            catch (Exception ex)
            {
                _log.Warn($"移除虚拟显示器失败（index {idx}）: {ex.Message}");
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        _createdIndex = null;

        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline && _displays.GetVirtualDisplays().Count > 0)
            await Task.Delay(150).ConfigureAwait(false);

        if (removed > 0) _log.Info($"{reason}: 已移除 {removed} 个虚拟显示器");
        return removed;
    }

    // ---------------------------------------------------------------------
    // State snapshot for the host UI
    // ---------------------------------------------------------------------

    public object BuildState()
    {
        var displays = _displays.GetAll();
        var virtualDisplays = displays.Where(d => d.IsVirtual).ToList();
        var vddStatus = _vdd.Status;
        var version = _vdd.Version;

        DisplayInfo? target = null;
        if (!string.IsNullOrEmpty(_targetDevice))
            target = displays.FirstOrDefault(d => string.Equals(d.DeviceName, _targetDevice, StringComparison.OrdinalIgnoreCase));

        var urls = NetworkInfo.GetViewerUrls(Settings.Port, Access.Token);
        var pipeline = Volatile.Read(ref _pipeline);

        double fps = 0, mbps = 0;
        if (pipeline != null)
        {
            lock (_statsLock)
            {
                var now = DateTime.UtcNow;
                var elapsed = (now - _statWindowStart).TotalSeconds;
                if (elapsed >= 0.4)
                {
                    _statFps = _statFrames / elapsed;
                    _statMbps = _statBytes * 8.0 / elapsed / 1_000_000.0;
                    _statFrames = 0;
                    _statBytes = 0;
                    _statWindowStart = now;
                }
                fps = _statFps;
                mbps = _statMbps;
            }
        }

        var encoderChoices = new List<object>();
        foreach (var (id, ffName) in new[]
                 {
                     ("nvenc", "h264_nvenc"), ("qsv", "h264_qsv"), ("amf", "h264_amf"), ("x264", "libx264"),
                 })
        {
            if (_ffmpeg.Encoders.Contains(ffName))
                encoderChoices.Add(new { id, name = CapturePipeline.FriendlyEncoder(ffName) });
        }

        return new
        {
            app = new { name = "VDStream", version = "1.0.0", port = Settings.Port },
            access = new { code = Access.DisplayCode, token = Access.Token },
            driver = new
            {
                status = StatusId(vddStatus),
                label = StatusLabel(vddStatus),
                installed = vddStatus == VddDriverStatus.Ok,
                version = version ?? "",
                message = DriverHint(vddStatus),
            },
            vdd = new
            {
                active = virtualDisplays.Count > 0,
                count = virtualDisplays.Count,
                displays = virtualDisplays.Select(d => new
                {
                    deviceName = d.DeviceName,
                    driverIndex = d.VirtualIndex,
                    width = d.Width,
                    height = d.Height,
                    hz = d.Hz,
                }).ToList(),
            },
            target = target == null
                ? null
                : new
                {
                    deviceName = target.DeviceName,
                    kind = _targetKind,
                    width = target.Width,
                    height = target.Height,
                    hz = target.Hz,
                    adapter = target.AdapterName,
                    monitor = target.MonitorName,
                    isVirtual = target.IsVirtual,
                },
            displays = displays.Select(d => new
            {
                deviceName = d.DeviceName,
                adapter = d.AdapterName,
                monitor = d.MonitorName,
                isVirtual = d.IsVirtual,
                isPrimary = d.Primary,
                x = d.X,
                y = d.Y,
                width = d.Width,
                height = d.Height,
                hz = d.Hz,
                modes = d.Modes,
            }).ToList(),
            urls,
            primaryUrl = urls.FirstOrDefault()?.Url,
            ffmpeg = new
            {
                available = _ffmpeg.Available,
                version = _ffmpeg.Version ?? "",
                encoders = encoderChoices,
            },
            settings = Settings,
            stream = new
            {
                state = _lifecycle,
                error = _streamError,
                message = _streamMessage,
                hasTarget = target != null,
                targetDevice = target?.DeviceName,
                encoder = pipeline?.Encoder,
                encoderLabel = pipeline != null ? CapturePipeline.FriendlyEncoder(pipeline.Encoder) : null,
                capture = pipeline?.Capture,
                captureLabel = pipeline != null ? CapturePipeline.FriendlyCapture(pipeline.Capture) : null,
                outputWidth = pipeline?.OutputWidth,
                outputHeight = pipeline?.OutputHeight,
                outputFps = pipeline?.OutputFps,
                targetBitrateMbps = pipeline != null ? pipeline.BitrateKbps / 1000.0 : (double?)null,
                fps = Math.Round(fps, 1),
                bitrateMbps = Math.Round(mbps, 2),
                startedAt = pipeline != null && _pipelineStartedUtc is DateTime started
                    ? DateTime.SpecifyKind(started, DateTimeKind.Utc).ToString("o")
                    : null,
                uptimeSeconds = pipeline != null && _pipelineStartedUtc is DateTime s
                    ? (int)Math.Max(0, (DateTime.UtcNow - s).TotalSeconds)
                    : 0,
                viewerCount = Hub.Count,
                viewers = Hub.Snapshot(),
            },
            logs = _log.Snapshot(80),
        };
    }

    public string BuildViewerUrl(UrlInfoDto? info = null) => (info ?? NetworkInfo.GetViewerUrls(Settings.Port, Access.Token).FirstOrDefault())?.Url ?? "";

    private static string StatusId(VddDriverStatus s) => s switch
    {
        VddDriverStatus.Ok => "ok",
        VddDriverStatus.NotInstalled => "not_installed",
        VddDriverStatus.Disabled => "disabled",
        VddDriverStatus.DisabledService => "service_disabled",
        VddDriverStatus.RestartRequired => "restart_required",
        VddDriverStatus.Inaccessible => "inaccessible",
        VddDriverStatus.DriverError => "driver_error",
        VddDriverStatus.UnknownProblem => "problem",
        _ => "unknown",
    };

    private static string StatusLabel(VddDriverStatus s) => s switch
    {
        VddDriverStatus.Ok => "已就绪",
        VddDriverStatus.NotInstalled => "未安装",
        VddDriverStatus.Disabled => "已禁用",
        VddDriverStatus.DisabledService => "服务已禁用",
        VddDriverStatus.RestartRequired => "需要重启",
        VddDriverStatus.Inaccessible => "无法访问",
        VddDriverStatus.DriverError => "驱动错误",
        VddDriverStatus.UnknownProblem => "驱动异常",
        _ => "未知状态",
    };

    private static string DriverHint(VddDriverStatus s) => s switch
    {
        VddDriverStatus.NotInstalled => "未检测到虚拟显示驱动。请安装 Parsec VDD（有正式签名，约 0.5 MB）",
        VddDriverStatus.Disabled => "虚拟显示驱动已被禁用，请在设备管理器中启用 Parsec Virtual Display Adapter",
        VddDriverStatus.DisabledService => "虚拟显示驱动服务被禁用，请在服务中启用相关服务",
        VddDriverStatus.RestartRequired => "虚拟显示驱动已安装，请重启 Windows 后再试",
        VddDriverStatus.Ok => "虚拟显示驱动运行正常",
        _ => "虚拟显示驱动当前不可用，可尝试重新安装或重启系统",
    };

    // ---------------------------------------------------------------------
    // Shutdown
    // ---------------------------------------------------------------------

    public async Task ShutdownAsync()
    {
        if (_disposed) return;
        _disposed = true;
        CancelIdleStop();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopPipelineLockedAsync(null).ConfigureAwait(false);
            Hub.ClearConfig();
            try
            {
                // Only clean up displays this session created or adopted as its target.
                // A startup failure (for example port already in use) must not remove
                // virtual displays that belong to another application.
                if (_createdIndex != null || _targetKind == "virtual")
                    await RemoveAllVirtualDisplaysLockedAsync("程序退出").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warn($"退出时移除虚拟显示器失败: {ex.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }

        _log.Info("串流服务已停止");
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
    }
}
