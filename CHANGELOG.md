# 更新日志 / Changelog

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。
版本号唯一来源为 `Community.PowerToys.Run.Plugin.Snip/plugin.json` 的 `Version`；发布时推送 `v<Version>` 标签，CI 会把安装程序与 zip 附加到 GitHub Release。

Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow [SemVer](https://semver.org/).
The single source of the version is `Version` in `plugin.json`; pushing a `v<Version>` tag attaches the installers and zips to a GitHub Release.

## [Unreleased]

### 新增 / Added

- **Fluent 2 视觉统一**：完成悬浮工具栏、设置窗（6 页签侧边栏 + 一体化标题栏 + 文件名模板占位符芯片）以及全部独立窗口/对话框（`OcrResultWindow`、`TranslateResultWindow`、`TextTranslateWindow`、`ScreenshotHistoryWindow`、`ColorPickerWindow`、`CustomAspectRatioDialog`、`PinImageWindow`、`MagnifierHud`、`PixelMagnifier`）的 Fluent 2 主题统一，彻底移除遗留霓虹绿 `#48D26E` 并修复图片翻译编辑卡片深色主题适配 — **Fluent 2 visual unification**: unified the floating toolbar, 6-tab settings window (integrated title bar + file-name template chips), and all standalone windows/dialogs on Fluent 2 tokens/typography/footer chrome, retired all remaining legacy neon-green `#48D26E` accents, and fixed dark-mode contrast for image-translate editor cards.
- **编辑器增强**：选中已有标注（矩形/椭圆/箭头/直线/画笔/高亮/步骤/文字/马赛克）后工具栏上下文联动，可直接修改颜色、粗细/步骤半径/马赛克块大小、文字背景与马赛克效果（均支持撤销/重做）；新增顺时针/逆时针 90° 旋转（`Ctrl+R` / `Ctrl+Shift+R`）与水平/垂直翻转（`Ctrl+H` / `Ctrl+Shift+H`），同步变换全部标注坐标；导出美化新增 5 套渐变背景预设（深海/晚霞/极光/薰衣草/石墨）、阴影强度（0–100%）与设置页实时缩略预览 — **Editor enhancements**: live restyling of selected annotations with contextual secondary bar sync (color, width/step radius/mosaic block size, text background, mosaic effect — all undoable); 90° CW/CCW rotation (`Ctrl+R`/`Ctrl+Shift+R`) and horizontal/vertical flip (`Ctrl+H`/`Ctrl+Shift+H`) with annotation coordinate remapping; export beautification adds 5 gradient presets (Ocean/Sunset/Aurora/Lavender/Graphite), shadow intensity (0–100%), and a live miniature preview in settings.
- **贴图（Pin）增强**：右键菜单与快捷键支持 `O` 文字提取（OCR）、`T` 图片翻译、`E` 重新进入编辑器标注、`H` 隐藏全部贴图（含桌面右下角恢复胶囊）/ 隐藏其他贴图 / 恢复；新增 `Ctrl`/`Alt`+滚轮不透明度 5% 调节、`Ctrl+Shift`+滚轮 1% 精调与 100%/80%/60%/40%/20% 预设子菜单（复用状态胶囊不闪烁重建窗口），PowerToys Run 支持 `snip pins` / `snip 贴图` 切换全部贴图显隐 — **Pin window enhancements**: context menu and shortcuts for OCR (`O`), image translate (`T`), re-edit (`E`), hide all (`H`, with restore pill) / hide others / restore; `Ctrl`/`Alt`+wheel (5%) and `Ctrl+Shift`+wheel (1%) opacity stepping plus preset submenu (updating the badge in place); `snip pins` / `snip 贴图` toggles visibility of all pins.
- **截图历史增强**：支持收藏/置顶条目（免疫数量/容量 LRU 淘汰与过期清理，列表置顶显示，支持 `收藏`/`置顶`/`starred`/`pinned` 搜索及「仅看收藏」筛选）；新增保留天数设置（`HistoryRetentionDays`，0–3650，0 = 永不过期） — **Screenshot history enhancements**: star/pin favorites (exempt from LRU count/byte eviction and age expiry, sorted first, searchable via `starred`/`pinned`/`收藏`/`置顶`, plus a Starred-only filter toggle); configurable retention days (`HistoryRetentionDays`, 0–3650, 0 = never expire).
- **构建与生态跟进**：三个工程与构建/打包脚本默认引用 `build/PowerToysRefs`，避免在 PowerToys `0.103+`（.NET 11）本机上出现 `MSB3277`/`CS1705` 编译冲突；新增 Command Palette（CmdPal）适配评估文档 [`docs/cmdpal-evaluation.md`](docs/cmdpal-evaluation.md) — **Build & ecosystem**: all projects and pack/build scripts default to `build/PowerToysRefs` to eliminate `MSB3277`/`CS1705` conflicts on PowerToys `0.103+` (.NET 11) hosts; added [`docs/cmdpal-evaluation.md`](docs/cmdpal-evaluation.md).

### 安全 / Security

- 安全残余收口：本地 API 未鉴权面（探活/预检/失败鉴权/畸形请求）独立限流（429 + `Retry-After`）；递归删除（语言包/历史隔离区/旧 OCR 缓存）不再跟随 junction/符号链接，语言码与注册表附件路径严格校验防穿越；剪贴板排除格式放置失败时拒绝写入载荷（不再静默进入 Win+V/云同步）；DPAPI 无法解密已存本地 API Token 时不再静默生成新 Token 或以空值覆盖密文，设置页 Token 默认遮罩、失焦自动重新遮罩、隐藏时明文控件不保留 Token；模型下载可取消（设置页取消按钮/关窗、翻译取消与卸载时停下载）；翻译记忆跨进程合并（他进程清空/换盐不再被本进程复活，他进程新条目可见）；模型注册表信任根在代码与 README 明示（固定 HTTPS 主机 + 逐级哈希校验，注册表响应未做签名验证，未采用内置哈希清单以免阻断 Mozilla 模型更新） — Security-residual sweep: separate rate limit for the local API's unauthenticated surface (429 + `Retry-After`); recursive deletes (language packs / history quarantine / legacy OCR cache) no longer follow junctions/symlinks, with strict language-code and registry attachment-path validation; clipboard payloads are refused when exclusion formats cannot be placed (no silent Win+V/cloud-sync leak); an undecryptable stored local-API token is never silently replaced or overwritten with empty, and the settings token is masked by default, re-masks on focus loss, and is not retained in the hidden plain editor; model downloads are cancellable (settings cancel/close, translation cancel, unload); translation memory merges cross-process changes (another process's clear/salt rotation is not resurrected, its new entries appear); the model-registry trust root is stated in code and README (fixed HTTPS hosts + per-step hash verification, registry response not signature-verified, no built-in hash manifest so Mozilla model updates are not blocked).

### 修复 / Fixed

- 编辑器与历史恢复（round7）：文字编辑键盘门控（Ctrl+Enter 提交、Alt+Enter 不提交、编辑中撤销/重做/删除不作用于整图、未改动的多行提交不产生撤销步、换行符统一）、字号步进越过预设档不回退且手柄缩放钳制在预设范围、工具栏芯片可聚焦/有读屏名/可键盘激活（空格在释放时激活）、自定义宽高比接受全角输入且极端比例微调不越界、截图历史索引缺失时重建而非清扫文件且超限条目隔离恢复、历史搜索匹配更多日期/尺寸格式、设置补丁容忍注释与尾随逗号并钳制数值/归一枚举 — Editor and history recovery (round7): inline-text keyboard gating (Ctrl+Enter commits, Alt+Enter does not, undo/redo/delete stay with the text while editing, an unchanged multi-line commit records no undo step, line breaks are normalized), font-size stepping past the presets never moves backwards and handle resize clamps to the preset range, toolbar chips are focusable, named for screen readers and keyboard-invokable (Space activates on release), custom aspect ratios accept full-width input and extreme-ratio nudges stay in bounds, a missing history index is rebuilt instead of sweeping files and over-cap entries are quarantined on recovery, history search matches more date/size formats, and settings patches tolerate comments/trailing commas while clamping numbers and normalizing enums.

## [1.8.0] - 2026-12-23

### 新增 / Added

- 截图历史窗关键词搜索（日期/尺寸/来源，含「今天/昨天/本周/本月」与双语来源名，多词须全匹配）与选区自定义宽高比（右键比例芯片输入宽:高如 `21:9`，`R` 循环新增「自定义」一档，默认 21:9，会话内有效） — Screenshot-history keyword search (date / size / source, including today/yesterday/week/month in both languages; every token must match) and a custom selection aspect ratio (right-click the ratio chip to enter width:height such as `21:9`; the `R` cycle gains a Custom stop, default 21:9, session-only).

- 接入 Sdcb.SimdCodecs 2.1.0（纯托管 SIMD 编解码，与 PaddleOCR 同作者，MIT；facade 全格式 + HEIF 子包共约 2.2 MB DLL）：WebP 保存改为内置真编码（有损，与 JPEG 共用质量设置，默认 92），原生 Windows 无需第三方 WIC 编码器，旧 WIC 探针已删除；打开图片新增 GIF / TIFF / HEIC / HEIF / ICO / CUR / QOI / Netpbm / JPEG 2000 / JBIG2（文件头识别 + 解码前尺寸预检 + EXIF/TIFF 方向摆正，多帧取第一帧，AVIF 仍不支持）；保存新增 TIFF / GIF。PNG/JPEG/BMP 保持 WIC 优先、内置编解码回退，WebP 与新格式反之。HEIF 为上游 opt-in 子包（HEVC 专利提示，MIT 不含专利授权），已在 csproj 注明 — Bundled Sdcb.SimdCodecs 2.1.0 (pure-managed SIMD codecs, same author as the PaddleOCR package, MIT; facade plus the HEIF package, ~2.2 MB of DLLs): WebP saving is now real bundled encoding (lossy, shares the JPEG quality setting, default 92) with no third-party WIC encoder needed on stock Windows, and the old WIC probe is removed; opening images now also supports GIF / TIFF / HEIC / HEIF / ICO / CUR / QOI / Netpbm / JPEG 2000 / JBIG2 (magic-byte detection, pre-decode size preflight, EXIF/TIFF orientation, first frame/page; AVIF still unsupported); saving gains TIFF / GIF. PNG/JPEG/BMP stay WIC-first with the bundled codec as fallback, WebP and the new containers the reverse. HEIF is upstream's opt-in package (HEVC patent notice; MIT conveys no patent licence), noted in the csproj.

- 保存命名模板 + JPEG 质量 + 自定义颜色/最近颜色 + 文字背景 + 导出美化 + 方向键微调：文件名模板支持 `{date}`/`{time}`/`{datetime}`/`{ms}`/`{width}`/`{height}`/`{seq}`（含 `{seq:000}`），设置页可编辑并实时预览，应用于自动保存与各另存为默认名，非法字符清理、重名取下一序号/后缀永不覆盖，留空保持原 `snapshot_...` 命名。JPEG 质量可设置（默认 92，同原硬编码）。标注新增自定义颜色选择器（HSV/十六进制/RGB/调色板），最近 8 个自定义颜色以隐藏设置项持久化（设置窗口草稿不回滚）；文字标注可带圆角背景（工具栏 `T` 开关 + 设置页颜色/不透明度，创建/编辑时捕获）。导出美化（留白/圆角/阴影/背景，默认关）作用于确认/复制/保存及自动保存，截图历史保存未美化原图，OCR/翻译/贴图保持原始像素。方向键微调选区 1 物理像素、Ctrl 10px、Shift 改大小、Ctrl+Shift 改大小 10px，宽高比锁定时保持比例（Shift 在此不触发拖拽临时 1:1） — Save file-name template + JPEG quality + custom/recent colors + text background + export beautification + arrow-key selection nudge: templates support `{date}`/`{time}`/`{datetime}`/`{ms}`/`{width}`/`{height}`/`{seq}` (incl. `{seq:000}`), are editable in settings with live preview, apply to auto-save and every Save-As default name, sanitize invalid characters, and never overwrite on collision; empty keeps the historical `snapshot_...` name. JPEG quality is configurable (default 92, the previous hard-coded value). Annotations gain a custom color picker (HSV/hex/RGB/palette) with the 8 most recent custom colors persisted in a hidden option (settings drafts cannot roll them back); text annotations can carry a rounded background (toolbar `T` toggle plus color/opacity in settings, captured at create/edit). Export beautification (padding/corner radius/shadow/background, off by default) applies to confirm/copy/save plus auto-save; screenshot history keeps the un-beautified original; OCR/translate/pin keep exact pixels. Arrow keys nudge the selection 1 physical pixel, Ctrl 10px, Shift resizes, Ctrl+Shift resizes 10px, keeping any aspect-ratio lock (Shift here does not trigger the drag-time temporary 1:1).

- 多动作全局快捷键 + 重复上次选区 + 固定宽高比锁定：区域（沿用旧 `GlobalHotkey` 设置键）/ 全屏 / 活动窗口 / 截图历史 / 编辑剪贴板图片 / 重复上次选区各有独立全局快捷键，默认全部禁用；专用设置窗口快捷键页六行录入（Backspace/Delete 或清除禁用），实时检测格式错误与插件内冲突（别名/修饰键顺序归一后比较）并阻止保存，PowerToys 设置页同步六个文本项，旧设置缺键保留现值。已被其他应用或 PowerToys 自身占用的组合无法提前检测，注册时按动作独立尝试、失败只影响该动作并通知。重复上次选区（Run 新增 `snip repeat`）把确认/复制/保存的选区以物理像素 + 显示器身份/边界/DPI 存入隐藏设置项：同屏原样复用（纯 DPI 变化不移动）、分辨率/布局变化按比例缩放、显示器移除或跨屏残缺时钳制进当前桌面、无记录时提示并回退区域截屏。选区新增自由 / 16:9 / 4:3 / 1:1 比例锁定：工具栏比例芯片或 `R` 键循环（拖拽前可设）、拖拽时 `Shift` 临时 1:1，拖拽创建与八手柄缩放保持比例并钳制在覆盖层/图片内，已有选区切换比例围绕中心收缩，浮动标签显示物理像素尺寸与当前比例 — Multi-action global hotkeys, repeat last selection, and fixed aspect-ratio lock: region (legacy `GlobalHotkey` key), full screen, active window, screenshot history, clipboard-image edit, and repeat last selection each get their own global hotkey, all disabled by default; the dedicated settings window's Hotkey page records six bindings (Backspace/Delete or Clear disables), checks format and intra-plugin conflicts live (aliases/modifier order normalized) and blocks saving, the PowerToys settings page mirrors six text options, and missing keys in older settings keep current values. Combinations owned by other apps or PowerToys itself cannot be detected in advance; registration is per-action, so a failure affects only that action and is reported. Repeat last selection (new Run command `snip repeat`) stores confirmed/copied/saved selections as physical pixels plus monitor identity/bounds/DPI in a hidden option: reused verbatim on the same monitor (DPI-only changes included), scaled proportionally on resolution/layout changes, clamped into the current desktop when its monitor is gone or a spanning rect is partly off-desktop, and falls back to a region capture with a notice when nothing is stored. Selections gain a Free / 16:9 / 4:3 / 1:1 aspect lock: toolbar ratio chip or `R` cycles it (settable before dragging), `Shift` while dragging temporarily locks 1:1, drag-create and eight-handle resize keep the ratio inside the overlay/image bounds, switching ratio shrinks an existing selection around its center, and a floating label shows the physical-pixel size and current ratio.

- 截图历史：开启后，新截取并确认 / 保存 / 复制的图片保留最近 50 张（数量 + 200 MB 容量双上限、最旧自动清理、相同图片去重），Run 新增「截图历史」（`snip history`）窗口，带缩略图（内存解密、不落明文文件），每项可打开再编辑、复制、保存、贴图、删除，支持拖入图片文件编辑与一键清空。隐私：原图与缩略图均以 DPAPI（CurrentUser）加密存放在 LocalAppData、不经云同步，加密失败则丢弃该条而非明文落盘；专用设置窗口与 PowerToys 设置页均可开启/关闭或清空，关闭后不再记录、已有历史保留到手动清空 — Screenshot history: once enabled, newly captured images you confirm / save / copy are kept (most recent 50, 200 MB cap, oldest evicted, identical images de-duplicated). A new Run command "Screenshot History" (`snip history`) opens a thumbnail window (decrypted in memory only, no plaintext files) where each entry can be reopened for editing, copied, saved, pinned or deleted; image files can be dropped onto the window, and everything can be cleared at once. Privacy: originals and thumbnails are DPAPI-encrypted (CurrentUser) under LocalAppData and never cloud-synced; if encryption fails the entry is dropped rather than written in plaintext. Enable, disable or clear it in the dedicated settings window or the PowerToys settings page — disabling stops new recording, existing entries stay until cleared.

- 从剪贴板 / 文件打开图片再编辑：Run 新增「编辑剪贴板图片」（`snip paste` / `snip clipboard`，优先取剪贴板 PNG、其次位图、再次复制的图片文件）与「打开图片文件…」（`snip open <路径>` 或文件对话框），进入与截屏相同的编辑器，标注 / OCR / 图片翻译 / 贴图 / 保存 / 复制全可用。支持 PNG / JPEG / WebP / BMP / GIF / TIFF / HEIC / HEIF / ICO / CUR / QOI / Netpbm / JPEG 2000 / JBIG2（按文件头识别、扩展名不符以内容为准，EXIF/TIFF 方向摆正，多帧/多页取第一帧）；大图居中按比例缩小预览、导出保持原分辨率，选区可裁剪但不超出图片，滚动截屏 / GIF / 窗口吸附在此模式下禁用；超大图（>100 MP 或单边 >32767 px、文件 >200 MB）与非图片剪贴板会明确提示 — Edit an existing image from the clipboard or a file: new Run commands "Edit Clipboard Image" (`snip paste` / `snip clipboard`; clipboard PNG first, then bitmap, then a copied image file) and "Open Image File…" (`snip open <path>` or a file dialog) open the same editor as a screenshot with annotate / OCR / image translate / pin / save / copy all available. PNG / JPEG / WebP / BMP / GIF / TIFF / HEIC / HEIF / ICO / CUR / QOI / Netpbm / JPEG 2000 / JBIG2 are detected by file header (content wins over extension; EXIF/TIFF orientation is applied; first frame/page of multi-frame files); large images preview scaled down while export keeps the original resolution, the selection can crop but never extends past the image, and scroll capture / GIF / window snapping are disabled in this mode; oversized images (>100 MP, edge >32767 px, file >200 MB) and a non-image clipboard produce a clear message.

### 变更（破坏性）/ Changed (breaking)

- **静默安装/卸载不再强行关闭 PowerToys**：PowerToys 运行时静默运行直接退出且不做任何更改（此前会默认同意并强杀）；无人值守升级须先退出 PowerToys，或显式加 `/CLOSEPOWERTOYS` 允许关闭并重启。交互安装仍征得同意后关闭。升级改为旧目录改名备份、成功后删除、失败/取消自动回滚旧版；安装程序声明 `MinVersion=10.0.19041`（Windows 10 2004+） — **Silent setup/uninstall no longer force-closes PowerToys**: while it runs, a silent run exits without changing anything (previously it silently took the OK default and killed it); unattended upgrades must exit PowerToys first or pass `/CLOSEPOWERTOYS` to explicitly allow closing and restarting it. Interactive setup still asks first. Upgrades now rename the old folder aside, delete it on success, and roll back automatically on failure/cancel; setup declares `MinVersion=10.0.19041` (Windows 10 2004+).

- 本地翻译 API 的 Token **不再接受 URL 传递**：只认 `Authorization: Bearer <token>` 请求头，`?token=<token>` 查询参数与 `/deeplx/<token>/translate` 路径 Token 一律 401（旧 DeepLX 路径形状仍可路由，但路径段被忽略，仍须携带 Authorization 头；请改用 `/deeplx/translate`）。设置页「复制沉浸式翻译 / DeepLX 地址」复制的 URL 不再内嵌 Token，须另行复制 Token 填入客户端的请求头 / API Key 设置；不支持自定义请求头的客户端将无法通过认证 — The local translation API token is **no longer accepted in the URL**: only the `Authorization: Bearer <token>` header authenticates, and `?token=<token>` query or `/deeplx/<token>/translate` path tokens now get 401 (the legacy DeepLX path shape still routes, but the segment is ignored and the header is still required; switch to `/deeplx/translate`). The settings page's copy-endpoint buttons now copy token-free URLs; copy the token separately into the client's header / API-key setting. Clients that cannot send custom headers can no longer authenticate.

### 安全 / Security

- 翻译记忆键改为带每机随机盐的 HMAC-SHA-256（盐经 DPAPI 加密存放，猜测的原文无法离线验证），旧明文/无盐哈希缓存自动迁移；加密失败时删除仍含旧明文的缓存文件而非让其继续可读，清空缓存同时轮换盐。三个工程启用 NuGet 锁文件、`packages.lock.json` 已提交入仓，CI（`.github/workflows/ci.yml`、`.github/workflows/installer.yml`）已钉 SHA、启用 `RestoreLockedMode=true` 并在 Release 时附带 `SHA256SUMS.txt` 与构建来源证明 — Translation-memory keys are now HMAC-SHA-256 under a per-install random salt (DPAPI-encrypted at rest, so guessed source text cannot be verified offline), with automatic migration of legacy plaintext/unsalted caches; if encryption fails, a cache file still holding legacy plaintext is deleted instead of left readable, and clearing the cache rotates the salt. All three projects enable NuGet lock files with `packages.lock.json` committed, and CI workflows pin Actions to commit SHAs, enforce `RestoreLockedMode=true`, and ship `SHA256SUMS.txt` plus build-provenance attestations on releases.
- 文本复制（OCR 结果、译文、取色值、本地 API Token 与接口地址）与截图一致，写入剪贴板时附带排除格式，不再进入 Win+V 剪贴板历史、云剪贴板同步或剪贴板监视处理 — Copied text (OCR results, translations, sampled colors, the local-API token and endpoint URLs) now carries the same clipboard exclusion formats as screenshots, keeping it out of Win+V history, cloud clipboard sync and clipboard-monitor processing.

### 变更 / Changed

- 截图历史改为**默认关闭、手动开启**，且只记录新截取并确认/保存/复制的截图（剪贴板图片、打开的文件、从历史重开的图片不再记录）；从默认开启的旧版升级时，已有历史记录的用户保持开启，其余自动关闭、可在设置中重新开启一次。历史索引不再保存原图 SHA-256 指纹（旧索引首次读取即回写擦除），超大截图（>100 MP 或单边 >32767 px）不再记入历史，历史保存未美化的原图而非美化后的导出图 — Screenshot history is now **off by default (opt-in)** and records only newly captured screenshots you confirm/save/copy (clipboard images, opened files and reopened entries are no longer recorded). Upgrading from a version where it defaulted on keeps it on only if you already have history entries; otherwise it is turned off and can be re-enabled once in settings. The history index no longer stores the original image's SHA-256 fingerprint (a legacy index is rewritten without it on first read), oversized captures (>100 MP or edge >32767 px) are not recorded, and history keeps the un-beautified original rather than the beautified export.

### 修复 / Fixed

- 整体优化（round5）：修复 5 处存量确定性单测失败（AdditionalOptions 计数 42、英文副标题使 `region` 查询返回 2 条、取消异常类型、GIF 已支持的旧断言）；SimdCodecs 损坏数据正确回退 WIC、HEIF 注册竞态修复、打包自检覆盖全部 16 个 SimdCodecs DLL 与传递依赖、文件名模板剥离 `.tif/.tiff`；专用设置窗口补齐复制通知/检查更新/滚动详细日志三项开关（且持久化），数字输入超范围钳制后回显并提示，热键录制放行 Tab 焦点移动且带修饰键的 Back/Delete/Escape 可绑定，模型包删除需确认并在后台执行；热键解析/保存/剪贴板错误文案本地化；剪贴板与拖放文件列表逐个尝试、损坏的第一个不挡住后面的；标注拖拽改平移预览（不再每帧重建标注与缓存），OCR 与扫码共享同一像素缓冲，SIMD 解码免整帧拷贝；删除死代码，EXIF 方向补端到端测试 — Overall optimization (round5): five pre-existing deterministic test failures fixed (42 AdditionalOptions, `region` query matching two commands via the English subtitle, cancellation exception type, stale GIF-unsupported assertion); corrupt SimdCodecs data now falls back to WIC, the HEIF registration race is fixed, pack self-checks cover all 16 SimdCodecs DLLs and transitive deps, and the file-name template strips `.tif/.tiff`; the dedicated settings window gains the notify-on-copy / check-for-updates / verbose-scroll-logging toggles (persisted), clamped numeric inputs are rewritten and reported, hotkey recording lets Tab move focus and modified Back/Delete/Escape bind, and model-pack deletion asks first and runs in the background; hotkey/save/clipboard error text is localized; clipboard and dropped file lists are tried in order so a corrupt first file no longer blocks the rest; annotation dragging previews via translation instead of rebuilding the annotation and its caches every frame, OCR and code scanning share one pixel buffer, and SIMD decoding avoids a full-frame copy; dead code removed, EXIF orientation covered end to end.

- CI 编译修复：修复插件 50 个与单测 12 个编译错误（StyleCop 多类型文件拆分 SA1402/SA1649、字段顺序与空行/参数换行、.NET 分析器 CA1512/CA1513/CA2201、真编译问题 CS1929/CS0165/CS8604、PaddleOCR 过时重载 CS0618 改用新重载，单测改用 `Assert.ThrowsExactly` 并为可空标注文件启用 nullable），三工程本地 .NET 10 真编译零警告；三个工程的 `packages.lock.json` 已提交入仓固定传递依赖（CI 与本地均支持 `-p:RestoreLockedMode=true` 强制锁文件恢复）。文本复制失败的异常类型由 `ExternalException` 改为 `InvalidOperationException`（与 `Clipboard.SetText` 的失败面一致），OCR 结果窗复制失败的捕获同步兼容两种异常 — CI build fixes: 50 plugin and 12 unit-test compile errors fixed (StyleCop multi-type file splits SA1402/SA1649, member ordering, blank lines and parameter wrapping; .NET analyzers CA1512/CA1513/CA2201; real compile issues CS1929/CS0165/CS8604; obsolete PaddleOCR overload CS0618 moved to the new overload; tests use `Assert.ThrowsExactly` and nullable is enabled where annotated), with all three projects building warning-free under .NET 10 locally; `packages.lock.json` for all three projects is now committed to pin transitive dependencies (enforced via `-p:RestoreLockedMode=true` locally and in CI). Text-copy failures now throw `InvalidOperationException` instead of `ExternalException` (matching `Clipboard.SetText`), and the OCR result window's copy-failure handler accepts both.

- 保存命名模板 `{seq}` 判定与占位符正则一致（`{sequence}`、`{seq:0000000}` 等按字面量处理），并发自动保存抢到同一序号时顺延下一序号而非失败，设置页预览注明 seq 固定显示为 1。打包三脚本自检 `Sdcb.SimdPaddleOCR.dll` 与 ChineseV6Tiny 模型程序集及 `deps.json` 必需库，zip 要求同时含 x64/ARM64 两份 ONNX Runtime 原生库，白名单 culture 模式三脚本一致 — Save-name `{seq}` detection now matches the placeholder regex exactly (`{sequence}`, `{seq:0000000}`, … stay literal), concurrent auto-saves racing for the same sequence move to the next one instead of failing, and the settings preview notes that seq is shown as 1. All three pack scripts self-check `Sdcb.SimdPaddleOCR.dll`, the ChineseV6Tiny model assembly and the required `deps.json` libraries, require both x64 and ARM64 ONNX Runtime natives in the zip, and share one culture-folder whitelist pattern.

- 打开图片/剪贴板图片在解码前按文件头预检尺寸，超限的解压炸弹式图片不再进入解码器，文件头不可解析时直接拒绝（不再回退解码）；剪贴板 PNG 流有界读取、CF_DIB 按字节/尺寸预检 — Opened/clipboard images are size-checked from their file header before decoding, so decompression-bomb images never reach the decoder, and an unparseable header is rejected outright instead of falling back to decoding; clipboard PNG streams are read with a hard cap and CF_DIB is byte/dimension-preflighted.
- 截图历史删除/清空的写序与竞态：先写索引后删文件，清空/关闭后已排队的记录不再把图片写回，多进程并发访问有跨进程锁 — History delete/clear write ordering and races: the index is written before files are deleted, queued recordings no longer write images back after a clear/disable, and concurrent processes are serialized with a cross-process lock.
- 全局热键只在绑定变化时重新注册，冲突通知不再每截一图弹一次；插件 Dispose 后迟到的设置更新不再复活热键/本地 API，本地 API 读取一致的设置快照 — Global hotkeys re-register only when bindings change and conflict notifications no longer repeat after every capture; a late settings update after Dispose no longer resurrects hotkeys/the local API, and the local API reads a consistent settings snapshot.
- 极端宽高比图片（如 30×32767）在编辑器中的裁切映射不再脱钩；导出美化移至后台渲染，失败时降级导出原图并保留标注；截图历史保存未美化原图，从历史重开确认时按当前设置美化一次、不叠加 — Extreme aspect-ratio images (e.g. 30×32767) no longer crop incorrectly in the editor; export beautification renders in the background and degrades to the original image on failure while keeping annotations; screenshot history stores the un-beautified original, so reopening an entry beautifies it once with the current settings instead of stacking frames.
- Firefox NMT 转换产物 `model.onnx` 每次使用前复验哈希，损坏/被篡改会自动重新转换；并发下载/转换有跨进程锁，不再互相踩踏 — The Firefox NMT conversion output `model.onnx` is hash-verified before each use and re-converted automatically if damaged or tampered with; concurrent downloads/conversions are serialized with a cross-process lock.

- 性能与一致性：已提交马赛克的渲染缓存此前从未写入、每次重绘都全区域重算，现真正缓存（源图/位置/块大小为键）；选区拖拽不再每帧强制测量整个工具栏与尺寸标签，悬停吸附目标未变时跳过视觉刷新，实时画笔改前缀几何缓存（长笔画不再 O(n²)）；设置页控件模板每主题只解析一次（此前约 60 次），翻译页的模型包枚举与翻译记忆计数改为首次切到该页才做磁盘 IO；历史缩略图直接由结果位图缩小生成、不再全帧解码 PNG，贴图复用已冻结的独立位图；翻译改为逐行回退：单行失败保留原文、其余行照常译出（全部失败仍报错，本地 API 保持全有全无），状态栏明确提示「部分行保留原文」且回退原文不写入翻译记忆；图片复制失败（剪贴板被占用）不再假报「已复制」；设置「应用」立即生效（此前应用后取消热键不注册），草稿应用不再回滚最近颜色/上次选区；历史索引被锁定时不再误清扫全部历史文件，饱和尺寸淘汰与文件名模板边界（保留名顶格、纯扩展名、代理对截断、目录占用候选名）已修 — Performance and consistency: committed mosaic renders are now actually cached (the cache was never populated, so every repaint recomputed the whole region; source/origin/block size are part of the key); selection drags no longer force-measure the whole toolbar and size label every frame, unchanged hover-snap targets skip the visual refresh, and the live pen uses a prefix-geometry cache (long strokes are no longer O(n²)); settings control templates parse once per theme instead of ~60 times, and the translate page's model-pack enumeration / translation-memory count do their disk IO on first visit to that page; history thumbnails shrink the result bitmap directly instead of decoding the full-size PNG, and pinning reuses an already-frozen standalone bitmap; translation now falls back per line (a failed line keeps its original text while the rest translate; all-lines-failed still errors, and the local API stays all-or-nothing), the status bar says so, and fallbacks are not stored in translation memory; a failed image copy (clipboard busy) no longer reports "copied"; settings Apply takes effect immediately (Apply-then-Cancel previously left hotkeys unregistered) and applying a draft no longer rolls back recent colors / last selection; a locked history index no longer sweeps every history file, and saturated-size eviction plus file-name template edges (reserved name at the cap, extension-only names, surrogate-pair truncation, directory-squatted candidate names) are fixed.

- 整体优化（round5 后续）：加固 flaky 单测（OCR 阈值、MainTests Dispose、GIF 时序）；EXIF 方向兼容 LONG 等数值类型；设置 Apply 后 Cancel 回滚一致性修复；打开图片减少一帧拷贝；文本标注缩放手柄改为变换预览；删除确凿死代码（未订阅的 `AnnotationCanvas.Committed` 事件、隐藏的设置窗 `_tabs`、滚动采集/钉住窗等零引用属性、`Main.PluginID`、若干零调用重载与未用 using） — Overall optimization (round5 follow-up): flaky tests hardened (OCR threshold, MainTests disposal, GIF timing); EXIF orientation accepts LONG and other numeric types; settings Apply-then-Cancel rollback is consistent; opening an image copies one frame less; text-annotation resize handles preview via transform; confirmed dead code removed (the unsubscribed `AnnotationCanvas.Committed` event, the hidden settings `_tabs`, zero-reference scroll-capture/pin properties, `Main.PluginID`, zero-call overloads and unused usings).

### 移除 / Removed

- 移除微信 OCR（WeChatOcr / `wco_data`）与 Windows OCR（`Windows.Media.Ocr`）引擎：文字提取与图片翻译只剩内置离线 PaddleOCR（纯 C# PP-OCRv6、模型内嵌，x64 / ARM64 均可用），不再有 OCR 组件下载与 Windows OCR 语言设置；旧设置中的 OCR 引擎选项不再生效。发布包随之合并为单包：每架构一个安装程序 `Snip-Setup-<版本>-<架构>.exe` 与一个 `Snip-<版本>.zip`，slim / full 双变体取消 — Removed the WeChat OCR (WeChatOcr / `wco_data`) and Windows OCR (`Windows.Media.Ocr`) engines: text extraction and image translation now use only the built-in offline PaddleOCR (pure C# PP-OCRv6 with embedded models, x64 and ARM64), with no OCR component download and no Windows OCR language setting; the OCR engine option in old settings no longer has any effect. Packages are merged accordingly: one installer per architecture (`Snip-Setup-<version>-<arch>.exe`) and one `Snip-<version>.zip`; the slim/full variants are gone.
- 移除 HyMT（HyMT2Sharp 本地 GGUF）与腾讯翻译（TMT）引擎：翻译提供商只剩「关闭」与进程内 Firefox NMT（Bergamot / Marian ONNX，离线），本地翻译 API 同样只暴露 Firefox NMT；旧设置中已失效的提供商值自动回退到 Firefox NMT — Removed the HyMT (HyMT2Sharp local GGUF) and Tencent (TMT) translation engines: the only providers left are Off and the in-process Firefox NMT (Bergamot / Marian ONNX, offline), which is also the only engine the local translation API exposes; stale provider values in old settings fall back to Firefox NMT.

## [1.7.0] - 2026-12-02

### 修复 / Fixed

- 下载缓存改为崩溃可恢复事务，恢复时清理残留 backup/staging，OCR 换源重试不再被标记删除中断；QR 扫描与识别支持取消 — Make download cache transactions crash-recoverable with backup/staging cleanup, keep OCR mirror retries from being aborted by delete markers, and support cancellation in QR scanning and recognition.
- 目标框架回调为 `net10.0-windows` 以兼容 PowerToys 0.10x 宿主 — Target `net10.0-windows` for PowerToys 0.10x host compatibility.

- 本地翻译 API 并发满时先读取有界请求体再返回带 CORS 的 429；请求读取与推理采用独立超时，推理超时返回 504；停止时跟踪并等待在途任务清理 — Drain bounded request bodies before concurrent-limit responses, separate I/O and inference deadlines, return 504 on inference timeout and track shutdown cleanup.
- HyMT 模型切换与卸载在缓存锁外释放资源，设置界面异步等待卸载；同步关闭保留有界等待，后台继续完成原生资源释放 — Release retired models outside the cache lock, unload asynchronously from settings and retain bounded synchronous shutdown waits.
- HTTP 翻译使用有界流式读取：成功响应最多 4 MiB、错误正文最多读取 16 KiB，读取正文期间仍受超时约束，超限不触发逐行回退 — Bound HTTP success/error response reads, preserve body-read timeouts and prevent oversized responses from triggering per-line fallback.
- GIF 单色/双色帧补正确的局部调色板标志；录制自动结束后直接保存，待保存会话不会被新录制覆盖；停止/关闭时等待采集结束再释放帧，并可取消在途编码 — Fix local palette flags, auto-stop saving, pending-session ownership and capture/encoder cleanup.
- 滚动采集增加 256 MiB 原始分片预算（含池化数组实际容量），达到上限明确提示；停止/取消先等待在途采集与对齐完成，重复帧和异常分支也释放缓冲区 — Bound retained scroll tiles and serialize stop, cancel and stitch ownership.
- 图片翻译窗口结束后解除 HyMT 模型事件订阅；渲染、段落擦除和 inpaint 支持取消，关闭窗口不再继续整段重绘 — Unsubscribe model events and cancel rendering/inpaint when the result window closes.
- 翻译记忆按 HTTP 端点、本地 GGUF 完整路径与文件版本隔离；设置保存串行合并、使用唯一临时文件与原子替换，失败保留设置窗口草稿 — Isolate cache identities and make settings writes atomic.
- HTTP 认证/服务错误不再逐行扩散请求；瞬态错误最多重试两次并尊重 Retry-After；失败批次会取消并等待其余请求 — Bound HTTP retries and drain concurrent requests after fatal failures.

### 性能与维护 / Performance and maintenance

- GIF 按比例限制最长边 960 px，目标采样间隔 80 ms，按实测时间记录帧延迟，并直接编码到文件；后台合并翻译缓存与画笔设置写入 — Scale GIF frames, preserve measured timing, stream output and coalesce persistence.
- SnipWindow 的 GIF、滚动截屏和导出协调拆到独立 partial 文件；发布打包前必须通过 Release 测试，标签必须匹配 plugin.json 版本；安装包先编译 AnyCPU IL 再按 RID 生成 R2R，兼容仓库自带 x64 宿主引用的 ARM64 交叉构建 — Split capture coordination, gate releases on tests/version validation and compile portable IL before architecture-specific R2R publishing.

### 修复（其他） / Other fixes

- 出现一次模态提示后，截图工具栏所有按钮都变成“图像翻译”并反复弹同一个提示（只能按 Esc 退出）：`ToolbarButton` 在鼠标**按下**时就同步触发 `Click`，提示框在按下事件里以模态方式运行并吃掉随后的鼠标松开事件，`OnMouseLeftButtonUp` 不再执行；而 `CaptureMouse()` 是在 `Click` 返回之后才调用，此时按键早已松开，捕获永久卡在这个按钮上——之后任何鼠标点击都被路由回它，于是不断重新触发同一个提示（Esc 是键盘事件所以不受影响）。现在改为在**松开**时触发 Click，并且先释放捕获再调用处理器（2 个回归单测） — Every toolbar button re-triggered the "translation engine not configured" prompt after it appeared once (only Esc could still cancel): `ToolbarButton` raised `Click` from the mouse-down handler, so a modal dialog opened there swallowed the physical mouse-up and `OnMouseLeftButtonUp` never ran; the `CaptureMouse()` that followed the handler then stuck forever and routed every later click back to that button. Click now fires on release, after the capture is released (2 regression tests) (@Jotaro2025)
- 本地翻译 API 的 429 可能变成“连接被重置”：限流检查在读取请求体之前就返回 429，服务器随后关闭套接字时接收缓冲区里还有未读的请求体，Windows 会发 RST 并丢弃已写出的响应，浏览器扩展看到的是网络错误而不是“rate limit exceeded”。现在先读完请求体再做限流判断（限流回归测试通过） — A rate-limited local-API request could surface as a reset connection: the 429 was written before the request body was read, so closing the socket with unread bytes made Windows send RST and discard the response. The body is now consumed before the rate-limit check (@Jotaro2025)
- 标注工具（矩形/椭圆/画笔）画不出来：`AnnotationCanvas` 是只绘制已有标注的自定义 `FrameworkElement`，空画布区域不参与 WPF 命中测试，第一次按下会落到下面的 `inputCatcher` 并被"选区拖拽"逻辑吃掉，因此永远无法创建第一个图形。现在画布先绘制一层覆盖全尺寸的透明矩形，使整个选区表面可命中；新增空画布命中测试 — Annotation tools (rect/ellipse/pen) could not draw: `AnnotationCanvas` is a custom `FrameworkElement` that only drew existing annotations, so its empty surface was not hit-testable and the first press fell through to the input catcher, where the selection-drag logic swallowed it. The canvas now paints a transparent full-surface rectangle, making the whole selection hit-testable; adds an empty-canvas hit-test regression test (@Jotaro2025)
- 画笔和直线完全画不出来、箭头只剩箭头头：`CreatePolyline` 给每一段都传了 `isStroked: false`，WPF 只把「标记为可描边」的线段算进描边，所以只描边不填充的图形（画笔、直线、箭头的杆）一个像素都不画；填充不受影响，这解释了为什么矩形/椭圆描边、高亮色块、箭头头、序号、文字都正常。改为 `isStroked: true` 后 9 种标注全部可见，并新增「每种标注必须真的画出像素」的回归测试（离屏渲染后数非白像素） — Pen strokes, straight lines and arrow shafts never painted: `CreatePolyline` flagged every segment `isStroked: false`, and WPF only strokes segments marked as stroked, so stroke-only shapes produced no pixels while fills (rect/ellipse outlines, highlight, arrow head, step badge, text) looked fine. Segments are now stroked, and a regression test renders one annotation of every kind and asserts it paints visible pixels (@Jotaro2025)
- 点「直线」工具立刻报错（`Cannot set a property on object 'System.Windows.Media.Pen' because it is in a read-only state.`）：上一版的画笔缓存把所有 Pen 冻结后共享，但直线分支还在渲染时改 `StartLineCap`/`EndLineCap`，一画直线就在渲染/布局线程抛出——此前画不了标注所以从未暴露。现在不再修改共享画笔（它本来就带圆头端点），并新增覆盖全部 9 种标注的渲染回归测试（布局渲染 + 导出渲染两条路径） — Picking the line tool crashed with "Cannot set a property on object 'System.Windows.Media.Pen' because it is in a read-only state": the shared cache freezes every pen, but the line branch still assigned StartLineCap/EndLineCap while rendering. The assignment is gone (the shared pen already has round caps) and new tests render one annotation of every kind through both the layout and export paths (@Jotaro2025)
- 首次捕获空白帧防护：WinRT Graphics Capture 在 D3D 设备冷启动/驱动或显示重置后可能返回全黑或纯色帧，覆盖层看起来像“没画出来”。现在捕获后抽样亮度，全黑/无变化时写日志并回退 GDI BitBlt；首次成功捕获日志附带 `luma min..max mean`，可直接区分“捕获是黑的”与“覆盖层没画” — First-capture blank-frame guard: WGC can return an all-black/uniform frame after a cold D3D device or display/driver reset, which looks like an overlay that failed to paint. Captures are now luma-sampled; all-black/uniform frames are logged and fall back to GDI BitBlt, and the first successful capture logs `luma min..max mean` so “capture was black” is distinguishable from “overlay did not paint” (@Jotaro2025)
- 截图覆盖层灰屏/无法绘制的环境相关诱因：截图时预加载 OCR 会在覆盖层构造阶段加载 PaddleOCR 的 Vulkan 后端，Vulkan 设备创建与 WinRT/D3D 捕获、首帧渲染在同一进程内竞争（本机日志可见捕获完成 0.5 s 后才完成 Vulkan 模型加载）。现在预热延后到覆盖层首帧之后，且 **Vulkan/Auto GPU 后端不在截图期间预热**（首次识别时加载）；CPU/微信/Windows 预热保留。旧冻结级联/DPI/HDR 修复仍在 — Environment-dependent trigger for a gray/blank snip overlay: preloading OCR loaded the PaddleOCR Vulkan backend while the overlay was being constructed, racing WinRT/D3D capture and first-frame composition in the same process (the local log shows Vulkan model load finishing ~0.5 s after capture). Prewarm now runs after the overlay's first frame, and **Vulkan/Auto GPU backends are not prewarmed during capture** (they load on first recognition); CPU/WeChat/Windows prewarm remains. The earlier freeze-cascade/DPI/HDR fixes are unchanged (@Jotaro2025)
- GIF 录制在全屏选区只录到 2 帧：帧预算原先固定 24 MB，而 3440×1440 单帧 BGRA 就有 ~19.8 MB，第二帧后预算为负、循环立刻结束。预算现在按分辨率缩放（目标 ~80 帧，24 MB 下限 / 256 MB 上限） — Full-screen GIF recording silently stopped after two frames: the retained-frame budget was a fixed 24 MB while one 3440×1440 BGRA frame is ~19.8 MB. The budget now scales with the frame size (~80 frames, 24 MB floor / 256 MB cap) (@Jotaro2025)
- 模型下载窗口可最小化后台运行：OCR 资源与 Hy-MT 翻译模型下载窗此前强制 `Topmost` 置顶且不在任务栏显示——永远悬浮在所有窗口之上，最小化后也无从找回。现在下载窗不再置顶，最小化到后台下载继续进行，任务栏留有入口可随时恢复查看进度 — Model download windows can now be minimized to run in the background: they were forced topmost (floating above every window) and hidden from the taskbar, so minimizing stranded them. They no longer stay on top and leave a taskbar entry to restore (@Jotaro2025)
- 图片翻译中途“卡住”（扫描线/闪光不动、进度条不动）：HyMT2Sharp 在调用线程上同步加载 GGUF 并逐 token 推理，结果窗现在跑在宿主 UI 线程上，整个模型加载 + 生成期间把 Dispatcher 堵死；模型闲置卸载（默认 10 分钟）后的下一次翻译最明显。翻译调用改为 `Task.Run` 后台执行，进度回调仍经 `Progress<T>` 回到 UI 线程 — The busy animation and progress bar froze mid-translate because HyMT2Sharp loads the GGUF and runs inference synchronously on the calling thread, which is the host UI dispatcher now that the result window runs there (worst after the 10-minute idle model unload). The translate call now runs on a pool thread; progress still marshals back (@Jotaro2025)
- 图片翻译留下的零散“黑点”和灰色涂抹：根因在擦除而不是贴字 —— OCR 框贴得比字形紧，字符的上/下伸部露在擦除框外，既原样留成黑点，又被 inpaint 从框边采样后拖进框内变成灰涂抹（用「只擦不画」实验在真实截图上复现）。现在擦除前按实际墨迹逐行自适应扩框（每边最多 6 px 或 40% 框高），并对行内代码的浅色底纹额外覆盖 2 行；顺带修掉扩框循环因 `top` 逐轮变化而跳行的 bug（4 个新单测） — Stray "black dots" and grey smears after image translation came from the erase step, not the glyph drawing: OCR boxes hug the x-height, so ascender/descender strokes stayed outside the erase rect (as dots) and were sampled by the inpaint and dragged inward (as smears). The paint box now grows row by row over real ink (≤ 6 px or 40% of the box height per side) plus two rows for inline-code tints (@Jotaro2025)
- 图片翻译结果里的零散“黑点”：OCR 会把同一视觉行内的行内代码/标点/单字切成独立的小框，渲染器逐框翻译贴字后，每个碎片都会在对应位置留下 1–2 个字的小字块。现在翻译前先按视觉行合并（同行合并、纯标点噪声丢弃、重复框去重），整行原文擦除更完整，译文也按整句送出（`TranslateLineMerger`，8 个单测） — Stray "black dots" in translated images: OCR reports inline-code / punctuation / single-character fragments as separate boxes on the same visual line, and painting each fragment's translation left 1–2 character blobs. Fragments are now merged into one box per visual line (punctuation-only noise dropped, duplicates collapsed) before translation and erase (@Jotaro2025)
- 图片翻译/文字提取结果窗跨线程崩溃：结果窗原本建在插件自建的截图 STA 上，运行期动态添加的 TextBox 会去应用宿主（PowerToys Run）线程创建的样式，样式 setter 里未冻结的 Freezable（画刷）一 seal 就抛 `VerifyAccess`（「调用线程无法访问此对象，因为另一个线程拥有该对象」），整个翻译流程在“构建译文编辑框”时失败。现在结果窗和设置窗口一样在宿主的 WPF Dispatcher 上创建（覆盖层隐藏/恢复与关闭改为跨线程调度），译文编辑框另加本地样式兜底；截图位图在交给宿主线程前先在截图线程上 `MaterializeFrozen` 成冻结副本（未冻结的位图连 `IsFrozen` 都会抛同样的异常） — Result windows (image translate / OCR) now open on PowerToys Run's WPF dispatcher instead of the snipping STA: dynamically added TextBoxes there applied host-thread styles whose unfrozen Freezables threw VerifyAccess and aborted the translate pipeline. The capture bitmap is materialized into a frozen copy on the snip thread first, since an unfrozen bitmap throws on plain `IsFrozen` access from the host thread (@Jotaro2025)
- 图片翻译结果整片空白：当拟合出的字号恰好落在 OCR 框高度边界上时，`FormattedText` 的 `MaxTextHeight` 会把整行裁掉（宽高变 0），于是原文被擦除、译文一个字都没画。现在绘制不再按框高裁剪，字号/换行在渲染前只计算一次；译文比原文长时擦除框按需向下（贴边时向上）扩展，最多 +40 px，避免长译文的尾部被静默丢弃 — Image translate no longer comes out blank: a fitted font size landing on the box-height boundary made FormattedText clip the whole line to 0×0, erasing the source and painting nothing. Drawing no longer clips to the box height, layout is computed once, and the erase box grows (down, or up at the image edge, max +40 px) so long translations keep their tail (@Jotaro2025)
- HDR 显示器截图发白：8 位 BGRA 捕获会把按 SDR 白电平放大的合成值直接剪辑，导致颜色被冲淡。现在 HDR 显示器改用 FP16 scRGB 捕获，并按 `DISPLAYCONFIG_SDR_WHITE_LEVEL` 做 HDR→SDR 色调映射；矩形/滚动分片/GIF/多屏合并同样走该路径；WGC 改为原生 COM 实现，修复宿主内 CsWinRT 重复运行时导致的 `Attempt to update previously set global instance` 抓屏失败 — Washed-out screenshots on HDR displays are fixed by FP16 scRGB capture + SDR white-level tone mapping; rect/scroll/GIF/multi-monitor paths share it, and a raw-COM WGC implementation no longer fails inside the PowerToys host (@Jotaro2025)
- 自动保存目录校验：设置中的保存目录含非法字符（如 `C:\Sho<ts`）、相对路径或孤立盘符冒号时回退默认目录——此前每次自动保存都以原始异常消息失败 — Invalid / relative save directories now fall back to the default folder instead of failing every auto-save (@Jotaro2025)
- GIF 录制中直接取消/关闭截屏窗（Esc 两连、Alt+F4、确认路径）后台捕获循环不再残留：此前循环会继续抓屏直到 300 帧上限，且 CTS 永不释放 — GIF recording loop now stops when the overlay closes or cancels mid-recording (@Jotaro2025)
- GIF 会话 `Dispose` 语义修正：先 Cancel 再 Dispose（原实现只 Dispose 不 Cancel，挂起的 `Task.Delay` 会以 ObjectDisposedException 风暴空转到底），循环改用缓存 CancellationToken 避免 Dispose 后访问 `.Token` 崩溃 — GIF session Dispose now cancels first and uses a cached token (@Jotaro2025)

### 新增 / Added

- PaddleOCR 引擎（第三个 OCR 引擎，设置里可选「PaddleOCR（内置离线）」）：接入 [Sdcb/SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR) 的纯 C# PP-OCRv6 推理（无任何原生依赖），模型（DET+CLS+REC+字典，ChineseV6Tiny，约 6 MB）随插件内嵌——无下载步骤、离线可用、x64 与 ARM64 均可运行（微信 OCR 仅 x64）。选区过小时与另两个引擎一样先放大再识别并把框映射回原图坐标；置信度统一到 0–1（该库 compact ArgMax 路径给出的是 softmax 前的平均激活、可能大于 1，按 sigmoid 单调压回区间）。自带真实推理冒烟测试（渲染 "Snip 1234" 后识别断言） — New PaddleOCR engine (third OCR option in settings, "PaddleOCR (built-in offline)"): pure C# PP-OCRv6 inference via [Sdcb/SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR) with zero native dependencies. Models (DET+CLS+REC+dictionary, ChineseV6Tiny, ~6 MB) are embedded in the plugin — offline, no download step, runs on x64 and ARM64 (WeChat OCR is x64-only). Small selections are upscaled before recognition and boxes mapped back to source space like the other engines; confidence is normalized to 0–1 (the library's compact ArgMax path reports mean pre-softmax activations that can exceed 1). Ships a real-inference smoke test (renders "Snip 1234" and asserts on the recognition) (@Jotaro2025)
- PaddleOCR 计算后端可选 CPU / Auto / Vulkan（默认 CPU，安全优先）：在 RX 9070 上实测全屏 3440×1440、60 行文字从 ~550 ms 降到 ~60 ms（Auto/Vulkan 约 8–9×，识别结果一致）。设置窗口与 PowerToys 设置页都有选项；选择变化时共享推理管线会按新后端重建，并在截图覆盖层打开时预加载（模型/管线编译），首次识别不再等 — PaddleOCR compute backend is now selectable (CPU / Auto / Vulkan, CPU by default for safety). On an RX 9070, a 3440×1440 screen with 60 text lines dropped from ~550 ms to ~60 ms (Auto/Vulkan ~8–9× with identical output). The shared pipeline rebuilds when the setting changes and is prewarmed while the snip overlay opens (@Jotaro2025)
- 图片翻译翻译记忆：完全一致的原文→译文按「引擎 + 模型 + 目标语言」缓存在 LocalAppData（LRU 上限 5000 条），同一界面再次截图时直接命中、不再跑模型；同一次截图内的重复文本只翻译一次。设置里可关闭或一键清空 — Image-translate translation memory: exact source→translation pairs are cached per engine + model + target language in LocalAppData (LRU, 5000 entries), so re-capturing the same screen skips the model entirely; duplicate strings within one capture are translated once. Can be disabled or cleared in settings (@Jotaro2025)
- 预加载开关（默认开启）：**截图时预加载 OCR** —— 选区覆盖层一打开就在后台启动所选 OCR 引擎（PaddleOCR 模型 / WeChatOCR.exe 子进程），本机实测微信 OCR 首次 715 ms → 440 ms；**图片翻译时预加载翻译模型** —— HyMT GGUF 在 OCR 进行时并行加载，实测加载 1.9–2.3 s，期间 OCR 仅 422→449 ms（+6%），OCR 结束后只剩 1.4 s 加载，首次翻译 130 ms。两项都可在设置中关闭 — Preload options (on by default): **Preload OCR when snipping** starts the selected engine when the overlay opens (measured first WeChat OCR 715 → 440 ms); **Preload translation model** loads the HyMT GGUF in parallel with OCR (load 1.9–2.3 s, OCR 422 → 449 ms while loading, first translate 130 ms afterwards). Both can be disabled in settings (@Jotaro2025)
- 本地翻译 API（浏览器扩展）：在 `127.0.0.1` 上把进程内 HyMT2Sharp 暴露为 `POST /v1/translate`（批量文本 + 目标语言）和 `GET /v1/health`，PowerToys Run 常驻时插件与浏览器共用模型和翻译缓存。安全：Bearer Token（常量时间比较）、Host 校验、可选 Origin 白名单、120 次/分钟 + 4 并发限流、1 MB / 200 条 / 20000 字符上限；只暴露本地 HyMT，不转发 HTTP/腾讯 Key。附最小 MV3 扩展示例与完整文档 — Local translation API for browser extensions: exposes the in-process HyMT2Sharp model on `127.0.0.1` via `POST /v1/translate` and `GET /v1/health`, sharing the model and translation cache with the plugin while PowerToys Run is resident. Bearer token (constant-time compare), Host validation, optional origin allowlist, 120 req/min + 4 concurrent, 1 MB / 200 texts / 20k chars caps; only the local HyMT engine is exposed. Includes a minimal MV3 extension sample and full docs (@Jotaro2025)
- 腾讯翻译（TMT）实现已内置但**默认从界面隐藏**（实验性，暂不提供设置项）：`Services/TencentTranslateTranslator.cs` 走 `TextTranslate` + TC3-HMAC-SHA256，Key/地域设置与语言映射齐备；启用只需在 `Main.AdditionalOptions` 与设置窗口恢复该提供商项 — Tencent TMT translator is implemented but hidden from the UI for now (experimental): `TencentTranslateTranslator` (TC3-HMAC-SHA256 `TextTranslate`), settings and language mapping are in place; re-enabling means restoring the provider item in `Main.AdditionalOptions` and the settings window (@Jotaro2025)
- 小图 OCR 增强：短边 < 128 px 的小选区在识别前 2× 放大（上限 1024 px），两个引擎统一生效；识别框/角点按比例映射回原图坐标，文本提取、图片翻译渲染与导出几何全部对齐原图 — Small-image OCR: 2× upscale before recognition with boxes mapped back to source space (@Jotaro2025)
- OCR 结果窗快捷键：Ctrl+C 复制全文（无选区时）、Ctrl+E 导出；复制/导出状态 2 秒后自动清除 — OCR result window: Ctrl+C / Ctrl+E shortcuts, transient status (@Jotaro2025)
- 「复制后通知」开关（默认关闭）：截屏复制到剪贴板后不再弹 PowerToys Run 通知，需要时在插件设置勾选 — Optional notify-after-copy toggle, off by default (@Jotaro2025)
- QR 多码识别：整图解码失败时按左/右半（含重叠）递归分半解码，并排/堆叠多码可全部解出（数量与深度有上限、结果去重） — Multi-QR collection via recursive half splits (@Jotaro2025)
- OCR 结果窗新增「导出…」：行级数据导出 Markdown 表格或 JSON（含 box/角点几何），`OcrExport` 纯函数渲染 — OCR export to Markdown / JSON with geometry (@Jotaro2025)
- 区域 GIF 录屏：工具栏录制按钮 + Esc/再点停止，选区逐帧捕获经自研 GIF89a 编码器（median-cut 调色板 + LZW，零依赖）保存 — Region GIF recording with a zero-dependency GIF89a encoder (@Jotaro2025)

### 变更 / Changed

- 图片翻译的擦除与重绘重做：不再整框抹掉再贴字，而是先从局部背景模型（环采样最小二乘平面 / 框内中值 / 环中值）构建字形 mask，**只擦笔画像素**——纯色与渐变背景按平面精确重建，浅色 pill/行内代码保留自己的底色，照片纹理退化为 Telea inpaint；原文字色、粗细与水平对齐从 mask 中采样继承（不再只有黑白二选一）；字号上限改按墨迹高度估计（OCR 框含留白，旧算法会放大 30%+），译文按基线对齐；相邻行先尝试逐行渲染（各自放得下就保留原行结构，UI 行不会被并成一句），放不下才聚成段落统一回流（中→英变长时整段扩展，不再逐行缩到 8 px）。新增 `TextMaskAnalyzer` / `BackgroundPlane` / `TranslateParagraph`，`LightInpaint` 增加区域局部 mask 入口 — Image-translate erase/render rework: instead of erasing the whole OCR box, a glyph mask is built from a local background model (least-squares ring plane / interior median / ring median) and **only stroke pixels are erased** — flat and gradient surfaces are reconstructed exactly by the plane, pills/code blocks keep their own fill, photo textures fall back to Telea inpaint. Ink colour, weight and alignment are sampled from the mask (no more black/white only); the font ceiling is derived from the glyph-mask height (OCR boxes carry padding, the old box-based cap overshot by 30%+) and text is baseline-aligned. Adjacent lines render per line when each translation fits (separate UI rows are not merged into one sentence) and only reflow as a paragraph when a translation genuinely does not fit (ZH→EN growth no longer shrinks every line to 8 px). Adds `TextMaskAnalyzer`, `BackgroundPlane`, `TranslateParagraph` and a region-local mask entry point in `LightInpaint` (@Jotaro2025)
- 设置窗口改版：按功能分组卡片（界面 / 截图与保存 / 滚动截屏 / 文字识别 / 图片翻译 + 引擎卡片）、统一字段间距与控件高度、圆角主次按钮与页脚分隔线、Tab 头留白、窗口默认 640×680；引擎卡片内不再重复「HTTP · / HyMT · / 翻译 ·」标签前缀 — Redesigned settings window: grouped cards, uniform field spacing and control heights, rounded primary/secondary buttons with a footer separator, inset tabs, 640×680 default size, and engine-prefix labels dropped inside their cards (@Jotaro2025)
- 钉图窗复制/保存后显示自消失状态徽标（成功绿色/失败红色，2 秒或点击后消失，移动/缩放跟随）——此前操作完全静默，失败无感知 — Pinned image window now shows a transient status pill after copy/save (@Jotaro2025)
- 工具栏马赛克工具 tooltip 随点击循环显示当前效果（像素化/高斯模糊/纯色涂抹）与下一步切换目标 — Mosaic toolbar tooltip now shows the active effect while cycling (@Jotaro2025)

### 性能 / Performance

- OCR 不再为 PaddleOCR 预先编码 PNG：文本提取/图片翻译直接把手上的 `BitmapSource` 交给识别器（只在微信/Windows OCR 路径才编码），全屏截图省掉 ~50–200 ms 的 PNG 编码与一次全帧拷贝；小图放大也不再编码一次 — No PNG encode before PaddleOCR: text extraction / image translate hand the bitmap straight to the recognizer (PNG only for the WeChat/Windows paths), saving ~50–200 ms and a full-frame copy per full-screen capture; small-image upscaling no longer encodes either (@Jotaro2025)
- 微信 OCR 输入改用 BMP：原生 `WeChatOCR.exe` 直接读未压缩 BMP，插件不再预编码 PNG（实测冷路径 715 → 562 ms；预热后原生约 250 ms）。上游包装层的 protobuf→文本→JSON 解析实测仅 0.44 ms/次，未 fork，分析见 `docs/wechatocr-optimization.md` — WeChat OCR now hands the native engine a BMP instead of a PNG (cold path 715 → 562 ms; native warm ~250 ms). The wrapper's protobuf→text→JSON pass costs only 0.44 ms/call, so no fork; see `docs/wechatocr-optimization.md` (@Jotaro2025)
- OCR 窗口的二维码扫描与 OCR 改为并行（之前先扫完整图才开始识别） — QR scanning and OCR now run concurrently in the OCR result window (@Jotaro2025)
- HTTP / 腾讯翻译的分批请求最多 3 路并发（结果槽位互不相交，顺序不变；3 路低于腾讯默认 5 QPS） — Remote translator chunks run up to 3 in flight (index-disjoint result slots preserve order; 3 stays under Tencent's default 5 QPS) (@Jotaro2025)
- HyMT2Sharp 批量翻译从 8 行/1500 字提升到 12 行/2000 字，减少重复指令 prefill；对齐失败仍回退逐行 — HyMT2Sharp batches 12 lines / 2000 chars instead of 8 / 1500, cutting repeated instruction prefill; misalignment still falls back per line (@Jotaro2025)
- HDR 色调映射 LUT 按白电平缓存（此前每帧重建 4096 项 sRGB 表），像素写入内联 — HDR tone-mapping LUT is cached per white level instead of rebuilt every frame (@Jotaro2025)
- 滚动拼接的 luma 平面改为线程内复用（每对 tile 原先分配两块 width×height 的 LOH 数组） — Scroll stitching reuses per-thread luma planes instead of allocating two width×height LOH arrays per tile pair (@Jotaro2025)
- 马赛克块平均向量化（byte→ushort→uint 两次 Widen + BGRA 通道掩码，兼容 AVX-512），块填充改 `Span<uint>.Fill` — Vectorized mosaic block averaging (@Jotaro2025)
- 滚动重复帧检测增加失配早退：明显不同的帧不再扫全像素 — Early-exit in duplicate-tile matching (@Jotaro2025)
- QR 二值化阈值趟向量化（`Vector.LessThan` 掩码） — Vectorized QR threshold pass (@Jotaro2025)

### 代码质量 / Code Quality

- HyMT 缓存路径相关单测改为注入临时缓存路径：本机已下载推荐模型时不再误报失败（424/424 通过，CI 与本机一致） — HyMT cache-path tests now inject a temp cache path, so a machine that has the recommended model downloaded no longer fails them (424/424 green locally and in CI) (@Jotaro2025)
- 滚轮投递（SendInput→UIA 回退 + 指针驻留）从 ScrollCaptureController 提取为 `ScrollWheelDriver` — Extracted ScrollWheelDriver from ScrollCaptureController (@Jotaro2025)
- 静默 catch 全量审计：9 处 best-effort 清理补意图注释；取消/关闭竞态的捕获顺序验证无吞没 — Silent-catch audit with intent comments (@Jotaro2025)
- 翻译渲染器字体回退审计：复合字体族 + 缺字回退路径验证一致，补防回归单测 — Font fallback audit with regression test (@Jotaro2025)

## [1.6.0] - 2026-10-25

### 新增 / Added

- 首次截屏预热：插件初始化后闲时预建截屏专用 STA 线程（Dispatcher + DPI 提升 + WPF Application），首次 Alt+A 不再付线程冷启动成本 — Prewarm the snip STA after plugin init so the first capture skips thread bootstrap (@Jotaro2025)
- 首次截屏预热（续）：同链预热 WinRT 捕获的 D3D 设备（适配器枚举 + 设备创建），首次整屏/窗口捕获再省一段 — Also prewarm the WinRT capture D3D device in the same prewarm chain (@Jotaro2025)
- WeChatOCR.exe 闲置自动回收：与 HyMT 模型共用同一「闲置 N 分钟卸载」设置（默认 10，0 关闭），OCR 子进程不再常驻 — Idle auto-recycle for the WeChatOCR.exe child process, sharing the HyMT idle-unload setting (@Jotaro2025)

### 变更 / Changed

- 安装程序改用 `dotnet publish` + ReadyToRun：插件 DLL 预编译为本机码，PowerToys 加载时省去 JIT（体积约 +120%，仅安装包路径；zip 路径不变）— Installer builds are now R2R-precompiled via publish (@Jotaro2025)
- 选区边框光晕由 DropShadowEffect 改为双层半透明边框：拖拽选区不再跑每帧 shader — Selection glow via stacked translucent borders instead of a per-frame DropShadow shader (@Jotaro2025)
- Win32 P/Invoke 迁移至 source-generated `LibraryImport`（消除运行时 marshal stub）；StringBuilder / 委托回调 / ByValTStr 结构三处保留经典 DllImport — Win32 P/Invokes migrated to source-generated LibraryImport (@Jotaro2025)
- SnipWindow 拆分：滚动实时预览提取为 `ScrollLivePreview`、放大镜 HUD 提取为 `MagnifierHud`（2227 → 2007 行，行为不变）— SnipWindow split: extract ScrollLivePreview and MagnifierHud (@Jotaro2025)
- 导出合成提取为 `SnipExportComposer`（选区裁剪 + 标注渲染纯函数化），新增 3 个 STA 单测覆盖物理像素映射与边界钳制 — Extract SnipExportComposer with STA unit tests (@Jotaro2025)
- `SnipVerbose.Scroll` 日志发射拆入 NoInlining 方法：JIT 不再强制加载 Wox.Plugin，无宿主环境（基准/子进程）调用不再 FileNotFoundException — Lazy Wox.Plugin load in SnipVerbose so benchmarks run hostless (@Jotaro2025)
- winget 1.5.0 清单就绪：真实 SHA256 与 Inno ProductCode，`winget validate` 通过，可 PR 到 winget-pkgs — winget 1.5.0 manifests with real hashes, validate-clean (@Jotaro2025)

## [1.5.0] - 2026-10-25

### 新增 / Added

- Run 入口支持活动窗口与全屏截图 — Window / full-screen capture entries in PowerToys Run (#77, @Jotaro2025)
- 截屏延迟可见倒计时浮层 — Visible countdown overlay for delayed capture (#73, @Jotaro2025)
- 标注：直线 / 半透明高亮 / 编号步骤 — Annotations: line, translucent highlight, numbered steps (#74, @Jotaro2025)
- 导出支持 JPEG / BMP（PNG 默认） — JPEG / BMP export with PNG default (#75, @Jotaro2025)
- 钉图滚轮缩放与透明度调节 — Pinned image wheel-zoom and opacity (#76, @Jotaro2025)
- Windows OCR 语言 Auto / 已安装列表 — Windows OCR language picker (Auto / installed) (#72, @Jotaro2025)
- 设置 HTTP API Key 改用 PasswordBox — PasswordBox for the HTTP API key (#70, @Jotaro2025)
- 可选 GitHub Releases 更新检查（默认关闭） — Optional update check against GitHub Releases, off by default (#79, @Jotaro2025)
- 捕获优先 WinRT Graphics Capture（GDI 回退） — Prefer WinRT Graphics Capture with GDI fallback (#80, @Jotaro2025)
- 滚动路径可选 Verbose 插件日志 — Optional verbose plugin logging for the scroll path (#82, @Jotaro2025)
- 滚动停止条帧数 / 暂停 / DPI 与 Esc 冲突提示 — Stop strip with frame count / pause; DPI & Esc conflict hints (#94, @Jotaro2025)
- SendInput 失败时回退 UIA ScrollPattern 滚动 — UIA ScrollPattern fallback when SendInput fails (#99, @Jotaro2025)
- 滚动截屏优先窗口捕获（CreateForWindow/PrintWindow），失败回退 hide+BitBlt — Prefer window capture for scrolling (#100, @Jotaro2025)
- 滚动截屏缓存帧间对齐秒出图、窗口捕获实时预览与固定侧边栏/底栏抗干扰 — Cached frame alignment for instant scroll preview; live window-capture preview; fixed side/bottom-bar immunity (#103, @Jotaro2025)
- 贴图置顶窗保留原图清晰度并支持复制 / 保存 / 1:1 重置 / 鼠标穿透 — Pin window keeps native resolution; copy / save / 1:1 reset / click-through (#104, @Jotaro2025)
- 标注体验打磨：画笔颜色 / 线宽持久化、序号防重、Shift 正交约束、高斯模糊 / 实心遮挡 — Annotation polish: persisted pen color / width, unique numbering, Shift ortho constraint, Gaussian blur / solid redaction (#105, @Jotaro2025)
- 图片翻译结果窗增强：原文 / 双语对照复制、一键贴图置顶、分片翻译局部容错 — Translate result window: source / bilingual copy, pin-to-top, per-chunk fault tolerance (#106, @Jotaro2025)
- 框选放大镜与零分配像素取色器（C / Shift+C 复制 HEX/RGB） — Selection magnifier with zero-alloc pixel color picker (#107, @Jotaro2025)
- 窗口与 UI Automation 子元素悬停自动吸附框选 — Hover snap to windows and UIA children (#108, @Jotaro2025)
- 二维码与条形码识别（一键复制及 HTTP/HTTPS 链接打开） — QR / barcode recognition with copy and link opening (#109, @Jotaro2025)
- 翻译进度增量上屏：忙碌态实时显示 n/m — Incremental translate progress (n/m) in the busy state (@Jotaro2025)

### 变更 / Changed

- 滚动相位相关改用仓库内 radix-2 FFT，移除 MathNet.Numerics 依赖（~1.6 MB） — Replace MathNet with in-repo radix-2 FFT for scroll phase correlation (#85, @Jotaro2025)
- winget 清单草稿（待 Release 资源与 SHA256） — winget manifest draft (#78, @Jotaro2025)
- 剔除 GlobalSuppressions 中 PowerToys 宿主专用项 — Drop PowerToys-host-only suppressions (#81, @Jotaro2025)

### 性能 / Performance

- AlphaBlendInto 使用 ArrayPool 临时缓冲 — ArrayPool scratch buffer for AlphaBlendInto (#67, @Jotaro2025)
- WinRT 捕获复用 FramePool，像素走 ArrayPool — FramePool reuse; ArrayPool pixels (#97, @Jotaro2025)
- ScrollWindowCapture 与 ScrollPhaseCorrelator 零分配 / ArrayPool 池化 — Zero-alloc / pooled scroll capture and phase correlation (#102, @Jotaro2025)
- 图像处理热路径算法加速（模糊 / 拼接 / QR / inpaint / 剪贴板） — Hot-path algorithm speedups (blur / stitch / QR / inpaint / clipboard) (@Jotaro2025)
- 注解画布渲染缓存与滚动采集吞吐优化 — Annotation canvas render cache; scroll capture throughput (@Jotaro2025)
- WeChat OCR 进程单例复用；Windows OCR 缩放合并进解码 transform — WeChatOCR process reuse; scaling merged into the decode transform (@Jotaro2025)
- UIA 滚动回退迁至常驻 MTA 工程线程，不再阻塞 UI STA — UIA scroll fallback on a resident MTA worker thread (@Jotaro2025)
- 捕获 item / session 跨 tile 复用 — Item / session reuse across tiles (@Jotaro2025)

### 修复 / Fixed

- 滚动截屏：#100 窗口捕获成功时遮罩保持可见，但 StartScrollCapture 仍 Opacity=0 打孔 → 选区持续白屏（拼接仍正常）；探测到窗口捕获后保留冻结预览、不打白洞，SW_HIDE 回退路径仍走 #87 隐藏+打孔 — Keep frozen selection preview on window-capture path (no white hole); SW_HIDE fallback still hides+punches (@Jotaro2025)

- 滚动截屏：会话内一次 SW_HIDE（消除每轮闪烁）；浮动「停止」条 + 全局 Esc/空格 可中途停止并保留已截帧（#89 后遮罩隐藏导致 Esc/工具条不可用）— Session-long overlay hide to cut flicker; floating Stop strip + global Esc/Space mid-stop keeping tiles (@Jotaro2025)

- 滚动截屏：每轮滚轮+截帧前 SW_HIDE 整个截屏窗（#88 日志 overlayCovers=False 仍 1 tile，洞/透明命中理论不足）；SW_SHOWNOACTIVATE 恢复以保持 Edge 前台；PostMessage 辅投 parent/root — Hide snip window for each wheel+capture cycle; restore without activating; PostMessage parent/root nudge (@Jotaro2025)

- 滚动截屏：SendInput 期间临时 WS_EX_TRANSPARENT 让滚轮命中 Edge；AttachThreadInput/SetForegroundWindow 激活目标；PostMessage 辅投；延长 settle；打孔前 Opacity+Render flush 并在 Begin 后复打孔 — Make SendInput hit Edge via temporary WS_EX_TRANSPARENT; activate underlay; PostMessage nudge; longer settle; anti-flash Opacity/Render + re-hole (@Jotaro2025)

- 滚动截屏：首轮左键聚焦 + 会话内光标保持选区中心（避免立刻还原导致 Edge 不滚）；放宽 duplicate auto-stop（阈值 4、至少 3 次成功滚轮）；StartScrollCapture 隐藏冻结截图再打孔，消除白闪 — Edge focus click + hold cursor; soften duplicate stop; hide frozen screenshot before hole to avoid white flash (@Jotaro2025)

- 滚动截屏对 Chromium/Edge：`SendMessage(WM_MOUSEWHEEL)` 虽返回 0 但页面不滚 → 相同 tile 立刻 auto-stop；改为优先 `SendInput(MOUSEEVENTF_WHEEL)`（选区 hole 内短暂移入光标后还原），失败再回退 SendMessage；保留 #84 下窗解析 — Prefer SendInput wheel so Edge/Chromium scroll; SendMessage fallback; keep underlay resolve from #84 (@Jotaro2025)

- 滚动截屏：白屏与 overlay 下滚轮命中失败导致立刻 auto-stop — Scroll-capture white screen; wheel hit-testing under the overlay (#84, @Jotaro2025)
- 滚动截屏：检测 UIPI / 提升目标并提示 — Detect UIPI / elevated targets and inform (#92, @Jotaro2025)
- 滚动会话结束统一先关停止条再恢复遮罩 — Close the stop strip before restoring the overlay at session end (#93, @Jotaro2025)
- 超高拼图 OCR 限高 / 分片并提示改用 Windows OCR — Cap OCR height for very tall stitches, chunk and hint Windows OCR (#95, @Jotaro2025)
- 串行化 WinRT Graphics Capture，失败时重建 D3D 设备 — Serialize WinRT capture; rebuild the D3D device on failure (#96, @Jotaro2025)
- 混合 DPI 下选区洞 / captureRect / 停止条比例换算 — Mixed-DPI scaling of the selection hole / captureRect / stop strip (#98, @Jotaro2025)
- 按窗捕获时保留选区冻结预览，避免白洞 — Keep the frozen preview on window capture (#101, @Jotaro2025)
- 附加选项 API Key 空框占位且留空保留 — AdditionalOptions API key placeholder; empty keeps the stored key (#71, @Jotaro2025)
- MouseMove 双注册去重、QR 扫描移出 UI 线程、HRGN 泄漏 — Deduplicate MouseMove registration; QR scan off the UI thread; HRGN leak (@Jotaro2025)
- WinRT 捕获 FrameArrived 泄漏退订 — Unsubscribe leaked FrameArrived handlers (@Jotaro2025)
- 放大镜十字线通道序、翻译字号不收缩、inpaint 环状伪影 — Magnifier crosshair channel order; translate font size; inpaint ringing artifacts (@Jotaro2025)
- 冻结级联导致放大镜崩溃与 D3D 预览灰屏 — Freeze() cascade crash in the magnifier; gray D3D preview (@Jotaro2025)
- DPI-unaware 宿主（PowerLauncher）下坐标虚拟化错位与 overlay 重复叠加 — Coordinate virtualization misalignment under a DPI-unaware host; duplicate overlay stacking (@Jotaro2025)
- 截屏专用 STA 未创建 WPF Application 时，系统主题切换经 ThemeManager → Application.Windows 跨线程 VerifyAccess，导致 PowerToys.PowerLauncher FATAL；STA 在 Dispatcher.Run 前创建 OnExplicitShutdown Application（若宿主尚无），否则安装 Dispatcher 异常过滤，插件 Dispose 时显式关闭自有 Application 而不关闭宿主 — Theme-change FATAL on snip STA (#83, @Jotaro2025)

### 测试与工程 / Tests & Engineering

- 修复 10 个从未绿过的存量测试（对齐方向 / 设置数 / 资源断言） — Fix 10 never-green legacy tests (@Jotaro2025)
- BenchmarkDotNet 基准项目覆盖图像处理热路径 — BenchmarkDotNet project for image hot paths (@Jotaro2025)
- 删除未使用资源 — Remove unused resources (#66, @Jotaro2025)

### 文档 / Docs

- e2e 清单：Edge 滚动 + 中途停止验收 — e2e checklist: Edge scroll & mid-stop (#91, @Jotaro2025)
- e2e 清单：DPAPI 与 OCR SHA 验收 — e2e checklist: DPAPI & OCR SHA (#68, @Jotaro2025)
- README 说明 OCR azure.cn 为哈希校验后的回退源 — README: azure.cn as hash-verified fallback (#69, @Jotaro2025)

## [1.4.0] - 2026-10-23


### 新增 / Added

- 安装程序：Inno Setup，x64 / ARM64 × slim / full 四个包；按用户安装无 UAC，检测 PowerToys ≥ 0.100，征得同意后关闭并重启 PowerToys，升级清理旧文件、保留数据，卸载可选删除数据 — Installer (x64/ARM64 × slim/full) (#58, @Jotaro2025)
- 滚动截屏：TDS 风格自动滚轮捕获与相位相关拼接 — Scroll capture with automatic wheel scrolling and stitching (#41, @Jotaro2025)
- 滚动截屏到底自动停止，停止后 Esc / 提示 UX — Auto-stop at the end of the page (#43, @Jotaro2025)
- 滚动间隔 / 最大帧数设置；可手动卸载 HyMT 模型 — Scroll interval / max-frame settings; unload HyMT model (#46, @Jotaro2025)
- 滚动拼接最大高度上限，达到即自动停止并提示 — Max stitched height with auto-stop (#50, @Jotaro2025)
- 向上滚动截屏入口；鼠标离开选区自动暂停 — Scroll-up capture; pause while the cursor leaves the selection (#56, @Jotaro2025)
- HyMT 模型闲置 N 分钟自动卸载（默认 10，0 关闭） — Idle auto-unload of the HyMT model (#52, @Jotaro2025)
- 设置页界面语言切换（跟随系统 / English / 简体中文） — UI language switch in settings (#38, @Jotaro2025)
- 截屏覆盖层右键取消（等同 Esc） — Right-click cancels the overlay (#40, @Jotaro2025)
- 译图忙态取消按钮 — Cancel button while translating an image (#47, @Jotaro2025)
- Windows.Media.Ocr 备用 OCR 引擎与引擎设置（自动 / 微信 / Windows），ARM64 可用文字提取与译图 — Windows OCR fallback engine and OCR engine setting, enabling OCR on ARM64 (#63, @Jotaro2025)
- 多显示器跨屏框选：按虚拟桌面捕获，混合 DPI 统一换算 — Cross-monitor selection with mixed-DPI support (#64, @Jotaro2025)

### 变更 / Changed

- 图片翻译 UX：隐藏 OCR 列表、处理动画、仅展示成品图 — Image-translate UX shows only the finished image (#42, @Jotaro2025)
- HTTP API Key 改用 DPAPI（当前用户）加密存储，旧明文自动迁移 — HTTP API key stored with DPAPI, plaintext migrated automatically (#62, @Jotaro2025)

### 性能 / Performance

- 滚动 tile 改用 BGRA `byte[]`，UI 线程再物化 WriteableBitmap — Scroll tiles as BGRA buffers (#44, @Jotaro2025)
- 翻译渲染避免整图二次 RenderTargetBitmap — Fewer full-image re-renders in translate (#48, @Jotaro2025)
- 翻译复制大图 CopyPixels 离开 UI 线程 — Off-UI copy for translated images (#49, @Jotaro2025)
- 主截图复制改用 CopyBitmapAsync — Off-UI copy for the main capture (#51, @Jotaro2025)

### 修复 / Fixed

- 滚动截屏：选区 hole 失败/全客户区打孔导致白屏，且 `ResolveScrollTargetAt` 命中 overlay 返回 Zero → 滚轮全失败 → 重复 tile 立刻 auto-stop — Keep frozen preview; refuse full-client hole; find window under overlay for wheel; do not count failed-wheel dups toward stop; Log.Warn/Info on auto-stop (@Jotaro2025)

- 设置窗口跨 Dispatcher 导致的 FATAL 崩溃 — Settings window cross-dispatcher crash (#36, @Jotaro2025)
- slim 包 OCR / 翻译提示框被 Topmost 遮挡导致「无响应」 — Prompts hidden behind the topmost overlay (#39, @Jotaro2025)
- HyMT Dispose 先取消推理再限时等待，避免卸载时卡死 — HyMT dispose no longer hangs (#55, @Jotaro2025)
- 原先被吞掉的异常改为写入插件日志 — Swallowed exceptions are now logged (#54, @Jotaro2025)
- OCR 组件包（wechatocr.1.0.5.nupkg）下载校验 SHA-256，不匹配即拒绝 — SHA-256 check for the OCR package download (#61, @Jotaro2025)

### 测试 / Tests

- ScrollStitcher 合成 tile 单测 — Synthetic-tile tests for ScrollStitcher (#45, @Jotaro2025)
- 翻译贴字预乘混合与边缘裁剪像素单测 — Premultiplied blend / edge-clip pixel tests (#53, @Jotaro2025)

### CI / 发布 / Release

- CI 警告即错误（含代码风格），上传 Release zip 与测试结果 — Warnings-as-errors CI, release zip and test-result artifacts (#57, @Jotaro2025)
- 版本号升至 1.4.0 并新增 CHANGELOG — Bump to 1.4.0 and add this changelog (#60, @Jotaro2025)
- DLL 版本取自 plugin.json；修正 .gitignore；验收清单补充安装程序 — Assembly version from plugin.json, .gitignore fix, installer checklist (#59, @Jotaro2025)

### 文档 / Docs

- 双语 README，突出 PowerToys / TDS / WeChatOcr / HyMT 致谢 — Bilingual README with acknowledgments (#37, @Jotaro2025)

## [1.3.0] 及更早 / and earlier

`plugin.json` 自 #6 起为 1.3.0，#1–#35 均在此版本号下合入且未单独打标签，主要包括：区域截屏与标注编辑器、文字提取（WeChatOcr，slim 包按需下载）、图片翻译（HTTP OpenAI 兼容 / 进程内 HyMT2Sharp，GGUF 下载、断点续传与 SHA-256 校验）、钉住图片、专用设置窗口与发布打包脚本，以及捕获 / 剪贴板 / 译图渲染的一系列性能优化（@Jotaro2025）。

`plugin.json` has been 1.3.0 since #6; #1–#35 landed under that version without separate tags: region capture and annotation editor, text extraction (WeChatOcr, on-demand download for slim), image translation (HTTP OpenAI-compatible / in-process HyMT2Sharp with GGUF download, resume and SHA-256 check), pin image, the dedicated settings window and pack scripts, plus capture / clipboard / translate-render performance work (@Jotaro2025).

[1.8.0]: https://github.com/Jotaro2025/PowerToys-Run-Snip/releases/tag/v1.8.0
[1.7.0]: https://github.com/Jotaro2025/PowerToys-Run-Snip/releases/tag/v1.7.0
[1.6.0]: https://github.com/Jotaro2025/PowerToys-Run-Snip/releases/tag/v1.6.0
[1.5.0]: https://github.com/Jotaro2025/PowerToys-Run-Snip/releases/tag/v1.5.0
[1.4.0]: https://github.com/Jotaro2025/PowerToys-Run-Snip/releases/tag/v1.4.0
