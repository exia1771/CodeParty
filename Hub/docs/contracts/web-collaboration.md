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
