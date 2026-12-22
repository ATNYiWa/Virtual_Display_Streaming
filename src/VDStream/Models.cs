using System.Text.Json.Serialization;

namespace VDStream;

public sealed class AppSettings
{
    public int Port { get; set; } = 8787;
    public bool OpenBrowser { get; set; } = true;
    public VirtualDisplaySettings VirtualDisplay { get; set; } = new();
    public StreamSettings Stream { get; set; } = new();

    public void Normalize()
    {
        Port = Math.Clamp(Port, 1024, 65535);
        VirtualDisplay ??= new VirtualDisplaySettings();
        Stream ??= new StreamSettings();
        VirtualDisplay.Width = Math.Clamp(VirtualDisplay.Width, 320, 8192);
        VirtualDisplay.Height = Math.Clamp(VirtualDisplay.Height, 240, 4320);
        VirtualDisplay.Hz = Math.Clamp(VirtualDisplay.Hz, 24, 480);
        if (QualityPreset.Find(Stream.Quality) == null) Stream.Quality = QualityPreset.Balanced.Id;
        if (!StreamSettings.Encoders.Contains(Stream.Encoder)) Stream.Encoder = "auto";
        if (!StreamSettings.Captures.Contains(Stream.Capture)) Stream.Capture = "auto";
    }
}

public sealed class VirtualDisplaySettings
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Hz { get; set; } = 60;
}

public sealed class StreamSettings
{
    public string Quality { get; set; } = "balanced";
    public string Encoder { get; set; } = "auto";
    public string Capture { get; set; } = "auto";
    public bool DrawMouse { get; set; } = true;

    [JsonIgnore] public static readonly string[] Encoders = { "auto", "nvenc", "qsv", "amf", "x264" };
    [JsonIgnore] public static readonly string[] Captures = { "auto", "ddagrab", "gdigrab" };
}

public sealed record QualityPreset(string Id, string Name, string Description, int MaxWidth, int MaxHeight, int Fps, int BitrateMbps)
{
    public static readonly QualityPreset Smooth = new("smooth", "流畅", "1280×720 · 30fps · 4 Mbps", 1280, 720, 30, 4);
    public static readonly QualityPreset Balanced = new("balanced", "均衡", "1920×1080 · 60fps · 10 Mbps", 1920, 1080, 60, 10);
    public static readonly QualityPreset High = new("high", "高清", "2560×1440 · 60fps · 18 Mbps", 2560, 1440, 60, 18);

    public static readonly QualityPreset[] All = { Smooth, Balanced, High };

    public static QualityPreset Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Balanced;

    public static (int Width, int Height) Fit(int srcWidth, int srcHeight, QualityPreset preset)
    {
        if (srcWidth <= 0 || srcHeight <= 0) return (preset.MaxWidth, preset.MaxHeight);
        double scale = Math.Min(1.0, Math.Min((double)preset.MaxWidth / srcWidth, (double)preset.MaxHeight / srcHeight));
        static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2.0) * 2);
        return (Even(srcWidth * scale), Even(srcHeight * scale));
    }
}

public sealed class LogEntryDto
{
    public string Time { get; set; } = "";
    public string Level { get; set; } = "info";
    public string Message { get; set; } = "";
}

public sealed class DisplayModeDto
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int Hz { get; set; }
}

public sealed class DisplayInfo
{
    public string DeviceName { get; set; } = "";
    public string AdapterName { get; set; } = "";
    public string MonitorName { get; set; } = "";
    public string MonitorId { get; set; } = "";
    public bool Active { get; set; }
    public bool Primary { get; set; }
    public bool IsVirtual { get; set; }
    public int? VirtualIndex { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Hz { get; set; }
    public List<DisplayModeDto> Modes { get; set; } = new();
}

public sealed class ViewerInfoDto
{
    public int Id { get; set; }
    public string Remote { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public int ConnectedSeconds { get; set; }
}

public sealed class UrlInfoDto
{
    public string Interface { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Primary { get; set; }
    /// <summary>"hotspot" (PC mobile hotspot), "wifi" or "lan".</summary>
    public string Kind { get; set; } = "lan";
    public string Label { get; set; } = "局域网";
}
