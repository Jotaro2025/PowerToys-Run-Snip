# winget 清单（1.7.0 就绪；1.8.0 清单已预备，待 Release 发布后同步 SHA256）

本目录为 [winget-pkgs](https://github.com/microsoft/winget-pkgs) 就绪的清单，包标识符：`Jotaro2025.PowerToysRunSnip`。

## 当前状态（1.8.0 预备）

- `1.8.0/` 四个清单文件已创建完成（无 `-slim` 后缀，`InstallerSwitches.Custom` 已配置 `/CLOSEPOWERTOYS` 以支持 PowerToys 运行时的静默安装/升级）：

  | 架构 | 当前本地构建 SHA256（仅供参考） |
  |---|---|
  | x64 | `529C1FA4E21889ECC6B4ED56A1A17C4C4E98F3D84F2ADA3A96AFB2BE9E42F694` |
  | arm64 | `6D88D706A0990DC4E546A261C2607FED83928678588FFC6DD24769DCD429C1CD` |

- **重要提醒**：推送 `v1.8.0` tag 后，GitHub Actions CI 会在云端 runner 上重新执行 ReadyToRun 发布并生成 `SHA256SUMS.txt`；由于不同构建机的 PE/R2R 时间戳不同，提交 `microsoft/winget-pkgs` PR 前 **必须使用 GitHub Release 资产中的 `SHA256SUMS.txt` 刷新 `1.8.0/Jotaro2025.PowerToysRunSnip.installer.yaml` 的 `InstallerSha256`**。

## 已发布版本（1.7.0）

- `1.7.0/` 四个清单文件已填入 **真实 SHA256**（取自 GitHub Release 资产 digest） 与 Inno `ProductCode`，可提交上游：

  | 架构 | SHA256 |
  |---|---|
  | x64-slim | `AAEC254DB6CFB29CA05ED108A27182898062E678767C38D08157A825A420F991` |
  | arm64-slim | `93F7D9E8AAE82EF26D1F730135B2370661F19AF2ED8BC6DCF855A37D2E3C5553` |

- `ProductCode` 取自 `installer/Snip.iss` 的 `AppId`（每架构一个 GUID + `_is1` 后缀）。
- locale 描述已中性化（不再提已移除的 OCR 引擎 / slim 变体，与当前功能一致；`InstallerUrl` 仍指向 1.7.0 实际发布的 `-slim` 资产，勿改）。清单不声明 `Commands`：`snip` 是 PowerToys Run 关键词，不是安装到 PATH 的命令。
- `1.4.0/` 是历史草稿（当时 Release 无资产、SHA 为占位符），仅留档，勿提交。`1.5.0/`、`1.6.0/` 为对应历史版本的清单（真实 SHA、描述含当时的 OCR 引擎与 slim 变体），同样仅留档、勿改勿当作当前版提交。

## 发布新版本时

1. 确认 Release 含 `Snip-Setup-<ver>-x64.exe` 与 `Snip-Setup-<ver>-arm64.exe`（自 1.8 起无 slim/full 变体，安装包不再带 `-slim` 后缀；1.7.0 及更早的历史清单保留当时的 slim 文件名，勿改）。
2. 计算 SHA256（下载后本地算，或 `gh release view` + `curl`）：
3. 复制上一版目录为 `<新版本>/`，更新 `PackageVersion`、`InstallerUrl`（无 `-slim` 后缀）、`InstallerSha256`、`ReleaseNotesUrl`；同时更新 locale 描述（OCR 已只剩内置 PaddleOCR，勿再写 Windows OCR / 微信 OCR / slim）。注意静默安装在 PowerToys 运行时不会强杀、会直接退出（1.8 起）：清单如需无人值守升级，须在 `InstallerSwitches.Custom` 加 `/CLOSEPOWERTOYS` 并在 PR 说明中注明，或接受用户先退出 PowerToys。
4. 本地验证：

```powershell
winget validate winget/Jotaro2025.PowerToysRunSnip/1.7.0
winget install --manifest winget/Jotaro2025.PowerToysRunSnip/1.7.0
```

5. Fork `microsoft/winget-pkgs`，将 `1.7.0/` 拷到 `manifests/j/Jotaro2025/PowerToysRunSnip/1.7.0/` 并开 PR（首次提交需走人工审核）。

## English

1.7.0 manifests carry real SHA256 hashes (from the GitHub Release asset digests) and Inno ProductCodes — ready for an
upstream winget-pkgs PR. 1.4.0 remains as a historical draft with placeholders;
do not submit it. For each new release: copy the previous version directory,
bump PackageVersion / InstallerUrl / InstallerSha256 / ReleaseNotesUrl, then
`winget validate` before PR.
