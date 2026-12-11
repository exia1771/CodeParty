# Receiver Memory 开关契约

Memory 仍由 Receiver 本地持有，笔记、key、source、正文、任务信息和私有路径都不经过 Hub。用户管理已从只读目录/正文浏览退场为**开关配置**：Hub 只同步总开关与三级范围，不传输、保存或索引任何笔记数据。

## 能力与兼容

`GET /api/v1/meta` / desktop probe 带 `X-HarnessHub-Memory-Settings: 1` 时才宣告 `entries.receiver_memory_settings=true`。Receiver 仅在完成本开关实现且本地 Memory 根可用时，对可信 live route 报告 capability `memory_settings=supported`；不得再报告 `memory_management`。

- 旧 Hub 缺新标志：不暴露新入口，Receiver 不启动开关同步。
- 旧 Receiver 缺新 capability：Hub 页面明确显示不支持/未同步，不调用 RPC，不假装保存。
- 目录 RPC、目录 Sync 和正文 View 已删除；旧 `/receiver-memory/sync` 返回 404，旧桌面方法返回 `UNSUPPORTED_CAPABILITY`。不保留隐藏的目录读取路径。

## 桌面 RPC

独立 desktop RPC service `memory` 白名单：

- `GetSettingsAsync(connectorId, receiverInstanceId)`：等待该 Receiver 的下一次同步快照；超时返回 `state=failed, error_code=unavailable`。
- `UpdateSettingsAsync(connectorId, receiverInstanceId, ReceiverMemorySettingsUpdate)`：携带 `expected_revision`、`enabled`、`scopes`，等待 Receiver 回执。

`SyncSettingsAsync` 只允许连接器凭据，不能从桌面调用。桌面调用仍要求当前用户为管理员；连接器、租约、令牌可用性和 capability 在请求前后都要校验。

## 设置同步

Receiver 经 connector 认证 POST `/api/v1/receiver-memory/settings/sync`（16 KiB，no-store）。body 字段：

- `receiver_instance_id`
- `state`：当前 `{ revision, enabled, scopes }`；读取失败时改为 `error_code`
- `receipt`：可选，`{ request_id, state, error_code?, settings? }`

响应 `request?` 为短期 update 请求：`request_id`、`receiver_instance_id`、`operation=update`、`expected_revision`、`enabled`、`scopes`、`expires_at`（20 秒）。同一请求只投递一次；回执必须匹配 request id、当前实例和预期 revision。提交失败返回 `failed` 回执，不得以旧状态冒充成功。

Hub 端只在没有待处理更新时接受主动 `state`；待处理期间只有匹配回执能推进已确认 revision。超时、撤销、代次/租约变化都返回不可用。

## 本地存储

Receiver 在自身 state 目录写 `memory-settings/<hub_instance_id>.json`，仅保存：

```json
{ "version": 1, "revision": 1, "enabled": false,
  "scopes": { "conversation": true, "friend": false, "global": true },
  "updated_at": "..." }
```

不保存 note key、source、正文、任务信息、好友/会话归属或绝对路径。文件按 Hub 实例隔离，默认全部启用，沿用既有行为；写入使用临时文件 + rename 与 revision CAS，权限沿用 Receiver 私有配置（目录 0700、文件 0600，平台允许时）。损坏或不可读时 fail closed，不回落为默认开启。

## 作用

- 总开关关闭优先：不自动注入、不读写、不列、不搜索；三个范围开关仍保留，重新打开即恢复既有笔记。
- 范围开关独立缩小 `conversation` / `friend` / `global`；关闭的范围不会出现在模型工具 schema 中，调用也会被拒绝。
- 自动上下文注入和模型端 `memory_save/list/search/read/delete` 都按调用时读取的开关执行。工具清单可能被 Harness 缓存，但实际调用仍以当前开关为准。
- 只有桌面管理员能改开关；模型没有修改开关的工具。旧绑定仍只允许 conversation，friend/global 保持 `MEMORY_INVALID`；现代 store 中已被用户关闭的已知 scope 返回 `MEMORY_DISABLED`。
- 关闭只停止后续读取、写入和注入；已经进入 native 会话历史的文字无法追回或删除。

## 验证

Receiver 公共层验证默认/关闭/恢复、重启持久化、CAS、按 Hub 隔离、损坏 fail closed、MCP 工具与自动注入门禁。Hub 服务端验证 Get/Update 回执、无目录/正文字段、旧端点退场、连接器/租约/令牌隔离和 capability 降级；真实请求 JSON 与 Receiver 共用 `Receiver/common/test/fixtures/hub-memory-settings-request.json` 做契约对照，防止只在一端补字段。桌面用真实 WPF 设置页与合成数据截图（默认、关闭、深色、窄窗口）验收，并用延迟响应双目标场景验证切换/保存/加载的迟到回执不改新页。
