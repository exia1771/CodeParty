# 一期 UI 分支与工作区契约增补（2026-11-10）

本增补替代 conversation-branches.md 中“仅允许删除非当前分支”的限制，并扩展 receiver-route-model-settings.md、receiver-workspaces.md 的桌面投影。原有认证、幂等、事务与代次边界继续适用。

## 分支模型

模型覆盖按 `(project_id, membership_id, branch_id)` 持久化。RouteModelOverrideView、RouteModelReceipt、RouteModelSettingsView 和 RequestRouteModelOverrideCommand 增加 `branch_id`。桌面读取与写入都传正在查看的分支。旧客户端省略时选择当前 active 分支；旧回执省略时只作用于当前 active 分支。Receiver 以分支作为模型路由键的一部分，按分支独立记录应用状态与回执。

迁移将原成员模型覆盖绑定到其 `session_branch_id ?? project.active_branch_id`，保留覆盖值与 revision；后续其他分支默认继承好友级模型。

新 Hub 宣告 `meta.entries.receiver_branch_model_overrides=true`。支持的 Receiver 在模型同步请求中同时发送 `supports_route_overrides=true` 与 `supports_branch_overrides=true`，回执可带 `session_generation` 以拒绝原生会话重置前的旧确认。旧 Hub 未宣告时 Receiver 保留旧路由键和旧回执形状；旧 Receiver 未宣告分支支持时新 Hub 不开放分支模型 picker、不返回路由覆盖，好友级模型仍可用，避免多个分支覆盖在旧路由键上相互影响。

## 删除分支

DeleteConversationBranchAsync 使用项目 revision、活动分支 ID 和目标 version 进行并发检查。删除活动分支时，选择剩余分支中最近活跃的一项（相同时间按 ordinal 倒序）。删除最后一个分支后，分支列表为空，`active_branch_id` 为零 UUID。接收端关闭原分支会话，历史记录保留为墓碑。用户手动新建后才能在新分支发送消息，新分支继续使用递增的 ordinal。

切换与删除在同一事务中进行，旧接收端的 busy、active-run 和能力检查继续适用。删除发出 `conversation.branch_deleted`。切换到其他分支时同时发出 `conversation.branch_changed`。活动分支变化或删空时，群聊和私聊都发出带有 `active_branch_id` 和 `branch_revision` 的 `project.updated`。

## 累计估算 Token

ConversationBranchView 增加可空整数 `estimated_tokens`。从每位好友在该分支原生会话的 `runtime.session_usage` 读取累计输入与输出，缓存读取已经是 input_tokens 的子集，不能再次相加；最新回合 usage 不能与累计 session_usage 相加。

任何好友缺少会话、数据、输入或输出计数，或总和溢出，整个分支返回 null。没有好友数据时也返回 null。只读取与当前 connector / session generation 相符的存量报告；离线本身不会使已知累计值失效。原生会话重置后在获得新报告前返回 null。它是显示估算，不是计费总量或跨重置代次的审计账本。

列表读取返回最新估算。接收端运行用量变化时发送 `conversation.branch_updated` 以触发列表重读，事件无需携带估算值。

## 清除记录与重开会话

- `IAdminService.ClearConversationBranchHistoryAsync(projectId, branchId, options)`，操作名 `admin.branches.clear_history`，返回 ConversationBranchView。
- `IAdminService.ReopenConversationBranchSessionsAsync(projectId, branchId, options)`，操作名 `admin.branches.reopen_sessions`，返回 ConversationBranchesView。

两者仅由经过认证的桌面管理协议调用；不作为 Connector/MCP 写工具开放，使用标准 CommandOptions 幂等键。不存在、已删除或其他项目的分支返回 NotFound；权限不足返回 Forbidden。

清除记录将分支 `HistoryClearedAfterSeq` 设为事务内已存在的项目最大事件序号，保留底层消息与审计数据。消息列表、单条读取、快照、参与上下文、搜索、历史窗口及分支引用上下文都隐藏创建序号不大于清除点的消息。未来消息保持可见。ConversationBranchView 和 `conversation.branch_updated` 事件包含 `history_cleared_after_seq`，客户端据此重置该分支时间线。清除操作不重置原生上下文。

重开会话按分支对所有已选择接收端的好友请求 fresh 代次，清理该分支工作面板并中断旧 session task；Hub 聊天记录不变。旧接收端只能重开其 active 分支，其他分支跳过；支持分支会话的接收端可在目标分支创建新会话。不隐式中断忙碌执行，busy/active-run/pending-session 由现有校验拒绝，整个操作回滚。

## worktree 回执

ReceiverWorkspaceReport 增加可选 `worktree: {path, branch, head}`。path 是 Git worktree 根目录的绝对路径；branch 在 detached HEAD 时为 null；head 是 40 或 64 位十六进制提交 ID。未创建首个提交时可提供已验证的根目录和分支，head 为 null；非 Git、Git 不可用或失败回执返回 null，不能以空字符串伪造。

Receiver 在本地对已解析的实际工作区执行 Git 查询。Git 元数据不阻塞已确认的原生工作区就绪回执或消息处理；首次可报告 null，探测完成后在同一代次内补充，迟到的旧代次结果丢弃。WSL 盘符挂载路径规范为 Windows 路径，使 Windows 与 WSL Harness 可以共享分组键；因此 worktree.path 可以与 actual_path 的平台格式不同。Hub 校验并存储回执，透传于 `MemberView.workspace.applied.worktree` 和分支会话工作区。客户端按 worktree.path 归组并关联使用它的好友；无元数据时显示“未提供”。这是用户已确认的客户端分组方式，不新增服务端分组集合。

仅在 `meta.entries.receiver_worktrees=true` 时 Receiver 查询并发送新字段；旧 Hub 的回执形状不变。

文件归属另见 [receiver-work-file-worktrees.md](receiver-work-file-worktrees.md)。成员工作区只表示会话环境，不能推断每个文件所在的 worktree。

## 验证

真 SQLite 服务端测试覆盖模型分支隔离、旧覆盖迁移、清除边界/未来消息/引用/参与上下文、最后分支删除与事件、Token 完整性与隔离、worktree 回执校验。Receiver 协议测试覆盖路由键、分支回执、worktree/分离 HEAD/非 Git 和图片附件提示词。真实模型与 UI 联调单独报告。
