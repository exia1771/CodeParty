# 接收端工作区只读资源

日期：2026-11-02。业务版本1.0的可选能力扩展，补齐WB3。只在现有已认证接入通道传输，不新增远程shell、文件写入或模型工具。

## 能力与兼容

Hub的`meta.entries.receiver_workspace_resources=true`允许Receiver报告`capabilities.workspace_resources`。只有实际接入资源桥的接收端声明supported；旧Hub不发送新字段，旧Receiver在新Hub继续显示未支持。资源浏览不要求Receiver原生模型支持特定工具。

桌面继续优先使用已确认可映射的同机路径。其它宿主、纯POSIX或无法映射的WSL位置，通过选中好友的接收端列目录和取得预览；路径不作为本机文件执行或交给Explorer。

## 桌面请求

仅进程内`IReceiverResourceService.BrowseAsync(projectId, ReceiverResourceQuery)`可发起，必须是本机管理员。请求包含：

- `membership_id`、`connector_id`、`receiver_instance_id`、`generation`、可空`workspace_request_id`：桌面看到的目标快照，任一已变化即拒绝。
- `operation`：`list`或`read`。
- `relative_path`：正斜线分隔的规范相对路径；空字符串仅表示列根目录。

服务端由当前ready回执取`actual_path`，不能由桌面任意指定绝对根。校验项目/成员/选中Connector、有效Receiver租约与Token/访问权限、能力和工作区代次。等待结果之前释放数据库会话，结果返回前重新验证目标与权限。

服务端生成`request_id`及20秒`expires_at`。请求只保留在有界内存中，关闭Hub、取消、超时即失效，不增加数据库表或聊天消息。每route有界、全局有界，Receiver只取得属于自身当前身份的请求。

## 认证接收端同步

`POST /api/v1/projects/{projectId}/receiver-resources/sync`使用现有Connector Bearer认证和项目成员权限，不映射MCP。

请求`ReceiverResourceSync`：`membership_id`、`receiver_instance_id`、`generation`、`workspace_request_id`及可空`receipt`。

响应`ReceiverResourceSyncResult.request`为空，或包含`request_id`、同一身份、`actual_path`、`operation`、`relative_path`、`expires_at`。Receiver再次对照本地已确认route和实际根，不从待应用意图或不匹配的会话读取。

回执`ReceiverResourceResult`：

```json
{
  "request_id": "00000000-0000-0000-0000-000000000001",
  "state": "ready",
  "error_code": null,
  "entries": [{"name":"notes.txt","relative_path":"notes.txt","is_directory":false,"size_bytes":12}],
  "content_base64": null,
  "truncated": false
}
```

`list`只带entries，最多500项；`truncated=true`表示仍有未显示项，不能显示为完整目录。条目路径必须是所请求目录的直接子项，name与路径末段一致，不能带私有目录、绝对路径或穿越。

`read`只带`content_base64`，解码后最多1MiB；目录不作为文件读取。`failed`只带固定`error_code`：`unavailable`、`invalid_path`、`forbidden`、`too_large`、`stale`、`unsupported`；不传原生错误文本。每次回执按request_id与完整身份匹配，晚包不能改写其它请求或新会话。

## 文件系统边界与显示

Receiver校验每段目录与最终对象，拒绝绝对路径、空中间段、`.`/`..`、反斜线、驱动/流分隔符、控制字符、`.harness`、`.git`、符号链接及其它可越根链接。对实际根和打开对象再次核验；打开时发现文件身份不符、路径失效或读取后发现超限，只返回失败。文件预览是一次有界读取，不承诺并发写入下的事务快照。不读取用户的原生会话home或凭据作资源元数据。

文件内容只通过专用同步通道交给发起桌面，不写消息、运行报告、日志、搜索索引、交接或MCP响应。桌面双击远端文件只打开有界只读预览，二进制明确提示；图片按本机安全解码/像素限额处理，不能执行脚本或主动内容。资源切换/窗口关闭取消请求，迟到结果按捕获的route代次丢弃。

## 验证

真实临时SQLite与认证HTTP验证桌面限定、选端/租约/Token/成员访问、重开与晚包、过期取消/并发边界、结果形状和限额。Receiver临时目录验证规范路径、隐藏私有目录、链接/越根/大文件。WPF验证远端树、刷新、预览和换好友晚包；真实远程机器及模型不由固定测试代替。
