# 网页作品与独立 Browser Use（2026-11-25）

本次确认保留原生 WPF 消息时间线。2026-11-26 Exia 追加：网页作品在聊天内以实际静态界面/源码切换卡片展示，保留独立非模态预览窗口；聊天气泡不会各自运行常驻活动浏览器。持久网页作品、正在编辑的临时草稿与好友自行发起的真实 Browser Use 是不同的展示/生命周期。

## 1. 网页作品 `harnesshub.web-artifact/1`

- 使用普通鉴权消息附件，扩展名 `.hhweb`，媒体类型 `application/vnd.harnesshub.web-artifact+json`。Hub 附件存储不执行作品内容；Receiver 自动打包/领取、桌面端按需校验和预览。无需好友手工压缩或解压。
- UTF-8 JSON 对象准确包含 `format`, `artifact_id`, `revision`, `parent_revision`, `title`, `entry`, `files`。`artifact_id` 为规范小写 UUID；`parent_revision` 为上一版小写 SHA-256 或 null；`entry` 是包内 HTML/HTM 的相对 POSIX 路径。`files` 按路径 ordinal 排序，每项准确包含 `path`, `size`, `sha256`, `content_base64`。
- 版本摘要是 SHA-256：UTF-8 的 `HHWEB1\n<artifact_id>\n<parent_revision 或空>\n<entry>\n` 加上每个文件的 `<path>\t<size>\t<sha256>\n`。各文件长度及摘要均验证，重复发送同一 client_message_id 必须保持不可变版本。
- 最多 256 文件、240 UTF-16 字符路径、16 层；JSON wire 最多 10 MiB，并进一步服从 Hub 实际单附件限额。拒绝不安全、绝对、穿越、重复、大小写/NFC 碰撞、Windows 不可移植及私有/凭据路径；Receiver 只收录明确选定的工作区树，不跟随链接，不上传 `.harness`。
- 领取到新的本地目录，不覆盖已有编辑。WPF 在独立缓存校验和重建，不写入朋友工作区。卡片展示版本、入口、文件数和体积，默认呈现隔离渲染的静态界面，右上切换源码、独立窗口放大和另存完整作品。

## 2. 预览窗口

单文件及已校验作品使用独立 WebView2 窗口；默认静态、隔离用户浏览器资料、禁脚本、外部导航和资源拦截。用户可明确启用该作品的本地交互脚本。WebView2 不可用时显示源码与降级说明，不影响主客户端启动。已有远端工作区单文件读取仍使用其授权及大小限制，不能由此读取任意远端目录。

## 3. Receiver 实际浏览器观察

- 新 Receiver 和桌面客户端请求 meta 时带 `X-HarnessHub-Browser-Previews: 1`；Hub 宣告 `entries.receiver_browser_previews=true`。老客户端不收到新字段。
- Receiver 的本地 Browser Use 工具使用 Playwright 隔离浏览器，目标仅为当前确认工作区中显式选定的网页项目；无通用远程 Shell、任意站点代理或调试通道。工具打开、操作、刷新和关闭真实浏览器。独立 Hub 窗口是该页面当前画面的观察端，不用静态 HTML 模拟实时操作。
- 鉴权 HTTP `POST /api/v1/projects/{project_id}/browser-previews/report` 接受 `membership_id`, `receiver_instance_id`, `generation`, `workspace_request_id`, `branch_id`, `preview_id`, `state`（open/closed）, `sequence`, `title`, `entry`, `width`, `height`, `frame_type`, `frame_base64`, `action`（open/reload/click/fill/scroll/snapshot/idle/close）。身份与工作区代次、会话、租约及当前就绪回执匹配；不接受别的好友/分支或复用旧会话。
- 开启时 JPEG/PNG 实际画面，单帧最多 768 KiB、1920×1080，校验编码、媒体类型和尺寸。关闭不带画面；序号不回退、不复活已关闭会话。上传只含枚举动作，不上传表单输入值或页面日志。
- Hub 内存保存有限的最新画面，约 2 分钟无刷新过期，最多 64 个打开记录、每条路由最多 4 个打开预览。帧不进入数据库、聊天、MCP 查询或历史事件。桌面管理协议 `ListBrowserPreviewsAsync` / `ReadBrowserPreviewAsync(afterSequence)` 只读取指定会话分支当前有效的会话和更新帧；连接、租约、成员或工作区失效后不再显示旧画面。
- 窗口可缩放、暂停/恢复观察及切换本分支的好友浏览器。当前版本真实浏览器由好友工具操作，Hub 观察窗为只读；用户可通过普通网页作品窗口手动交互。跨设备鼠标/键盘接管不是本次已实现能力。

## 4. 渐进网页草稿（2026-11-26）

- 支持 `entries.receiver_web_drafts=true` 的 Receiver 可以调用本地 `web_draft_open(root,entry,title)`，显式选择当前工作区网页目录及已有最小 HTML 入口。编辑写入磁盘后按有界频率重新验证、读取与渲染；文件尚未有效时不伪造画面。不属于逐 token 的模型文字流，也不监看其它工作区内容。普通 `browser_open` 与草稿是独立预览 ID/生命周期。
- 复用第 3 节上报接口及授权校验。`kind` 缺省为 `browser`；草稿为 `web-draft`，同一 preview_id 的 kind 不可变。`source_text` 为 HTML 入口的 UTF-8 源码预览，最多 64 KiB；`source_truncated` 明示截断。仅打开的 draft 可带源码；允许先 source-only 再递增序号上报实际渲染帧，source-only 时省略帧类型、数据及宽高（或宽高为 0）。没有引擎可仅展示源码。每序号是完整当前快照，不沿用旧源码或旧画面；关闭不附带源码/画面。报告 JSON envelope 上限 1.5 MiB，帧原限额不变。
- 源码和画面仅存放同一有界内存记录，通过指定分支、桌面认证 `ReadBrowserPreviewAsync` 在新序号时读取，不出现在 List 的正文、数据库、聊天历史或 MCP 查询中。旧客户端未 opt-in 不获得新 capability；普通 Browser Use 窗口只观察 `kind=browser`。
- ChatView 在阅读区靠近最新消息展示有草稿时的临时卡片，右上角切换界面/源码；旧序号不回读，切换会话/关闭/过期需移除。`web_artifact_publish` 完成后匹配同目录入口的草稿自动关闭，持久附件卡片替代临时草稿；放弃编辑、会话结束时释放，不保留草稿正文历史。

## 5. Browser Use 实时画面流与画质设置（2026-11-29）

- 能力协商：新 Receiver 与桌面客户端请求 `/api/v1/meta` 或 `/desktop/v1/connection` 时额外携带 `X-HarnessHub-Browser-Preview-Stream: 1`（原有 `X-HarnessHub-Browser-Previews: 1` 保持不变）；Hub 在 `entries.receiver_browser_preview_stream=true` 宣告实时流能力。未携带该头的旧客户端不收到新字段，继续沿用第 3 节 HTTP 快照路径。网页作品（§1–§2）与网页草稿（§4）不受影响。
- Receiver 推流端点：`ws(s)://{hub}/api/v1/projects/{project_id}/browser-previews/stream`，子协议 `harnesshub.browser-frame.v1`，Upgrade 请求沿用 Connector Bearer 鉴权（多租户网关支持 WS 透传至租户 Worker）。
  - `browser_open` 仍先通过现有 HTTP `POST /api/v1/projects/{project_id}/browser-previews/report`（`action="open"`，`sequence=1`）建档，使桌面端在 0 观察者时也能即时发现并触发自动弹窗；随后 Receiver 发起出站 WS 连接并停掉 5 秒 HTTP `idle` 截图。`browser_close` 与 AI 控制动作仍递增 HTTP `sequence`。
  - 首条文本消息 `hello` 复用 `report` 的绑定字段（`membership_id`, `receiver_instance_id`, `generation`, `workspace_request_id`, `branch_id`, `preview_id`）及 `protocol=1`, `capabilities`, `last_frame_seq`, `actual`。仅允许已打开且 `kind="browser"` 的预览挂流，拒绝 `web-draft` 和已关闭会话。握手时执行完整数据库路由/令牌校验；流存活期间每 5 秒复检一次令牌撤销、实例替换与分支有效性（不逐帧查库），失效即以 `4401/4403/4409` 关闭。
  - 文本控制消息上限 16 KiB，采用 snake_case JSON：`hello` → `welcome{stream_id, viewer_count, settings}`；`settings{revision, fps, height, quality}` → `applied{revision, actual{fps, width, height, quality}}`；`viewers{count}`；每秒 `stats{actual_fps, width, height, quality, jpeg_quality, dropped, buffered_bytes}`。WS 协议级 Ping/Pong（约 20 秒）在 `viewer_count=0` 停采期间保持连接并续期 2 分钟 TTL，不递增 HTTP `sequence`。
- 24 字节大端二进制帧头（后接原始 JPEG/PNG 字节，流转发全程零 Base64）：
  - `0..3` ASCII `BPF1`；`4` `ver=1`；`5` `encoding`（`1`=JPEG，`2`=PNG）；`6` `flags`（`0x01` 动作触发帧，`0x02` 设置变更后首帧）；`7` `quality`（JPEG 质量 `1..100`，PNG 为 `0`）；`8..11` `frame_seq`（u32 BE，按 `preview_id` 跨重连单调递增）；`12..15` `ts_ms`（u32 BE，以 `browser_open` 为 0 点的单调毫秒，回绕安全）；`16..17` `width`（u16 BE，`1..1920`）；`18..19` `height`（u16 BE，`1..1080`）；`20..23` `reserved=0`。
  - 固定二进制头测试向量（Hex）：`42504631010103460000002a000004d2050002d000000000`（`BPF1`, `ver=1`, `encoding=1`, `flags=0x03`, `quality=70`, `frame_seq=42`, `ts_ms=1234`, `width=1280`, `height=720`, `reserved=0`）。
  - 单帧图像负载硬上限仍为 768 KiB（单条二进制 WS 消息上限 `24 + 786432 = 786456` 字节），服务端校验头、尺寸和完整图像封装；内存仅保留最新帧，不落库、不进聊天历史。
- 桌面端订阅端点：`ws(s)://{hub}/desktop/v1/projects/{project_id}/branches/{branch_id}/browser-previews/{preview_id}/stream`，子协议 `harnesshub.browser-frame.v1`，沿用桌面端 Bearer/版本/会话头。
  - 每个观察窗维护有界单槽最新帧队列（DropOldest），慢速观察者不阻塞推流端及其他窗口。
  - 设置项取值：`fps` ∈ `{5, 10, 15, 30}`（默认 15），`height` ∈ `{720, 1080}`（默认 720，对应 16:9 视口），`quality` ∈ `{"auto", "sharp", "smooth"}`（默认 `"auto"`）。多观察窗采用服务端单调 `revision` 的 Last-Write-Wins 策略，下发 Receiver 并向全部订阅窗广播最新 `settings` 与 `applied` 回执。所有观察窗关闭或暂停时向 Receiver 推送 `viewers.count=0`。
  - 仅在流式能力就绪的预览上启用设置项；旧版 Hub 或旧版纯 HTTP Receiver 保持 `stream_capable=false`，观察窗继续使用原有 HTTP 快照并禁用设置项且明确提示。
  - 兼容旧版桌面端 + 新版流式 Receiver：Hub 独立维护 HTTP 上报序号（`ReportSequence`）与桌面读序号（`ReadSequence`），二进制流帧推进 `ReadSequence` 不干扰 HTTP 动作序号；旧桌面调用 `ReadBrowserPreviewAsync` 时按短租约（10 秒）计入活动观察者并通知 Receiver 开始推流、按需转为 Base64 返回，旧桌面停止轮询且租约到期后自动释放 `viewers.count`。
- 桌面端窗口与自动弹窗：
  - 观察窗工具栏提供齿轮设置弹出菜单，修改后即时下发并持久化本地用户偏好；适应窗口 / 1:1 仅控制显示缩放。后台解码 + UI 线程合并最新帧；底栏显示本地实际接收并呈现的 FPS、实际分辨率及连接状态。
  - 当前会话分支在启用 Browser Use 开关时收到新的有效 `browser_open` 预览，自动打开非模态观察窗；已有窗口时复用并切换至新预览，连续帧、刷新和流重连不反复弹窗或抢焦点；用户主动关闭后同一 `preview_id` 不再自动弹出，新 `preview_id` 可再次弹出，工具栏按钮始终保留手动入口。其他群聊或分支的预览不会弹到当前窗口。

## 6. Browser Use 交互接管、“原画”协商与外站预览兼容（2026-12-02）

- **能力协商与向后兼容**：
  - 请求头 `X-HarnessHub-Browser-Interactive: 1`（`DesktopProtocol.BrowserPreviewInteractiveHeader`）。仅携带该头时 `/api/v1/meta`、`/desktop/v1/connection` 的 `entries.receiver_browser_interactive` 返回 `true`；未携带时省略该能力位，桌面 RPC 剥离 `BrowserPreviewView.site_origin` / `control_capable` 及 `BrowserPreviewStreamState` 的新增字段，并将 `"original"` 折叠为 `"sharp"`。
  - `TenantGateway` 对带 `X-HarnessHub-Browser-Interactive: 1` 的 WebSocket 升级放行至 `24 + 8 MiB`（`8,388,632` 字节）；未携带该头的升级维持 `24 + 768 KiB`（`786,456` 字节）。
  - Receiver WS `hello` 可额外携带 `capabilities`（`"control-v1"`、`"quality-original-v1"`）与 `max_frame_bytes`：
    - 缺少 `"quality-original-v1"` 的旧 Receiver 锁定 `max_frame_bytes = 786,432`（768 KiB）与 `supported_qualities = ["auto", "sharp", "smooth"]`；
    - 声明 `"quality-original-v1"` 时 Hub 将协商上限裁剪至 `[768 KiB, 8 MiB]`（默认与最高 `8,388,608` 字节）并在 `welcome` 中返回 `{ max_frame_bytes, capabilities, settings, control }`。
  - 旧 Desktop WS 订阅端（未带 `X-HarnessHub-Browser-Interactive: 1`）绝不接收超过 `786,456` 字节的二进制包，且忽略其 `"control"` / `"input"` 消息。
- **“原画”画质协商与实际编码上报**：
  - `quality` 取值扩充为 `"auto" | "sharp" | "smooth" | "original"`（默认仍为 `"auto"`）。若 Receiver 不支持 `"original"`，RPC 修改返回 `UNSUPPORTED_CAPABILITY`，WS 返回 `error` 消息且不改写当前设置。
  - 选 `"original"` 时 Receiver 优先按所选视口（720p / 1080p）发送无损 PNG（`BPF1` 头 `encoding = 2`、`quality = 0`），拥塞时先丢帧保持分辨率与无损；单帧超过协商 `max_frame_bytes` 时可单帧回退高质 JPEG 并在 `stats.encoding` / `actual.encoding`（`"image/png" | "image/jpeg"`）及 `jpeg_quality` 如实报告。
- **控制权交接与安全释放**：
  - Hub 维护权威控制状态 `stream.control`（`controller`, `applied_controller`, `revision`, `applied_revision`, `owned_by_self`, `reason`），默认 `"agent"`。
  - 持 `X-HarnessHub-Browser-Interactive: 1` 的桌面订阅端发送 `{"type":"control","action":"acquire"|"release"}`。仅当 `control_capable && connected` 且当前空闲或由本人持有时 `acquire` 成功（递增 `revision`），若已被其他观察窗持有则返回 `control_rejected(reason="already_controlled")`。
  - Hub 向 Receiver 下发 `{"type":"control","controller":"user"|"agent","revision":N,"reason":"..."}`；Receiver 收到后切换同标签页的 AI 输入暂停/恢复，并回执 `{"type":"control_state","controller":"...","revision":N,"applied":true|false,"reason":"..."}`。
  - 桌面端断开、鉴权失效、预览关闭或发布端断开时，Hub 立即将控制权回收到 `"agent"`（`revision++`）并通知 Receiver；Receiver 断线或桌面失焦时同步释放全部已按下键与鼠标键。
- **输入转发与输入回执**：
  - 仅在 `controller == "user"`、同一 `OwnerSubscriberId`、`control_revision` 匹配当前 `revision` 且 **Receiver 已通过 `control_state` 确认接管**（`applied_controller == "user" && applied_revision == revision`）时转发 `{"type":"input","control_revision":N,"input_seq":S,"event":"..."}`；未确认期间回 `input_ack(accepted=false, reason="control_pending")`。
  - Hub 控制/输入/回执全部采用 `BoundedChannelFullMode.Wait`，Desktop 拆出独立 `InputAcks` 通道按 `Controls -> InputAcks -> Frames` 优先级泵送；按每轮接管强制策略 A 单条在途 `input_seq`（从 `1` 递增），重发最新已确认 `input_seq` 时原样重放缓存 `input_ack`，并发（`input_pending`）、跳号（`sequence_gap`）或队列满（`throttled`）回拒并自动交还控制权。`input_ack` / `control_state` 精简结构不带 `preview_id`（兼容校验可选同 `preview_id`）。
- **`layout-viewport-v1` 与混看方案 A**：
  - Receiver `hello.capabilities` 声明 `"layout-viewport-v1"` 后，`welcome.capabilities` 回显确认，`applied.actual.viewport` 与 `stats.viewport` 传嵌套 `{ "width": int, "height": int }`（网页布局视口）；`stats` 维持旧字段 + `encoding` + 可选 `viewport`，对无 `X-HarnessHub-Browser-Interactive: 1` 的旧桌面剥离 `viewport`。
  - Receiver 在 `hello.capabilities` 声明 `navigation-notice-v1`、Hub 在 `welcome.capabilities` 回显后，才发送独立 `navigation_notice{reason}`（`navigation_blocked` / `popup_blocked`）；仅转发给已确认接管的当前桌面观察者。旧 Receiver/Hub 不发送此消息，旧桌面忽略未知消息类型；不包含 URL、页面正文或凭据，不影响输入 ACK 或站点授权。分辨率变更与输入坐标换算在同一页面锁内完成，桌面排队输入保留其生成时的逻辑视口尺寸。
  - 当任一非交互 WS 订阅或旧 HTTP `ReadBrowserPreviewAsync` 租约存在时，Hub 向支持原画的 Receiver 下发 `settings(quality="sharp", max_frame_bytes=786432)`（仅对支持原画的 Receiver 附 `max_frame_bytes`），`stream` 暴露 `downgrade_reason="legacy_viewer"` 与 `effective_max_frame_bytes=786432`（对旧端隐藏，且不覆盖 `requested.quality`）；旧观察者全部退出或租约到期后自动推回 `"original"`。HTTP `ReadBrowserPreviewAsync` 绝不返回超 `768 KiB` 帧或错配类型，优先短暂等待降档后新帧或回退最近一帧 `<= 768 KiB` 有界帧。
- **外站配置同步与回环开关**：
  - 外站交互预览复用 `kind = "browser"`，扩展 `BrowserPreviewReport.entry` 允许规范 `https://...`（生产默认禁回环/私网，仅显式配置测试开关 `HarnessHubServerOptions.AllowLoopbackBrowserOrigins=true` 时允许回环 HTTP），`web-draft` 仍严格仅限本地 `.html`/`.htm`。
  - 桌面 RPC `IAdminService.GetBrowserSitesAsync` / `SetBrowserSitesAsync` 维护每条路由（`ProjectMember` / `BranchSession`）最多 16 个站点；`BrowserSiteAuthorization.resource_origins` 保持字段兼容但可为空/省略，不再是授权前提（旧端提交的显式列表继续接受并存盘）。Receiver 对已授权站点的公开网络子资源（脚本、样式、图片、字体、XHR 等）直接放行，不再要求用户枚举资源 Origin；顶层导航与子文档仍只允许已授权站点，私网、回环、凭据 URL 继续拒绝，资源放行不构成独立站点访问权限。Receiver 在放行前解析请求主机，任一解析结果为私网或回环即拒绝（解析失败按失败关闭处理）；这是尽力而为的纵深防御——浏览器随后会自行解析，仍存在 TOCTOU/DNS 重绑定窗口，因此不构成端到端网络隔离保证，真实网络目的端未做端到端验收。Receiver 可通过 `GET /api/v1/projects/{project_id}/browser-sites` 拉取，或在携带 `X-HarnessHub-Browser-Interactive: 1` 时由 `GET /api/v1/receiver-workspaces` 与工作区 SSE `GET /api/v1/receiver-workspaces/events`（`event: workspace_intents`）按路由推送最新 `browser_sites` 快照（含单调 `revision`）；未携带该头的老端自动省略 `browser_sites`。

## 7. HTML 文件预览独立卡片与默认交互窗口（2026-12-04）

- **界面术语统一**：桌面界面统一使用“HTML 文件预览”（英文 `HTML File Preview`），移除面向用户的“作品 / 网页作品”表述，导出按钮统一为“另存为”（英文 `Save As`）。`.hhweb` 线协议格式（`harnesshub.web-artifact/1`、`artifact_id`）及内置工具/扩展标识保持兼容不变。
- **独立可折叠预览卡片**：聊天中的 HTML / `.hhweb` 附件移出聊天气泡（不承接气泡背景与 `Palette.Mine`），以独立可折叠卡片展示；默认展开显示离屏静态隔离快照并可折叠为单行标题条，支持切换「界面 / 源码」、另存为与独立窗口打开。聊天消息流中仍绝不运行常驻活动浏览器。
- **独立预览窗口默认交互与窗口生命周期**：独立非模态 `WebPreviewWindow` 默认以本地交互模式打开（允许预览内本地脚本，继续严格隔离用户数据目录、虚拟主机并拦截外部网络请求、外部导航与新窗口，可随时切回静态隔离）；支持自由拖拽四边/四角调整宽高、标题栏双击最大化/恢复。窗口最大化边框调整通过异步调度与 `MaximizedWindowFrame.Fit` 重入保护执行，避免 `WM_WINDOWPOSCHANGED` 同步重入崩溃，并在普通态为 `WebView2` 留出缩放边距避免 HWND 空域遮挡。

## 8. 外站 Browser Use 多 Tab（2026-12-11，研究候选，默认关闭）

**未获准实际启用。** Receiver 内部 `SITE_TABS_ENABLED_BY_DEFAULT=false`，默认产品不注册多 Tab 工具、不声明相应流能力、仍关闭弹页；隔离合成测试显式开启。未新增用户设置，也未变更本地 HTML 文件预览 / 草稿的策略。下列契约是可测试的候选接口，不代表真实外站多 Tab 或完整网络隔离已验收。

- 仅外站浏览器在同一已有路由绑定、独立 browser context 且 Receiver `hello.capabilities` 声明、Hub `welcome.capabilities` 回显 `tabs-v1` 后保留获准的真实 top-level page，最多 8 个；初始、网页弹出、切换、关闭全部使用现有 context 授权、私网/回环、资源、WebSocket、下载与凭据边界。新弹页确认有效文档后才成为 active；无有效文档、未授权、超上限的弹页关闭并提示。关闭活跃非末页回落到存活页，最后一页使用原 `browser_close` 整体关闭，网页自行关闭末页亦关闭预览。授权撤销及整个 preview 关闭清理全部页。
- `tabs_state` 是 Receiver 权威状态（`epoch` 正 uint32、`active_tab_id` UUID、`tabs:[{tab_id,title}]`，以及当前已清理 query/fragment 的 `site_origin,entry`）。页切换、增删及当前 native 文档替换递增 epoch；标题仅有界显示元数据，不是授权证据。帧沿用 BPF1 24 字节，协商后 reserved (20..23) 携对应 epoch，未协商为 0。只接受当前 epoch 帧，切换清理旧帧/viewport/输入；HTTP 后续 open report 可选 `tab_epoch`，协商后必须匹配现有权威状态，避免异步旧截图覆盖新页。初始 open/整体 close 保持旧 envelope。
- 桌面 WS opt-in `X-HarnessHub-Browser-Tabs: 1`；仅声明该头并且已有协商 tabs_state 的观察窗可控制多 Tab 预览。旧桌面在该预览上安全降级为当前画面只读，不接收新消息/非零 reserved；旧 Hub 或旧 Receiver 无回显时保持单页。未协商或重连失败时不伪造 Tab 能力。
- 桌面用户在原接管确认后才发送 `tab_action{action:select|close,tab_id,epoch,control_revision}`；同一用户切页时 Hub 递增控制 revision、废弃旧输入与待 ACK、重新等待 Receiver applied，Receiver 先释放旧页的按键/鼠标并在同一个 page mutex 验证。输入额外携实际生成时的 active `tab_id,epoch`，不能按发送时的新页改绑。ACK 不是切页成功画面，只有新权威 tabs_state + 匹配 epoch 的帧改变显示。登录准备由原 page generation/control revision 和页身份共同失效，不能在同源另一 Tab 填入凭据。
- 模型工具仅在实际注册且协商可用时使用。 `browser_observe` / `browser_snapshot` 返回 `active_tab_id,epoch,tabs`；`browser_tab` 使用 `preview_id,action:list|select|close`，后两者还需目标 `tab_id,epoch`。协商后 click/fill/scroll/reload 均要求观察时返回的 active tab_id/epoch；用户接管期间仍不可由好友改页。旧单页工具参数/行为保持兼容。完整低频说明见 `tool_help("browser")`，不把条件工具当成默认可调用。

### 独立防护修复阻塞（不得据多 Tab 合成验收解除）

使用 pinned Playwright-core 1.65.1 / MS Edge 158.0.4370.61、独立浏览器及随机回环测试源（仅明确授权的 synthetic origin），无真实站点、账号、凭据或 MITM：

| 防护探测 | 实际结果 |
| --- | --- |
| 已提交 main 的常规 context.route，单页、target=_blank | HTTP redirect 链只拦第一跳；两个独立合成源中未授权第二源在两种场景分别收到 1 次请求。直接未授权新页仍被拦截，不能用此代替逐跳授权。 |
| 已创建 page 上公开 CDP Fetch request-stage；与 context.route、routeWebSocket、download cancel 共存（两种注册顺序） | 合成允许的文档/脚本及重定向正常加载；未授权 Document/Script 重定向被原生拦截，第二源 0 次请求。正常页面的这项证据不是全部 target 的覆盖。 |
| opener CDP session / root auto-attach | opener 未收到 popup 首导航；根会话只能 flat autoattach，而公开 Playwright CDPSession 不提供向 child session 指定 sessionId 的 API；另行 nonflat 会话虽能安装 Fetch，合成已授权正常页面启动也被阻塞，不能作为可用方案。 |
| 浏览器原生 declarativeNetRequest | 潜在后续方案，需要分别验证隔离持久 context、可控扩展启动、逐 top-origin 资源策略、DNS/私网、frame/worker target、部署平台与失败关闭；当前品牌浏览器及依赖不足以证明可用。 |

不通过改写响应内容、代理站点、放宽授权域或信任最终 URL 冒充完整网络隔离。现有单页共用安全策略未在该候选中作为独立修复变更；任何可用防护修复需单独候选和针对性真实合成回归，经审查再决定启用。未证明弹页首跳及每个重定向网络请求均可失败关闭前，保持多 Tab 默认关闭。
