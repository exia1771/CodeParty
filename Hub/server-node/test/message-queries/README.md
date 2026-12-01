# 会话消息读取对拍测试

用真实 `WorkerStorageRuntime` SQLite 库对拍 `GetMessagesAsync`：当前分支根/线程、`before`
分页、已清除历史、权限、附件/作者/回复统计、桌面回执与 history cards。

## 运行

在 `Hub/server-node/` 下：

```bash
node --test test/message-queries/message-queries.test.mjs
```

`package.json` 的 `test/**/*.test.mjs` glob 会自动纳入本目录。

## 断言

| 断言 | 说明 |
| --- | --- |
| 当前分支 | 只返回 active branch 的根消息；其他分支根消息不可见 |
| 线程读取 | `threadId` 返回根 + 直属回复并按 `created_at` 升序 |
| before 分页 | `pageSize=2` 连续翻页无重叠；next_cursor 绑定分支；旧两段游标可用 |
| 同毫秒边界 | 多个消息同一 `created_at` 时用 .NET Guid 比较补齐边界，翻页不丢行 |
| 已清除历史 | `history_cleared_after_seq` 之前且无新 `message.created` 事件的根消息不可见 |
| 权限/租户 | 非成员连接器、随机项目、归档项目均 `NOT_FOUND`；第二个租户库不能读本租户项目 |
| 分支冲突 | 三段游标或其他分支线程返回 `BRANCH_CONFLICT`；非法游标 `INVALID_CURSOR` |
| 无 active branch | 返回空页而不是错误 |
| MessageView | 作者名、`thread_id`、`reply_count`/`last_reply_at`、附件精确 `byte_size=1234567890123`、`storage_ref` |
| 卡片投影 | 管理员根读取返回卡片：`version=7`、`state=answered`、应答文本、`expires_at`、`native_ref=null`；线程读取为空对象 |
| 桌面回执 | 未协商 receipts 返回裸 `PageResult`；协商后返回 `desktop_receipt_version`、`data`、`client_message_ids`、`history_cards` |
| 能力裁剪 | `author_connector_name` 仅 `receiver_group_workflows` 输出（有/无元数据消息都覆盖）；`extension_mentions` 仅 `unified_extensions` 输出 |
| 旧卡片投影 | 仅 receipts+history_cards（无 conversation_features）仍返回卡片，但无 `steps`/`response.step_answers`；modern 头恢复二者 |
| 连续翻页 | 121 条同毫秒根消息分 50/50/21 页，游标精确、跨页无重复遗漏 |
| 超大整数 | `byte_size=9007199254740993` 在真实 worker 响应原文中保持十进制整数字面量，状态 200 |

## 合成环境

每个用例使用临时 `WorkerStorageRuntime` 目录，写入团队、成员、两个分支、根/回复/卡片消息、
`events` 清除边界、附件与 `interactions` 行；结束后关闭运行时并清理目录。第二个租户使用独立
临时库验证隔离。
