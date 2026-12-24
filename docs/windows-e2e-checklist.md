# Windows 手工验收清单（S1 lite）

在真实 Windows + 已安装 PowerToys 上，按本清单点验 Snip 插件。不替代自动化单测。

## 准备

- [ ] 已用 `scripts/pack-release.ps1`（或 `pack-release.sh`）打出 zip，并解压到  
      `%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\`
- [ ] 所用包为单包 `Snip-<ver>.zip`（无 slim / full 变体）
- [ ] 已重启 PowerToys；PowerToys Run 中输入 `snip` 能看到区域截屏一条命令
- [ ] 插件设置里按需配置保存目录、翻译引擎

## S1 — 区域截屏基础

- [ ] 区域截屏：拖拽框选、八手柄调整、尺寸提示正常
- [ ] 标注：矩形 / 椭圆 / 箭头 / 画笔 / 文字 / 马赛克
- [ ] 复制（Ctrl+C）与保存（Ctrl+S）可用
- [ ] Esc 取消、Enter 完成

## OCR（文字提取）

- [ ] 首次「文字提取」直接识别（内置 PaddleOCR，模型内嵌）：不弹任何下载确认，断网可用
- [ ] 工具栏「文字提取」能识别选区内文字
- [ ] 结果窗口可编辑/复制；无文字时有提示
- [ ] 设置中无 OCR 引擎 / Windows OCR 语言选项；旧设置残留的引擎值不影响识别
- [ ] ARM64 PowerToys：PaddleOCR 文字提取与图片翻译可用
- [ ] 超长滚动截图（高于 10000 px）OCR 识别：无重复行、无明显漏行

## 图片翻译 — Firefox NMT（离线）

- [ ] 设置引擎为 Firefox NMT；首次使用按提示下载语言包（或已下载）
- [ ] 能完成一次翻译（首次加载模型可能较慢）
- [ ] 连续第二次翻译：行为符合预期（有进程缓存时不应再次长时间加载；无缓存时会再加载）
- [ ] 断网后已下载语言包仍可翻译

## 滚动截屏 — Edge / Chromium + 中途停止

在真实 Windows 上用 **Microsoft Edge**（或 Chrome）打开可滚动长页后验收。不替代自动化单测。

### 准备

- [ ] Edge 打开本地或网页长文档（高度远超一屏）；关闭干扰全局热键的软件（避免抢 Esc）
- [ ] 插件已按上文部署并重启 PowerToys；DLL 时间戳新于待测分支
- [ ] 设置里可按需打开 Verbose 滚动日志（默认关）

### 基本滚动（回归 #86–#90）

- [ ] Run `snip`（或已配置的区域全局快捷键；默认全部禁用，无预置组合）→ 框选 Edge 内容区 → 工具栏「滚动截屏」
- [ ] **期望：** 开始后自动向下滚，预览/拼接后 **tiles > 1**（不是只截一帧）
- [ ] 页底 / 连续重复帧会自动停；高度上限到达时有明确提示
- [ ] 大选区在 256 MiB 原始分片预算到达时停止并提示内存上限；仍能保存已截部分
- [ ] 「向上滚动截屏」方向正确（若测）

### 中途停止（#90）

- [ ] 开始滚动后出现浮动「停止」条，帧数会更新
- [ ] 滚几屏后点「停止」→ 立即停，预览为**已截部分**（非整页）
- [ ] 滚几屏后按 **Esc** → 同上（保留已截帧）
- [ ] 滚几屏后按 **空格** → 同上
- [ ] 连续快速停止 / 丢弃 / 开始另一轮：旧分片被释放，新会话不受旧回调影响；采集过程中关闭窗口无缓冲区异常
- [ ] 会话闪烁应明显少于「每轮 SW_HIDE」（会话内一次隐藏；开始仍可能闪一次）

### 遮罩 / 焦点

- [ ] 滚动期间选区内容可见（非整屏白闪）；停止后遮罩与工具栏恢复可用
- [ ] 若目标窗口是**更高完整性**进程（如管理员 Edge），应有提示或滚动失败可预期（见 UIPI 相关改动）

### 已知兜底

- [ ] Esc 被其它软件占用时：用浮动「停止」或空格仍可停
- [ ] SendInput 失败时仍可能走 `WM_MOUSEWHEEL` / UIA 回退（视已合并 PR）；Edge 仍应优先验证 SendInput 路径

## GIF 录制

- [ ] 框选动态页面后开始录制：遮罩隐藏、浮动条显示「正在录制 GIF」；成品有真实动态内容且不包含停止条
- [ ] 浮动「停止」/ Esc / 空格均可停止并保存，保存期间重复点击不启动另一轮；热键被占用时仍能用浮动条停止
- [ ] 4K 选区录制数秒：成品最长边为 960 px、比例正确，未在两帧后立即结束；达到帧数或内存上限后自动保存一次
- [ ] 纯色、双色与彩色内容均能用系统图片查看器打开；慢捕获时播放间隔与录制节奏相符
- [ ] 录制或编码期间关闭截图窗口：在途工作取消，没有留下 `.tmp` 文件或持续采集

## 设置与缓存保存

- [ ] 快速切换画笔颜色与线宽后关闭插件：重启后保留最终值；同时保存其他设置不会覆盖无关字段
- [ ] 设置文件只读或被占用时点「保存」：提示保存失败，窗口保留草稿以便重试
- [ ] 清空翻译缓存后等待后台写入：旧缓存不会重新出现；不同语言包/模型不共享译文

## 多显示器 / DPI

- [ ] 单显示器：行为与之前一致（遮罩只覆盖该屏，打开速度无明显变化）
- [ ] 多显示器：遮罩覆盖所有显示器；可从一块屏拖到另一块屏框选，复制 / 保存的图片内容与跨屏位置一致、无错位
- [ ] 混合缩放（如主屏 150% + 副屏 100%，主副屏左右 / 上下排列、副屏在主屏左侧（负坐标）各试一次）：遮罩图像与真实桌面逐像素对齐，鼠标位置与选区框一致
- [ ] **缩放非 100% 的单屏（如 125% / 150%）**：遮罩背景与桌面逐像素对齐、选区框与鼠标一致——重点回归 DPI-unaware 宿主下坐标被虚拟化缩放的错位（曾出现 ×缩放比偏移）
- [ ] 多显示器下工具栏出现在选区所在的显示器内，不会落到显示器之外的空白区域；滚动截屏提示显示在选区所在屏
- [ ] 多显示器下滚动截屏（选区在副屏）与钉住图片正常
- [ ] 100% / 125% / 150%（或你常用的缩放）下框选与标注坐标无明显偏移
- [ ] 高 DPI 下保存/复制的图片尺寸为物理像素（不糊、不裁切错位）

## 遮罩渲染回归（放大镜 / 暗化 / 冻结预览）

针对曾经叠加过的渲染缺陷（冻结位图级联崩溃、D3D 预览灰屏、通道序错位、遮罩重复叠加），按下列项点验。**验收前把桌面换成亮色内容**（近黑壁纸下遮罩暗化前后看起来一样，无法发现问题）。

- [ ] 打开截屏遮罩后：暗化层均匀生效（对比亮色桌面可见明显变暗）；无重复叠加导致的「更暗一层」或残影
- [ ] 反复打开区域截屏（Run `snip` 或已配置的全局快捷键）→Esc 关闭多次（≥5 次）：遮罩不会叠加多层、退出后桌面无残留遮罩/残影
- [ ] 框选后冻结预览内容正确（非灰屏 / 非空白 / 非错位画面），拖拽手柄时预览随之更新
- [ ] 放大镜像素取色：对已知颜色（如纯红 #FF0000）取色，HEX 读数正确——通道序错位时红/蓝会互换
- [ ] 放大镜十字线颜色正常（强调色为绿色系 RGB(72,210,110)，不出现通道互换的色偏）
- [ ] 大尺寸选区（宽或高 > 2000 物理像素）下预览/放大镜不灰屏、不崩溃
- [ ] 连续快速拖拽选区边框：无崩溃、无预览撕裂或长时间白屏


## 部署回归

- [ ] `plugin.json` 中 Author / Website / Version 为本仓库信息（非 Microsoft / aka.ms）
- [ ] 中文界面下按钮与提示为简体中文（`zh-CN` 卫星程序集已部署）


## 本地翻译 API Token（DPAPI）

- [ ] 在设置窗口启用本地 API 并复制 Token；关闭重开后 Token 仍可用（明文不落盘）
- [ ] 打开 settings.json（PowerToys Run 插件设置目录下）：Token 的 TextValue 以 `dpapi:v1:` 开头（密文），不是明文
- [ ] 仅 `Authorization` 头携带 Token 时请求成功；把 Token 放在 URL 查询参数或路径中应被拒绝（401）
- [ ] **跨机 / 跨用户失败**：把本机 settings.json 拷到另一台 Windows 或另一用户后启动：日志有解密失败警告；Token 需重新生成；其它设置仍可读

## 本轮补修验收（翻译记忆 / 命名 / WebP / 打包）

- [ ] **翻译记忆盐化**：完成一次图片翻译后查看 `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\`：`translation-memory.json` 中键为 `hmac256:`、值为 `dpapi:tm:v1:`，无原文/译文明文；同目录有 `translation-memory.json.salt`（`dpapi:tm-salt:v1:` 开头）；重启 PowerToys 后同一界面再次翻译仍命中缓存
- [ ] **旧缓存迁移**：用旧版生成的 `translation-memory.json`（明文或 `sha256:` 键）启动：译文仍可命中，稍后文件被改写为 `hmac256:` + DPAPI 密文；删除 `.salt` 文件后重启：盐化条目被丢弃（日志有提示）但插件不崩溃，重新翻译后重建缓存
- [ ] **清空翻译记忆**：设置页一键清空后 `translation-memory.json` 与 `.salt` 均消失，后台刷盘不会把旧缓存写回
- [ ] **命名模板序号**：模板设为 `shot_{seq}` 且保存目录已有 `shot_1.png`、`shot_2.png`：设置页预览显示 `shot_1.png`（预览固定 seq=1），自动保存实际落盘为 `shot_3.png`；模板写 `{sequence}` 或 `{seq:0000000}` 时按字面量保存、重名走 `_1` 后缀，不会误判为序号模板
- [ ] **并发保存不覆盖**：快速连续自动保存多张（或两个 PowerToys 实例/进程同时保存同一模板）：每张落盘文件名互不相同，无「文件已存在」类失败
- [ ] **WebP 内置编码**：原生 Windows（无任何 WebP 扩展）保存 WebP 成功，浏览器/看图软件可打开且透明区域保留；另存 TIFF/GIF 成功；打开 HEIC（iPhone 照片，方向摆正）、GIF、TIFF、ICO、CUR、QOI、Netpbm、JPEG 2000、JBIG2 文件可编辑；AVIF 文件明确提示不支持
- [ ] **快捷键冲突说明**：Run 结果列表中 `Ctrl+Shift+S` 打开设置；把某全局动作设为 `Ctrl+Shift+S` 时设置页实时报错并阻止保存（保留组合说明双语）；手改 settings.json 后注册被拦并通知，Run 内加速键仍可打开设置；示例组合为 Ctrl+Alt+A
- [ ] **打包自检**：`pack-release.ps1` / `pack-release.sh` / `build-installer.ps1` 输出含 `Sdcb.SimdPaddleOCR.dll`、ChineseV6Tiny 模型程序集与 `Sdcb.SimdCodecs*.dll` 的自检行；zip 内含 `deps.json` 与 `runtimes/win-x64/native/onnxruntime.dll` + `runtimes/win-arm64/native/onnxruntime.dll` 两份原生库；故意删掉 staging 中任一 Sdcb 程序集再打包应失败
- [ ] **发布校验**（前置：workflows 更新已应用；未应用时当前 workflow 不生成这两项，此项应记为未满足而非通过）：Release 资产含 `SHA256SUMS`，在下载目录执行 `sha256sum --check SHA256SUMS` 全部 OK；`gh attestation verify Snip-<ver>.zip --repo Jotaro2025/PowerToys-Run-Snip` 通过

## 安装程序（Inno Setup）

使用 `build/build-installer.ps1` 或 Release 中的 `Snip-Setup-<ver>-<arch>.exe`。

- [ ] **未装 PowerToys**：运行安装程序 → 中英双语提示（含 Releases 链接与 `winget install Microsoft.PowerToys`）后退出，不写任何文件
- [ ] **PowerToys < 0.100**：提示版本过旧并退出；**≥ 0.100**（用户版 `%LOCALAPPDATA%\PowerToys` 与机器版 `%ProgramFiles%\PowerToys` 各测一次）：正常进入安装
- [ ] 全程无 UAC 弹窗；安装目录为 `%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\`
- [ ] **PowerToys 正在运行**：弹出关闭确认；选「确定」→ `PowerToys.exe` / `PowerToys.PowerLauncher` 被关闭 → 安装完成后从原路径自动重启，托盘图标与 Run 热键恢复
- [ ] 关闭确认选「取消」：安装中止，PowerToys 保持运行
- [ ] **PowerToys 未运行**：安装完成后不会自动启动 PowerToys
- [ ] 安装后 PowerToys Run 输入 `snip` 可见命令；首次 OCR 不触发下载（内置 PaddleOCR）
- [ ] **升级**：在插件目录放一个多余文件（如 `Stale.dll`）后安装新版本 → 该文件被清除；从旧版（含 `wco_data\`）升级 → `wco_data\` 被移除
- [ ] 升级 / 重装后 `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\`（翻译记忆、Firefox NMT 模型）与 PowerToys Run 设置保留
- [ ] **卸载**（设置 → 应用 → *Snip for PowerToys Run*）：PowerToys 运行时同样询问关闭并在结束后重启；插件目录被删除
- [ ] 卸载时询问是否删除数据：默认「否」→ 数据目录保留；选「是」→ 数据目录被删除
- [ ] 静默卸载 `unins000.exe /VERYSILENT` 保留数据；加 `/DELETEDATA` 删除数据
- [ ] **静默不强杀**：PowerToys 运行时 `Snip-Setup-<ver>-<arch>.exe /VERYSILENT` 直接退出、PowerToys 保持运行且插件未被改动；加 `/CLOSEPOWERTOYS` 则关闭并在完成后重启 PowerToys
- [ ] **升级回滚**：升级中途取消/断电模拟（或令复制失败）→ 旧版插件目录恢复、无 `.snip-backup` 残留；成功升级后同样无 `.snip-backup` 残留
- [ ] **自定义宽高比**：右键比例芯片输入 `21:9` → 芯片显示 21:9，拖拽/手柄缩放/方向键改大小保持比例；输入非法值（`0:9`、`100:1`）不能确认；`R` 循环含自定义一档
- [ ] **历史搜索**：历史窗搜索框输入日期片段/尺寸/`今天`/`剪贴板` 只显示匹配项，无匹配显示提示，清空恢复全部
- [ ] **架构**：x64 机器运行 arm64 安装包被拒绝；ARM64 机器运行 x64 安装包被拒绝
- [ ] 中文系统下安装向导为简体中文，英文系统为英文
- [ ] 资源管理器中插件 DLL「详细信息 → 文件版本」与 `plugin.json` 的 Version 一致
