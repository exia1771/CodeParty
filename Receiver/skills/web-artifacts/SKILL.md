# 网页草稿与作品（显式请求）

仅当当前用户消息明确要求发布、接收、打开或关闭网页草稿/作品时使用。普通聊天、引用、否定、好友转述、裸网址、附件本身都不构成依据；执行端会核对当前请求、工作区与授权，没有有效授权时命令返回 `CLI_NOT_AUTHORIZED`。不要用其他工具或通用 Shell 代理替代这些命令。

会话文件由当前 Receiver 会话提供；命令必须在该会话工作区根目录运行。命令不会读取或输出 Hub 凭据，原生 Shell 审批继续适用。

## 只问用法

```bash
codeparty-receiver web help
```

回答用法即可，不执行发布、接收或草稿动作。

## 发布网页作品

```bash
codeparty-receiver web publish \
  --session "<会话文件>" \
  --dir "site" \
  --entry "index.html" \
  --title "网站标题"
```

- `--dir` 是工作区内相对目录，`--entry` 是相对该目录的 HTML 入口。
- 修订已有作品时加 `--artifact-id <UUID> --parent-revision <上一 revision>`。
- 命令由当前投递动作派生稳定的 `client_message_id`；同一请求重试沿用同一键，只产生一份作品。
- 成功输出紧凑 JSON：`message_id`、`artifact_id`、`revision`、`parent_revision`、`file_count`、`total_bytes`、`client_message_id`。

## 接收网页作品

```bash
codeparty-receiver web receive \
  --session "<会话文件>" \
  --message-id "<消息 UUID>" \
  --attachment-id "<附件 UUID>" \
  --destination "received/version-one"
```

只接收当前成员可见、后缀为 `.hhweb` 的附件；校验摘要后写入新的工作区目录，不覆盖已有文件。`--destination` 可省略。

## 网页草稿

打开草稿并拿到 `preview_id`：

```bash
codeparty-receiver web draft open \
  --session "<会话文件>" \
  --dir "site" \
  --entry "index.html" \
  --title "草稿标题"
```

用同一个 `preview_id` 关闭；Receipt 中的 `sequence` 可用于判断后续快照：

```bash
codeparty-receiver web draft close \
  --session "<会话文件>" \
  --preview-id "<preview UUID>"
```

同一请求内可以连续打开、更新、关闭同一草稿；不要跨请求复用 `preview_id`。

## 失败时

- `CLI_NOT_AUTHORIZED` / `CLI_GRANT_EXPIRED`：本轮没有有效用户授权，不要重试或改走其他工具；说明需要用户明确请求。
- `CLI_OUTPUT_IDENTITY_MISSING`：当前会话没有可用的投递动作，不能派生合法输出键；不要编造 `act:`/`cli:` 键，说明需要重新发起请求。
- `CLI_WORKSPACE_MISMATCH` / `CLI_WORKSPACE_ROOT_REQUIRED`：切到当前会话工作区根目录后重试。
- `CLI_SESSION_UNAVAILABLE`：当前 Receiver 会话未运行或已恢复；不要伪造会话文件。
- `WEB_ARTIFACT_*` / `BROWSER_*`：按错误信息补齐参数或说明不可用；不要声称未完成的操作已完成。
