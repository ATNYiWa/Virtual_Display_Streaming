(() => {
  'use strict';

  const RESOLUTIONS = [
    { w: 1280, h: 720, label: '1280 × 720（HD）' },
    { w: 1600, h: 900, label: '1600 × 900（HD+）' },
    { w: 1920, h: 1080, label: '1920 × 1080（推荐）' },
    { w: 1920, h: 1200, label: '1920 × 1200（16:10）' },
    { w: 2560, h: 1440, label: '2560 × 1440（2K）' },
    { w: 2560, h: 1600, label: '2560 × 1600（2K 16:10）' },
    { w: 3440, h: 1440, label: '3440 × 1440（带鱼屏）' },
    { w: 3840, h: 2160, label: '3840 × 2160（4K）' },
  ];
  const HZ_OPTIONS = [60, 144, 240];
  const QUALITY = [
    { id: 'smooth', name: '流畅', detail: '720p · 30fps · 4 Mbps' },
    { id: 'balanced', name: '均衡', detail: '1080p · 60fps · 10 Mbps' },
    { id: 'high', name: '高清', detail: '1440p · 60fps · 18 Mbps' },
  ];

  const $ = (id) => document.getElementById(id);
  const el = {
    topDot: $('topDot'), topStatusText: $('topStatusText'),
    driverBanner: $('driverBanner'), driverBannerTitle: $('driverBannerTitle'), driverBannerText: $('driverBannerText'),
    installDriverBtn: $('installDriverBtn'), ffmpegBanner: $('ffmpegBanner'),
    heroTitle: $('heroTitle'), heroDesc: $('heroDesc'), urlBox: $('urlBox'), viewerUrl: $('viewerUrl'),
    urlSelect: $('urlSelect'),
    copyUrlBtn: $('copyUrlBtn'), accessCode: $('accessCode'), copyCodeBtn: $('copyCodeBtn'),
    viewerCount: $('viewerCount'), viewerPulse: $('viewerPulse'),
    primaryActionBtn: $('primaryActionBtn'), primaryTestBtn: $('primaryTestBtn'),
    qrImg: $('qrImg'), qrPlaceholder: $('qrPlaceholder'), qrCaption: $('qrCaption'),
    vddBadge: $('vddBadge'), resSelect: $('resSelect'), hzSelect: $('hzSelect'),
    applyDisplayBtn: $('applyDisplayBtn'), removeDisplayBtn: $('removeDisplayBtn'),
    streamBadge: $('streamBadge'), qualityGroup: $('qualityGroup'), encoderSelect: $('encoderSelect'),
    captureSelect: $('captureSelect'), mouseCheck: $('mouseCheck'),
    displayCount: $('displayCount'), displayList: $('displayList'),
    driverBadge: $('driverBadge'), stStream: $('stStream'), stTarget: $('stTarget'), stOutput: $('stOutput'),
    stEncoder: $('stEncoder'), stRate: $('stRate'), stViewers: $('stViewers'), streamError: $('streamError'),
    firewallBtn: $('firewallBtn'), logBox: $('logBox'), toast: $('toast'),
  };

  let state = null;
  let busy = false;
  let loading = false;
  let formDirty = false;
  let installBusyUntil = 0;
  let installPollTimer = null;
  let lastLogKey = '';
  let lastQrKey = '';
  let lastUrlOptionsKey = '';
  let selectedIp = null;
  let lastEncoderKey = '';
  let toastTimer = null;
  let offline = false;

  // ---------------------------------------------------------------- utils

  function esc(value) {
    return String(value == null ? '' : value)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }

  function toast(message, kind) {
    el.toast.textContent = message;
    el.toast.className = 'toast show' + (kind ? ' ' + kind : '');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { el.toast.className = 'toast'; }, 3200);
  }

  async function api(path, method, body) {
    const opts = { method: method || 'GET', cache: 'no-store', headers: {} };
    if (body !== undefined) {
      opts.headers['Content-Type'] = 'application/json';
      opts.body = JSON.stringify(body);
    }
    let res;
    try {
      res = await fetch(path, opts);
    } catch (e) {
      throw new Error('无法连接本地服务，请确认程序仍在运行');
    }
    let data = null;
    try { data = await res.json(); } catch (e) { /* non-JSON response */ }
    if (!res.ok || (data && data.ok === false)) {
      throw new Error((data && (data.error || data.message)) || `请求失败（HTTP ${res.status}）`);
    }
    return data;
  }

  async function copyText(text, okMessage) {
    if (!text) return;
    try {
      if (navigator.clipboard && window.isSecureContext) {
        await navigator.clipboard.writeText(text);
      } else {
        const ta = document.createElement('textarea');
        ta.value = text;
        ta.style.position = 'fixed';
        ta.style.opacity = '0';
        document.body.appendChild(ta);
        ta.select();
        document.execCommand('copy');
        document.body.removeChild(ta);
      }
      toast(okMessage || '已复制', 'ok');
    } catch (e) {
      toast('复制失败，请手动选择文本复制', 'error');
    }
  }

  async function runAction(fn) {
    if (busy) return;
    busy = true;
    render();
    try {
      await fn();
    } catch (e) {
      toast(e.message || '操作失败', 'error');
    } finally {
      busy = false;
      await loadState();
    }
  }

  // ---------------------------------------------------------------- static setup

  function initStaticControls() {
    el.resSelect.innerHTML = RESOLUTIONS.map(r => `<option value="${r.w}x${r.h}">${esc(r.label)}</option>`).join('');
    el.hzSelect.innerHTML = HZ_OPTIONS.map(h => `<option value="${h}">${h} Hz</option>`).join('');
    el.qualityGroup.innerHTML = QUALITY.map(q =>
      `<button type="button" class="seg-btn" data-quality="${q.id}"><strong>${esc(q.name)}</strong><small>${esc(q.detail)}</small></button>`
    ).join('');

    el.resSelect.addEventListener('change', () => { formDirty = true; });
    el.hzSelect.addEventListener('change', () => { formDirty = true; });

    el.qualityGroup.addEventListener('click', (ev) => {
      const btn = ev.target.closest('.seg-btn');
      if (!btn || busy || !state) return;
      const id = btn.dataset.quality;
      if (state.settings.stream.quality === id) return;
      saveStream({ quality: id }, '画质已切换');
    });

    el.encoderSelect.addEventListener('change', () => saveStream({ encoder: el.encoderSelect.value }, '编码器已更新'));
    el.captureSelect.addEventListener('change', () => saveStream({ capture: el.captureSelect.value }, '采集方式已更新'));
    el.mouseCheck.addEventListener('change', () => saveStream({ drawMouse: el.mouseCheck.checked }, '鼠标显示已更新'));

    el.primaryActionBtn.addEventListener('click', onPrimaryAction);
    el.primaryTestBtn.addEventListener('click', onPrimaryTest);
    el.applyDisplayBtn.addEventListener('click', () => {
      if (!state || busy) return;
      if (!state.driver.installed) { installDriver(); return; }
      addDisplayFromForm();
    });
    el.removeDisplayBtn.addEventListener('click', () => {
      if (busy) return;
      runAction(async () => {
        const r = await api('/api/displays/remove', 'POST');
        toast(r.message || '虚拟显示器已关闭', 'ok');
      });
    });
    el.installDriverBtn.addEventListener('click', installDriver);
    el.firewallBtn.addEventListener('click', () => {
      runAction(async () => {
        const r = await api('/api/setup/firewall', 'POST');
        toast(r.message || '已请求放行防火墙端口', 'ok');
      });
    });
    el.copyUrlBtn.addEventListener('click', () => {
      const info = getSelectedUrlInfo();
      copyText(info && info.url, '观看链接已复制');
    });
    el.urlSelect.addEventListener('change', () => {
      selectedIp = el.urlSelect.value;
      render();
    });
    el.copyCodeBtn.addEventListener('click', () => copyText(state && state.access.code, '访问码已复制'));
    el.qrImg.addEventListener('error', () => {
      el.qrImg.classList.add('hidden');
      el.qrPlaceholder.classList.remove('hidden');
      el.qrCaption.textContent = '二维码生成失败，请手动输入链接';
    });
  }

  function selectedResolution() {
    const [w, h] = (el.resSelect.value || '1920x1080').split('x').map(Number);
    const hz = Number(el.hzSelect.value || 60);
    return { width: w, height: h, hz };
  }

  function addDisplayFromForm() {
    if (!state.ffmpeg.available) { toast('未找到 FFmpeg，无法串流', 'error'); return; }
    const mode = selectedResolution();
    runAction(async () => {
      const r = await api('/api/displays/add', 'POST', mode);
      formDirty = false;
      toast(r.message || '虚拟显示器已开启', 'ok');
    });
  }

  function onPrimaryAction() {
    if (!state || busy) return;
    const target = state.target;
    if (target) {
      // A stream target (virtual display, primary test mode, or another monitor) takes
      // precedence: this button always stops it, even when the VDD driver is missing.
      if (target.kind === 'virtual') {
        runAction(async () => {
          const r = await api('/api/displays/remove', 'POST');
          toast(r.message || '虚拟显示器已关闭', 'ok');
        });
      } else {
        runAction(async () => {
          await api('/api/stream/target', 'POST', { deviceName: '' });
          toast('已停止串流', 'ok');
        });
      }
      return;
    }
    if (!state.driver.installed) { installDriver(); return; }
    addDisplayFromForm();
  }

  function onPrimaryTest() {
    if (!state || busy) return;
    if (!state.ffmpeg.available) { toast('未找到 FFmpeg，无法串流', 'error'); return; }
    const primary = state.displays.find(d => d.isPrimary) || state.displays[0];
    if (!primary) { toast('没有检测到活动显示器', 'error'); return; }
    runAction(async () => {
      await api('/api/stream/target', 'POST', { deviceName: primary.deviceName });
      toast(`已切换到 ${primary.deviceName}（测试模式，未创建虚拟屏）`, 'ok');
    });
  }

  function saveStream(patch, okMessage) {
    if (!state || busy) return;
    const s = state.settings;
    const payload = {
      port: s.port,
      openBrowser: s.openBrowser,
      virtualDisplay: Object.assign({}, s.virtualDisplay),
      stream: Object.assign({}, s.stream, patch),
    };
    runAction(async () => {
      await api('/api/settings', 'POST', payload);
      toast(okMessage || '串流设置已应用', 'ok');
    });
  }

  async function installDriver() {
    if (busy) return;
    busy = true;
    render();
    try {
      const r = await api('/api/setup/install-driver', 'POST');
      installBusyUntil = Date.now() + 20000;
      toast(r.message || '已打开安装窗口', 'ok');
      if (installPollTimer) clearInterval(installPollTimer);
      installPollTimer = setInterval(async () => {
        await loadState();
        if (state && state.driver.installed) {
          clearInterval(installPollTimer);
          installPollTimer = null;
          installBusyUntil = 0;
          toast('虚拟显示驱动已就绪', 'ok');
        }
      }, 1200);
    } catch (e) {
      toast(e.message || '启动安装失败', 'error');
    } finally {
      busy = false;
      await loadState();
    }
  }

  // ---------------------------------------------------------------- load + render

  async function loadState() {
    if (loading) return;
    loading = true;
    try {
      const res = await fetch('/api/state', { cache: 'no-store' });
      if (!res.ok) throw new Error('bad status');
      state = await res.json();
      offline = false;
      render();
    } catch (e) {
      offline = true;
      el.topDot.className = 'dot danger';
      el.topStatusText.textContent = '本地服务未响应，正在重试…';
    } finally {
      loading = false;
    }
  }

  function getSelectedUrlInfo() {
    if (!state || !Array.isArray(state.urls) || state.urls.length === 0) return null;
    return state.urls.find(u => u.ip === selectedIp) || state.urls[0];
  }

  function ensureOption(select, value, label) {
    if (![...select.options].some(o => o.value === value)) {
      const opt = document.createElement('option');
      opt.value = value;
      opt.textContent = label;
      select.appendChild(opt);
    }
  }

  function syncForm() {
    const vd = state.settings.virtualDisplay;
    const resVal = `${vd.width}x${vd.height}`;
    ensureOption(el.resSelect, resVal, `${vd.width} × ${vd.height}（当前）`);
    if (!formDirty) el.resSelect.value = resVal;

    ensureOption(el.hzSelect, String(vd.hz), `${vd.hz} Hz`);
    if (!formDirty) el.hzSelect.value = String(vd.hz);

    const enc = state.settings.stream.encoder;
    const encKey = JSON.stringify(state.ffmpeg.encoders) + '|' + enc;
    if (encKey !== lastEncoderKey) {
      lastEncoderKey = encKey;
      const opts = [`<option value="auto">自动（优先硬件编码）</option>`];
      for (const e of state.ffmpeg.encoders) opts.push(`<option value="${esc(e.id)}">${esc(e.name)}</option>`);
      if (enc !== 'auto' && !state.ffmpeg.encoders.some(e => e.id === enc)) {
        opts.push(`<option value="${esc(enc)}">${esc(enc)}（当前不可用）</option>`);
      }
      el.encoderSelect.innerHTML = opts.join('');
      el.encoderSelect.value = enc;
      el.encoderSelect.disabled = busy || !state.ffmpeg.available;
    }
    el.captureSelect.value = state.settings.stream.capture;
    el.mouseCheck.checked = !!state.settings.stream.drawMouse;
  }

  function render() {
    if (!state) return;
    const s = state;
    const stream = s.stream;
    const driver = s.driver;
    const target = s.target;
    const vddActive = s.vdd.active;
    const ffmpegOk = s.ffmpeg.available;
    const now = Date.now();

    // Top bar
    el.topDot.className = 'dot ' + (driver.installed ? 'ok' : 'warn');
    el.topStatusText.textContent = `服务运行中 · ${s.urls.length > 0 ? s.urls[0].ip + ':' + s.app.port : 'localhost:' + s.app.port}`;

    // Driver banner
    if (driver.status === 'ok') {
      el.driverBanner.classList.add('hidden');
    } else {
      el.driverBanner.classList.remove('hidden');
      const titles = {
        not_installed: '需要安装虚拟显示驱动',
        disabled: '虚拟显示驱动已被禁用',
        restart_required: '安装完成，需要重启 Windows',
        service_disabled: '虚拟显示驱动服务被禁用',
      };
      el.driverBannerTitle.textContent = titles[driver.status] || '虚拟显示驱动不可用';
      let text = driver.message || '虚拟显示驱动当前不可用。';
      if (driver.status === 'not_installed') {
        text += ' Windows 没有内置虚拟显示器，安装后即可一键创建虚拟屏。';
      }
      el.driverBannerText.textContent = text;

      const installing = now < installBusyUntil;
      el.installDriverBtn.disabled = busy || installing;
      el.installDriverBtn.innerHTML = installing
        ? '<span class="spinner sm"></span> 等待管理员安装…'
        : (driver.status === 'not_installed' ? '安装驱动（需要管理员）' : '重新安装驱动（需要管理员）');
    }

    // FFmpeg banner
    el.ffmpegBanner.classList.toggle('hidden', ffmpegOk);

    // Access / QR / viewer address selection
    el.accessCode.textContent = s.access.code;
    const urls = Array.isArray(s.urls) ? s.urls : [];
    if (urls.length === 0) {
      selectedIp = null;
      lastUrlOptionsKey = '';
      el.urlBox.classList.add('hidden');
      el.qrImg.classList.add('hidden');
      el.qrPlaceholder.classList.remove('hidden');
      el.qrCaption.textContent = '未检测到可用的网络地址，请检查 WiFi / 电脑热点';
      lastQrKey = '';
    } else {
      let info = urls.find(u => u.ip === selectedIp);
      if (!info) {
        info = urls[0];
        selectedIp = info.ip;
      }

      el.urlBox.classList.remove('hidden');
      el.viewerUrl.textContent = info.url;

      const optionsKey = urls.map(u => u.ip + '|' + (u.label || '') + '|' + (u.kind || '')).join(';');
      if (optionsKey !== lastUrlOptionsKey) {
        lastUrlOptionsKey = optionsKey;
        el.urlSelect.innerHTML = urls.map(u =>
          `<option value="${esc(u.ip)}">${esc(u.label || '网络')} · ${esc(u.ip)}</option>`).join('');
      }
      el.urlSelect.value = info.ip;
      el.urlSelect.classList.toggle('hidden', urls.length <= 1);

      const caption = info.kind === 'hotspot'
        ? '手机连接“电脑热点”后扫码，或输入访问码观看'
        : info.kind === 'wifi'
          ? '手机连接同一 WiFi 后扫码，或输入访问码观看'
          : '手机与电脑处于同一网络时扫码，或输入访问码观看';
      const qrKey = info.url + '|' + caption;
      if (lastQrKey !== qrKey) {
        lastQrKey = qrKey;
        el.qrPlaceholder.classList.add('hidden');
        el.qrImg.classList.remove('hidden');
        el.qrCaption.textContent = caption;
        el.qrImg.src = '/api/qr?ip=' + encodeURIComponent(info.ip) + '&v=' + encodeURIComponent(info.url);
      }
    }
    const viewers = stream.viewerCount || 0;
    el.viewerCount.textContent = viewers > 0 ? `${viewers} 台设备正在观看` : '暂无设备连接';
    el.viewerPulse.style.opacity = viewers > 0 ? '1' : '0.3';

    // Hero
    let heroTitle, heroDesc, primaryLabel, primaryClass;
    if (!target) {
      heroTitle = '用手机 / 平板扩展你的 Windows 桌面';
      heroDesc = '创建一块虚拟显示器，把要投屏的窗口拖过去，再通过 WiFi 实时传输到其他设备。';
      primaryLabel = driver.installed ? '开启虚拟屏' : '先安装虚拟显示驱动';
      primaryClass = driver.installed ? 'btn btn-primary btn-lg' : 'btn btn-ghost btn-lg';
    } else if (target.kind === 'virtual') {
      heroTitle = '虚拟屏已开启，等待设备观看';
      heroDesc = `${target.deviceName} · ${target.width}×${target.height} @ ${target.hz}Hz。把要投屏的窗口拖到这块虚拟屏上，再让其他设备扫码观看。`;
      primaryLabel = '关闭虚拟屏并停止';
      primaryClass = 'btn btn-danger-ghost btn-lg';
    } else {
      heroTitle = '正在串流当前主显示器';
      heroDesc = `${target.deviceName} · ${target.width}×${target.height} @ ${target.hz}Hz（测试模式，未创建虚拟屏）。`;
      primaryLabel = '停止串流';
      primaryClass = 'btn btn-danger-ghost btn-lg';
    }
    el.heroTitle.textContent = heroTitle;
    el.heroDesc.textContent = heroDesc;
    el.primaryActionBtn.textContent = primaryLabel;
    el.primaryActionBtn.className = primaryClass;
    el.primaryActionBtn.disabled = busy || (!!target && !driver.installed && target.kind === 'virtual');

    const primaryDisplay = s.displays.find(d => d.isPrimary);
    const showTest = !target && !vddActive;
    el.primaryTestBtn.classList.toggle('hidden', !showTest);
    el.primaryTestBtn.disabled = busy || !ffmpegOk || !primaryDisplay;

    // Virtual display card
    if (vddActive) {
      const vd = s.vdd.displays[0];
      el.vddBadge.textContent = vd ? `已开启 · ${vd.deviceName}` : '已开启';
      el.vddBadge.className = 'badge accent';
    } else {
      el.vddBadge.textContent = '未开启';
      el.vddBadge.className = 'badge';
    }
    syncForm();
    el.applyDisplayBtn.textContent = vddActive ? '应用分辨率 / 刷新率' : '开启虚拟屏';
    el.applyDisplayBtn.disabled = busy || !driver.installed || !ffmpegOk;
    el.removeDisplayBtn.disabled = busy || !vddActive;

    // Stream card
    const stateBadge = { live: ['串流中', 'ok'], starting: ['启动中…', 'accent'], error: ['异常', 'danger'] }[stream.state]
      || [target ? '待机' : '未开启', target ? 'warn' : ''];
    el.streamBadge.textContent = stateBadge[0];
    el.streamBadge.className = 'badge' + (stateBadge[1] ? ' ' + stateBadge[1] : '');

    el.qualityGroup.querySelectorAll('.seg-btn').forEach(btn => {
      btn.classList.toggle('active', btn.dataset.quality === s.settings.stream.quality);
      btn.disabled = busy || !ffmpegOk;
    });
    el.encoderSelect.disabled = busy || !ffmpegOk;
    el.captureSelect.disabled = busy || !ffmpegOk;
    el.mouseCheck.disabled = busy || !ffmpegOk;

    // Display list
    const displays = s.displays || [];
    el.displayCount.textContent = `${displays.length} 台活动显示器`;
    if (displays.length === 0) {
      el.displayList.innerHTML = '<div class="empty-note">没有检测到活动显示器</div>';
    } else {
      el.displayList.innerHTML = displays.map(d => {
        const badges = [];
        if (d.isPrimary) badges.push('<span class="badge accent">主屏</span>');
        if (d.isVirtual) badges.push('<span class="badge purple">虚拟屏</span>');
        if (target && target.deviceName === d.deviceName) badges.push('<span class="badge ok">串流目标</span>');
        const cls = ['display-item'];
        if (d.isVirtual) cls.push('is-virtual');
        if (target && target.deviceName === d.deviceName) cls.push('is-target');
        const sub = [d.adapter, d.monitor].filter(Boolean).join(' · ') || '未知显示设备';
        return `<div class="${cls.join(' ')}">
          <div class="display-icon">
            <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="1.7"><rect x="2.5" y="4" width="19" height="13" rx="2.2"/><path d="M8 20.5h8M12 17v3.5"/></svg>
          </div>
          <div class="display-main">
            <div class="display-title"><span>${esc(d.deviceName)}</span>${badges.join('')}</div>
            <div class="display-sub" title="${esc(sub)}">${esc(sub)}</div>
          </div>
          <div class="display-res">
            <strong>${d.width} × ${d.height}</strong>
            <span>${d.hz} Hz · (${d.x}, ${d.y})</span>
          </div>
        </div>`;
      }).join('');
    }

    // Sidebar status
    el.driverBadge.textContent = `驱动 ${driver.label}${driver.version ? ' v' + driver.version : ''}`;
    el.driverBadge.className = 'badge ' + (driver.installed ? 'ok' : (driver.status === 'not_installed' ? 'warn' : 'danger'));

    const streamText = {
      live: '串流中',
      starting: stream.message || '启动中…',
      error: '串流异常',
    }[stream.state] || (target ? (viewers > 0 ? '准备中…' : '待机 · 等待设备连接') : '未开启');
    el.stStream.textContent = streamText;
    el.stStream.style.color = stream.state === 'live' ? 'var(--ok)' : stream.state === 'error' ? 'var(--danger)' : '';

    el.stTarget.textContent = target
      ? `${target.deviceName} · ${target.width}×${target.height}@${target.hz}${target.kind === 'virtual' ? '（虚拟屏）' : target.kind === 'primary' ? '（主屏）' : ''}`
      : '未选择';

    if (stream.state === 'live') {
      el.stOutput.textContent = `${stream.outputWidth}×${stream.outputHeight} @ ${stream.outputFps}fps · ${stream.targetBitrateMbps} Mbps`;
      el.stEncoder.textContent = `${stream.encoderLabel || '—'} · ${stream.captureLabel || '—'}`;
      el.stRate.textContent = `${stream.fps || 0} fps · ${stream.bitrateMbps || 0} Mbps`;
    } else {
      el.stOutput.textContent = '—';
      el.stEncoder.textContent = '—';
      el.stRate.textContent = '—';
    }

    const viewerList = stream.viewers || [];
    el.stViewers.textContent = viewerList.length === 0
      ? '0 台'
      : `${viewerList.length} 台 · ${viewerList.slice(0, 2).map(v => v.remote).join('、')}${viewerList.length > 2 ? '…' : ''}`;

    if (stream.state === 'error' && stream.error) {
      el.streamError.classList.remove('hidden');
      el.streamError.textContent = (stream.message ? stream.message + '\n' : '') + stream.error;
    } else if (stream.state === 'starting' && stream.message) {
      el.streamError.classList.add('hidden');
    } else {
      el.streamError.classList.add('hidden');
    }

    renderLogs(s.logs || []);
  }

  function renderLogs(logs) {
    if (!logs.length) {
      if (lastLogKey !== 'empty') {
        lastLogKey = 'empty';
        el.logBox.innerHTML = '<div class="log-empty">暂无日志</div>';
      }
      return;
    }
    const last = logs[logs.length - 1];
    const key = logs.length + '|' + last.time + '|' + last.message;
    if (key === lastLogKey) return;
    lastLogKey = key;

    const box = el.logBox;
    const nearBottom = box.scrollHeight - box.scrollTop - box.clientHeight < 48;
    box.innerHTML = logs.map(l => {
      const lvl = l.level === 'warn' ? 'warn' : l.level === 'error' ? 'error' : 'info';
      const tag = lvl === 'warn' ? 'WARN' : lvl === 'error' ? 'ERR' : 'INFO';
      return `<div class="log-line"><span class="log-time">${esc(l.time)}</span><span class="log-lvl ${lvl}">${tag}</span><span class="log-msg">${esc(l.message)}</span></div>`;
    }).join('');
    if (nearBottom) box.scrollTop = box.scrollHeight;
  }

  // ---------------------------------------------------------------- boot

  initStaticControls();
  loadState();
  setInterval(loadState, 1500);
})();
