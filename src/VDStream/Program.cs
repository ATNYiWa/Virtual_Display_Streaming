using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using QRCoder;
using VDStream;
using VDStream.Streaming;
using VDStream.VirtualDisplay;
using VDStream.Web;

AppLog.TrySetUtf8Console();
DisplayNative.EnsureDpiAwareness();

var log = new AppLog();
var baseDir = AppContext.BaseDirectory;

// ----------------------------- CLI arguments -----------------------------
var noBrowser = false;
int? portOverride = null;
string? parserTestFile = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--no-browser":
            noBrowser = true;
            break;
        case "--port":
            if (i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) portOverride = p;
            i++;
            break;
        case "--parser-test":
            if (i + 1 < args.Length) parserTestFile = args[i + 1];
            i++;
            break;
        case "--vdd-diag":
            return RunVddDiagnostics();
        case "--display-diag":
            return RunDisplayDiagnostics();
        case "--help":
        case "-h":
            Console.WriteLine("VDStream - 无线虚拟扩展屏");
            Console.WriteLine("用法: VDStream.exe [--port 8787] [--no-browser] [--help] [--version]");
            Console.WriteLine("诊断: VDStream.exe --vdd-diag | --display-diag | --parser-test <file.h264>");
            return 0;
        case "--version":
            Console.WriteLine("VDStream 1.0.0");
            return 0;
    }
}

if (parserTestFile != null)
    return RunParserTest(parserTestFile);

// A second instance must not touch the VDD session (its cleanup would remove the
// virtual displays owned by the first instance).
using var singleInstance = new Mutex(true, @"Local\VDStream.SingleInstance", out var isFirstInstance);
if (!isFirstInstance)
{
    Console.WriteLine("VDStream 已经在运行。请使用已打开的控制面板（默认 http://localhost:8787/），或先关闭已有实例。");
    return 0;
}

// ----------------------------- Bootstrap -----------------------------

var configStore = new ConfigStore(baseDir);
var settings = configStore.Load();
if (portOverride is int po) settings.Port = Math.Clamp(po, 1024, 65535);
if (noBrowser || Environment.GetEnvironmentVariable("VDSTREAM_NO_BROWSER") == "1") settings.OpenBrowser = false;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 1024 * 1024;
    k.ListenAnyIP(settings.Port);
});

var app = builder.Build();

var vdd = new VddSession(log);
vdd.Start();
var displays = new DisplayService();
var ffmpeg = await FfmpegInfo.ProbeAsync(log);
var coordinator = new StreamCoordinator(log, configStore, settings, displays, vdd, ffmpeg);
var mjpeg = new MjpegStreamer(log, ffmpeg, displays, coordinator);
var qrCache = new Dictionary<string, byte[]>();
var qrLock = new object();

// ----------------------------- Middleware -----------------------------

app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "/";
    var loopback = NetUtil.IsLoopback(ctx.Connection.RemoteIpAddress);

    if (!loopback)
    {
        // The control panel and its APIs are local-only. LAN devices are viewers.
        if (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/view", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Redirect("/view.html" + ctx.Request.QueryString);
            return;
        }
        // Viewer compatibility endpoints are reachable from the LAN, but each validates
        // the access token itself before returning any data.
        var isViewerEndpoint = path.Equals("/api/mjpeg", StringComparison.OrdinalIgnoreCase) ||
                               path.Equals("/api/viewer-status", StringComparison.OrdinalIgnoreCase);
        if (!isViewerEndpoint &&
            (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/host.html", StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("控制台仅允许在本机访问");
            return;
        }
    }

    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.Headers.CacheControl = "no-store";
    }
    await next();
});

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
app.UseDefaultFiles();
app.UseStaticFiles();

// ----------------------------- APIs -----------------------------

app.MapGet("/api/state", () => Results.Json(coordinator.BuildState()));

app.MapPost("/api/displays/add", async (HttpContext ctx) =>
{
    try
    {
        var req = await ReadJsonAsync<AddDisplayRequest>(ctx);
        var result = await coordinator.AddVirtualDisplayAsync(req?.Width, req?.Height, req?.Hz);
        return Results.Json(result);
    }
    catch (Exception ex) when (ex is VddException or InvalidOperationException or JsonException)
    {
        return Error(ex.Message);
    }
});

app.MapPost("/api/displays/remove", async () =>
{
    try
    {
        return Results.Json(await coordinator.RemoveVirtualDisplayAsync());
    }
    catch (Exception ex) when (ex is VddException or InvalidOperationException)
    {
        return Error(ex.Message);
    }
});

app.MapPost("/api/stream/target", async (HttpContext ctx) =>
{
    try
    {
        var req = await ReadJsonAsync<TargetRequest>(ctx);
        return Results.Json(await coordinator.SetTargetDisplayAsync(req?.DeviceName));
    }
    catch (Exception ex) when (ex is VddException or InvalidOperationException or JsonException)
    {
        return Error(ex.Message);
    }
});

app.MapPost("/api/settings", async (HttpContext ctx) =>
{
    try
    {
        var req = await ReadJsonAsync<AppSettings>(ctx);
        if (req == null) return Error("请求内容为空");
        return Results.Json(await coordinator.UpdateSettingsAsync(req));
    }
    catch (Exception ex) when (ex is InvalidOperationException or JsonException)
    {
        return Error(ex.Message);
    }
});

app.MapPost("/api/setup/install-driver", () =>
{
    var script = Path.Combine(baseDir, "scripts", "install-driver.ps1");
    if (!File.Exists(script))
        return Results.Json(new { ok = false, error = "找不到安装脚本 scripts\\install-driver.ps1，请确认程序文件完整" }, statusCode: 500);

    try
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Port {settings.Port}",
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };
        Process.Start(psi);
        log.Info("已请求安装虚拟显示驱动（需要管理员权限）");
        return Results.Json(new { ok = true, message = "已打开安装窗口，请在弹出的管理员窗口中按提示完成安装" });
    }
    catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
    {
        return Results.Json(new { ok = false, error = "已取消管理员授权，未进行安装" }, statusCode: 400);
    }
    catch (Exception ex)
    {
        return Error($"无法启动安装程序: {ex.Message}");
    }
});

app.MapPost("/api/setup/firewall", () =>
{
    var script = Path.Combine(baseDir, "scripts", "allow-firewall.ps1");
    if (!File.Exists(script))
        return Results.Json(new { ok = false, error = "找不到脚本 scripts\\allow-firewall.ps1，请确认程序文件完整" }, statusCode: 500);

    try
    {
        var port = settings.Port;
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Port {port}",
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(script)!,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process.Start(psi);
        log.Info($"已请求放行防火墙端口（TCP {port}，专用/域网络 + 电脑热点网段）");
        return Results.Json(new { ok = true, message = "已请求放行防火墙端口，请在 UAC 窗口中点击“是”" });
    }
    catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
    {
        return Results.Json(new { ok = false, error = "已取消管理员授权" }, statusCode: 400);
    }
    catch (Exception ex)
    {
        return Error($"无法添加防火墙规则: {ex.Message}");
    }
});

app.MapGet("/api/qr", (string? ip) =>
{
    var urls = NetworkInfo.GetViewerUrls(settings.Port, coordinator.Access.Token);
    var info = string.IsNullOrWhiteSpace(ip)
        ? urls.FirstOrDefault()
        : urls.FirstOrDefault(u => string.Equals(u.Ip, ip, StringComparison.OrdinalIgnoreCase));
    var url = info?.Url;
    if (string.IsNullOrEmpty(url))
        return Results.Json(new { ok = false, error = "未检测到可用的局域网地址" }, statusCode: 404);

    byte[] png;
    lock (qrLock)
    {
        if (qrCache.Count > 8) qrCache.Clear();
        if (!qrCache.TryGetValue(url, out png!))
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
            using var qr = new PngByteQRCode(data);
            png = qr.GetGraphic(10, new byte[] { 0x0b, 0x10, 0x20, 0xff }, new byte[] { 0xf6, 0xf8, 0xfc, 0xff });
            qrCache[url] = png;
        }
    }
    return Results.File(png, "image/png");
});

app.MapGet("/ws", async (HttpContext ctx) =>
{
    await coordinator.Hub.HandleWebSocketAsync(ctx, coordinator.Access);
});

// Compatibility viewer (no WebCodecs / non-secure HTTP LAN): token-protected status + MJPEG stream.
app.MapGet("/api/viewer-status", async (HttpContext ctx) =>
{
    await mjpeg.HandleStatusAsync(ctx);
});

app.MapGet("/api/mjpeg", async (HttpContext ctx) =>
{
    await mjpeg.HandleStreamAsync(ctx);
});

// ----------------------------- Start -----------------------------

try
{
    await app.StartAsync();
}
catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
{
    log.Error($"无法在端口 {settings.Port} 上启动服务: {ex.Message}");
    Console.WriteLine("端口可能已被占用，可用 --port 指定其他端口，例如: VDStream.exe --port 8899");
    Console.WriteLine("按任意键退出…");
    try { Console.ReadKey(true); } catch { /* ignore */ }
    await coordinator.ShutdownAsync();
    await vdd.DisposeAsync();
    await app.DisposeAsync();
    return 1;
}

PrintBanner(coordinator.Port, coordinator, log, ffmpeg);

if (settings.OpenBrowser)
{
    try
    {
        Process.Start(new ProcessStartInfo($"http://localhost:{settings.Port}/") { UseShellExecute = true });
    }
    catch (Exception ex)
    {
        log.Warn($"无法自动打开浏览器: {ex.Message}");
    }
}

try
{
    await app.WaitForShutdownAsync();
}
finally
{
    await coordinator.ShutdownAsync();
    await vdd.DisposeAsync();
    await app.DisposeAsync();
}

return 0;

// ----------------------------- Helpers -----------------------------

static IResult Error(string message) => Results.Json(new { ok = false, error = message }, statusCode: 400);

static async Task<T?> ReadJsonAsync<T>(HttpContext ctx) where T : class
{
    if (ctx.Request.ContentLength is 0) return null;
    try
    {
        return await ctx.Request.ReadFromJsonAsync<T>(ctx.RequestAborted);
    }
    catch (JsonException)
    {
        throw;
    }
    catch (InvalidOperationException)
    {
        // Wrong content-type or empty body.
        return null;
    }
}

static void PrintBanner(int port, StreamCoordinator coordinator, AppLog log, FfmpegInfo ffmpeg)
{
    var urls = NetworkInfo.GetViewerUrls(port, coordinator.Access.Token);
    Console.WriteLine();
    Console.WriteLine("============================================================");
    Console.WriteLine("  VDStream · 无线虚拟扩展屏 已启动");
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine($"  本机控制台 : http://localhost:{port}/");
    if (urls.Count > 0)
    {
        Console.WriteLine($"  观看地址   : {urls[0].Url}");
        Console.WriteLine($"  访问码     : {coordinator.Access.DisplayCode}");
        foreach (var extra in urls.Skip(1))
            Console.WriteLine($"  备用地址   : {extra.Url}  ({extra.Interface})");
    }
    else
    {
        Console.WriteLine("  未检测到局域网 IPv4 地址，请检查 WiFi / 以太网连接。");
    }
    Console.WriteLine($"  FFmpeg     : {(ffmpeg.Available ? "v" + ffmpeg.Version : "未找到（串流不可用）")}");
    if (coordinator.Settings.OpenBrowser)
        Console.WriteLine("  提示       : 若浏览器没有自动打开，请手动访问上面的本机控制台地址。");
    Console.WriteLine("  关闭本窗口即停止串流（虚拟屏也会自动移除）。");
    Console.WriteLine("============================================================");
    Console.WriteLine();
}

static int RunVddDiagnostics()
{
    try
    {
        var status = ParsecVdd.QueryDriverStatus(out var problem);
        Console.WriteLine($"QueryDriverStatus = {status} (problem={problem})");
        var handle = ParsecVdd.OpenDeviceHandle();
        Console.WriteLine($"OpenDeviceHandle  = 0x{handle.ToInt64():X} valid={ParsecVdd.IsValidHandle(handle)}");
        if (ParsecVdd.IsValidHandle(handle))
        {
            Console.WriteLine($"DriverVersion     = {ParsecVdd.QueryVersion(handle) ?? "(null)"}");
            Console.WriteLine($"Update            = {ParsecVdd.Update(handle)}");
            ParsecVdd.CloseDeviceHandle(handle);
        }
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("VDD diagnostics failed: " + ex);
        return 1;
    }
}

static int RunDisplayDiagnostics()
{
    DisplayNative.EnsureDpiAwareness();
    foreach (var raw in DisplayNative.EnumerateRaw())
    {
        var mode = "";
        if (!string.IsNullOrEmpty(raw.DeviceName) && DisplayNative.TryGetCurrentMode(raw.DeviceName, out var dm))
            mode = $"{dm.dmPelsWidth}x{dm.dmPelsHeight}@{dm.dmDisplayFrequency} pos=({dm.dmPositionX},{dm.dmPositionY}) fields=0x{dm.dmFields:X}";
        Console.WriteLine($"{raw.DeviceName} | adapter={raw.AdapterName} | monitor={raw.MonitorName} | active={raw.Active} primary={raw.Primary} virtual={raw.VirtualIndex} | id={raw.MonitorId} | {mode}");
    }
    return 0;
}

static int RunParserTest(string path)
{
    if (!File.Exists(path))
    {
        Console.Error.WriteLine("找不到文件: " + path);
        return 2;
    }

    var data = File.ReadAllBytes(path);
    var parser = new H264AccessUnitParser();
    var configs = 0;
    var frames = 0;
    var keyframes = 0;
    var bytes = 0L;
    var firstNalCheckOk = true;
    parser.ConfigChanged += _ => Interlocked.Increment(ref configs);
    parser.AccessUnitReady += au =>
    {
        Interlocked.Increment(ref frames);
        if (au.IsKeyframe) Interlocked.Increment(ref keyframes);
        Interlocked.Add(ref bytes, au.Avcc.Length);
        // Verify AVCC length prefixes walk the buffer exactly.
        var pos = 0;
        while (pos + 4 <= au.Avcc.Length)
        {
            var len = (au.Avcc[pos] << 24) | (au.Avcc[pos + 1] << 16) | (au.Avcc[pos + 2] << 8) | au.Avcc[pos + 3];
            pos += 4;
            if (len <= 0 || pos + len > au.Avcc.Length) { firstNalCheckOk = false; break; }
            pos += len;
        }
        if (pos != au.Avcc.Length) firstNalCheckOk = false;
    };

    // Feed in awkward chunk sizes to exercise start-code and NAL boundaries.
    var chunk = 7919;
    for (var offset = 0; offset < data.Length; offset += chunk)
        parser.Feed(data.AsSpan(offset, Math.Min(chunk, data.Length - offset)));
    parser.Flush();

    Console.WriteLine($"parser-test: input={data.Length} bytes, configs={configs}, frames={frames}, keyframes={keyframes}, avccBytes={bytes}, avccValid={(firstNalCheckOk ? "yes" : "no")}");
    return frames > 0 && configs > 0 && firstNalCheckOk ? 0 : 1;
}

namespace VDStream
{
    public sealed record AddDisplayRequest(int? Width, int? Height, int? Hz);
    public sealed record TargetRequest(string? DeviceName);
}
