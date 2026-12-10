# Snip — PowerToys Run 截屏与本地翻译插件

**[中文](README.md) | [English](README.en.md)**

PowerToys Run（PowerToys 启动器）的**截屏与离线翻译**插件：区域 / 窗口 / 全屏截屏、标注、滚动截屏、GIF 录屏、OCR 文字提取、二维码/条形码识别、图片翻译、文本翻译、钉住浮窗，以及面向浏览器扩展的本地翻译 API。纯 C#/WPF 实现，不修改 PowerToys，也不依赖 TDS 二进制。

当前插件元数据版本见 [`plugin.json`](Community.PowerToys.Run.Plugin.Snip/plugin.json)（Author: Jotaro2025）。

## 致谢与来源

本插件面向 / 依赖官方宿主，并引用了以下项目的思路或包；**与 Microsoft 无隶属关系**，为社区插件。

| 项目 | 作用 | 许可 / 说明 |
|------|------|-------------|
| **[microsoft/PowerToys](https://github.com/microsoft/PowerToys)** | PowerToys Run 插件宿主；引用其自带的 `Wox.Plugin` 等程序集 | MIT |
| **[LdotJdot/TDS](https://github.com/LdotJdot/TDS)**（[`TDSAot/ScreenShot/`](https://github.com/LdotJdot/TDS/tree/main/TDSAot/ScreenShot)） | 区域截屏的捕获、遮罩、标注、**滚动截屏拼接**等实现思路；本仓库为面向 PowerToys Run 的纯 C#/WPF 重写 | 不依赖 TDS 二进制；不修改 PowerToys |
| **[Sdcb/SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR)**（[NuGet](https://www.nuget.org/packages/Sdcb.SimdPaddleOCR)） | 内置离线 OCR（纯 C# PP-OCRv6 推理，内嵌 ChineseV6Tiny 模型，无原生依赖） | Apache-2.0 |
| **[WeChatOcr](https://github.com/ZGGSONG/WeChatOcr)**（[NuGet](https://www.nuget.org/packages/WeChatOcr/)） | 可选 OCR（文字提取 / 图片翻译） | 仅包引用；包说明为 “Study only, do not use for commercial purposes”；OCR 组件来自微信生态 |
| **Mozilla Firefox Translations / Bergamot**（经 [ONNX Runtime](https://github.com/microsoft/onnxruntime) 与 [ZstdSharp.Port](https://github.com/oleg-st/ZstdSharp) 运行） | 默认进程内离线神经机器翻译（Firefox NMT）；按语言对从 Mozilla Remote Settings 按需下载并校验 | 模型按需下载，**不随插件捆绑** |
| 本仓库新增代码 | 插件本体 | [MIT](LICENSE) |

> **学习向说明：** WeChatOcr 按包说明面向学习/研究；商业产品请自行评估合规与替代方案（或直接使用内置的 PaddleOCR / Windows OCR）。

## 功能

在 PowerToys Run 中输入关键词 `snip`，可使用以下入口（图标随系统深浅主题自动切换）：

- **区域截屏**：遮罩框选 + 标注 / 滚动截屏 / GIF 录屏 / OCR / 图片翻译 / 钉住
- **活动窗口截屏**：直接捕获当前活动窗口
- **全屏截屏**：直接捕获当前显示器整屏
- **文本翻译**：打开独立文本翻译窗口；也支持在 Run 中直接输入 `snip t <文本>`、`snip tr <文本>`、`snip translate <文本>` 或 `snip 翻译 <文本>` 快速进入
- **设置**：打开 Fluent 风格的 Snip 专用设置窗口（也可在任意 `snip` 结果的右键菜单或按 `Ctrl+Shift+S` 打开）

也可在设置中配置**全局快捷键**直接触发区域截屏；设置截屏延迟后，触发时会显示可见倒计时浮层。

### 区域截屏编辑器

- 拖拽框选、八手柄调整选区、放大镜取色 HUD 与实时尺寸提示
- **9 种标注工具**：矩形、椭圆、箭头、直线、画笔、半透明高亮、编号步骤、文字、马赛克（点击循环切换像素化 / 高斯模糊 / 纯色涂抹）
- 7 色颜色板 + 4 档笔画粗细（自动记忆上次颜色与粗细）；撤销 / 重做
- 导出格式支持 **PNG（默认）/ JPEG / BMP**
- 快捷键：Enter 完成、Esc 取消、右键取消、Ctrl+C 复制、Ctrl+S 保存、Ctrl+Z 撤销、Ctrl+Y 重做、Delete 删除选中标注
- **滚动截屏**（思路来自 TDS）：框选后点工具栏「滚动截屏」，选区挖洞露出桌面并自动滚轮逐帧捕获（含实时预览），停止后点完成/保存一次性拼接长图。滚轮优先 `SendInput(MOUSEEVENTF_WHEEL)`（Chromium/Edge 可用），失败再回退 UIA / `WM_MOUSEWHEEL`；会话内遮罩一次隐藏减闪，可用浮动「停止」条 / Esc / 空格中途停并保留已截帧。原始分片保留预算为 256 MiB，达到内存或长图高度上限会自动停止并提示保存
- **GIF 录制**：内置零依赖 GIF89a 编码器，选区按比例缩小至最长边 960 px，目标采样间隔 80 ms，按实测时间记录帧延迟。点浮动「停止」条或按 Esc / 空格保存；最多 300 帧、保留帧预算 24–256 MiB，达到上限自动保存。保存期间禁止重复录制；关闭截图窗口会取消在途采集和编码
- **文字提取（OCR）与扫码**：并行执行 OCR 识别与零依赖二维码（含多码递归识别）/ Code-128B 条形码扫描；结果窗可编辑、复制（`Ctrl+C`）或导出为 Markdown 表格 / JSON（`Ctrl+E`）；关闭后回到遮罩可继续标注
- **钉住图片**：置顶轻量浮窗（拖动移动；Esc / 双击 / 右键关闭），复制/保存后显示自消失状态徽标；不结束截屏会话
- **图片翻译**：OCR 取框后本地翻译，按字形级背景模型精准擦除原文并重绘译文（保留纯色/渐变/行内代码底色、继承字色粗细与对齐、长译文按段落回流）；结果窗支持滚轮缩放、拖拽平移、自适应尺寸、编辑译文并「重新贴图」、复制译文/原文/双语、钉住与保存图片
- **会话保持**：OCR / 翻译时先隐藏遮罩，关闭结果窗后恢复同一选区与标注；钉住不关遮罩
- **多显示器 + 高 DPI**：单显示器时只捕获该屏；多显示器时遮罩覆盖整个虚拟桌面，**选区可跨显示器**，按物理像素捕获并在混合缩放（如 100% + 150%）下统一换算；工具栏与滚动提示留在选区所在显示器内。显示器尺寸不同时，虚拟桌面中无显示器的空白区域截出来为黑色
- **WinRT Graphics Capture**（优先，失败或全黑帧自动回退 GDI BitBlt）：整屏 / 活动窗口更易保留光标与合成内容；跨屏虚拟桌面、滚动分片与任意矩形仍走 GDI。导出为 SDR BGRA32；HDR 显示器改用 FP16 scRGB 捕获并按系统 SDR 白电平做 HDR→SDR 色调映射，避免 8 位合成剪辑导致的发白。需 Windows 10 1903+。详见下方「截图后端」。

设置窗、OCR 窗、图片翻译窗、文本翻译窗与下载窗均采用随系统深浅主题自适应的 **Fluent 界面**。界面语言默认跟随 PowerToys / 系统（内置英文 + 简体中文），可在专用设置窗口「常规」顶部或 AdditionalOptions `UiLanguage`（`system` / `en` / `zh-CN`）手动切换，立即生效。

## 系统要求

- [PowerToys](https://github.com/microsoft/PowerToys) **≥ 0.100**（.NET 10 宿主）
- **x64** 或 **ARM64** PowerToys：微信 OCR 原生组件仅有 x64 版本；ARM64（或手动选择时）可使用内置的 **PaddleOCR** 或系统自带的 **Windows OCR**
- Windows 10 1903+ / Windows 11（插件为 WPF）

## 截图后端

| 路径 | 用途 | 限制 |
|------|------|------|
| **WinRT Graphics Capture** | 单显示器整屏、活动窗口（`CreateForMonitor` / `CreateForWindow`） | Win10 1903+；光标可选；HDR→FP16 scRGB 按 SDR 白电平映射为 SDR BGRA32；全黑/受保护内容自动回退 GDI |
| **GDI BitBlt**（回退） | 虚拟桌面跨屏、滚动分片、矩形裁剪、WinRT 失败时 | 不含硬件光标合成；HDR 显示器的矩形/分片捕获自动改走 WGC FP16 路径 |

`CaptureFactory` 在 Windows 上返回 `PreferWinRtCaptureService`：能走 WinRT 则优先，否则静默回退 GDI。

## 安装

### 方式一：安装程序（推荐）

从 [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases) 下载与 **Windows 架构** 对应的安装程序（安装程序采用 ReadyToRun 预编译以加快加载）：

| 文件 | 架构 | 内容 |
|---|---|---|
| `Snip-Setup-<ver>-x64-slim.exe` | x64 | 精简版（内置 PaddleOCR 与 Firefox NMT 运行时）；首次使用微信 OCR 时按需下载 `wco_data` |
| `Snip-Setup-<ver>-x64-full.exe` | x64 | slim + 内置 `wco_data`（约 61 MB），离线即可使用微信 OCR |
| `Snip-Setup-<ver>-arm64-slim.exe` | ARM64 | 同 x64-slim |
| `Snip-Setup-<ver>-arm64-full.exe` | ARM64 | 同 x64-full；ARM64 上无法运行微信 OCR，选 slim 即可 |

- **前置条件：需先安装 PowerToys ≥ 0.100**（首个 .NET 10 宿主版本，本插件目标为 `net10.0-windows`）。安装程序会自动检测 PowerToys 版本；未安装或版本过旧会提示 [PowerToys Releases](https://github.com/microsoft/PowerToys/releases) / `winget install Microsoft.PowerToys` 并退出。
- **按用户安装、无需管理员（无 UAC）**，安装到 `%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\`。
- 若 PowerToys 正在运行，会征得同意后关闭 `PowerToys.exe` / `PowerToys.PowerLauncher`，安装完成后从原路径重新启动（原本未运行则不启动）。卸载同理。
- x64 与 ARM64 安装程序互不通用，架构不匹配时拒绝安装。
- **升级**：直接运行新版本安装程序；会先清空插件目录中的旧文件再复制（slim/full 可互相覆盖）。设置与已下载的数据（`%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\` 及 `%LOCALAPPDATA%\firefoxnmt\models\`）不会被删除。
- **卸载**：在「设置 → 应用」中卸载 *Snip for PowerToys Run*；默认保留数据，卸载时会询问是否一并删除（默认「否」）。静默卸载可加 `/DELETEDATA` 删除数据。
- **Firefox NMT 翻译语言包不打包进安装程序**：首次翻译某语言对时按需下载到 `%LOCALAPPDATA%\firefoxnmt\models\`（也可在设置窗口中预先下载与管理）。

### 方式二：手动解压 zip

1. 从 [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases) 下载 `Snip-<ver>.zip`（精简包，推荐）或 `Snip-<ver>-full.zip`
2. 解压得到的 `Snip\` 目录整体放到：

```
%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\
```

（PowerToys 0.9x 及更早为 `%LOCALAPPDATA%\Microsoft\PowerToys\RunPlugins\`。）

3. 重启 PowerToys

典型目录内容：

```
Snip\
├── Community.PowerToys.Run.Plugin.Snip.dll
├── plugin.json
├── Images\…
├── Sdcb.SimdPaddleOCR*.dll                                     # 内置离线 PaddleOCR（含模型）
├── Microsoft.ML.OnnxRuntime.dll、ZstdSharp.dll 等               # 进程内 Firefox NMT 运行时
├── WeChatOcr.dll、Google.Protobuf.dll、Newtonsoft.Json.dll      # 微信 OCR 托管依赖（两种包都有）
├── wco_data\…                                                  # 仅 full 包；slim 首次微信 OCR 下载
└── zh-CN\….resources.dll
```

插件以 `DynamicLoading` 加载；`Wox.Plugin` 等由 PowerToys 提供，不会复制到输出目录。

## 用法

1. 打开 PowerToys Run，输入 `snip`
2. 选择 **区域截屏** / **活动窗口截屏** / **全屏截屏**，框选后标注 / 滚动截屏 / GIF / OCR / 译图 / 钉住 / 复制 / 保存
3. 或选择 **文本翻译**（也可直接输入 `snip t Hello world` / `snip 翻译 Hello world`）
4. 或选择 **设置**（或右键菜单 / `Ctrl+Shift+S`），打开专用设置窗口
5. 若已配置全局快捷键，可直接触发区域截屏

## 设置

### 专用设置窗口（推荐）

PowerToys Run → `snip` → **设置**。采用侧边导航 Fluent 布局，包含 **常规 / 快捷键 / 翻译 / 关于** 四页，支持「应用」即时生效、实时启停本地翻译 API 并查看运行状态/请求统计/兼容端点，以及管理已安装的 Firefox NMT 语言包。保存时原子写回 PowerToys Run `settings.json`，与系统设置页同步。

### PowerToys 系统设置页

PowerToys 设置 → PowerToys Run → Snip 的 **AdditionalOptions** 同样可用。主要配置项：

| 项 | 说明 |
|----|------|
| 保存目录 | 留空则用 `图片\Snip` |
| 截屏后复制到剪贴板 | 默认开 |
| 复制后通知 | 默认关；开启后截屏复制成功时弹 Run 通知 |
| 区域截屏后自动保存 | 默认关 |
| 截屏延迟（毫秒） | 默认 150，给 Run 隐藏窗口的时间；> 0 时显示倒计时浮层 |
| 滚动截屏间隔 / 最大分片数 | 默认 200 ms / 200 片 |
| 界面语言 | `system` / `en` / `zh-CN` |
| 全局快捷键 | 如 `Ctrl+Shift+S`；留空禁用 |
| OCR 引擎 / PaddleOCR 计算后端 / 预加载 OCR / Windows OCR 语言 | 见下方「文字提取（OCR）」 |
| 翻译引擎 | `Firefox NMT（本地离线，默认）` / `关闭` |
| 目标语言 / 源语言 | 默认目标 `简体中文`，源语言 `auto`（自动检测） |
| Firefox NMT 模型目录 / 离线模式 / 闲置卸载分钟数 / 立即卸载 | 见下方「翻译」；闲置卸载默认 10 分钟（同时回收 `WeChatOCR.exe`） |
| 翻译记忆 / 翻译时预加载模型 | 均默认开启 |
| 本地翻译 API（启用 / 端口 / Token / 允许来源） | 默认关闭，端口 `17853`；Token 经 DPAPI 加密存储，系统设置页留空保存即保留原 Token |
| 检查插件更新 | 默认关闭；开启后静默查询一次 GitHub Releases 与 `plugin.json` 比较，网络失败不提示 |
| 滚动截屏详细日志 | 默认关闭；排障时开启 |

## 文字提取（OCR）

三种引擎均在本地识别，结果统一供「文字提取」与「图片翻译」使用；短边 < 128 px 的小选区会自动 2× 放大识别并把坐标映射回原图。设置项 **OCR 引擎**：

| 选项 | 行为 |
|---|---|
| **自动**（默认） | x64 上已有微信 OCR 组件（full 包或已下载）→ 微信 OCR；否则 → Windows OCR（不弹下载提示） |
| **微信 OCR** | 始终用微信 OCR；slim 包首次使用提示下载组件 |
| **Windows OCR** | 始终用系统自带 `Windows.Media.Ocr`（可在设置中指定语言或 `auto`） |
| **PaddleOCR（内置离线）** | 纯 C# PP-OCRv6，模型内嵌、无需下载，x64 / ARM64 均可用 |

ARM64 版 PowerToys 中使用 PaddleOCR 或 Windows OCR（微信 OCR 只有 x64 原生组件）。

OCR 结果窗同时在后台并行扫描 **QR 二维码（含多码递归识别）** 与 **Code-128B 条形码**，并支持将行级识别结果（含坐标）导出为 **Markdown 表格** 或 **JSON**（`Ctrl+E`）。

### PaddleOCR 计算后端（AMD / NVIDIA / Intel GPU 加速）

选择 PaddleOCR 引擎后，可选 **PaddleOCR 计算后端**：

| 选项 | 行为 |
|---|---|
| **CPU**（默认） | 托管 SIMD 内核，最稳定，不加载任何显卡驱动 |
| **自动** | 由库探测：仅当 GPU 实测快于 CPU 时才用 GPU |
| **Vulkan GPU** | 强制走系统 `vulkan-1.dll`（AMD / NVIDIA / Intel） |

实测（Ryzen 9 9900X + Radeon RX 9070，3440×1440 全屏 60 行文字）：CPU ~550 ms，Vulkan / 自动 ~60 ms，约 **8–9×**，识别结果一致。注意：Vulkan 会在 PowerToys Run 宿主进程内加载显卡驱动与第三方 Vulkan layer，驱动故障可能影响宿主；因此默认保持 CPU，确认稳定后可按需切换。

设置项 **截图时预加载 OCR**（默认开启）：覆盖层首帧绘制完成后，在后台启动当前引擎（PaddleOCR CPU 后端加载模型 / 微信 OCR 启动子进程 / Windows OCR 预建识别器）。**Vulkan/Auto GPU 后端不在截图期间预热**（首次识别时加载），避免与覆盖层首帧 D3D 渲染争用。

### 微信 OCR

使用 NuGet 包 [WeChatOcr](https://www.nuget.org/packages/WeChatOcr/)（见上文致谢），**不需要安装微信**。

- **精简包（slim / 默认 `Snip-<ver>.zip`）**：不含 `wco_data`；首次使用微信 OCR 时提示下载并解压到 `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\wco_data\`（下载窗口可最小化后台运行）
- **完整包（full）**：插件目录自带 `wco_data\`，可离线 OCR（约多 61 MB）
- **下载源**：优先 [nuget.org](https://www.nuget.org/) flat container，失败时回退 [Azure CN 镜像](https://nuget.cdn.azure.cn/)；任意来源均强制校验代码内钉死的 SHA-256（`OcrAssetsDownloader.ExpectedSha256`）
- 仅 **x64**；截图以未压缩 **BMP** 临时文件交给 `WeChatOCR.exe`（免 PNG 编码开销，包装层分析见 [`docs/wechatocr-optimization.md`](docs/wechatocr-optimization.md)）；子进程随闲置卸载设置自动回收

### Windows OCR

- 系统自带，无需下载，x64 与 ARM64 均原生运行；中文识别效果一般弱于微信 OCR / PaddleOCR，且不提供倾斜文字四边形
- 需要已安装 OCR 语言：「设置 → 时间和语言 → 语言和区域」添加对应语言并确认已安装「光学字符识别」，或在管理员 PowerShell 运行 `Add-WindowsCapability -Online -Name "Language.OCR~~~zh-CN~0.0.1.0"` 后重启 PowerToys
- 可在设置项 **Windows OCR 语言** 中设为 `auto`（按系统语言列表自动选择）或指定 BCP-47 标签（如 `zh-Hans-CN`、`en-US`）
- 超长滚动截图会自动分段识别

## 翻译（图片翻译 / 文本翻译 / 本地 API）

插件内置 **Firefox NMT**（Mozilla Bergamot / Marian ONNX）作为默认离线翻译引擎，无需云端 API Key，支持并行 ONNX 推理与以英文为枢纽的多语互译。

- **模型按需下载**：首次使用某语言对时自动从 Mozilla Remote Settings 下载并做 SHA-256 校验，本地转换为 ONNX，默认缓存在 `%LOCALAPPDATA%\firefoxnmt\models\`（可在设置中修改目录、预先下载/删除语言包，或开启纯离线模式）
- **闲置卸载**：ONNX 会话与 `WeChatOCR.exe` 共用「闲置卸载分钟数」（默认 10 分钟，0 表示不卸载），也可在设置中随时手动卸载释放内存
- **预加载翻译模型**（默认开启）：打开图片翻译窗口时，若对应语言包已安装在本地，立即在后台与 OCR 并行预热 ONNX 会话
- **翻译记忆**（默认开启）：完全一致的原文→译文按引擎、模型与目标语言缓存在 `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\translation-memory.json`（LRU，最多 5000 条），同一界面再次截屏或重复文本直接命中；设置窗口可关闭或一键清空

### 图片翻译

复用 OCR 逐行框并按视觉行合并与段落分析：擦除阶段基于局部背景模型构建字形 mask，**仅擦除笔画像素**（纯色与渐变背景平面重建、浅色底纹/行内代码保留底色、复杂纹理自动回退 Telea inpaint），继承原文字色、粗细与对齐方式，译文超长时按段落回流。

结果窗以**成品图为主**，支持：
- 滚轮缩放、鼠标拖拽平移、自适应窗口尺寸
- 展开「调整译文」手动修改后「重新贴图」
- 一键复制译文 / 原文 / 双语对照、复制图片、钉住图片、保存图片
- 处理中可点「取消」或按 `Esc` 中止

### 文本翻译

在 PowerToys Run 中选择 **文本翻译**，或直接输入 `snip t <文本>` / `snip tr <文本>` / `snip translate <文本>` / `snip 翻译 <文本>` 即可打开独立文本翻译窗口，支持源语言自动检测、多语言切换与源/目标语言一键互换。

### 本地翻译 API（浏览器扩展 / MTranServer 兼容）

设置 → 翻译 → **本地翻译 API**：勾选启用即可即时生效（端口默认 `17853`），设置页内置状态指示、健康测试、请求/译段统计及所有端点一键查看。服务仅监听 `127.0.0.1`，支持 HTTP/1.1 Keep-Alive（最高 32 并发、64 连接、2000 次/分钟），PowerToys Run 常驻时插件与浏览器共用同一份模型与翻译缓存。

支持原生接口与 **MTranServer / 主流浏览器翻译扩展** 兼容端点：

| 端点 | 用途 |
|------|------|
| `POST /v1/translate`、`GET /v1/health` | Snip 原生批量翻译与健康检查 |
| `POST /translate`、`POST /translate/batch`、`POST /detect`、`GET /languages`、`GET /health`、`GET /version` | MTranServer 兼容端点 |
| `POST /imme` | 沉浸式翻译（Immersive Translate） |
| `POST /kiss` | 简约翻译（Kiss Translator） |
| `POST /deeplx`、`POST /deeplx/translate`、`POST /deeplx/{token}/translate` | DeepLX 兼容客户端 |
| `POST /hcfy` | 划词翻译 |

```bash
curl -X POST http://127.0.0.1:17853/v1/translate \
  -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
  -d '{"texts":["Hello world"],"target":"简体中文"}'
```

安全机制：常量时间比对 Token（支持 `Authorization: Bearer <token>`、`?token=<token>` 或 DeepLX 路径 Token；Token 经 Windows DPAPI 加密保存）、Host 校验（防 DNS rebinding）、可选 Origin 白名单、请求体与文本数量/长度上限。完整协议见 [`docs/local-translation-api.md`](docs/local-translation-api.md)，最小浏览器扩展示例见 [`samples/browser-extension`](samples/browser-extension)。

## winget（草稿）

仓库内 [`winget/`](winget/) 提供 `Jotaro2025.PowerToysRunSnip` 清单草稿，指向 GitHub Release 的 `Snip-Setup-<ver>-{x64,arm64}-slim.exe`。**上传安装包并填入真实 SHA256 后**再向 [winget-pkgs](https://github.com/microsoft/winget-pkgs) 提交；详见 [`winget/README.md`](winget/README.md)。

## 构建、测试与本地部署

需要 .NET 10 SDK 和已安装的 PowerToys（引用其 `Wox.Plugin` 等）。CI / 无完整安装时可用仓库内 `build/PowerToysRefs` 作为 `-p:PowerToysInstallDir=...`（见 `.github/workflows/ci.yml`）。

```powershell
dotnet build Community.PowerToys.Run.Plugin.Snip
# PowerToys 装在其他位置时：
dotnet build Community.PowerToys.Run.Plugin.Snip -p:PowerToysInstallDir="D:\PowerToys"

dotnet test Community.PowerToys.Run.Plugin.Snip.UnitTests
```

本机开发可使用一键部署脚本（Release 构建、停止 PowerToys、镜像复制到插件目录，并在交互式桌面下安全重启 PowerToys）：

```powershell
.\scripts\deploy-local.ps1
# 精简部署（不含 wco_data）：
.\scripts\deploy-local.ps1 -ExcludeWeChatOcr
```

代码按 PowerToys 同款规则集构建（StyleCop + .NET 分析器，启用可空引用类型，警告即错误）。

## 发布打包

版本号以 `plugin.json` 的 `Version` 为准，变更记录见 [CHANGELOG.md](CHANGELOG.md)；推送 `v<Version>` 标签即由 CI 附加到 GitHub Release。

```powershell
# Windows（需本机 PowerToys，或 -PowerToysInstallDir）
.\scripts\pack-release.ps1
.\scripts\pack-release.ps1 -PowerToysInstallDir "D:\PowerToys"
```

```bash
# Linux / CI 交叉编译（EnableWindowsTargeting）
./scripts/pack-release.sh --powertoys-dir /path/to/PowerToysOrStubs
```

脚本会 Release 构建、暂存到 `artifacts/staging/Snip/`（跳过 `.pdb`）、自检关键文件，并生成：

- **`Snip-<Version>-slim.zip`** / **`Snip-<Version>.zip`（默认，推荐）**：无 `wco_data`，微信 OCR 按需下载
- **`Snip-<Version>-full.zip`**：含 `wco_data`，可离线使用微信 OCR

### 安装程序（Inno Setup）

需要 [Inno Setup](https://jrsoftware.org/isinfo.php) **6.5+**（`choco install innosetup` / `winget install JRSoftware.InnoSetup`）。

```powershell
.\build\build-installer.ps1 -PowerToysInstallDir "D:\PowerToys"
# 仅某架构 / 某变体：-Architectures x64 -Variants slim；指定 ISCC：-IsccPath "C:\...\ISCC.exe"
```

脚本分别以 `win-x64` / `win-arm64` 构建，暂存 slim 与 full 布局，再用 `installer/Snip.iss` 编译 4 个安装程序到 `artifacts/installer/`。版本号取自 `plugin.json`，经 `ISCC /DAppVersion=…` 传入。Linux 上可通过 wine 运行 ISCC（`-IsccPath` 填 wine 内的 Windows 路径）。

CI（`.github/workflows/installer.yml`）在 Windows 上构建 4 个安装程序与 zip 并上传为 artifact；推送 `v*` 标签时一并附加到 GitHub Release。

Windows 手工验收见 [docs/windows-e2e-checklist.md](docs/windows-e2e-checklist.md)。

## 在 PowerToys 源码树内开发

若要把插件提交进 [microsoft/PowerToys](https://github.com/microsoft/PowerToys)，将 `Community.PowerToys.Run.Plugin.Snip` 复制到 `src/modules/launcher/Plugins/`，并把工程文件里的四个 `<Reference>` 换成对源码工程的引用：

```xml
<ItemGroup>
  <ProjectReference Include="..\..\Wox.Plugin\Wox.Plugin.csproj">
    <Private>false</Private>
  </ProjectReference>
</ItemGroup>
```

（`Wox.Plugin` 会传递引用 `ManagedCommon`、`Common.UI`、`Settings.UI.Library`。）

## 许可

本仓库新增代码以 MIT 许可发布，见 [LICENSE](LICENSE)。第三方组件的许可与使用限制见上文「致谢与来源」。
