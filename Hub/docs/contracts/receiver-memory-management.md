# Receiver Memory 用户只读管理契约

Memory 仍由 Receiver 本地持有。模型本地 memory_save/list/read/search/delete 的既有身份和三域隔离保持不变。用户管理不是好友/模型 MCP 工具、不是普通文件浏览、附件、Browser Use、后台同步或备份。Hub 无 Memory 数据库；目录及单篇正文只允许一次已授权的短期桌面请求/回执，不进入事件、消息、缓存、日志或持久化。目录仅元数据，不随普通 Receiver 状态报告主动上报。正文默认关闭，Receiver 必须经本机用户明确授权，并在每个 View 时检查授权、根、域、当前路由和版本；不能安全传输时保持关闭。UI 仅以普通文本呈现，不解释为命令、不自动向模型发送、不将正文持久化。

## 能力与兼容

`GET /api/v1/meta` / desktop probe 带 `X-HarnessHub-Memory-Management: 1` 时才宣告 `entries.receiver_memory_management=true`；缺标志仍用旧协议。Receiver 仅在完成该管理实现时对可信 live route 报告 capability `memory_management=supported`，旧 Hub 缺标志不可报此未知 capability。不能安全读取、离线、旧版本、未分配/未准备好的路由明确不可用；不等于无记忆。管理目录列表应由用户主动刷新，按已登记可用路由展示状态；friend/global 仅同一可靠的物理根 ID + Hub/好友作用域去重，根身份不可靠时保留来源，不合并不同根。显示位置为 Receiver + 可信所属会话/好友/全局 scope，不显示私有绝对路径。

## 瞬时请求

独立 desktop RPC service `memory` 白名单 `IReceiverMemoryService.ListAsync(projectId, ReceiverMemoryQuery)`、`ReadAsync(projectId, ReceiverMemoryQuery)`。不暴露 Sync 给桌面；连接凭据不能调用 desk RPC。
Query 字段：membership_id、connector_id、receiver_instance_id、generation、workspace_request_id?、scope（conversation|friend|global）、key?、expected_revision?、root_id?。list 后三项必须 null；read 必须精确携带列表返回的 key、revision、root_id（64 小写十六进制、Receiver opaque root identity，非路径）。Hub 核对已登记未归档项目、成员、当前 connector、可用 token、项目权限、实例活租约、代次、workspace request、ready 状态及能力，发起/回执/返回前均校验。

Receiver 经 connector 认证 POST `/api/v1/projects/{projectId}/receiver-memory/sync`（限 256 KiB，no-store），提交 membership_id、receiver_instance_id、generation、workspace_request_id?、receipt?（无请求时仅轮询）。响应 request? 为 request_id、membership_id、receiver_instance_id、generation、workspace_request_id?、operation=list/read、scope、key?、expected_revision?、root_id?、expires_at。20s 到期、调用取消、路由/凭据变更即丢；回执严格匹配 pending request 和当前路由。禁止将目录或正文附到未请求的 report 或普通 MCP。
Receiver 只从已验证本地路由上下文派生 Hub/agent/project/membership/memory root，不接受外部传路径或任意 owner。只读实现勿触发 migratePrivate、写文件/建目录/修改权限。保留原 OS 私有根安全要求（Linux 原生 0700 测试；不能为 /mnt/d 共享目录放宽）。conversation 对应 Hub+agent+project+membership，friend 对应 Hub+agent（包括 clone 自身独立 ID），global 对应该可信根+Hub；不按 user 输入覆盖。旧私有 conversation 可能惰性迁移，目录不得主动迁移；未迁移或无法无损安全读取旧源标 partial。

## 回执

ReceiverMemoryResult: request_id、state=ready/failed、error_code?、scope?、root_id?、entries?、key?、revision?、content?、partial?。ready list 仅 scope/root_id/entries/partial；最多 128 行，每行 key、revision（1..JS safe integer）、updated_at、can_view（仅 UI 提示）。partial 必须 true/false，true 表示仅部分目录，不能称为无记忆；不传内容、agent-supplied source、路径。ready read 仅 scope/root_id/key/revision/content；四元组与请求完全一致，正文最多 4096 UTF-16 字符。local policy 每次读取重新检查（不依赖 can_view）。failed 仅 request_id/state/error_code，码为 unavailable/unsupported/forbidden/stale/not_found/conflict/corrupt/busy/too_large，无正文或元数据。没有可靠授权或传输条件只返回 unavailable/forbidden；目录仍可独立呈现。
Hub transient service 仅把单篇正文返回发起该次请求的桌面，响应 no-store；不写数据库，不发事件，不把内容放到错误或日志。逾期或已取消的 receipt 即使到达也丢弃。UI View 单独只读弹窗，关闭即释放正文；不得批量索引正文、后台预取或持久缓存。无写/删除/编辑入口。

## 验证

服务端真实 SQLite/TestServer 的 ReceiverMemoryTests：合成目录/View、拒绝正文时仍能目录、scope/root/key/revision/partial 限制、请求者和 connector 隔离、代次/旧端、撤销、迟到/取消，无事件及日志正文。DesktopTransportTests 验证独立 opt-in 与 RPC 方法白名单。Receiver 需独立验证原生私有临时根、Hub/好友（包含 clone）/会话/全局隔离、同根去重、旧源 partial、本机授权撤回、重连和旧端。桌面真实设置与 View 截图/键盘/主题由 WPF 负责人验收；本契约测试不能替代真实跨端或原生账号联调。
