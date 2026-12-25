# Snip — PowerToys Run 截屏与本地翻译插件

**[中文](README.md) | [English](README.en.md)**

PowerToys Run（PowerToys 启动器）的**截屏与离线翻译**插件：区域 / 窗口 / 全屏截屏、标注、滚动截屏、GIF 录屏、OCR 文字提取、二维码/条形码识别、图片翻译、文本翻译、钉住浮窗，以及面向浏览器扩展的本地翻译 API。纯 C#/WPF 实现，不修改 PowerToys，也不依赖 TDS 二进制。

当前插件元数据版本见 [`plugin.json`](Community.PowerToys.Run.Plugin.Snip/plugin.json)（Author: Jotaro2025）。

## 目录

- [致谢与来源](#致谢与来源) · [功能](#功能) · [系统要求](#系统要求) · [截图后端](#截图后端) · [安装](#安装) · [用法](#用法) · [设置](#设置)
- [文字提取（OCR）](#文字提取ocr) · [翻译（图片翻译 / 文本翻译 / 本地 API）](#翻译图片翻译--文本翻译--本地-api) · [已知限制](#已知限制) · [winget](#winget)
- [构建、测试与本地部署](#构建测试与本地部署) · [发布打包](#发布打包) · [在 PowerToys 源码树内开发](#在-powertoys-源码树内开发) · [许可](#许可)

## 致谢与来源

本插件面向 / 依赖官方宿主，并引用了以下项目的思路或包；**与 Microsoft 无隶属关系**，为社区插件。

| 项目 | 作用 | 许可 / 说明 |
|------|------|-------------|
| **[microsoft/PowerToys](https://github.com/microsoft/PowerToys)** | PowerToys Run 插件宿主；引用其自带的 `Wox.Plugin` 等程序集 | MIT |
| **[LdotJdot/TDS](https://github.com/LdotJdot/TDS)**（[`TDSAot/ScreenShot/`](https://github.com/LdotJdot/TDS/tree/main/TDSAot/ScreenShot)） | 区域截屏的捕获、遮罩、标注、**滚动截屏拼接**等实现思路；本仓库为面向 PowerToys Run 的纯 C#/WPF 重写 | 不依赖 TDS 二进制；不修改 PowerToys |
| **[Sdcb/SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR)**（[NuGet](https://www.nuget.org/packages/Sdcb.SimdPaddleOCR)） | 内置离线 OCR（纯 C# PP-OCRv6 推理，内嵌 ChineseV6Tiny 模型，无原生依赖） | Apache-2.0 |
| **[Sdcb.SimdCodecs](https://www.nuget.org/packages/Sdcb.SimdCodecs)**（含 Heif 子包） | 内置纯托管 SIMD 图片编解码：WebP 真编码、TIFF/GIF 保存与 HEIC/HEIF 等格式打开 | MIT（HEIF 为上游 opt-in，HEVC 专利提示，MIT 不含专利授权） |
| **Mozilla Firefox Translations / Bergamot**（经 [ONNX Runtime](https://github.com/microsoft/onnxruntime) 与 [ZstdSharp.Port](https://github.com/oleg-st/ZstdSharp) 运行） | 默认进程内离线神经机器翻译（Firefox NMT）；按语言对从 Mozilla Remote Settings 按需下载并做 SHA-256 校验 | 模型按需下载，**不随插件捆绑** |
| 本仓库新增代码 | 插件本体 | [MIT](LICENSE) |

## 功能

在 PowerToys Run 中输入关键词 `snip`，可使用以下入口（图标随系统深浅主题自动切换）：

- **区域截屏**：遮罩框选 + 标注 / 滚动截屏 / GIF 录屏 / OCR / 图片翻译 / 钉住
- **活动窗口截屏**：直接捕获当前活动窗口
- **全屏截屏**：捕获整个虚拟桌面并预选（单显示器即整屏；多显示器时所有显示器一并预选，选区可跨屏，显示器之间无覆盖的空白区域为黑色，可再拖拽缩小选区去掉黑区）
- **重复上次选区**：按上次确认的区域再次截屏并预选（也可输入 `snip repeat`）；选区以物理像素 + 显示器身份保存，纯 DPI 变化原样复用、分辨率变化按比例缩放、显示器被移除时钳制进当前桌面，没有记录时提示并回退区域截屏
- **文本翻译**：打开独立文本翻译窗口；也支持在 Run 中直接输入 `snip t <文本>`、`snip tr <文本>`、`snip translate <文本>` 或 `snip 翻译 <文本>` 快速进入；窗口内按 Ctrl+Enter 触发翻译
- **截图历史**：确认 / 保存 / 复制的图片保留最近 50 张（最多 200 MB，DPAPI 加密存放在 LocalAppData，不同步），可重新打开再编辑、复制、保存、贴图或删除，也可拖入图片文件编辑；也可输入 `snip history`。历史窗可按关键词搜索（日期/尺寸/来源，如 `2026-12`、`1920x1080`、`今天`、`剪贴板`）。默认关闭，需在设置中手动开启；仅记录新截取的图片，剪贴板图片/打开的文件/从历史重开的图片不记录。DPAPI 仅隔离其他 Windows 用户与离线磁盘读取，以你的用户身份运行的程序仍可解密。从默认开启的旧版升级时：已有历史记录则保持开启，否则会被关闭，可在设置中重新开启一次
- **编辑剪贴板图片**：把剪贴板中的图片（或复制的图片文件）打开到与截屏相同的编辑器，标注 / OCR / 翻译 / 贴图 / 复制 / 保存全可用；也可输入 `snip paste` 或 `snip clipboard`
- **打开图片文件…**：编辑 PNG / JPEG / WebP / BMP / GIF / TIFF / HEIC / HEIF / ICO / CUR / QOI / Netpbm / JPEG 2000 / JBIG2 文件（按文件头识别格式，EXIF/TIFF 方向自动摆正，多帧/多页取第一帧）；也可输入 `snip open <路径>` 直接打开。WebP/HEIC/HEIF 等由内置 Sdcb.SimdCodecs 编解码，不依赖系统 WIC 扩展
- **设置**：打开 Fluent 风格的 Snip 专用设置窗口（也可在任意 `snip` 结果的右键菜单中打开，或在 Run 结果列表中按 `Ctrl+Shift+S`——这是 Run 内的上下文加速键，不是全局快捷键；不要把 `Ctrl+Shift+S` 再分配给下面的全局动作：设置校验会直接拒绝该保留组合（手改 settings.json 时注册也会被拦下并通知），避免全局注册截获 Run 内加速键）

也可在设置中为区域 / 全屏 / 活动窗口 / 截图历史 / 编辑剪贴板图片 / 重复上次选区分别配置**全局快捷键**（默认全部禁用，留空即禁用该动作；同一组合不能分配给两个动作，设置页会实时检测并阻止保存。已被其他应用或 PowerToys 自身占用的组合无法提前检测，注册失败时通知，且只影响该动作；Run 内设置加速键 `Ctrl+Shift+S` 为保留组合、会被校验拒绝，见上）；设置截屏延迟后，触发时会显示可见倒计时浮层。

### 区域截屏编辑器

- 拖拽框选、八手柄调整选区、放大镜取色 HUD 与实时尺寸提示（选区上方浮动标签显示物理像素尺寸）
- **固定宽高比锁定**：工具栏比例芯片或 `R` 键循环 自由 / 16:9 / 4:3 / 1:1 / 自定义（拖拽前即可选；右键比例芯片（或聚焦芯片后 Shift+Enter）输入自定义宽:高，如 `21:9`，默认 21:9），拖拽创建与八手柄缩放均保持比例并钳制在覆盖层（编辑已有图片时为图片范围）内；已有选区时切换比例会围绕中心收缩适配。拖拽时按住 `Shift` 临时锁定 1:1（工具栏已锁定其他比例时保持所选比例）
- **9 种标注工具**：矩形、椭圆、箭头、直线、画笔、半透明高亮、编号步骤、文字、马赛克（点击循环切换像素化 / 高斯模糊 / 纯色涂抹）
- 7 色颜色板 + **自定义颜色选择器**（HSV / 十六进制 / RGB，最近 8 个自定义颜色持久化并显示在工具栏）+ 4 档笔画粗细（自动记忆上次颜色与粗细）；撤销 / 重做。文字标注可加**圆角背景**（工具栏 `T` 开关或 `Shift+T`，设置页调颜色/不透明度；背景在创建/编辑时捕获，旧标注不受后续设置影响）。**文字标注支持多行**（编辑时 `Shift+Enter` 换行、`Enter` 提交、`Esc` 取消编辑；编辑中 Delete / Ctrl+C/Z/Y/S 只作用于文本框，不触发整图操作），**字号可调**（工具栏 `A-` / `A+` 或 `Ctrl+=` / `Ctrl+-`，12–64 预设档位；字号存于标注本身，选中已有文字时调整即改该标注（可撤销），导出与编辑器一致）
- 导出格式支持 **PNG（默认）/ JPEG / WebP（与 JPEG 共用质量设置，默认 92）/ BMP / TIFF / GIF**；设置中的**默认保存格式**决定自动保存写出的格式与各保存对话框的预选格式，另可开启**保存后打开文件夹**（默认关，打开所在文件夹并选中文件）。WebP/TIFF/GIF 由内置 Sdcb.SimdCodecs 编码（纯托管 SIMD），原生 Windows 无需安装任何编解码扩展即可保存 WebP
- **保存文件名模板**：设置页可编辑并实时预览，占位符 `{date}` `{time}` `{datetime}` `{ms}` `{width}` `{height}` `{seq}` / `{seq:000}`，应用于自动保存与各另存为默认名；非法字符替换为 `_`，重名自动取下一序号/后缀、永不覆盖（并发保存抢到同一序号时自动顺延下一序号）。设置页预览中 `{seq}` 固定显示为 1，实际保存取第一个空闲序号。留空保持 `snapshot_yyyyMMdd_HHmmss_fff`
- **导出美化**（默认关）：留白（默认 32px）/ 圆角（12px）/ 阴影 / 背景色（默认白，留空透明）。作用于确认 / 复制 / 保存（含自动保存）；截图历史保存未美化的原图，重开确认时美化一次不叠加；OCR、图片翻译、贴图保持原始像素
- 快捷键：Enter 完成、Esc 取消、右键取消、Ctrl+C 复制、Ctrl+S 保存、Ctrl+Z 撤销、Ctrl+Y 重做、Delete 删除选中标注、R 循环宽高比锁定、拖拽时 Shift 临时 1:1、**方向键微调选区 1px（Ctrl 10px，Shift 改大小，Ctrl+Shift 改大小 10px；宽高比锁定时保持比例）**、C 复制放大镜取色值（十六进制）、Shift+C 复制取色值（RGB）；**1–9、0 选工具**（选择/矩形/椭圆/箭头/直线/画笔/文字/高亮/编号/马赛克）、**Shift+1–7 选颜色、Shift+8 自定义颜色**、**[ / ] 笔画粗细**、**Ctrl+= / Ctrl+- 文字字号**、**O 文字提取、Q 扫码、T 图片翻译、P 钉住、G 滚动截屏、Shift+G 向上滚动、Shift+R 录制 GIF、Shift+T 文字背景**，**? 或 F1**（或工具栏 ? 按钮）打开快捷键帮助。工具栏按钮可 Tab 聚焦、方向键移动、Enter/空格激活，并带读屏名称（与提示文案一致，含快捷键）
- **滚动截屏**（思路来自 TDS）：框选后点工具栏「滚动截屏」，选区挖洞露出桌面并自动滚轮逐帧捕获（含实时预览），停止后点完成/保存一次性拼接长图。滚轮优先 `SendInput(MOUSEEVENTF_WHEEL)`（Chromium/Edge 可用），失败再回退 UIA / `WM_MOUSEWHEEL`；会话内遮罩一次隐藏减闪，可用浮动「停止」条 / Esc / 空格中途停并保留已截帧。原始分片保留预算为 256 MiB，达到内存或长图高度上限会自动停止并提示保存
- **GIF 录制**：内置零依赖 GIF89a 编码器，选区按比例缩小至最长边 960 px（设置可调 240–2560），目标采样间隔 80 ms（可调 20–1000），按实测时间记录帧延迟。点浮动「停止」条或按 Esc / 空格保存；最多 300 帧（可调 10–600）、保留帧预算 24–256 MiB，达到上限自动保存。保存期间禁止重复录制；关闭截图窗口会取消在途采集和编码
- **文字提取（OCR）与扫码**：并行执行 OCR 识别与零依赖二维码（含多码递归识别）/ Code-128B 条形码扫描；结果窗可编辑、复制（`Ctrl+C`）或导出为 Markdown 表格 / JSON（`Ctrl+E`）；关闭后回到遮罩可继续标注
- **钉住图片**：置顶轻量浮窗（拖动移动；滚轮缩放、`Ctrl`/`Alt`+滚轮调不透明度、`Ctrl+Shift`+滚轮 1% 精调；右键菜单含 OCR / 翻译 / 重新编辑 / 不透明度预设 / 隐藏其他或全部贴图 / 恢复；Esc / 双击 / 右键关闭；`O` 提取文字、`T` 图片翻译、`E` 重新编辑、`H` 隐藏全部贴图、`Ctrl+C` 复制、`Ctrl+S` 保存、`Ctrl+T` 切换鼠标穿透、`Ctrl+0` 重置缩放与不透明度；Run 输入 `snip pins` 或 `snip 贴图` 可切换全部贴图显隐），不结束截屏会话
- **编辑器增强**：选中已有图形/步骤/文字/马赛克标注后可直接修改颜色、粗细/半径/块大小、文字背景与马赛克效果（支持撤销/重做）；支持顺时针/逆时针 90° 旋转（`Ctrl+R` / `Ctrl+Shift+R`）与水平/垂直翻转（`Ctrl+H` / `Ctrl+Shift+H`），并同步变换所有标注坐标；导出美化内置深海/晚霞/极光/薰衣草/石墨渐变预设、阴影强度（0–100%）与设置页实时缩略预览
- **图片翻译**：OCR 取框后本地翻译，按字形级背景模型精准擦除原文并重绘译文（保留纯色/渐变/行内代码底色、继承字色粗细与对齐、长译文按段落回流）；结果窗支持滚轮缩放、拖拽平移、自适应尺寸（Ctrl+0 复位）、编辑译文并「重新贴图」、复制译文/原文/双语、钉住与保存图片（Ctrl+S）
- **会话保持**：OCR / 翻译时先隐藏遮罩，关闭结果窗后恢复同一选区与标注；钉住不关遮罩
- **多显示器 + 高 DPI**：单显示器时只捕获该屏；多显示器时遮罩覆盖整个虚拟桌面，**选区可跨显示器**，按物理像素捕获并在混合缩放（如 100% + 150%）下统一换算；工具栏与滚动提示留在选区所在显示器内。显示器尺寸不同时，虚拟桌面中无显示器的空白区域截出来为黑色
- **WinRT Graphics Capture**（优先，失败或全黑帧自动回退 GDI BitBlt）：整屏 / 活动窗口更易保留光标与合成内容；跨屏虚拟桌面、滚动分片与任意矩形仍走 GDI。导出为 SDR BGRA32；HDR 显示器改用 FP16 scRGB 捕获并按系统 SDR 白电平做 HDR→SDR 色调映射，避免 8 位合成剪辑导致的发白。插件需 Windows 10 2004（19041）+。详见下方「截图后端」。

设置窗、OCR 窗、图片翻译窗与文本翻译窗均采用随系统深浅主题自适应的 **Fluent 界面**。界面语言默认跟随 PowerToys / 系统（内置英文 + 简体中文），可在专用设置窗口「常规」顶部或 AdditionalOptions `UiLanguage`（`system` / `en` / `zh-CN`）手动切换，立即生效。

## 系统要求

- [PowerToys](https://github.com/microsoft/PowerToys) **≥ 0.100**（.NET 10 宿主）
- **x64** 或 **ARM64** PowerToys：内置 **PaddleOCR**（纯 C#、模型内嵌）在两种架构上均可离线运行
- Windows 10 2004（19041）+ / Windows 11（插件为 WPF；安装程序 `MinVersion=10.0.19041`）

## 截图后端

| 路径 | 用途 | 限制 |
|------|------|------|
| **WinRT Graphics Capture** | 单显示器整屏、活动窗口（`CreateForMonitor` / `CreateForWindow`） | 插件需 Win10 2004（19041）+；光标可选；HDR→FP16 scRGB 按 SDR 白电平映射为 SDR BGRA32；全黑/受保护内容自动回退 GDI |
| **GDI BitBlt**（回退） | 虚拟桌面跨屏、滚动分片、矩形裁剪、WinRT 失败时 | 不含硬件光标合成；HDR 显示器的矩形/分片捕获自动改走 WGC FP16 路径 |

`CaptureFactory` 在 Windows 上返回 `PreferWinRtCaptureService`：能走 WinRT 则优先，否则静默回退 GDI。

## 安装

### 方式一：安装程序（推荐）

从 [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases) 下载与 **Windows 架构** 对应的安装程序（安装程序采用 ReadyToRun 预编译以加快加载）：

| 文件 | 架构 | 内容 |
|---|---|---|
| `Snip-Setup-<ver>-x64.exe` | x64 | 内置 PaddleOCR 与 Firefox NMT 运行时 |
| `Snip-Setup-<ver>-arm64.exe` | ARM64 | 同 x64 |

- **前置条件：需先安装 PowerToys ≥ 0.100**（首个 .NET 10 宿主版本，本插件目标为 `net10.0-windows`）。安装程序会自动检测 PowerToys 版本；未安装或版本过旧会提示 [PowerToys Releases](https://github.com/microsoft/PowerToys/releases) / `winget install Microsoft.PowerToys` 并退出。
- **按用户安装、无需管理员（无 UAC）**，安装到 `%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\`。
- 若 PowerToys 正在运行，交互安装会征得同意后关闭 `PowerToys.exe` / `PowerToys.PowerLauncher`，安装完成后从原路径重新启动（原本未运行则不启动）。卸载同理。**静默安装/卸载不会强行关闭 PowerToys**：其运行时直接退出且不做更改，退出 PowerToys 后重试，或加 `/CLOSEPOWERTOYS` 明确允许关闭并重启。
- x64 与 ARM64 安装程序互不通用，架构不匹配时拒绝安装。
- **升级**：直接运行新版本安装程序；旧插件目录先改名备份，安装成功后删除，失败/取消自动回滚旧版。设置与已下载的数据（`%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\` 及 `%LOCALAPPDATA%\firefoxnmt\models\`）不会被删除。
- **卸载**：在「设置 → 应用」中卸载 *Snip for PowerToys Run*；默认保留数据，卸载时会询问是否一并删除（默认「否」）。静默卸载可加 `/DELETEDATA` 删除数据。
- **Firefox NMT 翻译语言包不打包进安装程序**：首次翻译某语言对时按需下载到 `%LOCALAPPDATA%\firefoxnmt\models\`（也可在设置窗口中预先下载与管理）。

### 方式二：手动解压 zip

1. 从 [Releases](https://github.com/Jotaro2025/PowerToys-Run-Snip/releases) 下载 `Snip-<ver>.zip`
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
├── Community.PowerToys.Run.Plugin.Snip.deps.json               # DynamicLoading 依赖清单，缺失则 NuGet 依赖无法解析
├── plugin.json
├── Images\…
├── Sdcb.SimdPaddleOCR.dll                                     # 内置离线 PaddleOCR 核心
├── Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny.dll                 # PP-OCRv6 tiny 模型（内嵌资源，另有 ModelProvider / TextLineOrientation 等 Sdcb 程序集）
├── Sdcb.SimdCodecs.dll、Sdcb.SimdCodecs.Abstractions.dll、Sdcb.SimdCodecs.Bmp.dll、Sdcb.SimdCodecs.Color.Icc.dll、Sdcb.SimdCodecs.Gif.dll、Sdcb.SimdCodecs.Heif.dll、Sdcb.SimdCodecs.Ico.dll、Sdcb.SimdCodecs.Jbig2.dll、Sdcb.SimdCodecs.Jpeg.dll、Sdcb.SimdCodecs.Jpeg.GainMap.dll、Sdcb.SimdCodecs.Jpeg2000.dll、Sdcb.SimdCodecs.Png.dll、Sdcb.SimdCodecs.Pnm.dll、Sdcb.SimdCodecs.Qoi.dll、Sdcb.SimdCodecs.Tiff.dll、Sdcb.SimdCodecs.Webp.dll  # 内置 Sdcb.SimdCodecs 编解码（16 个纯托管 DLL）
├── Microsoft.ML.OnnxRuntime.dll、ZstdSharp.dll 等               # 进程内 Firefox NMT 运行时
├── runtimes\win-x64\native\onnxruntime.dll                     # ONNX Runtime 原生库（zip 同时含 win-arm64 一份）
├── runtimes\win-arm64\native\onnxruntime.dll
└── zh-CN\….resources.dll
```

插件以 `DynamicLoading` 加载；`Wox.Plugin` 等由 PowerToys 提供，不会复制到输出目录。打包脚本会自检 `deps.json` 列出的每个必需库（ONNX Runtime、Sdcb.SimdPaddleOCR、ChineseV6Tiny 模型、16 个 Sdcb.SimdCodecs DLL、ZstdSharp）及其程序集是否齐全，缺失即打包失败。

## 用法

1. 打开 PowerToys Run，输入 `snip`
2. 选择 **区域截屏** / **活动窗口截屏** / **全屏截屏**，框选后标注 / 滚动截屏 / GIF / OCR / 译图 / 钉住 / 复制 / 保存
3. 或选择 **文本翻译**（也可直接输入 `snip t Hello world` / `snip 翻译 Hello world`）
   或选择 **编辑剪贴板图片**（`snip paste`）/ **打开图片文件…**（`snip open <路径>`），在同一编辑器中再编辑已有图片（大图按比例缩小预览，导出保持原分辨率；选区可裁剪但不超出图片范围）
4. 或选择 **设置**（或右键菜单 / `Ctrl+Shift+S`），打开专用设置窗口
5. 若已配置全局快捷键，可直接触发对应动作（区域 / 全屏 / 窗口 / 历史 / 剪贴板编辑 / 重复上次选区）

## 设置

### 专用设置窗口（推荐）

PowerToys Run → `snip` → **设置**。采用侧边导航 Fluent 2 布局，包含 **常规 / 保存与导出 / 标注与美化 / 快捷键 / OCR 与翻译 / 关于** 六页（含一体化标题栏与文件名模板占位符芯片），支持「应用」即时生效、导出美化实时预览、实时启停本地翻译 API 并查看运行状态/请求统计/兼容端点，以及管理已安装的 Firefox NMT 语言包。保存时原子写回 PowerToys Run `settings.json`，与系统设置页同步。

### PowerToys 系统设置页

PowerToys 设置 → PowerToys Run → Snip 的 **AdditionalOptions** 同样可用。主要配置项：

| 项 | 说明 |
|----|------|
| 保存目录 | 留空则用 `图片\Snip` |
| 截屏后复制到剪贴板 | 默认开 |
| 复制后通知 | 默认关；开启后截屏复制成功时弹 Run 通知 |
| 区域截屏后自动保存 | 默认关 |
| 保存文件名模板 | 留空保持 `snapshot_yyyyMMdd_HHmmss_fff`；占位符见上文「区域截屏编辑器」 |
| 默认保存格式 / 保存后打开文件夹 | 默认 PNG（自动保存与保存对话框预选）；打开文件夹默认关 |
| JPEG / WebP 质量 | 默认 92 |
| GIF 帧间隔 / 最大边长 / 最大帧数 | 默认 80 ms / 960 px / 300 帧 |
| 文字标注背景（开关 / 颜色 / 不透明度） | 默认关；颜色默认 `#000000`，不透明度默认 55% |
| 导出美化（开关 / 预设渐变 / 留白 / 圆角 / 阴影与强度 / 背景色） | 默认关；内置深海/晚霞/极光/薰衣草/石墨渐变预设，留白默认 32px、圆角 12px、阴影默认开（强度 50%）、背景默认 `#FFFFFF`（留空透明） |
| 保留截图历史 / 保留天数 | 默认关（手动开启）；仅新截取；最近 50 张 / 200 MB，DPAPI 加密存 LocalAppData；支持收藏（免淘汰/免过期）与按天数自动清理（0 = 永不过期），可在专用设置窗口关闭或清空 |
| 截屏延迟（毫秒） | 默认 150，给 Run 隐藏窗口的时间；> 0 时显示倒计时浮层 |
| 滚动截屏间隔 / 最大分片数 | 默认 200 ms / 200 片 |
| 界面语言 | `system` / `en` / `zh-CN` |
| 全局快捷键（六个动作） | 区域（沿用旧 `GlobalHotkey`）/ 全屏 / 活动窗口 / 截图历史 / 编辑剪贴板图片 / 重复上次选区各一个，如 `Ctrl+Alt+A`（Run 内设置加速键 `Ctrl+Shift+S` 为保留组合，校验会拒绝）；留空禁用该动作，默认全部禁用；插件内冲突在专用设置窗口实时检测，外部占用注册失败时通知 |
| PaddleOCR 计算后端 / 预加载 OCR | 见下方「文字提取（OCR）」 |
| 翻译引擎 | `Firefox NMT（本地离线，默认）` / `关闭` |
| 目标语言 / 源语言 | 默认目标 `简体中文`，源语言 `auto`（自动检测） |
| Firefox NMT 模型目录 / 离线模式 / 闲置卸载分钟数 / 立即卸载 | 见下方「翻译」；闲置卸载默认 10 分钟 |
| 翻译记忆 / 翻译时预加载模型 | 均默认开启 |
| 本地翻译 API（启用 / 端口 / Token / 允许来源） | 默认关闭，端口 `17853`；Token 经 DPAPI 加密存储，系统设置页留空保存即保留原 Token |
| 检查插件更新 | 默认关闭；开启后静默查询 GitHub Releases 与 `plugin.json` 比较；失败按退避重试（30 秒 / 2 分钟 / 10 分钟），成功后 24 小时内不重复查询 |
| 滚动截屏详细日志 | 默认关闭；排障时开启 |

## 文字提取（OCR）

OCR 由内置的 **PaddleOCR** 在本地识别，结果统一供「文字提取」与「图片翻译」使用；短边 < 128 px 的小选区会自动 2× 放大识别并把坐标映射回原图。

| 引擎 | 行为 |
|---|---|
| **PaddleOCR（内置离线）** | 纯 C# PP-OCRv6，模型内嵌、无需下载，x64 / ARM64 均可用 |

OCR 结果窗同时在后台并行扫描 **QR 二维码（含多码递归识别）** 与 **Code-128B 条形码**，并支持将行级识别结果（含坐标）导出为 **Markdown 表格** 或 **JSON**（`Ctrl+E`）。

### PaddleOCR 计算后端（AMD / NVIDIA / Intel GPU 加速）

可设置 **PaddleOCR 计算后端**：

| 选项 | 行为 |
|---|---|
| **CPU**（默认） | 托管 SIMD 内核，最稳定，不加载任何显卡驱动 |
| **自动** | 由库探测：仅当 GPU 实测快于 CPU 时才用 GPU |
| **Vulkan GPU** | 强制走系统 `vulkan-1.dll`（AMD / NVIDIA / Intel） |

实测（Ryzen 9 9900X + Radeon RX 9070，3440×1440 全屏 60 行文字）：CPU ~550 ms，Vulkan / 自动 ~60 ms，约 **8–9×**，识别结果一致。注意：Vulkan 会在 PowerToys Run 宿主进程内加载显卡驱动与第三方 Vulkan layer，驱动故障可能影响宿主；因此默认保持 CPU，确认稳定后可按需切换。

设置项 **截图时预加载 OCR**（默认开启）：覆盖层首帧绘制完成后，在后台预加载 PaddleOCR CPU 后端模型。**Vulkan/Auto GPU 后端不在截图期间预热**（首次识别时加载），避免与覆盖层首帧 D3D 渲染争用。

## 翻译（图片翻译 / 文本翻译 / 本地 API）

插件内置 **Firefox NMT**（Mozilla Bergamot / Marian ONNX）作为默认离线翻译引擎，无需云端 API Key，支持并行 ONNX 推理与以英文为枢纽的多语互译。

- **模型按需下载**：首次使用某语言对时自动从 Mozilla Remote Settings 下载并做 SHA-256 校验（注册表经固定 Mozilla HTTPS 主机获取、附件哈希/大小与转换产物逐级校验，但注册表响应本身未做签名验证，信任根说明见 `MozillaModelManager` 注释；下载可取消），本地转换为 ONNX，默认缓存在 `%LOCALAPPDATA%\firefoxnmt\models\`（可在设置中修改目录、预先下载/删除语言包，或开启纯离线模式）
- **闲置卸载**：ONNX 会话按「闲置卸载分钟数」自动卸载（默认 10 分钟，0 表示不卸载），也可在设置中随时手动卸载释放内存
- **预加载翻译模型**（默认开启）：打开图片翻译窗口时，若对应语言包已安装在本地，立即在后台与 OCR 并行预热 ONNX 会话
- **翻译记忆**（默认开启）：完全一致的原文→译文按引擎、模型与目标语言缓存在 `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\translation-memory.json`（LRU，最多 5000 条），同一界面再次截屏或重复文本直接命中；设置窗口可关闭或一键清空。落盘不含可读文本：键为带每机随机盐的 HMAC-SHA-256（盐本身经 DPAPI 加密存放在同目录 `.salt` 文件，猜测的原文无法离线验证），译文经 DPAPI 加密；旧版明文/无盐哈希缓存会在加载时自动迁移，加密失败时宁可删除旧明文文件也不明文落盘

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

设置 → 翻译 → **本地翻译 API**：勾选启用即可即时生效（端口默认 `17853`），设置页内置状态指示、健康测试、请求/译段统计及所有端点一键查看。服务仅监听 `127.0.0.1`，支持 HTTP/1.1 Keep-Alive（最高 8 并发、32 连接、300 次/分钟），PowerToys Run 常驻时插件与浏览器共用同一份模型与翻译缓存。

支持原生接口与 **MTranServer / 主流浏览器翻译扩展** 兼容端点：

| 端点 | 用途 |
|------|------|
| `POST /v1/translate`、`GET /v1/health` | Snip 原生批量翻译与健康检查 |
| `POST /translate`、`POST /translate/batch`、`POST /detect`、`GET /languages`、`GET /health`、`GET /version` | MTranServer 兼容端点 |
| `POST /imme` | 沉浸式翻译（Immersive Translate） |
| `POST /kiss` | 简约翻译（Kiss Translator） |
| `POST /deeplx`、`POST /deeplx/translate` | DeepLX 兼容客户端 |
| `POST /hcfy` | 划词翻译 |

```bash
curl -X POST http://127.0.0.1:17853/v1/translate \
  -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
  -d '{"texts":["Hello world"],"target":"简体中文"}'
```

安全机制：常量时间比对 Token（**只接受 `Authorization: Bearer <token>` 请求头，不要把 Token 放进 URL**——`?token=` 与路径 Token 不再被接受；Token 经 Windows DPAPI 加密保存）、Host 校验（防 DNS rebinding）、可选 Origin 白名单、请求体与文本数量/长度上限；未鉴权面（探活/预检/失败鉴权）与已鉴权翻译分开限流。Token 在设置页默认遮罩显示，DPAPI 无法解密已存 Token 时不会静默生成新 Token 覆盖，需手动重新生成。完整协议见 [`docs/local-translation-api.md`](docs/local-translation-api.md)，最小浏览器扩展示例见 [`samples/browser-extension`](samples/browser-extension)。

## 已知限制

- **OCR 只有 PaddleOCR**：微信 OCR 与 Windows OCR 已移除，无引擎可选；旧设置中的 OCR 引擎项不再生效。
- **截图历史**：默认关闭、仅记录新截取的确认/保存/复制图片；DPAPI 仅隔离其他 Windows 用户，以你的用户身份运行的程序仍可解密；超大截图（>100 MP 或单边 >32767 px）不记入历史。
- **打开已有图片编辑**：滚动截屏 / GIF / 窗口吸附在此模式下禁用；超大图（>100 MP、单边 >32767 px 或文件 >200 MB）会拒绝打开；AVIF 暂不支持打开，HEIC/HEIF 仅解码（不能保存为 HEIC/HEIF）。
- **全局快捷键**：已被其他应用或 PowerToys 自身占用的组合无法提前检测，注册失败时通知且只影响该动作；Run 内设置加速键 `Ctrl+Shift+S` 为保留组合，设置校验与注册都会拒绝。
- **本地翻译 API**：Token 只接受 `Authorization: Bearer <token>` 请求头，不支持自定义请求头的客户端无法通过认证。
- **多显示器空白区**：虚拟桌面中无显示器覆盖的区域截出来为黑色。

## winget

仓库内 [`winget/`](winget/) 提供 `Jotaro2025.PowerToysRunSnip` 清单：1.7.0 清单已填真实 SHA256、可向 [winget-pkgs](https://github.com/microsoft/winget-pkgs) 提交；1.8.0 清单待 Release 资产发布后按 [`winget/README.md`](winget/README.md) 的步骤生成（安装包为 `Snip-Setup-<ver>-{x64,arm64}.exe`，无 slim/full 变体）。

## 构建、测试与本地部署

需要 .NET 10 SDK。三个工程、`scripts/pack-release.ps1`、`build/build-installer.ps1` 及 `scripts/deploy-local.ps1` 的编译步骤已默认引用仓库内 `build/PowerToysRefs`（PowerToys 0.97.0 编译期引用），可直接在 PowerToys 0.100–0.102（.NET 10）与 0.103+（.NET 11）本机上零冲突构建；详见 [`build/PowerToysRefs/README.md`](build/PowerToysRefs/README.md)。新一代启动器 Command Palette（CmdPal）适配评估见 [`docs/cmdpal-evaluation.md`](docs/cmdpal-evaluation.md)。

三个工程均启用了 NuGet 锁文件（`RestorePackagesWithLockFile`），各工程目录下的 `packages.lock.json` 已提交入仓以固定传递依赖版本；增删/升级依赖后重新 `dotnet restore` 并一并提交更新后的锁文件。CI 与本地均支持 `-p:RestoreLockedMode=true` 强制锁文件恢复、漂移即失败。

```powershell
dotnet build Community.PowerToys.Run.Plugin.Snip
# PowerToys 装在其他位置时：
dotnet build Community.PowerToys.Run.Plugin.Snip -p:PowerToysInstallDir="D:\PowerToys"

dotnet test Community.PowerToys.Run.Plugin.Snip.UnitTests
```

本机开发可使用一键部署脚本（Release 构建、停止 PowerToys、镜像复制到插件目录，并在交互式桌面下安全重启 PowerToys）：

```powershell
.\scripts\deploy-local.ps1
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

- **`Snip-<Version>.zip`**

### 安装程序（Inno Setup）

需要 [Inno Setup](https://jrsoftware.org/isinfo.php) **6.5+**（`choco install innosetup` / `winget install JRSoftware.InnoSetup`）。

```powershell
.\build\build-installer.ps1 -PowerToysInstallDir "D:\PowerToys"
# 仅某架构：-Architectures x64；指定 ISCC：-IsccPath "C:\...\ISCC.exe"
```

脚本分别以 `win-x64` / `win-arm64` 构建并暂存，再用 `installer/Snip.iss` 编译 2 个安装程序到 `artifacts/installer/`。版本号取自 `plugin.json`，经 `ISCC /DAppVersion=…` 传入。Linux 上可通过 wine 运行 ISCC（`-IsccPath` 填 wine 内的 Windows 路径）。

CI（`.github/workflows/installer.yml`）在 Windows 上构建 2 个安装程序与 zip 并上传为 artifact；推送 `v*` 标签时一并生成 `SHA256SUMS.txt`、附加构建来源证明（attestation）并上传到 GitHub Release。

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
