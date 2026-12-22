namespace VDStream.VirtualDisplay;

/// <summary>High-level view over active Windows displays, enriched with mode data.</summary>
public sealed class DisplayService
{
    private readonly object _modeCacheLock = new();
    private readonly Dictionary<string, List<DisplayModeDto>> _modeCache = new(StringComparer.OrdinalIgnoreCase);

    public List<DisplayInfo> GetAll(bool includeInactive = false)
    {
        var result = new List<DisplayInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in DisplayNative.EnumerateRaw())
        {
            if (string.IsNullOrEmpty(raw.DeviceName)) continue;
            if (!raw.Active && !includeInactive) continue;

            // A single adapter may report multiple attached monitors (clones); keep the first
            // entry per GDI device name, preferring an active one.
            if (!seen.Add(raw.DeviceName)) continue;

            var info = new DisplayInfo
            {
                DeviceName = raw.DeviceName,
                AdapterName = raw.AdapterName,
                MonitorName = raw.MonitorName,
                MonitorId = raw.MonitorId,
                Active = raw.Active,
                Primary = raw.Primary,
                IsVirtual = raw.VirtualIndex.HasValue || IsParsecDisplay(raw),
                VirtualIndex = raw.VirtualIndex,
            };

            if (DisplayNative.TryGetCurrentMode(raw.DeviceName, out var dm))
            {
                info.Width = (int)dm.dmPelsWidth;
                info.Height = (int)dm.dmPelsHeight;
                info.Hz = (int)dm.dmDisplayFrequency;
                info.X = dm.dmPositionX;
                info.Y = dm.dmPositionY;
            }

            info.Modes = GetModesCached(raw.DeviceName);
            result.Add(info);
        }

        result.Sort((a, b) =>
        {
            if (a.Primary != b.Primary) return a.Primary ? -1 : 1;
            return string.CompareOrdinal(a.DeviceName, b.DeviceName);
        });
        return result;
    }

    public List<DisplayInfo> GetVirtualDisplays()
        => GetAll().Where(d => d.IsVirtual).OrderBy(d => d.VirtualIndex ?? int.MaxValue).ToList();

    public DisplayInfo? FindByDeviceName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return null;
        return GetAll().FirstOrDefault(d => string.Equals(d.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
    }

    public bool TrySetMode(DisplayInfo display, int width, int height, int hz, out string detail)
    {
        var ok = DisplayNative.TrySetMode(display.DeviceName, width, height, hz, display.Modes, out detail);
        if (ok) InvalidateModes(display.DeviceName);
        return ok;
    }

    public void InvalidateModes(string? deviceName = null)
    {
        lock (_modeCacheLock)
        {
            if (deviceName == null) _modeCache.Clear();
            else _modeCache.Remove(deviceName);
        }
    }

    private List<DisplayModeDto> GetModesCached(string deviceName)
    {
        lock (_modeCacheLock)
        {
            if (_modeCache.TryGetValue(deviceName, out var cached))
                return cached;
        }

        var modes = DisplayNative.EnumerateModes(deviceName);
        lock (_modeCacheLock)
        {
            _modeCache[deviceName] = modes;
        }
        return modes;
    }

    private static bool IsParsecDisplay(RawDisplayInfo raw)
        => raw.MonitorId.Contains(ParsecVdd.MonitorId, StringComparison.OrdinalIgnoreCase) ||
           raw.MonitorName.Contains(ParsecVdd.MonitorName, StringComparison.OrdinalIgnoreCase) ||
           (raw.AdapterName.Contains("Parsec", StringComparison.OrdinalIgnoreCase) &&
            raw.AdapterName.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase));
}
