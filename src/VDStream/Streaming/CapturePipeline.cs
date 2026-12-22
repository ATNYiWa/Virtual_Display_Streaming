using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace VDStream.Streaming;

public sealed class PipelineStartException : Exception
{
    public PipelineStartException(string message) : base(message) { }
}

public sealed class EncodedFrame
{
    public byte[] Avcc { get; init; } = Array.Empty<byte>();
    public bool IsKeyframe { get; init; }
    public double TimestampMs { get; init; }
}

/// <summary>
/// One ffmpeg capture + H.264 encode pipeline feeding the WebSocket hub.
/// The pipeline is hot-swappable: a failed encoder candidate is discarded in favour of the next one.
/// </summary>
public sealed class CapturePipeline : IAsyncDisposable
{
    private const int StartupTimeoutMs = 4500;
    private const string EncoderNvenc = "h264_nvenc";
    private const string EncoderQsv = "h264_qsv";
    private const string EncoderAmf = "h264_amf";
    private const string EncoderX264 = "libx264";

    private readonly AppLog _log;
    private readonly H264AccessUnitParser _parser = new();
    private readonly List<string> _args;
    private readonly Queue<string> _stderrTail = new();
    private readonly object _stderrLock = new();
    private readonly TaskCompletionSource<bool> _firstConfigTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly object _dispatchLock = new();
    private bool _active;

    private Process? _proc;
    private Task? _stdoutPump;
    private Task? _stderrPump;
    private volatile bool _stopping;
    private int _disposed;

    public DisplayInfo Target { get; }
    public QualityPreset Quality { get; }
    public string Encoder { get; }
    public string Capture { get; }
    public int OutputWidth { get; }
    public int OutputHeight { get; }
    public int OutputFps { get; }
    public int BitrateKbps { get; }
    public int Gop { get; }
    public DateTime StartedAtUtc { get; } = DateTime.UtcNow;
    public H264Config? CurrentConfig { get; private set; }
    public long FramesProduced => Interlocked.Read(ref _framesProduced);
    public long BytesProduced => Interlocked.Read(ref _bytesProduced);
    public bool HasExited => _exitedTcs.Task.IsCompleted;
    public string CommandLine { get; }

    private long _framesProduced;
    private long _bytesProduced;

    public event Action<CapturePipeline, H264Config>? ConfigChanged;
    public event Action<CapturePipeline, EncodedFrame>? FrameReady;
    public event Action<CapturePipeline, string>? Exited;

    public static string FriendlyEncoder(string name) => name switch
    {
        EncoderNvenc => "NVIDIA NVENC",
        EncoderQsv => "Intel Quick Sync",
        EncoderAmf => "AMD AMF",
        EncoderX264 => "x264 (CPU)",
        _ => name,
    };

    public static string FriendlyCapture(string name) => name switch
    {
        "ddagrab" => "DXGI Desktop Duplication",
        "gdigrab" => "GDI 区域捕获",
        _ => name,
    };

    private CapturePipeline(string ffmpegPath, DisplayInfo target, QualityPreset quality, int outW, int outH, int fps,
        int bitrateKbps, int gop, string encoder, CaptureOption capture, bool drawMouse, AppLog log)
    {
        _log = log;
        Target = target;
        Quality = quality;
        OutputWidth = outW;
        OutputHeight = outH;
        OutputFps = fps;
        BitrateKbps = bitrateKbps;
        Gop = gop;
        Encoder = encoder;
        Capture = capture.Kind;
        _args = BuildArgs(ffmpegPath, target, outW, outH, fps, bitrateKbps, gop, encoder, capture, drawMouse);
        CommandLine = $"\"{ffmpegPath}\" " + string.Join(" ", _args.Select(a => a.Contains(' ') || a.Contains(',') || a.Contains('=') ? $"\"{a}\"" : a));
    }

    public static async Task<CapturePipeline> StartAsync(FfmpegInfo ffmpeg, DisplayInfo target, IReadOnlyList<DisplayInfo> allDisplays,
        QualityPreset quality, StreamSettings settings, AppLog log, CancellationToken ct)
    {
        if (!ffmpeg.Available || string.IsNullOrEmpty(ffmpeg.Path))
            throw new PipelineStartException("未找到 FFmpeg，无法采集和编码画面");

        if (target.Width <= 0 || target.Height <= 0)
            throw new PipelineStartException($"目标显示器 {target.DeviceName} 没有有效的分辨率");

        var (encoders, error) = ffmpeg.ResolveEncoders(settings.Encoder);
        if (error != null) throw new PipelineStartException(error);

        var (outW, outH) = QualityPreset.Fit(target.Width, target.Height, quality);
        var fps = quality.Fps;
        var gop = Math.Max(1, fps);
        var bitrateKbps = quality.BitrateMbps * 1000;

        var captures = new List<CaptureOption>();
        if (settings.Capture != "gdigrab")
        {
            var index = await DdagraProbe.ResolveAsync(ffmpeg.Path, target, allDisplays, log, ct).ConfigureAwait(false);
            if (index is int idx)
                captures.Add(new CaptureOption("ddagrab", idx));
            else if (settings.Capture == "ddagrab")
                throw new PipelineStartException("无法把目标显示器映射到 DXGI 输出（ddagrab）。请改用“自动”或“gdigrab”采集模式");
        }
        if (settings.Capture != "ddagrab")
            captures.Add(new CaptureOption("gdigrab", -1));

        var errors = new List<string>();
        foreach (var capture in captures)
        {
            foreach (var encoder in encoders)
            {
                ct.ThrowIfCancellationRequested();
                var pipeline = new CapturePipeline(ffmpeg.Path, target, quality, outW, outH, fps, bitrateKbps, gop, encoder, capture, settings.DrawMouse, log);
                try
                {
                    await pipeline.StartProcessAsync(ct).ConfigureAwait(false);
                    log.Info($"串流已启动: {DisplayCaptureName(capture)} + {FriendlyEncoder(encoder)}, 输出 {outW}×{outH}@{fps}, {quality.BitrateMbps} Mbps");
                    return pipeline;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var message = ex.Message.Replace("\r", " ").Replace("\n", " ").Trim();
                    errors.Add($"{capture.Kind}/{encoder}: {message}");
                    log.Warn($"方案 {capture.Kind} + {encoder} 启动失败: {message}");
                    await pipeline.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        throw new PipelineStartException("无法启动视频采集/编码。\n" + string.Join("\n", errors.TakeLast(4)));
    }

    private static string DisplayCaptureName(CaptureOption c)
        => c.Kind == "ddagrab" ? $"ddagrab#{c.OutputIndex}" : "gdigrab";

    private async Task StartProcessAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _args[0],
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        for (var i = 1; i < _args.Count; i++) psi.ArgumentList.Add(_args[i]);

        _parser.ConfigChanged += OnParserConfig;
        _parser.AccessUnitReady += OnParserAccessUnit;

        try
        {
            _proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 FFmpeg 进程");
        }
        catch (Exception ex)
        {
            throw new PipelineStartException($"启动 FFmpeg 失败: {ex.Message}");
        }

        try { _proc.StandardInput.Close(); } catch { /* ignore */ }
        try { _proc.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { /* ignore */ }

        _stdoutPump = Task.Run(() => StdoutPumpAsync(_proc, _pumpCts.Token));
        _stderrPump = Task.Run(() => StderrPumpAsync(_proc, _pumpCts.Token));

        var timeout = Task.Delay(StartupTimeoutMs, ct);
        var completed = await Task.WhenAny(_firstConfigTcs.Task, _exitedTcs.Task, timeout).ConfigureAwait(false);
        if (completed == _firstConfigTcs.Task && _firstConfigTcs.Task.IsCompletedSuccessfully)
            return;

        ct.ThrowIfCancellationRequested();
        var detail = _exitedTcs.Task.IsCompleted
            ? (BuildExitReason() ?? "FFmpeg 提前退出")
            : $"等待首帧超时（{StartupTimeoutMs} ms）";
        throw new PipelineStartException(detail);
    }

    private void OnParserConfig(H264Config config)
    {
        CurrentConfig = config;
        _firstConfigTcs.TrySetResult(true);
        lock (_dispatchLock)
        {
            if (_active) ConfigChanged?.Invoke(this, config);
        }
    }

    private void OnParserAccessUnit(H264AccessUnit unit)
    {
        var frame = new EncodedFrame
        {
            Avcc = unit.Avcc,
            IsKeyframe = unit.IsKeyframe,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        Interlocked.Increment(ref _framesProduced);
        Interlocked.Add(ref _bytesProduced, frame.Avcc.Length + 9);
        lock (_dispatchLock)
        {
            // Frames produced before the owner attaches are dropped; the decoder starts
            // on the first keyframe after activation anyway.
            if (_active) FrameReady?.Invoke(this, frame);
        }
    }

    /// <summary>
    /// Enables event delivery after the owner has subscribed. The config event is always
    /// dispatched before any frame event so clients never see a frame ahead of its config.
    /// </summary>
    public void Activate()
    {
        lock (_dispatchLock)
        {
            if (_active) return;
            _active = true;
            if (CurrentConfig != null) ConfigChanged?.Invoke(this, CurrentConfig);
        }
    }

    private async Task StdoutPumpAsync(Process proc, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            var stream = proc.StandardOutput.BaseStream;
            while (!ct.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0) break;
                _parser.Feed(buffer.AsSpan(0, read));
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            if (!_stopping) AddStderr($"stdout read error: {ex.Message}");
        }
        finally
        {
            try { _parser.Flush(); } catch { /* ignore */ }
            _exitedTcs.TrySetResult(true);

            if (!_stopping)
            {
                // Give the process a moment to finish writing its exit code/stderr.
                try { await proc.WaitForExitAsync(new CancellationTokenSource(500).Token).ConfigureAwait(false); } catch { /* ignore */ }
                var reason = BuildExitReason() ?? "FFmpeg 已退出";
                _log.Error($"串流管道意外退出: {reason}");
                Exited?.Invoke(this, reason);
            }
        }
    }

    private async Task StderrPumpAsync(Process proc, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                if (!string.IsNullOrWhiteSpace(line))
                    AddStderr(line.Trim());
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch
        {
            // Stream closed.
        }
    }

    private void AddStderr(string line)
    {
        lock (_stderrLock)
        {
            _stderrTail.Enqueue(line.Length > 400 ? line[..400] : line);
            while (_stderrTail.Count > 24) _stderrTail.Dequeue();
        }
    }

    private string? BuildExitReason()
    {
        string[] tail;
        lock (_stderrLock) tail = _stderrTail.ToArray();
        var code = "?";
        try { if (_proc != null && _proc.HasExited) code = _proc.ExitCode.ToString(CultureInfo.InvariantCulture); } catch { /* ignore */ }
        var important = tail.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                                        l.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
                                        l.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                                        l.Contains("unable", StringComparison.OrdinalIgnoreCase)).TakeLast(3).ToList();
        if (important.Count == 0) important = tail.TakeLast(2).ToList();
        return important.Count > 0
            ? $"FFmpeg 退出 (code {code}): {string.Join(" | ", important)}"
            : $"FFmpeg 退出 (code {code})";
    }

    // ---------------------------------------------------------------------
    // Command line construction
    // ---------------------------------------------------------------------

    private sealed record CaptureOption(string Kind, int OutputIndex);

    private static List<string> BuildArgs(string ffmpegPath, DisplayInfo target, int outW, int outH, int fps, int bitrateKbps,
        int gop, string encoder, CaptureOption capture, bool drawMouse)
    {
        var args = new List<string>
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-loglevel", "warning",
        };

        var mouse = drawMouse ? "1" : "0";
        if (capture.Kind == "ddagrab")
        {
            var graph = $"ddagrab=output_idx={capture.OutputIndex}:framerate={fps}:draw_mouse={mouse}," +
                        $"hwdownload,format=bgra,scale={outW}:{outH}:flags=fast_bilinear,format=yuv420p";
            args.Add("-filter_complex");
            args.Add(graph);
        }
        else
        {
            args.AddRange(new[]
            {
                "-f", "gdigrab",
                "-framerate", fps.ToString(CultureInfo.InvariantCulture),
                "-draw_mouse", mouse,
                "-offset_x", target.X.ToString(CultureInfo.InvariantCulture),
                "-offset_y", target.Y.ToString(CultureInfo.InvariantCulture),
                "-video_size", $"{target.Width}x{target.Height}",
                "-i", "desktop",
                "-vf", $"scale={outW}:{outH}:flags=fast_bilinear,format=yuv420p",
            });
        }

        AddEncoderArgs(args, encoder, bitrateKbps, gop);
        args.AddRange(new[] { "-an", "-f", "h264", "-flush_packets", "1", "pipe:1" });
        return args;
    }

    private static void AddEncoderArgs(List<string> a, string encoder, int bitrateKbps, int gop)
    {
        var rate = $"{bitrateKbps}k";
        var g = gop.ToString(CultureInfo.InvariantCulture);
        switch (encoder)
        {
            case EncoderNvenc:
                a.AddRange(new[]
                {
                    "-c:v", "h264_nvenc",
                    "-preset", "p1",
                    "-tune", "ull",
                    "-zerolatency", "1",
                    "-rc", "cbr",
                    "-b:v", rate, "-maxrate", rate, "-bufsize", rate,
                    "-g", g,
                    "-aud", "1",
                    "-delay", "0",
                    "-profile:v", "high",
                    "-pix_fmt", "yuv420p",
                });
                break;

            case EncoderQsv:
                a.AddRange(new[]
                {
                    "-c:v", "h264_qsv",
                    "-preset", "veryfast",
                    "-b:v", rate, "-maxrate", rate, "-bufsize", rate,
                    "-g", g,
                    "-bf", "0",
                    "-profile:v", "high",
                    "-pix_fmt", "nv12",
                });
                break;

            case EncoderAmf:
                a.AddRange(new[]
                {
                    "-c:v", "h264_amf",
                    "-usage", "lowlatency",
                    "-quality", "speed",
                    "-rc", "cbr",
                    "-b:v", rate, "-maxrate", rate, "-bufsize", rate,
                    "-g", g,
                    "-bf", "0",
                    "-profile:v", "high",
                    "-pix_fmt", "nv12",
                });
                break;

            default:
                a.AddRange(new[]
                {
                    "-c:v", "libx264",
                    "-preset", "ultrafast",
                    "-tune", "zerolatency",
                    "-b:v", rate, "-maxrate", rate, "-bufsize", rate,
                    "-g", g, "-keyint_min", g,
                    "-x264-params", "aud=1:repeat-headers=1:scenecut=0",
                    "-profile:v", "high",
                    "-pix_fmt", "yuv420p",
                });
                break;
        }
    }

    // ---------------------------------------------------------------------
    // Lifecycle
    // ---------------------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping = true;
        _parser.ConfigChanged -= OnParserConfig;
        _parser.AccessUnitReady -= OnParserAccessUnit;

        try { _pumpCts.Cancel(); } catch { /* ignore */ }

        var proc = _proc;
        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
            }
            catch
            {
                // Already gone.
            }
        }

        foreach (var pump in new[] { _stdoutPump, _stderrPump })
        {
            if (pump == null) continue;
            try { await pump.WaitAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false); } catch { /* ignore */ }
        }

        try { proc?.Dispose(); } catch { /* ignore */ }
        _proc = null;
        _pumpCts.Dispose();
    }
}

/// <summary>Maps GDI display devices to DXGI output indices for ffmpeg's ddagrab source.</summary>
internal static class DdagraProbe
{
    private static readonly Regex OpenedRegex = new(@"Opened dxgi output \d+ with dimensions (\d+)x(\d+)", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, Dictionary<string, int>> Cache = new();
    private const int MaxOutputs = 8;

    public static async Task<int?> ResolveAsync(string ffmpegPath, DisplayInfo target, IReadOnlyList<DisplayInfo> allDisplays,
        AppLog log, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var active = allDisplays.Where(d => d.Active && d.Width > 0 && d.Height > 0)
            .OrderBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
        var signature = string.Join("|", active.Select(d => $"{d.DeviceName}:{d.Width}x{d.Height}")) + "|" + ffmpegPath;
        if (!Cache.TryGetValue(signature, out var map))
        {
            map = await ProbeAsync(ffmpegPath, active, log, ct).ConfigureAwait(false);
            if (Cache.Count > 32) Cache.Clear();
            Cache[signature] = map;
        }

        return map.TryGetValue(target.DeviceName, out var index) ? index : null;
    }

    private static async Task<Dictionary<string, int>> ProbeAsync(string ffmpegPath, List<DisplayInfo> displays, AppLog log, CancellationToken ct)
    {
        var outputs = new List<(int Index, int Width, int Height)>();
        for (var index = 0; index < MaxOutputs; index++)
        {
            var dims = await ProbeOutputAsync(ffmpegPath, index, ct).ConfigureAwait(false);
            if (dims == null) break; // DXGI outputs are contiguous per adapter.
            outputs.Add((index, dims.Value.Width, dims.Value.Height));
        }

        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var display in displays)
        {
            var same = displays.Where(d => d.Width == display.Width && d.Height == display.Height).ToList();
            if (same.Count != 1) continue; // ambiguous geometry: fall back to gdigrab for safety.
            var output = outputs.Where(o => o.Width == display.Width && o.Height == display.Height).ToList();
            if (output.Count == 1)
                map[display.DeviceName] = output[0].Index;
        }

        log.Info(map.Count > 0
            ? "DXGI 输出映射: " + string.Join(", ", map.Select(kv => $"{kv.Key}→output {kv.Value}"))
            : "未能将任何显示器匹配到 DXGI 输出，将使用 GDI 采集");
        return map;
    }

    private static async Task<(int Width, int Height)?> ProbeOutputAsync(string ffmpegPath, int index, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var a in new[]
                 {
                     "-hide_banner", "-nostdin", "-loglevel", "verbose",
                     "-filter_complex", $"ddagrab=output_idx={index}:framerate=1,hwdownload,format=bgra",
                     "-frames:v", "1", "-f", "null", "-",
                 })
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            try { proc.StandardInput.Close(); } catch { /* ignore */ }
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(6000);
            try
            {
                await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { /* ignore */ }
                if (ct.IsCancellationRequested) throw;
                return null;
            }

            _ = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var match = OpenedRegex.Match(stderr);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, out var w) &&
                int.TryParse(match.Groups[2].Value, out var h))
            {
                return (w, h);
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
