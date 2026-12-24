# 本地翻译 API（浏览器扩展 / MTranServer 兼容）

插件内置一个只监听 `127.0.0.1` 的 HTTP/1.1 翻译服务，把进程内的 **Firefox NMT**（Mozilla Bergamot / Marian ONNX）模型暴露给浏览器扩展与第三方客户端。PowerToys Run 常驻时，浏览器、文本翻译与图片翻译共用同一份模型与翻译缓存。

## 启用

1. 打开 Snip 设置 → **翻译**：确认翻译引擎为 **Firefox NMT**（默认）。
2. 在同一页的 **本地翻译 API** 卡片中：
   - 勾选启用（支持即时启停，也可点击「应用」生效）；
   - 端口默认 `17853`（范围 `1024–65535`）；
   - 复制 **Bearer Token**（默认遮罩、点「显示」才明文，窗口失焦自动重新遮罩；可随时重新生成；在 `settings.json` 中经 Windows DPAPI 加密存储。若设置从其他机器/用户恢复导致 DPAPI 无法解密已存 Token，服务不会启动、也不会静默生成新 Token 覆盖已存值，需在此手动重新生成）；
   - 允许来源可留空（仅回环来源获得 CORS 响应头，浏览器扩展来源需显式填写；仍需 Token），或填写逗号/分号分隔的来源（如 `chrome-extension://<id>`）。
3. 设置页实时展示运行状态指示灯、请求数 / 译段数统计、兼容端点一览，并内置一键健康测试按钮。

PowerToys Run 重启后服务会随插件自动恢复；插件卸载或禁用时端口关闭。

## 安全模型与限额

- **仅回环监听**：只绑定 `127.0.0.1`，不监听局域网；校验 `Host`（仅允许 `127.0.0.1` / `localhost` 且端口匹配），防 DNS rebinding。
- **Token 认证**（常量时间比较）：**只接受 `Authorization: Bearer <token>` 请求头**（`Bearer` 前缀与 Token 均大小写敏感，不接受裸 Token）。不要把 Token 放进 URL——查询参数 `?token=<token>` 与路径 Token（如旧式 `/deeplx/<token>/translate`）**不再被接受**，URL 会泄漏到日志、历史记录与 Referer。旧 DeepLX 路径形状仍可路由，但路径段会被忽略，仍须携带 Authorization 头；新配置请用无 Token 路径 `/deeplx/translate`。
  - 探活端点 `GET /health`、`GET /__heartbeat__`、`GET /__lbheartbeat__` 无需 Token（仅返回 `{"status":"ok"}`，不暴露引擎/端口/版本）；`GET /v1/health`、`GET /version`、`GET /languages` 与全部 POST 端点均需 Token。
- **CORS**：`Allowed origins` 非空时，带 `Origin` 的请求必须匹配（大小写不敏感），不匹配直接 403；留空时仅回环来源（`http(s)://127.0.0.1` / `localhost` / `::1`）会被回显，绝不回显 `*`，浏览器扩展来源（如 `chrome-extension://<id>`）须显式加入白名单。业务端点始终需要 Token。
- **连接与并发**：支持 HTTP/1.1 Keep-Alive（单连接最多 100 次请求，空闲超时 15 秒）；限流 **300 请求/分钟**、最多 **8 并发请求**、最多 **32 活动连接**；未鉴权面（探活、预检、失败鉴权、畸形请求）使用独立的同额限流桶，不占用已鉴权翻译额度，超限返回 429 并带 `Retry-After: 60`。并发满时会先读取有界请求体再返回带 CORS 的 429，避免套接字提前关闭引发客户端连接重置。
- **请求体上限**：请求头 ≤ 16 KiB，请求体 ≤ 1 MiB，单次 ≤ 200 条文本，单条 ≤ 4000 字符，总计 ≤ 20000 字符。
- **超时隔离**：请求读取限时 30 秒；模型冷启动、排队与推理使用独立的 5 分钟预算，超时返回 504 并取消后台任务。
- **隐私**：不记录请求原文，日志仅记录错误消息。

## 原生端点

### `GET /v1/health`（需 Token）

```bash
curl -H "Authorization: Bearer <token>" http://127.0.0.1:17853/v1/health
```

```json
{ "status": "ok", "engine": "firefoxnmt", "port": 17853 }
```

### `POST /v1/translate`（需 Token）

```bash
curl -X POST http://127.0.0.1:17853/v1/translate \
  -H "Authorization: Bearer <token>" \
  -H "Content-Type: application/json" \
  -d '{"texts":["Hello world","Open settings"],"target":"简体中文"}'
```

```json
{ "translations": ["你好，世界", "打开设置"], "count": 2 }
```

- `target` 可省略，默认使用设置中的目标语言。
- 相同原文在同批次内去重；翻译记忆按「引擎 + 模型 + 目标语言」命中，重复页面通常 1–3 ms 返回。
- 首次请求某语言对时会自动下载并转换为 ONNX（若未开启离线模式）；加载后的 ONNX 会话常驻并受「闲置卸载分钟数」设置管理。

## MTranServer 与浏览器扩展兼容端点

| 方法与路径 | 说明 |
|---|---|
| `GET /health`、`/__heartbeat__`、`/__lbheartbeat__` | 免 Token 探活，返回 `{ "status": "ok" }` |
| `GET /version` | 版本信息（需 Token），返回 `{ "version": "...", "engine": "firefoxnmt" }` |
| `GET /languages` | 支持的语言代码列表（需 Token） |
| `POST /detect` | 语言检测：`{"text":"..."}` → `{"language":"en"}`（需 Token） |
| `POST /translate` | MTranServer 单条翻译：`{"from":"auto","to":"zh-Hans","text":"...","html":false}` → `{"result":"..."}` |
| `POST /translate/batch` | MTranServer 批量翻译：`{"from":"auto","to":"zh-Hans","texts":[...],"html":false}` → `{"results":[...]}` |
| `POST /imme` | **沉浸式翻译（Immersive Translate）**：`{"source_lang":"auto","target_lang":"zh-CN","text_list":[...]}` → `{"translations":[{"detected_source_lang":"...","text":"..."}]}` |
| `POST /kiss` | **简约翻译（Kiss Translator）**：支持单条 `text` 或批量 `texts` + `from`/`to` |
| `POST /deeplx`、`/deeplx/translate`（旧形状 `/deeplx/{任意段}/translate` 仍路由，但路径段不作认证） | **DeepLX 兼容**：`{"text":"...","source_lang":"AUTO","target_lang":"ZH"}` → `{"code":200,"data":"...",...}` |
| `POST /hcfy` | **划词翻译**：`{"text":"...","source":"auto","destination":["zh-CN"]}` → `{"text":"...","from":"...","to":"...","result":[...]}` |

## 错误码

| 状态码 | 含义 |
|---|---|
| 400 | JSON/字段错误、Host 不合法 |
| 401 | Token 缺失或错误 |
| 403 | Origin 不在允许列表 |
| 404 | 路径不存在或 HTTP 方法不支持 |
| 411 | 既没有 `Content-Length` 也不是 `Transfer-Encoding: chunked` |
| 413 | 请求体、文本条数或字符数超限 |
| 429 | 触发速率限制或并发已满 |
| 502 | 翻译器返回异常结果 |
| 503 | 翻译引擎已关闭或模型不可用 / 加载失败 |
| 504 | 模型加载、排队或推理超过 5 分钟 |

## 浏览器扩展示例

见 [`samples/browser-extension`](../samples/browser-extension)：

1. Chrome / Edge → 扩展 → 打开开发者模式 → 加载已解压的扩展。
2. 扩展选项里填写 API 地址（默认 `http://127.0.0.1:17853/v1/translate`）和 Token。
3. 选中网页文字 → 右键 → **用 Snip 翻译所选内容**。

也可直接在沉浸式翻译、简约翻译、划词翻译或支持 DeepLX / MTranServer 的客户端中填入对应端点（例如 `http://127.0.0.1:17853/imme` 或 `http://127.0.0.1:17853/deeplx/translate`），并在客户端的请求头 / API Key 设置中填 `Authorization: Bearer <token>`——不要把 Token 拼进 URL；不支持自定义请求头的客户端将无法通过认证。

## 为什么不单独做服务

PowerToys Run 默认常驻，插件进程就是现成的模型宿主。把服务放在插件内可以：

- 复用已加载的 Firefox NMT ONNX 会话，避免浏览器与插件各自重复占用内存；
- 复用翻译记忆与批量去重；
- 不新增安装包、托盘程序或开机自启项。
