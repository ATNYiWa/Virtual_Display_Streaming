# VDStream · 无线虚拟扩展屏

在 Windows 上创建一块**虚拟显示器**，把虚拟屏上的桌面内容低延迟地通过 **WiFi** 实时传输到手机、平板或另一台电脑的浏览器中显示。

- 电脑端：一个 ASP.NET Core 控制台程序（`VDStream.exe`），负责创建虚拟显示器、采集桌面、H.264 硬件编码和推流。
- 观看端：直接用浏览器打开链接或扫二维码，无需安装 App。支持 WebCodecs 时走 H.264 低延迟模式（WebSocket + WebCodecs）；**手机通过局域网 HTTP 访问时浏览器不会开放 WebCodecs，会自动切换到 MJPEG 兼容模式**，老浏览器/内置浏览器也能看。
- 虚拟显示器：使用有正式签名的 **Parsec Virtual Display Driver (VDD)**，通过其公开的 IOCTL 接口创建/移除，程序退出或崩溃后由驱动看门狗自动清理。

```
┌──────────────────────────── Windows 电脑 ────────────────────────────┐        ┌── 手机 / 平板 / 电脑 ──┐
│                                                                      │        │                        │
│  ┌────────────────┐   IOCTL + 100ms 心跳   ┌────────────────────┐   │  WiFi  │  Chrome / Edge / Safari │
│  │ Parsec VDD 驱动 │ ◄───────────────────── │  VDStream 服务      │   │ ◄───── │  WebCodecs H.264 解码    │
│  │ (签名驱动)      │ ──► 虚拟显示器 \\.\DISPLAYn ──┐              │   │WebSocket│  Canvas 全屏显示        │
│  └────────────────┘                        │  │ ffmpeg 采集+编码  │  │ H.264  │  (扫码 / 输入访问码)     │
│                                            │  └──────────────────┘  │        └────────────────────────┘
│  控制台（仅本机访问）http://localhost:8787/  │                        │        │
└──────────────────────────────────────────────────────────────────────┘        └────────────────────────┘
```

---

## 功能特性

- **一键虚拟屏**：默认 `1920×1080@60Hz` 扩展桌面，支持 720p ~ 4K、60/144/240Hz 预设模式（Parsec VDD 内置）。
- **硬件编码优先**：自动按 NVENC → Intel Quick Sync → AMD AMF → x264 (CPU) 顺序尝试，失败自动降级到下一个；也可手动指定编码器。
- **两种采集方式**：优先 DXGI Desktop Duplication（`ddagrab`，低占用、支持鼠标指针），无法映射时自动回退到 GDI 区域采集（`gdigrab`）。
- **双模式浏览器观看**：
  - 低延迟模式（H.264）：WebSocket 传输 AVCC H.264，WebCodecs 直接解码到 Canvas；仅当页面处于安全上下文（`localhost` / HTTPS）且浏览器支持 WebCodecs 时启用。
  - 兼容模式（MJPEG）：自动用于不支持 WebCodecs 的浏览器，以及所有通过 `http://局域网IP:8787` 访问的手机（WebCodecs 在非安全上下文中不可用）。FFmpeg 输出 `multipart/x-mixed-replace` JPEG 流（约 720p · 15fps），用普通 `<img>` 显示，几乎兼容所有手机浏览器和内置 WebView；也可在链接后加 `&mode=mjpeg` 强制启用。
- **多设备同时观看**：每个观看端独立队列（最多缓存 4 帧），慢设备不会拖累其他设备，也不会无限累积延迟。
- **访问控制**：观看需要 8 位访问码（40 bit 随机）；控制面板和所有管理 API 仅允许本机 `localhost` 访问，局域网设备只能打开观看页和鉴权后的 WebSocket。
- **无驱动也能试**：主屏测试模式可以直接串流当前主显示器，用来验证网络和观看端。
- **电脑热点也能用**：自动识别 Windows 移动热点并把热点地址（如 `192.168.137.1`）作为二维码首选；控制台可在“电脑热点 / WiFi / 局域网”多个观看地址之间切换，每个地址各自生成二维码。
- **免配置部署**：屏幕二维码、复制链接/访问码、实时日志、运行状态、串流中切换画质/编码器、退出自动清理虚拟屏。
- **纯软件**：除必须的签名显示驱动和 FFmpeg 外，无其他外部服务依赖。

> 不包含音频传输和远程键鼠控制；按需求只做“虚拟显示器画面 → 其他设备显示”。

---

## 快速开始（使用已构建版本）

环境要求：

| 组件 | 要求 |
|---|---|
| 系统 | Windows 10 1903+ x64（Parsec VDD 0.45 推荐 21H2+，本机 19045 符合）/ Windows 11 |
| FFmpeg | 已安装并在 `PATH` 中，或把 `ffmpeg.exe` 放到程序目录 / `tools\` 下；未安装可执行 `winget install Gyan.FFmpeg` |
| 观看端 | 任意现代手机/电脑浏览器。WebCodecs（H.264 低延迟）仅在安全上下文（`localhost` 或 HTTPS）且浏览器支持时启用；其他情况自动使用 MJPEG 兼容模式，无需额外配置 |
| 权限 | 仅安装虚拟显示驱动、添加防火墙规则时需要一次管理员授权（UAC），日常运行不需要管理员 |

步骤：

1. 运行 `dist\VDStream.exe`（或双击 `start.bat`）。控制台窗口会显示本机控制台地址、观看地址和访问码，并自动打开控制面板 `http://localhost:8787/`。
2. **安装虚拟显示驱动**：在控制面板顶部点击 **“安装驱动（需要管理员）”**，或在程序目录手动运行 `scripts\install-driver.bat`。
   - 脚本会下载 Parsec 官方安装包 `https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe`（约 0.5 MB，正式签名），以 `/S` 静默安装，并调用 `allow-firewall.ps1` 添加/更新两条防火墙规则：`VDStream TCP 8787`（专用/域网络）与 `VDStream Hotspot TCP 8787`（公用网络，仅限热点网段 `192.168.137.0/24`）。
   - 安装窗口关闭后，控制面板会在几秒内自动识别到驱动。如果手机仍然无法打开观看页，请点击控制台的“放行防火墙端口”按钮或运行 `scripts\allow-firewall.bat`（需要 UAC 同意）。
3. 在 **虚拟显示器** 卡片选择分辨率和刷新率，点击 **“开启虚拟屏”**。Windows 中会出现一块新的虚拟显示器，默认以“扩展桌面”方式工作。
4. 把需要投屏的窗口拖到这块虚拟屏上（或在上面打开应用）。
5. 让手机/平板连接同一个 WiFi，扫描控制面板上的二维码（自动携带访问码），或打开观看地址后手动输入访问码。
6. 若手机打不开页面：允许 Windows 防火墙入站连接（点击控制面板的 **“放行防火墙端口”**，或运行 `scripts\allow-firewall.bat`），并确认手机与所选观看地址处于同一网络。
7. **手机连接电脑热点**（可选，校园网/公共 WiFi 常禁止设备互访时推荐）：先在 Windows 设置 → 网络和 Internet → 移动热点中开启热点，让手机连上该热点。控制台会把二维码和链接自动切换到热点地址（如 `http://192.168.137.1:8787/view.html?t=...`）；如果显示了多个地址，可在链接左侧的下拉框中选“电脑热点 · 192.168.137.1”。

> 没有安装驱动时，也可以点击首页的 **“仅串流当前主屏（测试）”** 体验串流链路。

---

## 使用说明

### 控制面板

- **首页**：当前串流状态、观看链接、二维码、访问码、在线设备数；主按钮会根据状态变为“开启虚拟屏 / 关闭虚拟屏并停止 / 停止串流”。
- **虚拟显示器**：选择分辨率与刷新率后点击“开启虚拟屏”；对已开启的虚拟屏再次点击会重新应用分辨率（对应 Windows 显示模式切换）。
- **串流画质**：
  - 流畅：`1280×720 @ 30fps · 4 Mbps`（适合较弱的 WiFi / 手机）
  - 均衡：最高 `1920×1080 @ 60fps · 10 Mbps`（默认，保持源比例，例如 2560×1600 → 1728×1080）
  - 高清：最高 `2560×1440 @ 60fps · 18 Mbps`
  修改后若正在串流会立即重启采集管线并热切换，观看端无需刷新。
- **编码器**：自动 / NVIDIA NVENC / Intel Quick Sync / AMD AMF / x264。仅列出当前 FFmpeg 包含的编码器。
- **采集方式**：自动（优先 DXGI）/ DXGI 桌面复制 / GDI 兼容模式。
- **显示器列表**：所有活动显示器及其分辨率、位置、主屏/虚拟屏/串流目标标记。

### 观看端（手机 / 平板 / 另一台电脑）

- 打开 `http://<电脑IP>:8787/view.html`，输入控制面板上的 8 位访问码；或直接扫码。
- 连接后若主机尚未开启串流，会显示“等待主机开启虚拟屏 / 串流”。
- 顶部状态栏显示实时帧率、估算延迟（基于 ping/pong 时钟对齐 + 帧时间戳）、码率、分辨率；3.5 秒无操作自动隐藏，轻触画面可再次显示/隐藏。
- **全屏**按钮调用浏览器全屏 API；支持屏幕常亮（Wake Lock，浏览器支持时）和横竖屏自适应（保持比例、黑边填充）。
- 切到后台时观看端会主动断开以节省资源，回到前台自动重连。
- **故障恢复**：
  - WiFi 抖动断开 → 自动重连（退避 0.6~4 秒）。
  - 主机重启后访问码会变化 → 观看端会提示重新输入新访问码。
  - 解码队列积压或解码报错 → 丢弃到下一个关键帧（≤1 秒）自动恢复，HUD 会显示“正在恢复画面…”。

### 串流目标的两种模式

| 模式 | 说明 |
|---|---|
| 虚拟屏（主流程） | 通过 VDD 创建新显示器，目标自动切到该虚拟屏；窗口拖过去即可。 |
| 主屏测试 | 不创建虚拟屏，直接串流现有主显示器；用于没有安装驱动时验证网络/浏览器。 |

---

## 工作原理

### 1. 虚拟显示器（Parsec VDD）

本项目复用 [parsec-vdd](https://github.com/nomi-san/parsec-vdd) 公开的 IOCTL 协议（`core/parsec-vdd.h` / `docs/PARSEC_VDD_RE.md`）：

| IOCTL | 作用 |
|---|---|
| `0x22E004` ADD | 创建虚拟显示器，返回驱动索引 0~15 |
| `0x22A008` REMOVE | 按索引移除虚拟显示器（输入缓冲区第 1~4 字节为小端 uint32 索引） |
| `0x22A00C` UPDATE | 看门狗心跳，**约 100ms 一次**；停止约 1 秒后驱动会自动拔掉虚拟屏 |
| `0x22E010` VERSION | 查询驱动版本 |

实现位置：`src\VDStream\VirtualDisplay\ParsecVdd.cs`、`VddSession.cs`。

- 专用后台线程每 100ms 发送心跳；另一个线程每 1.5 秒检测 PnP 驱动状态（SetupDi + `CM_Get_DevNode_Status`）并自动打开/关闭设备句柄。
- ADD/REMOVE 采用重叠 I/O + 5 秒超时（驱动在连续 ADD/REMOVE 之间有约 3 秒的保持期；超时会 `CancelIoEx` 并阻塞等待，避免内核回调写入已释放内存）。
- 新虚拟屏出现后，先调用 `SetDisplayConfig(SDC_APPLY | SDC_TOPOLOGY_EXTEND)` 强制使用“扩展桌面”，避免 Windows 10 把新虚拟屏当成唯一主屏而关掉物理屏（实测若不做这一步，物理屏会被替换）；随后通过 `EnumDisplayDevicesW` 找到 `PSCCDD0 / ParsecVDA` 显示器，从设备接口路径里的 `UID` 推算驱动索引（`UID256` → index 0），再调用 `ChangeDisplaySettingsExW` 设置分辨率/刷新率（失败时重试一次，仍失败则沿用当前模式）。
- 程序退出时按索引从大到小移除虚拟屏（避免 Windows 10 Connectivity 布局缓存问题）；即使进程被强杀，驱动看门狗也会在 ~1 秒后自动清理。

### 2. 采集与编码（FFmpeg 子进程）

实现位置：`src\VDStream\Streaming\CapturePipeline.cs`、`H264Parser.cs`、`FfmpegInfo.cs`。

- **DXGI 采集映射**：启动时用 `ddagrab` 逐个探测 DXGI 输出（最多 8 个）的分辨率，与 GDI 显示器按“尺寸唯一匹配”建立映射并缓存。若目标虚拟屏由另一块 GPU 渲染、DXGI 默认适配器看不到它，或存在分辨率相同的多个显示器，则自动回退 `gdigrab` 区域采集（使用显示器的位置与尺寸）。
- **输出尺寸**：按画质上限等比缩小（不放大），宽高取偶数，保证浏览器配置与实际编码尺寸一致。
- **编码器参数**（低延迟 CBR、GOP = 1 秒）：
  - NVENC：`-preset p1 -tune ull -zerolatency 1 -rc cbr -g fps -aud 1 -delay 0`
  - QSV：`-preset veryfast -b:v ... -g fps -bf 0`
  - AMF：`-usage lowlatency -quality speed -rc cbr -bf 0`
  - x264：`-preset ultrafast -tune zerolatency -x264-params aud=1:repeat-headers=1:scenecut=0`
- **启动回退**：采集方式 × 编码器逐项尝试；某个组合 4.5 秒内没有出现首个 SPS/PPS 或进程提前退出，则记录 FFmpeg 错误摘要并尝试下一项。
- **H.264 解析**（`H264AccessUnitParser`）：处理 Annex-B 起始码跨数据块、无 AUD 的编码器、多 slice 帧、SPS/PPS 变更；把每个访问单元转换成 4 字节长度前缀的 AVCC，并根据 SPS/PPS 生成 `AVCDecoderConfigurationRecord` 与 `codec` 字符串（如 `avc1.64002A`）。
- **按需启停**：有观看端连接时才启动 FFmpeg；最后一个观看端断开 8 秒后释放编码进程；管道意外退出时最多自动重试 3 次（15 秒稳定运行后计数清零）。

### 3. 传输协议（WebSocket `/ws?t=<访问码>`）

- 文本消息（JSON）：
  - `{"type":"config","codec":"avc1.64002A","description":"<base64 avcC>","width":1728,"height":1080,"fps":60}`
  - `{"type":"pong","t":...,"serverTime":1797945000000}`（回复客户端的 `{"type":"ping","t":...}`，用于估算延迟）
- 二进制消息（一帧一条）：`[flags:1][timestampMs:8 LE double][AVCC access unit...]`，`flags & 1` 表示关键帧。
- 顺序保证：先发 config 再发帧；关键帧前若队列溢出，客户端等待下一个关键帧。
- 每客户端最多排队 4 帧；队列溢出时暂停发送增量帧直到下一个关键帧，保证 WiFi 较差时不会把延迟越积越高。

### 4. 观看端解码（`wwwroot/js/view.js`）

**低延迟模式（H.264 + WebCodecs）：**

- 仅在 `window.VideoDecoder` 存在（需要安全上下文：`localhost` 或 HTTPS）且没有强制 MJPEG 时使用。
- 收到 `config` 后调用 `new VideoDecoder({output, error}).configure({codec, description, optimizeForLatency, hardwareAcceleration:'prefer-hardware'})`，失败时退回不带硬件偏好/额外参数的配置；全部失败则自动切换到 MJPEG 兼容模式。
- `EncodedVideoChunk` 类型 `key`/`delta` 直接喂给解码器，输出 `VideoFrame` 立即 `drawImage` 到 Canvas 并 `close()`。
- 本地估算延迟：通过 ping/pong 估算 `serverEpochMs - clientEpochMs` 偏移（指数平滑），再用帧头时间戳计算 `clientNow - frameTs + offset`。
- 解码队列超过 24 帧、解码报错或 `VideoDecoder` 状态异常时，关闭解码器并在下一个关键帧时用最新 config 重建。
- 4 秒没有新帧（主机暂停/关闭虚拟屏）时显示等待遮罩；重新收到 config 后自动恢复。

**兼容模式（MJPEG，自动兜底）：**

- 当 `!window.VideoDecoder` 时自动启用，连接页会显示兼容模式说明；也可在观看链接后加 `&mode=mjpeg`（或 `&compat=1`）强制启用。手机通过 `http://192.168.137.1:8787/...` 访问时属于非安全上下文，浏览器不会暴露 WebCodecs，因此**手机默认都会走这个模式**。
- 客户端每 1.5 秒请求需要访问码的 `GET /api/viewer-status?t=...`：主机无目标时显示等待；有目标时把 `<img id="mjpegImg">` 指向 `GET /api/mjpeg?t=...`，由浏览器原生显示 `multipart/x-mixed-replace` MJPEG 流；流中断时自动重新检查并重连。
- 服务端每个 MJPEG 请求启动一个短生命周期 FFmpeg：与低延迟模式相同的采集选择（优先 `ddagrab`，失败回退 `gdigrab`），最高 1280×720（保持比例）、15fps、`-q:v 8`，输出 `-f mpjpeg -boundary_tag vdstreamframe` 直接转发给浏览器；客户端断开即结束 FFmpeg。
- HUD 显示“兼容模式 · MJPEG”，分辨率取自图片实际尺寸；无需 WebSocket、WebCodecs 或 MSE。
- 兼容模式与 H.264 模式共用同一个“串流目标”（虚拟屏或主屏测试），但各自独立采集：仅有 MJPEG 观看端时不会启动 H.264 管线。

---

## 配置与命令行

程序首次运行在 `VDStream.exe` 同目录生成/使用 `config.json`（不存在时使用默认值）：

```json
{
  "port": 8787,
  "openBrowser": true,
  "virtualDisplay": { "width": 1920, "height": 1080, "hz": 60 },
  "stream": {
    "quality": "balanced",
    "encoder": "auto",
    "capture": "auto",
    "drawMouse": true
  }
}
```

- 控制面板修改串流设置/虚拟屏模式时会自动写回该文件。
- `port` 修改后需重启程序；`openBrowser=false` 可关闭启动时自动打开浏览器。

命令行参数（可写入快捷方式）：

```
VDStream.exe [--port 8787] [--no-browser] [--help] [--version]
VDStream.exe --vdd-diag                     # 诊断：查询 VDD 驱动状态、设备句柄与版本
VDStream.exe --display-diag                 # 诊断：列出所有适配器/显示器（含非活动）与当前模式
VDStream.exe --parser-test <file.h264>      # 开发自检：解析 Annex-B 文件并统计帧数/AVCC 合法性
```

同一会话只允许运行一个 VDStream 实例（命名互斥量保护），避免第二个实例的清理逻辑误删第一个实例的虚拟屏。

环境变量：`FFMPEG_PATH` 可指定 ffmpeg.exe；`VDSTREAM_NO_BROWSER=1` 等同 `--no-browser`。

---

## HTTP API（控制台使用；除 `/ws` 外仅允许本机回环地址）

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/state` | 完整状态：驱动、显示器、目标、观看地址、FFmpeg、设置、串流统计、最近 80 条日志 |
| POST | `/api/displays/add` | 创建/应用虚拟屏，Body `{"width":1920,"height":1080,"hz":60}`（均可省略，使用配置值） |
| POST | `/api/displays/remove` | 停止串流并移除虚拟屏 |
| POST | `/api/stream/target` | 设置串流目标 `{"deviceName":"\\\\.\\DISPLAY1"}`；空字符串停止并清除目标 |
| POST | `/api/settings` | 更新设置（与 `config.json` 同结构），串流中会热重启管线 |
| GET | `/api/qr` | 观看地址二维码 PNG；可选 `?ip=192.168.137.1` 指定 `urls` 中的某个地址（默认第一个，优先电脑热点） |
| POST | `/api/setup/install-driver` | 以管理员权限启动 `scripts\install-driver.ps1`（UAC 确认） |
| POST | `/api/setup/firewall` | 以管理员权限运行 `scripts\allow-firewall.ps1`（UAC 确认），写入专用/域网络与热点网段的防火墙规则 |
| GET | `/ws?t=<访问码>` | 低延迟观看端 WebSocket（H.264，非回环访问时需携带访问码） |
| GET | `/api/viewer-status?t=<访问码>` | 兼容模式状态查询；非回环访问时凭访问码可用 |
| GET | `/api/mjpeg?t=<访问码>` | 兼容模式 MJPEG 流（`multipart/x-mixed-replace`）；非回环访问时凭访问码可用 |
| GET | `/view.html` | 观看页（局域网可访问；访问 `/` 会被重定向到这里） |

---

## 安全说明

- 访问码每次启动随机生成（8 位、32 字符无歧义字母表，约 40 bit 熵），观看 WebSocket 必须携带正确访问码；错误时返回 401，观看端提示重新输入。
- 控制面板与 `/api/*` 只接受回环地址请求；局域网其他设备访问会得到 403（`/`、`/view` 会重定向到观看页）。**请勿把端口通过路由器映射到公网。**
- 视频流和访问码在局域网内使用明文 HTTP/WebSocket 传输，未做端到端加密。请只在可信的家庭/办公 WiFi 使用；在公共 WiFi 上使用时请自行评估风险。
- 安装脚本只从 Parsec 官方 HTTPS 地址下载驱动安装包，也可以提前把 `parsec-vdd-0.45.0.0.exe` 放到 `driver\` 子目录离线安装。
- 防火墙规则只放行观看端口：`VDStream TCP 8787` 对“专用/域”网络开放任意来源；`VDStream Hotspot TCP 8787` 对“公用”网络仅放行本机热点网段 `192.168.137.0/24`，其他公用网络来源仍被拦截。可在管理员命令行用 `netsh advfirewall firewall delete rule name="VDStream TCP 8787"` 与 `netsh advfirewall firewall delete rule name="VDStream Hotspot TCP 8787"` 删除。

---

## 从源码构建与项目结构

需要 .NET 8 SDK（Windows x64）。构建：

```powershell
# 在项目根目录
.\scripts\build.ps1          # 或双击 scripts\build.bat
# 产物输出到 dist\：VDStream.exe（自包含单文件）、wwwroot\、scripts\、start.bat、README.md
```

开发运行：`dotnet run --project src\VDStream\VDStream.csproj -- --no-browser --port 8787`

```
VDStream/
├─ README.md
├─ start.bat                      # 启动 dist\VDStream.exe 或根目录 exe
├─ scripts/
│  ├─ install-driver.bat/.ps1     # 安装 Parsec VDD + 防火墙规则（自动提权）
│  ├─ allow-firewall.bat          # 仅添加防火墙规则
│  └─ build.bat/.ps1              # 发布自包含单文件到 dist
├─ src/VDStream/
│  ├─ Program.cs                  # 启动、Kestrel、中间件、API、二维码、命令行
│  ├─ StreamCoordinator.cs        # 虚拟屏/串流/观看端状态编排
│  ├─ Models.cs / AppLog.cs / ConfigStore.cs / NetworkInfo.cs
│  ├─ VirtualDisplay/
│  │  ├─ ParsecVdd.cs             # VDD 原生 IOCTL / SetupDi 封装
│  │  ├─ VddSession.cs            # 句柄管理、100ms 心跳、状态轮询、Add/Remove
│  │  ├─ DisplayNative.cs         # EnumDisplayDevices / DEVMODE / ChangeDisplaySettingsEx
│  │  └─ DisplayService.cs        # 显示器列表、模式缓存、虚拟屏识别
│  ├─ Streaming/
│  │  ├─ FfmpegInfo.cs            # 定位 FFmpeg、探测编码器
│  │  ├─ CapturePipeline.cs       # 参数构造、进程管理、回退、DXGI 输出探测、读帧
│  │  └─ H264Parser.cs            # Annex-B → AVCC、SPS/PPS/avcC
│  ├─ Web/
│  │  ├─ ViewerHub.cs             # WebSocket 连接与每客户端队列、背压策略
│  │  └─ Security.cs              # 访问码、回环地址判断
│  └─ wwwroot/                    # 控制台与观看端前端（无外部 CDN 依赖）
└─ dist/                          # 构建产物（可直接分发）
```

前端没有任何外部 CDN/字体/JS 依赖：`QRCoder` 在服务端生成二维码 PNG；其余为原生 HTML/CSS/JS。

---

## 故障排查

| 现象 | 排查 |
|---|---|
| 顶部提示“未安装虚拟显示驱动” | 点击“安装驱动（需要管理员）”，完成 UAC 后等待安装窗口结束；若提示需要重启则重启 Windows。仍不行时在设备管理器“显示适配器”中查看是否出现 **Parsec Virtual Display Adapter**。 |
| 手机无法打开观看页 | 确认手机与电脑在同一 WiFi，或手机连接的是电脑“移动热点”；在控制台链接左侧下拉框选择与手机网络对应的地址（如“电脑热点 · 192.168.137.1”）并重新扫码；点击“放行防火墙端口”并同意 UAC；确认 Windows 网络配置文件为“专用网络”（热点场景放行规则已覆盖 `192.168.137.0/24`）；关闭路由器/校园网的 AP 隔离或改用电脑热点；检查 VPN/虚拟网卡拦截。 |
| 手机页面以前提示“当前浏览器不支持 WebCodecs” | 现在不会再被拦截：手机会自动进入 **兼容模式（MJPEG，约 720p · 15fps）**，HUD 显示“兼容模式 · MJPEG”。原因：WebCodecs 只在安全上下文（HTTPS 或 localhost）开放，手机通过 `http://局域网IP` 访问时浏览器不会提供它，与浏览器新旧无关。若画面花屏/卡顿，可在链接后加 `&mode=mjpeg` 强制兼容模式或换用系统浏览器；旧版浏览器若连 MJPEG 都无反应，请改用 Chrome / Edge / Safari。 |
| 有访问码但连接提示访问码错误 | 控制面板每次重启都会生成新访问码，重新扫码或输入新码；确认没有把字母 O 与数字 0 混淆（访问码不包含 O/0/1/I/L）。 |
| 提示未找到 FFmpeg | 安装 `winget install Gyan.FFmpeg` 并重启程序；或把 `ffmpeg.exe` 放入程序目录 `tools\`。 |
| 画面黑屏 / 卡住 | 确认窗口已经拖到虚拟屏上（不是留在主屏）；尝试切换“仅串流主屏”或把编码器改为 x264、画质改为流畅；受 HDCP 保护的视频内容会黑屏，属系统限制。 |
| 画面不够流畅 / 延迟大 | 使用 5GHz WiFi；画质改为“流畅”；把电脑靠近路由器；关闭手机省电模式；在 WiFi 信号弱时可缩短电脑与路由器距离。 |
| 虚拟屏模式设置失败 | 所选“分辨率 × 刷新率”在该显示器上不受支持时会自动回退到 60Hz；日志里会给出 `modeDetail`；可重新选择 1920×1080@60。 |
| 开启虚拟屏后物理屏熄灭 / 只剩虚拟屏 | 程序会自动调用 `SetDisplayConfig` 切回“扩展桌面”；若仍如此，点击“关闭虚拟屏”再重新开启，或重启 Windows 后重试。 |
| 端口 8787 被占用 | 使用 `VDStream.exe --port 8899` 启动，并记得重新放行对应端口。 |
| 程序崩溃/被结束后虚拟屏残留 | 驱动看门狗约 1 秒后自动移除；若仍残留，重新启动程序点击“关闭虚拟屏”，或在设备管理器中禁用/启用适配器。 |

---

## 验证状态（如实说明）

开发机环境：Windows 10 专业版 19045、NVIDIA RTX 5060 Laptop + Intel UHD、FFmpeg 8.1.2、Edge 159（无头模式自动化验证）、Parsec VDD 0.45.0.0。

**已实机验证（虚拟屏 → 采集 → 编码 → WebSocket → Edge WebCodecs 解码完整链路）：**

- **虚拟显示器创建**：VDStream 正确识别 Parsec VDD v0.45；创建虚拟屏后，通过 `SetDisplayConfig` 切换扩展桌面，物理屏保持主屏 `2560×1600@180`，虚拟屏 `\\.\DISPLAY19` 以 `1920×1080@60` 扩展在 `(2560, 0)`。测试中发现：如果不调用 `SetDisplayConfig(SDC_TOPOLOGY_EXTEND)`，Windows 10 会让新虚拟屏取代物理屏成为唯一主屏；该问题已修复。
- **分辨率/刷新率切换**：`1920×1080@60` → `2560×1440@144` → `2560×1440@60` → `1920×1080@60` 均返回成功并生效，物理屏不受影响。
- **虚拟屏采集与浏览器解码**：`1920×1080@60` 虚拟屏经 `ddagrab#1 + NVENC` 输出 1920×1080@60，Edge WebCodecs 解码 62.3fps、379/379 帧；把记事本窗口移动到虚拟屏后，观看端看到的是虚拟屏上独立的记事本窗口和蓝色默认桌面（不是物理屏内容）。强制使用 `gdigrab` 时同样按虚拟屏坐标 `(2560, 0)` 正确采集到虚拟屏画面（413/413 帧，~60fps）。
- **高清输出**：虚拟屏 `2560×1440@144` + “高清”预设时输出 `2560×1440@60 / 18 Mbps`（静态桌面实测 ~11 Mbps），Edge 解码 59.8fps（300/300 帧，`avc1.640033`）。
- **观看中切换虚拟屏分辨率**：观看端不刷新页面自动恢复 ~59.4fps；修复了切换前未先停止采集管线导致 FFmpeg 报错的问题，复测无错误日志。
- **移除与异常清理**：观看中移除虚拟屏，观看端 4 秒后显示“等待主机画面”，服务器回到主屏且 `vdd.active=false`；强制结束 VDStream 进程后，VDD 看门狗约 1 秒自动移除虚拟屏，主屏恢复。
- **主屏测试模式**（无需创建虚拟屏）：`NVENC + ddagrab`（1728×1080@60，~60fps，~10 Mbps）、`QSV + ddagrab`、`x264 + gdigrab`（1080p 预设降至 1152×720@30）均能出流并被 Edge WebCodecs 正确解码；两个观看端同时在线均稳定 ~60fps；串流中从 `x264+流畅` 切到 `NVENC+均衡`，观看端无需刷新自动恢复 ~59fps 并切换分辨率；最后一个观看端断开 8 秒后编码进程自动退出。
- **控制台与观看端 UI**：无头浏览器点击验证了开启/关闭虚拟屏、分辨率下拉、主屏测试/停止、画质切换、访问码输入、错误访问码提示、移动端布局与 HUD，无 JS 异常。
- **访问控制**：错误访问码/错误 token 的 `/ws` 返回 401，局域网访问 `/api/state` 返回 403，局域网访问 `/` 与 `/view` 重定向到 `/view.html`，`/view.html` 与静态资源返回 200。
- **驱动安装与卸载**：测试期间通过 `install-driver.ps1` 的流程安装了 Parsec VDD 0.45 并完成上述验证；测试结束后曾用官方 `uninstall.exe /S` 卸载并确认设备管理器、安装目录与显示布局恢复原状（直接使用虚拟屏需先点击“安装驱动”或运行 `scripts\install-driver.bat`）。
- **电脑热点访问**：当 Windows 移动热点开启（`Microsoft Wi-Fi Direct Virtual Adapter`，`192.168.137.1`）时，`/api/state` 的 `urls` 会把“电脑热点”排在最前，控制台默认显示热点地址与对应二维码，并可在“电脑热点 / WiFi / 局域网”地址间切换；`/api/qr?ip=192.168.137.1` 可按地址生成二维码。防火墙实测配置为 `VDStream TCP 8787`（专用/域网络）与 `VDStream Hotspot TCP 8787`（公用网络仅限 `192.168.137.0/24`），并清除了会拦截公用网络访问的旧应用级规则。

- **MJPEG 兼容模式验证**：用无头 Edge 访问非安全地址 `http://192.168.137.1:8787/view.html?t=...`（`isSecureContext=false`、`supportsWebCodecs=false`）时自动进入 `mode=mjpeg`，HUD 显示“兼容模式 · MJPEG / 1280×720 / 15 fps”，`<img>` 正常显示虚拟屏画面（`http://localhost:8787` 下 H.264 WebCodecs 模式回归测试仍正常：1920×1080@60，约 58fps）。同时验证了兼容模式下访问码表单连接、错误访问码提示、观看中关闭虚拟屏后显示“等待主机开启…”以及断开后 FFmpeg 进程归零。

**未能在本机实机验证的部分：**

- `h264_amf`（本机无 AMD GPU）：手动选择该编码器若启动失败会显示 FFmpeg 错误摘要，自动模式会自动回退到可用的编码器。
- 真实 WiFi / 实体手机上的端到端延迟、丢包与弱网表现，以及 MJPEG 兼容模式在各品牌手机内置浏览器/WebView 中的实际兼容性：本机通过无头 Edge（含非安全上下文模拟）验证了流程与画面显示，尚未用实体手机跨热点测试。
- `allow-firewall.ps1` 使用的 `netsh` 规则命令已在本机以管理员权限实测生效（两条规则及清理旧的应用级拦截规则）；通过控制台“放行防火墙端口”按钮触发 UAC 并执行脚本的完整流程未做自动化验证。若规则没有生效，可右键以管理员身份运行 `scripts\allow-firewall.bat`。
- 不传输系统音频，也不支持远程键盘/鼠标控制。

---

## 第三方组件与许可

- [Parsec Virtual Display Driver](https://builds.parsec.app/vdd/)：Parsec 提供的签名虚拟显示驱动，本项目只通过其安装包安装并调用 IOCTL，不修改驱动文件。
- IOCTL 协议参考：[nomi-san/parsec-vdd](https://github.com/nomi-san/parsec-vdd)（MIT）。
- [FFmpeg](https://ffmpeg.org/)：需用户自行安装，本项目通过子进程调用。
- [QRCoder](https://github.com/codebude/QRCoder)：MIT，服务端生成二维码 PNG。
- 本项目源码可自由修改和分发；使用 Parsec 驱动与 FFmpeg 时请遵守各自许可。
