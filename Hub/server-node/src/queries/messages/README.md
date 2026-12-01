# 会话消息读取切片（Node 24 ESM）

对齐 `QueryService.GetMessagesAsync`、`ReadBranchMessages`、`ConversationBranches.VisibleMessages`、
`AuthorNames`、`LoadReplyStats`、`LoadAttachments` 与 `Projections.ToView(Message)`，为桌面
``queries/GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])`` 提供只读实现。

## 行为

- 只读项目**当前 active branch**；无 active branch 返回 `{items:[],next_cursor:null}`。
- `threadId` 为空时只读根消息（`parent_message_id IS NULL`），否则读该根及其直属回复。
- `before` 使用 C# `CursorCodec` 的两段/三段游标：先取 `created_at < before` 的
  `pageSize+1` 行，再合并同毫秒且 `Guid.CompareTo < beforeId` 的边界行，统一排序后才
  `Take(pageSize+1)` 并移除末行，翻页后按升序返回；连续翻页每页不超过 `pageSize`。
  三段游标必须属于当前分支，否则 `BRANCH_CONFLICT`；非法游标为 `INVALID_CURSOR`。
- `threadId` 属于其他分支时返回 `BRANCH_CONFLICT`；`LoadProject` 的归档、任务会话父项目、
  成员/管理员权限规则与项目查询切片一致，失败统一 `NOT_FOUND`。
- 已删除分支与 `history_cleared_after_seq` 之前没有更新 `message.created` 事件的消息不可见；
  没有分支行的历史消息保持可见。
- `MessageView` 输出真实字段与缺省值：`thread_id`、作者名（Agent 名或 team `user_call_name`）、
  `reply_count`/`last_reply_at`（仅根消息）、按 `ordinal` 排序的附件（精确 `byte_size` 等）、
  `branch_id`（历史空分支输出空 GUID）以及可选的 `context_branch_ids`。
- 桌面响应按能力裁剪：`author_connector_name` 仅在 `receiver_group_workflows` 协商时输出，
  `extension_mentions` 仅在 `unified_extensions` 协商时输出；`receipts` 封装 `data`/
  `client_message_ids`，`history_cards` 即使在无卡片或线程读取时也返回对象，未协商
  `conversation_features` 时删除卡片的 `steps` 与 `response.step_answers`。
- 附件 `byte_size` 使用 SQLite BigInt 精确读取；超过 IEEE-754 安全整数时作为原始 JSON
  数字 token 输出（如 `9007199254740993`），不经过 JS Number 舍入。
- `historyCards` 仅桌面管理员且非线程读取时加载，按 `message_id` 返回 `InteractionView`；
  线程读取与连接器读取返回空对象。卡片版本、状态、选项、应答与过期状态来自
  `interactions` 行，精确对齐 C# 的 `version`/`expires_at` 等数值。

## 桌面接线

`createMessagesDesktopHandler(service)` 注册到固定 dispatcher，并自行实现与 C# 相同的桌面响应
投影：未协商 receipts 时直接返回 `PageResult<MessageView>`；协商后返回
`desktop_receipt_version`、`data`、`client_message_ids`，`history_cards` 生效时附加（必要时
裁剪）卡片。这样避免共享投影在 `conversation_features` 缺失时整段省略卡片。

## 已知差异

- `InteractionView.approval_session_state`、`operation` 与 `native_ref` 固定为 null：Node 尚无
  native approval 控制通道或 operation 状态机，不伪造这些派生字段；带 native/operation 的
  pending 卡片只覆盖 expires/requester/task/run 这些过期原因。
- 其它 DTO 的 receiver-group/unified-extension 字段仍由各自 handler 负责；本切片只处理
  `MessageView` 与 history cards。
