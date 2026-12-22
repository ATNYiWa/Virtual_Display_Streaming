using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VDStream.Streaming;

public sealed class FfmpegInfo
{
    public string? Path { get; private set; }
    public string? Version { get; private set; }
    public HashSet<string> Encoders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Available => !string.IsNullOrEmpty(Path) && !string.IsNullOrEmpty(Version);

    private static readonly Regex EncoderLine = new(@"^\s*[A-Z\.]{6}\s+(\S+)", RegexOptions.Compiled);

    public static async Task<FfmpegInfo> ProbeAsync(AppLog log)
    {
        var info = new FfmpegInfo();
        foreach (var candidate in FindCandidates())
        {
            try
            {
                var versionOut = await RunCaptureAsync(candidate, new[] { "-hide_banner", "-version" }, 5000).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(versionOut)) continue;

                var firstLine = versionOut.Split('\n', 2)[0].Trim();
                var match = Regex.Match(firstLine, @"^ffmpeg version (\S+)");
                info.Version = match.Success ? match.Groups[1].Value : firstLine;
                info.Path = candidate;

                var encodersOut = await RunCaptureAsync(candidate, new[] { "-hide_banner", "-encoders" }, 8000).ConfigureAwait(false);
                foreach (var line in encodersOut.Split('\n'))
                {
                    var m = EncoderLine.Match(line.TrimEnd('\r'));
                    if (m.Success) info.Encoders.Add(m.Groups[1].Value);
                }
                break;
            }
            catch
            {
                // Try the next candidate.
            }
        }

        if (info.Available)
            log.Info($"FFmpeg 已就绪: v{info.Version} ({info.Path})");
        else
            log.Error("未找到可用的 FFmpeg。请安装 FFmpeg 并加入 PATH（例如 winget install Gyan.FFmpeg），或把 ffmpeg.exe 放到程序目录。");
        return info;
    }

    public (List<string> Encoders, string? Error) ResolveEncoders(string setting)
    {
        if (!Available)
            return (new List<string>(), "未找到 FFmpeg，无法进行视频编码");

        var auto = new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" };
        string[] wanted = setting switch
        {
            "nvenc" => new[] { "h264_nvenc" },
            "qsv" => new[] { "h264_qsv" },
            "amf" => new[] { "h264_amf" },
            "x264" => new[] { "libx264" },
            _ => auto,
        };

        var list = wanted.Where(Encoders.Contains).ToList();
        if (list.Count == 0)
        {
            return (list, setting == "auto"
                ? "当前 FFmpeg 不包含可用的 H.264 编码器"
                : $"当前 FFmpeg 不包含所选的编码器（{setting}）");
        }
        return (list, null);
    }

    private static IEnumerable<string> FindCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrWhiteSpace(env))
        {
            if (seen.Add(env) && File.Exists(env)) yield return env;
        }

        foreach (var local in new[]
                 {
                     System.IO.Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
                     System.IO.Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
                     System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe"),
                 })
        {
            if (seen.Add(local) && File.Exists(local)) yield return local;
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try
            {
                candidate = System.IO.Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe");
            }
            catch
            {
                continue;
            }
            if (seen.Add(candidate) && File.Exists(candidate)) yield return candidate;
        }
    }

    private static async Task<string> RunCaptureAsync(string fileName, IEnumerable<string> args, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 FFmpeg");
        using var cts = new CancellationTokenSource(timeoutMs);
        var stdout = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { /* ignore */ }
            return "";
        }
        var text = await stdout.ConfigureAwait(false);
        await stderr.ConfigureAwait(false);
        return text;
    }
}
