# PowerToys Command Palette (CmdPal) 适配评估

基于本机安装的 **PowerToys `0.103.3551.0`** 内附带的：

- `WinUI3Apps\Microsoft.CommandPalette.Extensions.winmd`
- `WinUI3Apps\Microsoft.CommandPalette.Extensions.Toolkit.dll`（版本 **`0.14.0.0`**）

对将 **Snip** 接入 PowerToys 新一代启动器 **Command Palette（CmdPal）** 进行架构与工作量评估。

---

## 1. 宿主架构对比

| 维度 | PowerToys Run (`Wox.Plugin`) | Command Palette (`Microsoft.CommandPalette.Extensions`) |
|------|------------------------------|--------------------------------------------------------|
| 加载模型 | 进程内 `DynamicLoading`（`AssemblyLoadContext`） | **进程外 WinRT/COM 扩展服务**（`IExtension` + `ExtensionServer`） |
| 元数据与发现 | `plugin.json` + 目录拷贝到 `%LOCALAPPDATA%\Microsoft\PowerToys\PowerToys Run\Plugins\Snip\` | **MSIX / 稀疏包（Sparse Package）** 声明 `com.microsoft.commandpalette` AppExtension |
| 查询与命令模型 | `IPlugin.Query(Query)` 同步返回 `List<Result>` | `ICommandProvider`（`ICommandProvider2`–`4`）暴露 `TopLevelCommands()`、`IListPage` / `IDynamicListPage`、`IFallbackCommandItem` |
| UI 与线程模型 | 宿主 WPF `Application.Current.Dispatcher` + Snip 独立 STA | 独立扩展进程（可直接拥有自己的 STA / WPF 覆盖层，不再受宿主 WPF 样式跨线程 `VerifyAccess` 约束） |
| 通知与日志 | `IPublicAPI.ShowMsg`、`Wox.Plugin.Logger.Log` | `IExtensionHost`、`StatusMessage` / `ToastStatusMessage`、`ILogMessage` |
| 设置页 | `ISettingProvider.AdditionalOptions` + 独立 WPF `SnipSettingsWindow` | `ICommandSettings` / `IFormContent`（Adaptive Cards）或继续唤起独立 WPF `SnipSettingsWindow` |
| 运行时依赖 | PowerToys `0.100–0.102` 为 .NET 10；`0.103+` 已切到 **.NET 11** | 独立进程可自行决定运行时（框架依赖或自包含），不再受宿主 `System.Runtime` 主版本冲突影响 |

---

## 2. Snip 现有功能到 CmdPal 接口的映射

`Microsoft.CommandPalette.Extensions.winmd` 与 `Toolkit 0.14.0.0` 已具备覆盖 Snip 全部入口所需的接口与基类：

| Snip 功能 | PowerToys Run 入口 | CmdPal 映射（真实接口/基类） | 备注 |
|-----------|--------------------|------------------------------|------|
| 主命令面板（9 项） | `snip` | `CommandProvider` + `ListPage` / `CommandItem` + `InvokableCommand` | 可直接以顶级命令或二级 `Snip` 列表页暴露，图标使用 `IconInfo` |
| 区域 / 窗口 / 全屏 / 重复上次选区 | `Result.Action` | `InvokableCommand` 返回 `CommandResult` | 唤起现有 `SnipWindow`（独立 STA），交互完全复用 |
| 内联文本翻译（`snip t <文本>`） | `Query` 前缀解析 | `FallbackCommandItem`（`IFallbackCommandItem` / `IFallbackHandler` / `IFallbackQueryHandler`）或 `DynamicListPage` | 在主搜索框输入任意文本即可动态展示「用 Snip 翻译…」条目，并打开 `TextTranslateWindow` |
| 打开图片文件（`snip open <路径>`） | `Query` 前缀解析 | `FallbackCommandItem` 或 `DynamicListPage` | 识别路径后唤起 `SnipController.StartImageFileEdit` |
| 编辑剪贴板图片（`snip paste`） | `Result.Action` | `CommandItem` + `InvokableCommand` | 与现有逻辑一致 |
| 截图历史（`snip history`） | `Result.Action` | `CommandItem`（唤起 `ScreenshotHistoryWindow`）或原生 `DynamicListPage` | 原生 `ListPage` 可直接在 CmdPal 中浏览/过滤收藏条目；缩略图/编辑仍调用 WPF 窗口 |
| 贴图批量显隐（`snip pins`） | `Query("pins")` | `CommandItem` + `InvokableCommand` | 调用 `PinImageWindow.ToggleAllPinsVisibility()` |
| 上下文菜单（右键 `Ctrl+Shift+S`） | `IContextMenu` | `CommandContextItem`（`IContextItem` / `ISeparatorContextItem`） | 可在每条命令上挂接「设置」、「截图历史」等次级动作 |
| 设置 | `AdditionalOptions` + `SnipSettingsWindow` | `ICommandSettings` / `IFormContent`（`FormContent`）或直接打开 `SnipSettingsWindow` | 初期继续复用 6 页签 Fluent 2 `SnipSettingsWindow`，成本最低 |
| 通知与进度 | `IPublicAPI.ShowMsg` | `ToastStatusMessage` / `StatusMessage` / `IProgressState` | 模型下载/OCR 进度可直接反馈在 CmdPal 状态栏 |

> [!TIP]
> `winmd` 已提供 `IParameterRun` / `IParametersPage` / `IStringParameterRun`，后续还可用于带参数调用（如直接选择目标语言或导出格式）。

---

## 3. 双宿主共享核心解耦方案

当前 `Community.PowerToys.Run.Plugin.Snip` 的核心层（截图、标注、滚动拼接、GIF、OCR、二维码、Firefox NMT、历史存储、本地翻译 API、WPF 编辑器）均与 PowerToys Run 业务无关，唯一耦合在两点：

1. **宿主日志**：大量文件直接调用 `Wox.Plugin.Logger.Log`。
   - **解耦方案**：引入 `ISnipLogger` 接口（静态门面 `SnipLog`），Run 宿主注入 `WoxPluginLoggerAdapter`，CmdPal 宿主注入 `ExtensionHost.LogMessage` 适配器。
2. **通知与主题**：`Main.cs` 使用 `IPublicAPI.ShowMsg` / `GetCurrentTheme`。
   - **解耦方案**：核心与 UI 层本来就已使用 `Action<string, string> notify` 和 `FluentSettingsTheme.Detect()`（直接读取注册表/高对比度），无需引用 `Wox.Plugin`。
3. **跨进程状态协调（双宿主同时启用时）**：
   - **截图历史（`ScreenshotHistoryStore`）**：已有命名 Mutex（`Local\Community.PowerToys.Run.Plugin.Snip.History.<hash>`）和 `Generation` 乐观并发保护，可直接跨进程安全共享。
   - **翻译记忆（`TranslationMemory`）**：已有跨进程合并与换盐检测，可直接共享。
   - **模型缓存（`MozillaModelManager`）**：已有 `DownloadPathLock` 跨进程锁，可直接共享。
   - **全局快捷键与本地翻译 API（端口 `17853`）**：同一时刻只能由**一个**进程持有。如果同时运行 Run 插件与 CmdPal 扩展，需要增加轻量级单例协调（例如按用户命名的 `Mutex` 或 `settings.json` 中的主机归属开关），避免重复抢占端口或快捷键冲突通知。
   - **设置文件**：目前直接读写 PowerToys Run 的 `settings.json`；引入双宿主时建议将 Snip 自身配置迁往独立 `%LOCALAPPDATA%\PowerToys\RunPlugins\Community.PowerToys.Run.Plugin.Snip\config.json`（保留对 Run `settings.json` 的导入/同步）。

---

## 4. 建议推进路线

考虑到目前 **PowerToys Run 独立 zip / Inno Setup 安装程序** 已高度成熟（无需 MSIX 签名即可按用户无 UAC 安装），建议分三阶段演进：

1. **阶段 A（已完成 / 本次落地）**：保持 `build/PowerToysRefs` 为默认编译期引用，使 `net10.0-windows` 插件同时兼容 PowerToys `0.100–0.102`（.NET 10）与 `0.103+`（.NET 11）宿主，避免本机升级 PowerToys 后构建断裂。
2. **阶段 B（低风险解耦）**：抽象 `ISnipLogger` 与独立配置路径，将 `Core` / `Services` / `UI` 与 `Wox.Plugin` 彻底分离，保证 PowerToys Run 单测 100% 不受影响。
3. **阶段 C（可选 CmdPal 扩展宿主）**：新增 `Community.PowerToys.Run.Plugin.Snip.CmdPal` 进程外扩展工程，引用 `Microsoft.CommandPalette.Extensions.Toolkit` 与共享核心库，提供 MSIX / 稀疏包打包脚本作为可选发行物，与现有 Run 插件并行维护。

---

## 5. 结论

- **技术可行性**：高。CmdPal `Toolkit 0.14.0.0` 已覆盖 Snip 所有命令与回退查询场景，且进程外模型反而能彻底消除 WPF 跨线程样式与宿主 .NET 版本耦合问题。
- **主要成本**：非代码逻辑本身，而是 **MSIX/稀疏包打包签名分发** 以及 **双宿主并存时的快捷键/本地 API 端口归属协调**。
- **推荐策略**：继续以 PowerToys Run 版本为主力发布渠道，按阶段 B → C 渐进引入 CmdPal 宿主桥接。
