using System.Diagnostics;
using System.Globalization;
using VDStream.VirtualDisplay;

namespace VDStream.Streaming;

/// <summary>
/// Compatibility viewer for browsers/webviews without WebCodecs (which is also unavailable
/// on plain HTTP LAN addresses because WebCodecs requires a secure context). Each request
/// streams multipart/x-mixed-replace JPEG frames (720p, 15 fps) from its own short-lived
/// ffmpeg process; any browser that can display an &lt;img&gt; can show it.
/// </summary>
public sealed class MjpegStreamer
{
    public const int Fps = 15;
    private const int JpegQuality = 8;
    private const string Boundary = "vdstreamframe";

    private readonly AppLog _log;
    private readonly FfmpegInfo _ffmpeg;
    private readonly DisplayService _displays;
    private readonly StreamCoordinator _coordinator;

    public MjpegStreamer(AppLog log, FfmpegInfo ffmpeg, DisplayService displays, StreamCoordinator coordinator)
    {
        _log = log;
        _ffmpeg = ffmpeg;
        _displays = displays;
        _coordinator = coordinator;
    }

    private bool Validate(HttpContext ctx)
        => _coordinator.Access.Validate(ctx.Request.Query["t"].ToString());

    private DisplayInfo? ResolveTarget()
    {
        var target = _coordinator.CurrentTarget;
        if (target == null) return null;
        var fresh = _displays.FindByDeviceName(target.DeviceName);
        return fresh is { Active: true, Width: > 0, Height: > 0 } ? fresh : null;
    }

    /// <summary>Small token-protected status endpoint used by the viewer fallback page.</summary>
    public async Task HandleStatusAsync(HttpContext ctx)
    {
        if (!Validate(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("访问码无效");
            return;
        }

        var target = ResolveTarget();
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsJsonAsync(new
        {
            ok = true,
            hasTarget = target != null,
            width = target?.Width ?? 0,
            height = target?.Height ?? 0,
            fps = Fps,
            mode = "mjpeg",
        }, ctx.RequestAborted);
    }

    public async Task HandleStreamAsync(HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        if (!Validate(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("访问码无效");
            return;
        }

        if (!_ffmpeg.Available || string.IsNullOrEmpty(_ffmpeg.Path))
        {
            await WriteUnavailableAsync(ctx, "未找到 FFmpeg，无法使用兼容模式");
            return;
        }

        var target = ResolveTarget();
        if (target == null)
        {
            await WriteUnavailableAsync(ctx, "主机尚未开启虚拟屏或串流目标");
            return;
        }

        MjpegSession? session = null;
        try
        {
            session = await StartSessionAsync(target, ct).ConfigureAwait(false);
            if (session == null)
            {
                await WriteUnavailableAsync(ctx, "无法启动兼容模式串流");
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={Boundary}";
            ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            ctx.Response.Headers.Pragma = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            await ctx.Response.StartAsync(ct).ConfigureAwait(false);

            await ctx.Response.Body.WriteAsync(session.FirstChunk.AsMemory(0, session.FirstLength), ct).ConfigureAwait(false);
            await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);

            var buffer = new byte[32 * 1024];
            var stream = session.Process.StandardOutput.BaseStream;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0) break;
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Viewer went away.
        }
        catch (IOException)
        {
            // Connection reset by the viewer.
        }
        catch (Exception ex)
        {
            if (!ctx.Response.HasStarted)
            {
                _log.Warn($"MJPEG 兼容模式启动失败: {ex.Message}");
                await WriteUnavailableAsync(ctx, "无法启动兼容模式串流");
            }
        }
        finally
        {
            if (session != null)
                await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task WriteUnavailableAsync(HttpContext ctx, string message)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsync(message);
    }

    private async Task<MjpegSession?> StartSessionAsync(DisplayInfo target, CancellationToken ct)
    {
        var allDisplays = _displays.GetAll();
        var (outW, outH) = QualityPreset.Fit(target.Width, target.Height, QualityPreset.Smooth); // capped at 1280x720

        var captures = new List<(string Kind, int Index)>();
        if (!string.Equals(_coordinator.Settings.Stream.Capture, "gdigrab", StringComparison.OrdinalIgnoreCase))
        {
            var index = await DdagraProbe.ResolveAsync(_ffmpeg.Path!, target, allDisplays, _log, ct).ConfigureAwait(false);
            if (index is int idx) captures.Add(("ddagrab", idx));
        }
        captures.Add(("gdigrab", -1));

        var errors = new List<string>();
        foreach (var capture in captures)
        {
            ct.ThrowIfCancellationRequested();
            var args = BuildArgs(_ffmpeg.Path!, target, outW, outH, capture.Kind, capture.Index, _coordinator.Settings.Stream.DrawMouse);
            var psi = new ProcessStartInfo
            {
                FileName = args[0],
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            for (var i = 1; i < args.Count; i++) psi.ArgumentList.Add(args[i]);

            Process? proc = null;
            try
            {
                proc = Process.Start(psi);
            }
            catch (Exception ex)
            {
                errors.Add($"{capture.Kind}: {ex.Message}");
                continue;
            }
            if (proc == null)
            {
                errors.Add($"{capture.Kind}: 无法启动 FFmpeg");
                continue;
            }

            try { proc.StandardInput.Close(); } catch { /* ignore */ }
            var tail = new Queue<string>();
            var tailLock = new object();
            var stderrPump = Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        lock (tailLock)
                        {
                            tail.Enqueue(line.Trim());
                            while (tail.Count > 10) tail.Dequeue();
                        }
                    }
                }
                catch { /* process ended */ }
            });

            var first = new byte[32 * 1024];
            var firstLen = 0;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(8000);
                try
                {
                    firstLen = await proc.StandardOutput.BaseStream.ReadAsync(first.AsMemory(0, first.Length), timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    firstLen = 0;
                    if (ct.IsCancellationRequested)
                    {
                        KillQuietly(proc);
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    lock (tailLock) tail.Enqueue(ex.Message);
                    firstLen = 0;
                }
            }

            if (firstLen > 0)
            {
                var captureName = capture.Kind == "ddagrab" ? $"ddagrab#{capture.Index}" : "gdigrab";
                _log.Info($"MJPEG 兼容串流已启动: {captureName} → {outW}×{outH}@{Fps}");
                return new MjpegSession(_log, proc, stderrPump, first, firstLen, captureName, outW, outH);
            }

            // Startup failed for this capture method: collect ffmpeg's error and try the next one.
            KillQuietly(proc);
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { /* ignore */ }
            await Task.WhenAny(stderrPump, Task.Delay(250)).ConfigureAwait(false);
            string[] lines;
            lock (tailLock) lines = tail.ToArray();
            var detail = lines.Length > 0 ? string.Join(" | ", lines.TakeLast(2)) : "等待首帧超时";
            errors.Add($"{capture.Kind}: {detail}");
            try { proc.Dispose(); } catch { /* ignore */ }
        }

        _log.Warn("MJPEG 兼容模式启动失败: " + string.Join(" ; ", errors));
        return null;
    }

    private static void KillQuietly(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
    }

    private static List<string> BuildArgs(string ffmpegPath, DisplayInfo target, int outW, int outH, string captureKind,
        int outputIndex, bool drawMouse)
    {
        var args = new List<string>
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
        };
        var mouse = drawMouse ? "1" : "0";
        var fps = Fps.ToString(CultureInfo.InvariantCulture);

        if (captureKind == "ddagrab")
        {
            var graph = $"ddagrab=output_idx={outputIndex}:framerate={fps}:draw_mouse={mouse}," +
                        $"hwdownload,format=bgra,scale={outW}:{outH}:flags=fast_bilinear,format=yuvj420p";
            args.Add("-filter_complex");
            args.Add(graph);
        }
        else
        {
            args.AddRange(new[]
            {
                "-f", "gdigrab",
                "-framerate", fps,
                "-draw_mouse", mouse,
                "-offset_x", target.X.ToString(CultureInfo.InvariantCulture),
                "-offset_y", target.Y.ToString(CultureInfo.InvariantCulture),
                "-video_size", $"{target.Width}x{target.Height}",
                "-i", "desktop",
                "-vf", $"scale={outW}:{outH}:flags=fast_bilinear,format=yuvj420p",
            });
        }

        args.AddRange(new[]
        {
            "-c:v", "mjpeg",
            "-q:v", JpegQuality.ToString(CultureInfo.InvariantCulture),
            "-f", "mpjpeg",
            "-boundary_tag", Boundary,
            "-flush_packets", "1",
            "pipe:1",
        });
        return args;
    }

    private sealed class MjpegSession : IAsyncDisposable
    {
        private readonly AppLog _log;
        private readonly Task _stderrPump;
        private readonly string _captureName;
        private readonly int _width;
        private readonly int _height;
        private int _disposed;

        public Process Process { get; }
        public byte[] FirstChunk { get; }
        public int FirstLength { get; }

        public MjpegSession(AppLog log, Process process, Task stderrPump, byte[] firstChunk, int firstLength,
            string captureName, int width, int height)
        {
            _log = log;
            Process = process;
            _stderrPump = stderrPump;
            FirstChunk = firstChunk;
            FirstLength = firstLength;
            _captureName = captureName;
            _width = width;
            _height = height;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            KillQuietly(Process);
            try { await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* ignore */ }
            await Task.WhenAny(_stderrPump, Task.Delay(300)).ConfigureAwait(false);
            try { Process.Dispose(); } catch { /* ignore */ }
            _log.Info($"MJPEG 兼容串流已结束（{_captureName}，{_width}×{_height}@{Fps}）");
        }
    }
}
