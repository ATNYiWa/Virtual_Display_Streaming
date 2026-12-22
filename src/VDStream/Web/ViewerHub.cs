using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace VDStream.Web;

public sealed class StreamConfigMessage
{
    public string Type { get; set; } = "config";
    public string Codec { get; set; } = "avc1.640028";
    public string Description { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
}

/// <summary>
/// Fans out encoded frames to all connected browsers. Every client has its own small
/// bounded queue: slow WiFi links drop back to "wait for next keyframe" instead of
/// accumulating latency or blocking other viewers.
/// </summary>
public sealed class ViewerHub
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _lock = new();
    private readonly List<ViewerClient> _clients = new();
    private readonly AppLog _log;
    private byte[]? _configJson;
    private int _nextId;

    public event Action? ViewerCountChanged;

    public ViewerHub(AppLog log)
    {
        _log = log;
    }

    public int Count
    {
        get { lock (_lock) return _clients.Count; }
    }

    public List<ViewerInfoDto> Snapshot()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            return _clients.Select(c => new ViewerInfoDto
            {
                Id = c.Id,
                Remote = c.Remote,
                UserAgent = c.UserAgent,
                ConnectedSeconds = (int)Math.Max(0, (now - c.ConnectedAtUtc).TotalSeconds),
            }).ToList();
        }
    }

    public void UpdateConfig(StreamConfigMessage config)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(config, JsonOptions);
        lock (_lock)
        {
            _configJson = json;
            foreach (var client in _clients)
                client.EnqueueConfig(json);
        }
    }

    public void ClearConfig()
    {
        lock (_lock) _configJson = null;
    }

    public void BroadcastFrame(byte[] wireFrame, bool isKeyframe)
    {
        lock (_lock)
        {
            foreach (var client in _clients)
                client.EnqueueFrame(wireFrame, isKeyframe);
        }
    }

    public void BroadcastNotice(string text)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new { type = "notice", message = text }, JsonOptions);
        lock (_lock)
        {
            foreach (var client in _clients)
                client.EnqueueText(json);
        }
    }

    private void Register(ViewerClient client)
    {
        lock (_lock)
        {
            if (_configJson != null)
                client.EnqueueConfig(_configJson);
            _clients.Add(client);
        }
        ViewerCountChanged?.Invoke();
    }

    private void Unregister(ViewerClient client)
    {
        bool removed;
        lock (_lock) removed = _clients.Remove(client);
        if (removed) ViewerCountChanged?.Invoke();
    }

    public async Task HandleWebSocketAsync(HttpContext ctx, AccessControl access)
    {
        var token = ctx.Request.Query["t"].ToString();
        if (!access.Validate(token))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("访问码无效");
            return;
        }

        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("需要 WebSocket 连接");
            return;
        }

        var remote = NetUtil.NormalizeRemote(ctx.Connection.RemoteIpAddress);
        var userAgent = ctx.Request.Headers.UserAgent.ToString();
        if (userAgent.Length > 180) userAgent = userAgent[..180];

        using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
        });

        var client = new ViewerClient(Interlocked.Increment(ref _nextId), ws, remote, userAgent, _log);
        Register(client);
        _log.Info($"观看端已连接: #{client.Id} {remote} (在线 {Count})");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var sendTask = client.SendLoopAsync(cts.Token);
        var receiveTask = client.ReceiveLoopAsync(cts.Token);
        try
        {
            await Task.WhenAny(sendTask, receiveTask).ConfigureAwait(false);
        }
        finally
        {
            cts.Cancel();
            client.Complete();
            try { await Task.WhenAll(sendTask, receiveTask).WaitAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false); } catch { /* ignore */ }
            Unregister(client);
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* ignore */ }
            _log.Info($"观看端已断开: #{client.Id} {remote} (在线 {Count})");
        }
    }
}

public sealed class ViewerClient
{
    private const int MaxQueuedFrames = 4;
    private readonly WebSocket _ws;
    private readonly AppLog _log;
    private readonly object _sync = new();
    private readonly Queue<OutItem> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private int _framesQueued;
    private bool _needKeyframe = true;
    private bool _closed;

    public int Id { get; }
    public string Remote { get; }
    public string UserAgent { get; }
    public DateTime ConnectedAtUtc { get; } = DateTime.UtcNow;

    private readonly struct OutItem
    {
        public OutItem(byte[] payload, bool isBinary, bool isFrame)
        {
            Payload = payload;
            IsBinary = isBinary;
            IsFrame = isFrame;
        }
        public byte[] Payload { get; }
        public bool IsBinary { get; }
        public bool IsFrame { get; }
    }

    public ViewerClient(int id, WebSocket ws, string remote, string userAgent, AppLog log)
    {
        Id = id;
        _ws = ws;
        Remote = remote;
        UserAgent = userAgent;
        _log = log;
    }

    public void EnqueueConfig(byte[] json)
    {
        lock (_sync)
        {
            if (_closed) return;
            // Old frames belong to the previous decoder configuration; drop them.
            _queue.Clear();
            _framesQueued = 0;
            _queue.Enqueue(new OutItem(json, isBinary: false, isFrame: false));
            _needKeyframe = true;
            ReleaseSignal();
        }
    }

    public void EnqueueText(byte[] json)
    {
        lock (_sync)
        {
            if (_closed) return;
            _queue.Enqueue(new OutItem(json, isBinary: false, isFrame: false));
            ReleaseSignal();
        }
    }

    public void EnqueueFrame(byte[] wire, bool isKeyframe)
    {
        lock (_sync)
        {
            if (_closed) return;
            if (_needKeyframe)
            {
                if (!isKeyframe) return;
                _needKeyframe = false;
            }

            if (_framesQueued >= MaxQueuedFrames)
            {
                if (!isKeyframe)
                {
                    // Wireless link is behind: skip forward to the next keyframe (at most ~1 s).
                    _needKeyframe = true;
                    return;
                }
                RemoveQueuedFramesLocked();
            }

            _queue.Enqueue(new OutItem(wire, isBinary: true, isFrame: true));
            _framesQueued++;
            ReleaseSignal();
        }
    }

    private void RemoveQueuedFramesLocked()
    {
        if (_queue.All(i => !i.IsFrame))
        {
            _framesQueued = 0;
            return;
        }
        var keep = new List<OutItem>();
        foreach (var item in _queue)
            if (!item.IsFrame) keep.Add(item);
        _queue.Clear();
        foreach (var item in keep) _queue.Enqueue(item);
        _framesQueued = 0;
    }

    private void ReleaseSignal()
    {
        try { _signal.Release(); } catch (SemaphoreFullException) { /* ignore */ }
    }

    public async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_ws.State != WebSocketState.Open) break;
                await _signal.WaitAsync(ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
                {
                    OutItem item;
                    lock (_sync)
                    {
                        if (_queue.Count == 0) break;
                        item = _queue.Dequeue();
                        if (item.IsFrame) _framesQueued = Math.Max(0, _framesQueued - 1);
                    }

                    await _ws.SendAsync(item.Payload, item.IsBinary ? WebSocketMessageType.Binary : WebSocketMessageType.Text,
                        true, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close.
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (!_closed) _log.Warn($"向观看端 #{Id} 发送失败: {ex.Message}");
            }
        }
        finally
        {
            Complete();
        }
    }

    public async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var text = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    text.Write(buffer, 0, result.Count);
                    if (text.Length > 64 * 1024) text.SetLength(0);
                    if (result.EndOfMessage)
                    {
                        var msg = Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length);
                        text.SetLength(0);
                        HandleTextMessage(msg);
                    }
                }
            }
        }
        catch (WebSocketException)
        {
            // Client went away.
        }
        finally
        {
            Complete();
        }
    }

    private void HandleTextMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl) || typeEl.GetString() != "ping")
                return;

            double t = 0;
            if (root.TryGetProperty("t", out var tEl) && tEl.ValueKind == JsonValueKind.Number)
                t = tEl.GetDouble();

            var reply = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "pong",
                t,
                serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }, ViewerHub.JsonOptions);
            EnqueueText(reply);
        }
        catch
        {
            // Ignore malformed client messages.
        }
    }

    public void Complete()
    {
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            _queue.Clear();
            _framesQueued = 0;
            ReleaseSignal();
        }
    }
}
