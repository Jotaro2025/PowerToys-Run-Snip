# PowerToys Run Snip — Design System (`DESIGN.md`)

**Product:** PowerToys Run Snip `v1.8.0` (Windows 11 WPF screenshot, annotation, OCR, and offline translation plugin).  
**Design Language:** Windows 11 **Fluent 2** — unifying the Settings Window and the Floating Screenshot Overlay Toolbar under one calm, cohesive visual system, retiring the legacy neon-green `#48D26E` overlay accent.  
**Stitch Reference:** https://stitch.google.com/projects/8291466574401722016

## 1. Color Tokens

### Light Theme (Settings Window & Light Overlay)
| Token | Hex | Usage |
|---|---|---|
| `CanvasBg` | `#F3F3F3` | Main window background |
| `NavPaneBg` | `#F3F3F3` | Left navigation rail (blended Mica-style title bar) |
| `NavItemHover` | `#E8E8EC` | Navigation item hover fill |
| `NavItemActive` | `#EAEAEF` | Active navigation item fill with 3px left Accent pill |
| `CardBg` | `#FFFFFF` | Fluent SettingCard surface |
| `CardBorder` | `#E5E5EA` | 1px subtle card border |
| `SubCardBg` | `#F9F9FB` | Nested preview / secondary surface |
| `TextPrimary` | `#1B1B1F` | Headings and primary labels |
| `TextSecondary` | `#5F5F69` | Descriptions and secondary metadata |
| `TextTertiary` | `#7E7E88` | Placeholders and hints |
| `Accent` | `#0067C0` | Primary buttons, active nav bar, confirm CTA |
| `AccentHover` | `#1975C5` | Primary hover |
| `AccentPressed` | `#0056A3` | Primary pressed |
| `AccentText` | `#FFFFFF` | Text/icons on Accent fill |
| `ControlBg` | `#FFFFFF` | Inputs, dropdowns, secondary buttons |
| `ControlHoverBg` | `#F7F7FA` | Control hover |
| `ControlBorder` | `#D1D1D8` | 1px control outline |
| `FooterBg` | `#EDEDEF` | Settings bottom action bar |
| `SuccessText` | `#0F7B0F` | Success status |
| `ErrorText` | `#C42B1C` | Error / destructive |
| `WarningText` | `#9D5D00` | Warning |

### Dark Theme & Floating Overlay Surfaces
| Token | Value | Usage |
|---|---|---|
| `CanvasBg` | `#202020` | Dark window background |
| `CardBg` | `#2B2B2F` | Dark card surface |
| `CardBorder` | `#3A3A40` | Dark hairline border |
| `FloatingAcrylicDark` | `rgba(30, 30, 34, 0.95)` / `rgba(32, 32, 36, 0.88)` | Floating toolbar dark acrylic surface |
| `FloatingAcrylicLight` | `rgba(252, 252, 254, 0.92)` | Floating toolbar light acrylic surface |
| `FloatingBorderDark` | `rgba(255, 255, 255, 0.15)` | 1px hairline border on dark floating pills |
| `TextPrimary` | `#F5F5F7` | Dark primary text/icons |
| `TextSecondary` | `#A8A8B3` | Dark secondary text/icons |
| `Accent` | `#4CC2FF` | Active tool indicator, selection border, confirm button |
| `AccentHover` | `#60CDFF` | Dark accent hover |
| `AccentPressed` | `#3BB4F2` | Dark accent pressed |
| `AccentText` | `#001B2E` | Icon/text on dark Accent fill |
| `SuccessText` | `#6CCB5F` | Dark success |
| `ErrorText` | `#FF99A4` | Dark error |

### Annotation Palette (User Strokes)
- Red `#EE204D`, Blue `#007AFF`, Green `#34C759`, Orange `#FF9500`, Yellow `#FFD60A`, White `#FFFFFF`, Black `#000000`, plus custom HSV color wheel.

## 2. Typography
- **Font Family:** `"Segoe UI Variable Text", "Segoe UI Variable", "Microsoft YaHei UI", system-ui, sans-serif`
- **Numerals:** `font-variant-numeric: tabular-nums` for pixel dimension pills (`652 × 309`), font size (`A 20`), and timestamps.
- **Scale:**
  - Page title: `24px / 600`
  - Section heading: `13px / 600`
  - Setting title / body: `14px / 500`
  - Description / chip: `12px / 400`
  - Toolbar readout / dimension badge: `11px–12px / 600`

## 3. Spacing, Radii & Elevation
- **Grid:** `4px` base unit (`8px`, `12px`, `16px`, `24px` rhythm).
- **Corner Radius:** Window/card `8px`, floating primary bar `12px`, contextual secondary bar `10px`, tool buttons & chips `6px`, color dots full circle, dimension badge `6px`, resize handles `2.5px`.
- **Elevation:**
  - Settings cards: flat 1px border (`#E5E5EA` light / `#3A3A40` dark).
  - Floating bars & popovers: subtle `1px` light hairline rim + ambient shadow.
- **Iconography:** Fluent System Icons / Segoe Fluent style, consistent `1.5px` stroke weight, `16px` glyphs centered in `28px×28px` hit targets.

## 4. Finalized Option 2 — Compact Floating Quick Toolbar (`~620px`)
Three flat groups separated by `1px × 18px` vertical hairlines (`Confirm ✓` is **always anchored at the far right**):

1. **Left Group — 6 Primary Annotation Slots (covering all 10 tools with zero loss):**
   - `选择` (`Select`)
   - `形状 ▾` (`Rect`, `Ellipse`, `Line`)
   - `箭头` (`Arrow`)
   - `画笔 ▾` (`Pen`, `Highlight`)
   - `文字` (`Text`)
   - `标记 ▾` (`Step`, `Mosaic`)
2. **Middle Group — Smart & Capture:**
   - `自由` aspect-ratio chip (click cycles; right-click custom)
   - `OCR`, `翻译`, `贴图`
   - `更多捕获 ▾` popover: `扫码`, `滚动截屏`, `向上滚动`, `GIF 录制`, `帮助`
   - Active-session stop/record controls surface inline during scroll capture or GIF recording.
3. **Right Group — History & Terminal Actions:**
   - `撤销`, `重做`, `保存`, `取消 ×`, **`✓` Confirm (`#4CC2FF` fill, `#001B2E` icon)**

### Contextual Secondary Attribute Bar (Row 2)
- `Select`: **Collapsed** (calm single-row idle state).
- `Rect` / `Ellipse` / `Line` / `Arrow` / `Pen` / `Highlight` / `Step`: colors + 4 stroke widths.
- `Text`: colors + text background `T` toggle + `A- / 20 / A+` font size.
- `Mosaic`: 3-mode selector (`像素化` / `高斯模糊` / `纯色涂抹`) + 4 strength/width steps.

### Selection Dimension Pill
- Single source of truth (`SnipWindow._selectionSizeLabel`), Dark Acrylic capsule positioned **12px above** the selection top-left corner so it cleanly clears the 10px resize handles with zero ghosting/overlap.

## 5. Finalized Settings Window IA (6 Balanced Tabs)
Seamless frameless Mica-style title bar blended into left navigation rail (`截图 v1.8.0`):
1. `常规` — 界面语言、默认行为、更新检查、诊断日志
2. `保存与导出` — 保存目录、文件名模板（可点击占位符 chip + 实时预览胶囊）、默认格式、JPEG 质量、GIF 录制、滚动截屏
3. `标注与美化` — 导出美化（含实时缩略预览）、文字圆角背景、截图历史（DPAPI 加密）
4. `快捷键` — 6 项全局热键键帽录入卡 + 内联保留键/冲突校验
5. `OCR 与翻译` — PaddleOCR 后端与预热、Firefox NMT 引擎/语言包/翻译记忆缓存、本地 HTTP API（端口 + 遮罩 Token）
6. `关于` — 版本信息、更新检查、开源致谢与仓库链接
