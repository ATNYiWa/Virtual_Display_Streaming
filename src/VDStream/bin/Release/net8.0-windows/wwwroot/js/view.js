(() => {
  'use strict';

  const $ = (id) => document.getElementById(id);
  const canvas = $('videoCanvas');
  const ctx = canvas.getContext('2d', { alpha: false, desynchronized: true });
  const mjpegImg = $('mjpegImg');
  const compatNote = $('compatNote');
  const waiting = $('waiting');
  const waitingText = $('waitingText');
  const connectScreen = $('connectScreen');
  const connectError = $('connectError');
  const codeForm = $('codeForm');
  const codeInput = $('codeInput');
  const connectBtn = $('connectBtn');
  const hud = $('hud');
  const hudDot = $('hudDot');
  const hudStatus = $('hudStatus');
  const badgeRes = $('badgeRes');
  const badgeFps = $('badgeFps');
  const badgeLatency = $('badgeLatency');
  const badgeBitrate = $('badgeBitrate');
  const fullscreenBtn = $('fullscreenBtn');
  const fullscreenLabel = $('fullscreenLabel');

  const supportsWebCodecs = typeof window.VideoDecoder === 'function' && typeof window.EncodedVideoChunk === 'function';
  const queryParams = new URLSearchParams(location.search);
  const forceMjpeg = queryParams.get('mode') === 'mjpeg' || queryParams.get('compat') === '1';
  const MJPEG_FPS = 15;
  const PLAYBACK_STALL_MS = 4000;
  const RENDER_QUEUE_LIMIT = 24;

  let token = '';
  let ws = null;
  let everOpened = false;
  let pausedByVisibility = false;
  let lastFailureWasAuth = false;
  let preferMjpeg = !supportsWebCodecs || forceMjpeg;
  let mjpegActive = false;
  let mjpegStreaming = false;
  let mjpegPollTimer = null;
  let mjpegStatusAbort = null;
  let mjpegRetryTimer = null;
  let mjpegFallbackScheduled = false;

  let reconnectTimer = null;
  let reconnectAttempt = 0;
  let waitHintTimer = null;
  let pingTimer = null;
  let statsTimer = null;
  let hudHideTimer = null;
  let wakeLock = null;

  let currentConfig = null;
  let decoder = null;
  let decoderBroken = false;
  let needKeyframe = true;
  let live = false;
  let resyncCount = 0;

  let clockOffset = null;          // serverEpochMs - clientEpochMs
  let streamLatency = null;        // ms
  let lastFrameArrivalPerf = 0;
  let lastPingAt = 0;

  let renderedInWindow = 0;
  let bytesInWindow = 0;
  let lastWindowAt = performance.now();
  let totalFramesIn = 0;
  let totalFramesRendered = 0;
  let streamFps = 0;
  let streamMbps = 0;

  // ------------------------------------------------------------ helpers

  function normalizeCode(raw) {
    return String(raw || '').toUpperCase().replace(/[^A-Z0-9]/g, '');
  }

  function formatCode(raw) {
    const n = normalizeCode(raw);
    return n.length > 4 ? n.slice(0, 4) + '-' + n.slice(4, 8) : n;
  }

  function b64ToBytes(b64) {
    const bin = atob(b64);
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  }

  function showConnectError(message) {
    connectError.textContent = message;
    connectError.classList.remove('hidden');
  }

  function hideConnectError() {
    connectError.classList.add('hidden');
  }

  function setWaiting(show, text) {
    waiting.classList.toggle('hidden', !show);
    if (text != null) waitingText.textContent = text;
  }

  function setStatus(text, dot) {
    hudStatus.textContent = text;
    hudDot.className = 'dot ' + (dot || '');
  }

  function clearCanvas() {
    try {
      ctx.fillStyle = '#000';
      ctx.fillRect(0, 0, canvas.width, canvas.height);
    } catch (e) { /* ignore */ }
  }

  function showHud() {
    clearTimeout(hudHideTimer);
    hud.classList.remove('hidden', 'hud-hidden');
    document.body.classList.remove('hud-off');
  }

  function scheduleHudHide() {
    clearTimeout(hudHideTimer);
    if (!live) return;
    hudHideTimer = setTimeout(() => {
      if (live) {
        hud.classList.add('hud-hidden');
        document.body.classList.add('hud-off');
      }
    }, 3500);
  }

  function showConnectScreen(message) {
    clearTimeout(hudHideTimer);
    clearTimeout(waitHintTimer);
    waitHintTimer = null;
    hud.classList.add('hidden', 'hud-hidden');
    document.body.classList.remove('hud-off');
    waiting.classList.add('hidden');
    connectScreen.classList.remove('hidden');
    if (message) showConnectError(message);
    else hideConnectError();
  }

  // ------------------------------------------------------------ decoder

  function destroyDecoder() {
    const old = decoder;
    decoder = null;
    if (!old) return;
    try { if (old.state !== 'closed') old.close(); } catch (e) { /* ignore */ }
  }

  function createDecoder() {
    destroyDecoder();
    if (!currentConfig) return false;

    let description;
    try { description = b64ToBytes(currentConfig.description); }
    catch (e) {
      decoderBroken = true;
      setWaiting(true, '视频参数无效，无法初始化解码器');
      return false;
    }

    const variants = [
      { codec: currentConfig.codec, description, optimizeForLatency: true, hardwareAcceleration: 'prefer-hardware', avc: { format: 'avc' } },
      { codec: currentConfig.codec, description, optimizeForLatency: true },
      { codec: currentConfig.codec, description },
    ];

    let lastError = null;
    for (const cfg of variants) {
      let d = null;
      try {
        d = new VideoDecoder({ output: onVideoFrame, error: onDecoderError });
        d.configure(cfg);
        decoder = d;
        decoderBroken = false;
        return true;
      } catch (e) {
        lastError = e;
        try { if (d && d.state !== 'closed') d.close(); } catch (_) { /* ignore */ }
      }
    }

    decoderBroken = true;
    console.warn('VideoDecoder.configure failed:', lastError);
    setStatus('切换到兼容模式…', 'warn');
    setWaiting(true, '当前浏览器无法解码 H.264，正在切换到兼容模式（MJPEG）…');
    scheduleMjpegFallback();
    return false;
  }

  // WebCodecs exists but H.264 decoding is unavailable: switch to the MJPEG viewer.
  function scheduleMjpegFallback() {
    if (mjpegFallbackScheduled) return;
    mjpegFallbackScheduled = true;
    preferMjpeg = true;
    setTimeout(() => {
      mjpegFallbackScheduled = false;
      if (!mjpegActive) beginMjpeg();
    }, 60);
  }

  function onDecoderError(error) {
    const old = decoder;
    decoder = null;
    try { if (old && old.state !== 'closed') old.close(); } catch (e) { /* ignore */ }
    needKeyframe = true;
    if (live) {
      live = false;
      clearTimeout(hudHideTimer);
    }
    resyncCount++;
    console.warn('VideoDecoder error:', error);
    if (ws && ws.readyState === WebSocket.OPEN) {
      showHud();
      setStatus('正在恢复画面…', 'warn');
      setWaiting(true, '解码异常，正在等待关键帧恢复画面…');
    }
  }

  function onVideoFrame(frame) {
    try {
      if (currentConfig) {
        const w = currentConfig.width;
        const h = currentConfig.height;
        if (canvas.width !== w || canvas.height !== h) {
          canvas.width = w;
          canvas.height = h;
        }
        ctx.drawImage(frame, 0, 0, w, h);
      }
    } catch (e) {
      console.warn('drawImage failed:', e);
    } finally {
      try { frame.close(); } catch (e) { /* ignore */ }
    }

    renderedInWindow++;
    totalFramesRendered++;

    if (!live) {
      live = true;
      clearTimeout(waitHintTimer);
      waitHintTimer = null;
      setWaiting(false);
      showHud();
      setStatus('实时画面', 'ok');
      scheduleHudHide();
      acquireWakeLock();
    }
  }

  // ------------------------------------------------------------ protocol

  function handleText(msg) {
    if (!msg || typeof msg !== 'object') return;
    if (msg.type === 'config') {
      clearTimeout(waitHintTimer);
      waitHintTimer = null;
      applyConfig(msg);
    } else if (msg.type === 'pong') {
      handlePong(msg);
    } else if (msg.type === 'notice') {
      if (msg.message) {
        showHud();
        setWaiting(true, msg.message);
      }
    }
  }

  function applyConfig(cfg) {
    if (!cfg || !cfg.codec || !cfg.description) return;
    const width = Math.max(2, Number(cfg.width) || 1280);
    const height = Math.max(2, Number(cfg.height) || 720);
    currentConfig = {
      codec: cfg.codec,
      description: cfg.description,
      width,
      height,
      fps: Number(cfg.fps) || 60,
    };

    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
    }
    clearCanvas();
    badgeRes.textContent = `${width}×${height}`;

    live = false;
    needKeyframe = true;
    decoderBroken = false;
    clearTimeout(hudHideTimer);
    showHud();
    setStatus('缓冲中…', 'warn');
    setWaiting(true, '已收到视频参数，正在等待关键帧…');

    createDecoder();
  }

  function handleBinary(buffer) {
    if (!currentConfig || buffer.byteLength < 10) return;
    bytesInWindow += buffer.byteLength;
    totalFramesIn++;

    const view = new DataView(buffer);
    const flags = view.getUint8(0);
    const ts = view.getFloat64(1, true);
    const payload = new Uint8Array(buffer, 9);
    const isKey = (flags & 1) !== 0;

    if (decoderBroken) return;
    if (needKeyframe && !isKey) return;

    if (!decoder || decoder.state !== 'configured') {
      if (!isKey) return;
      if (!createDecoder()) return;
    }

    if (needKeyframe) {
      needKeyframe = false;
      waitHintTimer && clearTimeout(waitHintTimer);
      waitHintTimer = null;
      setStatus('解码中…', 'warn');
    }

    const now = performance.now();
    lastFrameArrivalPerf = now;
    if (clockOffset !== null) {
      const latency = (performance.timeOrigin + now) - ts + clockOffset;
      streamLatency = Math.max(0, latency);
    }

    try {
      decoder.decode(new EncodedVideoChunk({
        type: isKey ? 'key' : 'delta',
        timestamp: Math.round(ts * 1000),
        data: payload,
      }));
    } catch (e) {
      onDecoderError(e);
      return;
    }

    // If the decoder falls behind (slow device / throttled tab), drop to the next
    // keyframe instead of letting latency grow without bound.
    if (decoder && decoder.decodeQueueSize > RENDER_QUEUE_LIMIT) {
      destroyDecoder();
      needKeyframe = true;
      resyncCount++;
      live = false;
      showHud();
      setStatus('正在同步画面…', 'warn');
      setWaiting(true, '正在同步画面…');
    }
  }

  function sendPing() {
    if (ws && ws.readyState === WebSocket.OPEN) {
      lastPingAt = performance.now();
      try { ws.send(JSON.stringify({ type: 'ping', t: lastPingAt })); } catch (e) { /* ignore */ }
    }
  }

  function handlePong(msg) {
    if (typeof msg.t !== 'number' || typeof msg.serverTime !== 'number') return;
    const now = performance.now();
    const rtt = now - msg.t;
    if (rtt < 0 || rtt > 3000) return;
    // serverTime was sampled roughly half a round trip after msg.t.
    const sample = msg.serverTime - (performance.timeOrigin + msg.t + rtt / 2);
    clockOffset = clockOffset === null ? sample : clockOffset * 0.75 + sample * 0.25;
  }

  // ------------------------------------------------------------ timers & stats

  function startTimers() {
    stopPingTimer();
    sendPing();
    pingTimer = setInterval(sendPing, 2000);
  }

  function stopPingTimer() {
    if (pingTimer) {
      clearInterval(pingTimer);
      pingTimer = null;
    }
  }

  function tickStats() {
    const now = performance.now();

    if (mjpegActive) {
      const gotFrame = mjpegStreaming && mjpegImg.naturalWidth > 0;
      if (gotFrame) {
        if (!live) {
          live = true;
          setWaiting(false);
          showHud();
          setStatus('兼容模式 · MJPEG', 'ok');
          scheduleHudHide();
          acquireWakeLock();
        }
        badgeRes.textContent = `${mjpegImg.naturalWidth}×${mjpegImg.naturalHeight}`;
        badgeFps.textContent = `${MJPEG_FPS} fps`;
        badgeLatency.textContent = '兼容模式';
        badgeBitrate.textContent = 'MJPEG';
      } else if (!live) {
        badgeRes.textContent = '--';
        badgeFps.textContent = '-- fps';
        badgeLatency.textContent = '-- ms';
        badgeBitrate.textContent = 'MJPEG';
      }
      return;
    }

    const dt = Math.max(0.05, (now - lastWindowAt) / 1000);
    streamFps = renderedInWindow / dt;
    streamMbps = bytesInWindow * 8 / dt / 1e6;
    renderedInWindow = 0;
    bytesInWindow = 0;
    lastWindowAt = now;

    if (live) {
      badgeFps.textContent = `${Math.round(streamFps)} fps`;
      badgeBitrate.textContent = `${streamMbps.toFixed(1)} Mbps`;
      if (streamLatency !== null && now - lastFrameArrivalPerf < 2500) {
        badgeLatency.textContent = `${Math.max(0, Math.round(streamLatency))} ms`;
      } else {
        badgeLatency.textContent = '-- ms';
      }
    } else {
      badgeFps.textContent = '-- fps';
      badgeBitrate.textContent = '-- Mbps';
      badgeLatency.textContent = '-- ms';
    }
    if (!currentConfig) badgeRes.textContent = '--';

    // The host may have closed its virtual display or paused the stream while the
    // WebSocket stays open. Show a waiting overlay instead of a frozen picture.
    if (live && lastFrameArrivalPerf > 0 && now - lastFrameArrivalPerf > PLAYBACK_STALL_MS &&
        ws && ws.readyState === WebSocket.OPEN) {
      live = false;
      needKeyframe = true;
      destroyDecoder();
      showHud();
      setStatus('等待主机画面…', 'warn');
      setWaiting(true, '主机暂时没有画面，等待串流恢复…');
    }
  }

  // ------------------------------------------------------------ compatibility mode (MJPEG)

  // Used when WebCodecs is unavailable (old browser/webview, or plain-HTTP LAN access,
  // where browsers do not expose WebCodecs at all). Streams multipart JPEG into an <img>.
  function stopMjpeg() {
    mjpegActive = false;
    mjpegStreaming = false;
    if (mjpegPollTimer) { clearInterval(mjpegPollTimer); mjpegPollTimer = null; }
    if (mjpegRetryTimer) { clearTimeout(mjpegRetryTimer); mjpegRetryTimer = null; }
    if (mjpegStatusAbort) {
      const ctrl = mjpegStatusAbort;
      mjpegStatusAbort = null;
      try { ctrl.abort(); } catch (e) { /* ignore */ }
    }
    clearTimeout(hudHideTimer);
    try { mjpegImg.removeAttribute('src'); } catch (e) { /* ignore */ }
    mjpegImg.classList.add('hidden');
    canvas.classList.remove('hidden');
  }

  function stopMjpegStreamOnly() {
    mjpegStreaming = false;
    live = false;
    clearTimeout(hudHideTimer);
    try { mjpegImg.removeAttribute('src'); } catch (e) { /* ignore */ }
  }

  function beginMjpeg() {
    preferMjpeg = true;
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
    clearTimeout(waitHintTimer);
    waitHintTimer = null;
    closeSocketSilently();
    stopPingTimer();
    destroyDecoder();
    stopMjpeg();
    releaseWakeLock();

    if (token.length !== 8) {
      showConnectScreen();
      return;
    }

    clearCanvas();
    connectScreen.classList.add('hidden');
    hideConnectError();
    canvas.classList.add('hidden');
    mjpegImg.classList.remove('hidden');

    everOpened = false;
    live = false;
    currentConfig = null;
    streamLatency = null;
    badgeRes.textContent = '--';
    badgeFps.textContent = '-- fps';
    badgeLatency.textContent = '-- ms';
    badgeBitrate.textContent = 'MJPEG';

    showHud();
    setStatus('正在连接主机（兼容模式）…', 'warn');
    setWaiting(true, '正在连接主机（兼容模式 MJPEG）…');

    mjpegActive = true;
    mjpegStreaming = false;
    pollMjpegStatus();
    mjpegPollTimer = setInterval(pollMjpegStatus, 1500);
    acquireWakeLock();
  }

  async function pollMjpegStatus() {
    if (!mjpegActive || pausedByVisibility) return;
    if (mjpegStatusAbort) {
      try { mjpegStatusAbort.abort(); } catch (e) { /* ignore */ }
    }
    const ctrl = new AbortController();
    mjpegStatusAbort = ctrl;
    let res;
    let data;
    try {
      res = await fetch(`/api/viewer-status?t=${encodeURIComponent(token)}`, { cache: 'no-store', signal: ctrl.signal });
      if (!mjpegActive || ctrl !== mjpegStatusAbort) return;
      if (res.status === 401) { handleMjpegAuthFailure(); return; }
      if (!res.ok) throw new Error('HTTP ' + res.status);
      data = await res.json();
    } catch (e) {
      if (ctrl.signal.aborted || !mjpegActive) return;
      stopMjpegStreamOnly();
      showHud();
      setStatus('连接已断开，正在重连…', 'danger');
      setWaiting(true, '连接已断开，正在重连…（兼容模式）');
      return;
    }
    if (!mjpegActive || ctrl !== mjpegStatusAbort) return;

    if (data && data.hasTarget) {
      if (!mjpegStreaming) startMjpegStream();
    } else if (mjpegStreaming || live) {
      stopMjpegStreamOnly();
      showHud();
      setStatus('等待主机画面…', 'warn');
      setWaiting(true, '已连接主机，正在等待主机开启虚拟屏 / 串流…（兼容模式）');
    } else {
      showHud();
      setStatus('已连接，等待画面…', 'warn');
      setWaiting(true, '已连接主机，正在等待主机开启虚拟屏 / 串流…（兼容模式）');
    }
  }

  function startMjpegStream() {
    mjpegStreaming = true;
    live = false;
    showHud();
    setStatus('正在缓冲画面…', 'warn');
    setWaiting(true, '正在获取画面（兼容模式 MJPEG）…');
    mjpegImg.src = `/api/mjpeg?t=${encodeURIComponent(token)}&_=${Date.now()}`;
  }

  function handleMjpegAuthFailure() {
    lastFailureWasAuth = true;
    stopMjpeg();
    showConnectScreen('无法连接：访问码不正确，或主机已重启导致访问码失效');
    codeInput.value = formatCode(token);
    setTimeout(() => {
      try { codeInput.focus(); codeInput.select(); } catch (e) { /* ignore */ }
    }, 80);
  }

  function onMjpegError() {
    if (!mjpegActive || !mjpegStreaming) return;
    mjpegStreaming = false;
    live = false;
    clearTimeout(hudHideTimer);
    showHud();
    setStatus('画面中断，正在重连…', 'warn');
    setWaiting(true, '画面流已中断，正在重连…（兼容模式）');
    clearTimeout(mjpegRetryTimer);
    mjpegRetryTimer = setTimeout(() => {
      if (mjpegActive && !mjpegStreaming) pollMjpegStatus();
    }, 800);
  }

  // ------------------------------------------------------------ socket lifecycle

  function closeSocketSilently() {
    const sock = ws;
    ws = null;
    if (!sock) return;
    sock.onopen = null;
    sock.onmessage = null;
    sock.onclose = null;
    sock.onerror = null;
    try { sock.close(); } catch (e) { /* ignore */ }
  }

  function beginConnect() {
    if (!supportsWebCodecs || preferMjpeg) {
      beginMjpeg();
      return;
    }
    if (token.length !== 8) {
      showConnectScreen();
      return;
    }

    stopMjpeg();
    mjpegFallbackScheduled = false;
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
    clearTimeout(waitHintTimer);
    waitHintTimer = null;
    closeSocketSilently();
    stopPingTimer();
    destroyDecoder();
    releaseWakeLock();

    everOpened = false;
    live = false;
    currentConfig = null;
    clockOffset = null;
    streamLatency = null;
    needKeyframe = true;
    decoderBroken = false;
    resyncCount = 0;
    renderedInWindow = 0;
    bytesInWindow = 0;
    lastWindowAt = performance.now();
    lastFrameArrivalPerf = 0;
    badgeRes.textContent = '--';
    badgeFps.textContent = '-- fps';
    badgeLatency.textContent = '-- ms';
    badgeBitrate.textContent = '-- Mbps';
    clearCanvas();

    connectScreen.classList.add('hidden');
    hideConnectError();
    showHud();
    setStatus('正在连接主机…', 'warn');
    setWaiting(true, '正在连接主机…');

    const proto = location.protocol === 'https:' ? 'wss://' : 'ws://';
    let sock;
    try {
      sock = new WebSocket(`${proto}${location.host}/ws?t=${encodeURIComponent(token)}`);
    } catch (e) {
      onSocketClosed(false);
      return;
    }
    ws = sock;
    sock.binaryType = 'arraybuffer';

    sock.onopen = () => {
      if (ws !== sock) return;
      everOpened = true;
      lastFailureWasAuth = false;
      reconnectAttempt = 0;
      setStatus('已连接，等待主机画面…', 'warn');
      setWaiting(true, '已连接主机，正在等待主机开启虚拟屏 / 串流…');
      startTimers();
      acquireWakeLock();
      waitHintTimer = setTimeout(() => {
        if (ws === sock && !live && !currentConfig) {
          setWaiting(true, '已连接主机，正在等待主机开启虚拟屏 / 串流…\n请确认电脑端控制台已开启虚拟屏或点击了“仅串流当前主屏”。');
        }
      }, 2200);
    };

    sock.onmessage = (ev) => {
      if (ws !== sock) return;
      if (typeof ev.data === 'string') {
        let msg;
        try { msg = JSON.parse(ev.data); } catch (e) { return; }
        handleText(msg);
      } else if (ev.data instanceof ArrayBuffer) {
        handleBinary(ev.data);
      }
    };

    sock.onclose = () => {
      if (ws !== sock) return;
      onSocketClosed(everOpened);
    };

    sock.onerror = () => { /* onclose always follows */ };
  }

  function onSocketClosed(wasOpened) {
    clearTimeout(waitHintTimer);
    waitHintTimer = null;
    closeSocketSilently();
    stopPingTimer();
    destroyDecoder();
    releaseWakeLock();
    live = false;
    currentConfig = null;
    needKeyframe = true;
    streamLatency = null;

    if (pausedByVisibility) return;

    if (!wasOpened) {
      // Handshake never completed: wrong/expired code, or host unreachable.
      lastFailureWasAuth = true;
      clearCanvas();
      showConnectScreen('无法连接：访问码不正确，或主机已重启导致访问码失效');
      codeInput.value = formatCode(token);
      setTimeout(() => {
        try { codeInput.focus(); codeInput.select(); } catch (e) { /* ignore */ }
      }, 80);
      return;
    }

    showHud();
    clearCanvas();
    setStatus('连接已断开，正在重连…', 'danger');
    setWaiting(true, '连接已断开，正在重连…');
    reconnectAttempt++;
    const delay = Math.min(4000, 600 + reconnectAttempt * 500);
    clearTimeout(reconnectTimer);
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      if (!pausedByVisibility && !document.hidden) beginConnect();
    }, delay);
  }

  // ------------------------------------------------------------ wake lock & fullscreen

  async function acquireWakeLock() {
    try {
      if (!('wakeLock' in navigator) || document.visibilityState !== 'visible' || wakeLock) return;
      const wl = await navigator.wakeLock.request('screen');
      wakeLock = wl;
      wl.addEventListener('release', () => {
        if (wakeLock === wl) wakeLock = null;
      });
    } catch (e) {
      wakeLock = null;
    }
  }

  function releaseWakeLock() {
    const wl = wakeLock;
    wakeLock = null;
    try { if (wl) wl.release(); } catch (e) { /* ignore */ }
  }

  function updateFullscreenLabel() {
    const active = !!(document.fullscreenElement || document.webkitFullscreenElement);
    fullscreenLabel.textContent = active ? '退出' : '全屏';
    fullscreenBtn.title = active ? '退出全屏' : '全屏';
  }

  fullscreenBtn.addEventListener('click', () => {
    const de = document.documentElement;
    try {
      const active = document.fullscreenElement || document.webkitFullscreenElement;
      if (!active) {
        const req = de.requestFullscreen || de.webkitRequestFullscreen;
        if (req) {
          const p = req.call(de);
          if (p && typeof p.catch === 'function') p.catch(() => {});
        }
      } else {
        const exit = document.exitFullscreen || document.webkitExitFullscreen;
        if (exit) {
          const p = exit.call(document);
          if (p && typeof p.catch === 'function') p.catch(() => {});
        }
      }
    } catch (e) { /* ignore */ }
  });
  document.addEventListener('fullscreenchange', updateFullscreenLabel);
  document.addEventListener('webkitfullscreenchange', updateFullscreenLabel);

  // Tap the picture to toggle the HUD.
  document.addEventListener('pointerdown', (ev) => {
    if (connectScreen.classList.contains('hidden') === false) return;
    if (ev.target && ev.target.closest && ev.target.closest('#hud')) return;
    if (hud.classList.contains('hud-hidden')) {
      hud.classList.remove('hud-hidden');
      document.body.classList.remove('hud-off');
      scheduleHudHide();
    } else if (live) {
      clearTimeout(hudHideTimer);
      hud.classList.add('hud-hidden');
      document.body.classList.add('hud-off');
    }
  });

  // ------------------------------------------------------------ input & visibility

  codeInput.addEventListener('input', () => {
    const raw = codeInput.value;
    const clean = raw.toUpperCase().replace(/[^A-Z0-9-]/g, '');
    if (clean !== raw) {
      const pos = codeInput.selectionStart;
      codeInput.value = clean;
      try { codeInput.setSelectionRange(pos, pos); } catch (e) { /* ignore */ }
    }
  });

  codeForm.addEventListener('submit', (ev) => {
    ev.preventDefault();
    const n = normalizeCode(codeInput.value);
    if (n.length !== 8) {
      showConnectError('请输入 8 位访问码（例如 ABCD-EFGH）');
      return;
    }
    token = n;
    lastFailureWasAuth = false;
    mjpegFallbackScheduled = false;
    codeInput.value = formatCode(n);
    codeInput.blur();
    hideConnectError();
    try {
      const url = new URL(location.href);
      url.searchParams.set('t', token);
      history.replaceState(null, '', url);
    } catch (e) { /* ignore */ }
    if (preferMjpeg || !supportsWebCodecs) beginMjpeg();
    else beginConnect();
  });

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      pausedByVisibility = true;
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
      clearTimeout(waitHintTimer);
      waitHintTimer = null;
      stopMjpeg();
      closeSocketSilently();
      stopPingTimer();
      destroyDecoder();
      releaseWakeLock();
      live = false;
      currentConfig = null;
      needKeyframe = true;
    } else if (pausedByVisibility) {
      pausedByVisibility = false;
      if (token.length === 8 && !lastFailureWasAuth) {
        if (preferMjpeg || !supportsWebCodecs) beginMjpeg();
        else beginConnect();
      }
    }
  });

  window.addEventListener('pagehide', () => {
    pausedByVisibility = true;
    clearTimeout(reconnectTimer);
    stopMjpeg();
    closeSocketSilently();
    stopPingTimer();
    destroyDecoder();
    releaseWakeLock();
  });

  // ------------------------------------------------------------ diagnostics

  window.__vdStats = () => ({
    mode: preferMjpeg ? 'mjpeg' : 'h264',
    supportsWebCodecs,
    secureContext: !!window.isSecureContext,
    live,
    everOpened,
    wsState: ws ? ws.readyState : -1,
    decoderState: decoder ? decoder.state : null,
    decoderBroken,
    needKeyframe,
    resyncCount,
    canvasWidth: canvas.width,
    canvasHeight: canvas.height,
    codec: currentConfig ? currentConfig.codec : null,
    fps: Math.round(streamFps * 10) / 10,
    mbps: Math.round(streamMbps * 100) / 100,
    latencyMs: streamLatency === null ? null : Math.round(streamLatency),
    totalFramesIn,
    totalFramesRendered,
    mjpegActive,
    mjpegStreaming,
    mjpegWidth: mjpegImg.naturalWidth,
    mjpegHeight: mjpegImg.naturalHeight,
    mjpegSrc: mjpegImg.getAttribute('src') || '',
    connectError: connectError.classList.contains('hidden') ? '' : connectError.textContent,
    waitingText: waiting.classList.contains('hidden') ? '' : waitingText.textContent,
    hudStatus: hudStatus.textContent,
  });

  // ------------------------------------------------------------ boot

  statsTimer = setInterval(tickStats, 500);
  mjpegImg.addEventListener('error', onMjpegError);

  const initial = normalizeCode(queryParams.get('t') || '');
  if (!supportsWebCodecs) {
    preferMjpeg = true;
    compatNote.classList.remove('hidden');
  } else if (forceMjpeg) {
    preferMjpeg = true;
    compatNote.textContent = '已按链接参数启用兼容模式（MJPEG，约 720p · 15fps）。';
    compatNote.classList.remove('hidden');
  }

  if (initial.length === 8) {
    token = initial;
    codeInput.value = formatCode(initial);
    connectScreen.classList.add('hidden');
    if (preferMjpeg) beginMjpeg();
    else beginConnect();
  } else {
    if (initial.length > 0) codeInput.value = formatCode(initial);
    showConnectScreen();
    setTimeout(() => {
      try { codeInput.focus(); } catch (e) { /* ignore */ }
    }, 120);
  }

  // Free timers when the page is unloaded.
  window.addEventListener('unload', () => {
    if (statsTimer) clearInterval(statsTimer);
  });
})();
