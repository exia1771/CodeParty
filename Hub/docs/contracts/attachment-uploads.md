# 消息附件逐件上传

逐件上传支持一条消息最多 12 件附件，每件 1 字节至 10 MiB，合计最多 120 MiB。Hub 的 64 MiB 请求体上限继续适用。附件逐件发送原始字节，提交消息时只发送文件索引和摘要。单条消息的权限、排序、回复关系、分支和投递规则沿用 `messages.send`。

## 能力协商

Receiver 读取 `GET /api/v1/meta` 的 `entries.attachment_staging`。桌面探测连接时发送 `X-HarnessHub-Attachment-Staging: 1`，从连接响应的 `meta` 读取同一字段。省略该标头的桌面客户端仍收到原有响应形状。启用时 `limits` 提供 `staged_attachments_per_message`、`staged_attachment_bytes`、`staged_total_bytes` 和 `attachment_upload_ttl_seconds`。

未宣告能力的服务继续走内联附件路径，按服务报告的件数上限执行。缺少件数字段时兼容 4 件。

## 路由与请求

Receiver 使用 `/api/v1/projects/{projectId}/attachment-uploads`，桌面使用 `/desktop/v1/projects/{projectId}/attachment-uploads`。两个入口沿用各自的身份验证。暂存内容只对创建者可写，并绑定租户、项目、成员和目标分支。

| 请求 | 数据与行为 |
| --- | --- |
| `POST /` | JSON 包含 `client_message_id`、可选 `membership_id`、`branch_id` 和 `expected_branch_id`，及有序的 `items`。每项提供 `name`、`byte_size`、小写十六进制 `sha256`，以及可选 `media_type` 和 `kind`。相同申请返回同一个 `data.upload_id`、`expires_at` 和各项进度。 |
| `PUT /{uploadId}/items/{index}` | 从 0 开始的文件索引。发送一段原始字节并设置 `Content-Length`。发送部分字节时带 `Content-Range: bytes start-end/total`，末偏移包含在范围内。上传完成后校验长度与 SHA-256。 |
| `POST /{uploadId}/commit` | JSON 包含 `message`（原 `SendMessageCommand`，省略 `attachments`）和按原序排列的 `items`（每项 `index` 与 `sha256`）。响应为原 `messages.send` 命令回执。 |
| `DELETE /{uploadId}` | 取消未提交的上传并清理字节。已提交的消息不能使用此接口撤回。 |

创建和上传响应中的单项进度为 `{index, received_bytes, state}`，状态为 `pending` 或 `ready`。上传偏移不符时返回 409 `ATTACHMENT_UPLOAD_OFFSET`，`error.details.received_bytes` 是服务持有的长度。重复申请可恢复同一批文件的进度。摘要不符返回 422 `CONTENT_MISMATCH` 并清空该项。超过大小限制返回 413。取消或过期后重新申请原 ID 返回 410 `ATTACHMENT_UPLOAD_EXPIRED`。

## 提交与清理

- 所有条目就绪后才可提交。提前提交返回 409 `ATTACHMENT_UPLOAD_INCOMPLETE`。目标分支变化或删除时返回 `BRANCH_CONFLICT`。服务再次校验附件，按登记顺序写入附件记录，并在同一消息事务中生成投递事件。
- 桌面的提交幂等键为 `msg-{client_message_id}`，Receiver 沿用原始 `client_message_id`，包括本轮的 `act:…:n` 键。提交回执丢失时使用同一个上传 ID、消息及幂等键重试。成功重放返回原来的消息 ID，只有一次消息和通知。
- 未提交的字节保留一小时。提交、取消或到期后回收暂存字节，保留请求记录以识别旧 ID。上传中的文件不出现在聊天记录、收件箱或 MCP 附件查询中。
- 桌面与 Receiver 都保留稳定的本机发送快照，重试不会重新读取源文件。消息附件的下载和 Native Receiver 的图片注入规则沿用现有协议。
