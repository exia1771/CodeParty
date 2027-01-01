# 接收端工作区与会话代次

> 接收端将会话映射保存在自己的状态目录，原生历史和凭据由各 Harness 管理。工作区只用于访问项目文件。Hub 不解析、上传或备份本机私有记忆，资源树与普通附件继续排除旧 `.harness`。

会话按文件夹匹配好友的接收端及手动覆盖见 [好友接收端与会话路由](conversation-receivers.md)。

## 文件夹锁定

- 桌面右侧的“更换文件夹”针对当前会话分支。群聊和私聊的空白分支可以通过 `UpdateConversationBranchSettingsAsync` 提交 `expected_version` 和绝对 `workspace_path`。空字符串恢复继承目录，省略该字段保留当前值。服务在收到 `X-HarnessHub-Branch-Workspace: 1` 时，向桌面返回自定义的 `workspace_path` 及是否曾有公开记录的 `workspace_folder_locked`。
- 分支的第一条公开记录会锁定该分支的文件夹。清除时间线后仍保持锁定。变更与检查处于同一写事务，已锁定时返回 HTTP 409 `folder_locked`。同一路径无变更。群设置中的默认 `repository` 以及旧客户端的成员级 `change_workspace` 仍按全群历史锁定。任务会话保留固定目录。当非锁定会话的成员工作区回执已处于 `failed` 时，可通过恢复动作或更换目录为该成员重新选定目录并开启新代次（不自动重放已投递消息）。
- 主分支和其他分支均使用 Receiver 私有绑定。工作区的旧 `session.json` 不参与会话恢复，也不影响目录选择。
- 未启动的分支保存路径后，在第一次发送时把新路径作为 `workspace.requested_path`。已经开启的分支重新请求该分支的会话代次。其他分支继续使用各自的路径或继承目录，旧接收端随主分支切换目标路径。
- `ProjectView.message_count` 是所有分支的公开时间线条目总数，包含消息、回复和卡片，不包含思考或其他私有状态；项目列表、快照、参与上下文、项目变更返回值及所有 `project.updated` 事件均携带实际非负整数。C# 属性为 `int? MessageCount`，仅用于区分旧服务端缺字段的响应（null），新服务端的空会话为 0。旧服务端回退本地历史判断，新客户端对非 null 值采用服务端计数，并在本地收到新记录时立即锁定。
- 没有记录的会话可以在已上报的接收端离线（停止或租约失效）时保存新文件夹。上线后按持久化的新意图开启会话。活跃运行及未回执的会话请求仍拒绝。单纯重开同一路径沿用原有在线要求。

2026-11-04扩展：[会话分支](conversation-branches.md)（meta `conversation_branches`）。每个代次绑定`branch_id`与`session_mode`(fresh/resume)，回执增加`branch_id/native_history/resume_error_code/transcript_seeded`；`RequestReceiverSessionCommand.resume_branch_session`用于失败重试。本页代次、cutoff、围栏与失败规则不变。

日期：2026-10-30。业务版本1.0的可选能力扩展。实际原生会话和文件系统状态由Receiver实现，Hub不运行模型、shell或厂商驱动。

## 协商与兼容

`meta.entries.receiver_workspaces=true` 才允许新Receiver发送 `receivers.report.workspace` 及 `capabilities.workspace_sessions`。旧Receiver不发送新字段，未声明能力不得被显示为支持重开。新Hub仍接受无workspace的旧报告；已有明确会话请求的路由必须按新的代次隔离要求执行，不允许旧Receiver绕过。

## 意图与回执

桌面专用 `IAdminService.RequestReceiverSessionAsync` 接收membership_id、change_workspace、requested_path。change_workspace=false保持期望目录；true+null使用Receiver默认目录。每个新请求递增generation并生成request_id，记录history_after_event_seq，返回pending；同幂等键重试复用原结果。该管理动作不映射HTTP/MCP。

分支专属克隆好友离线时，`friend_clone_reconnect` 支持从所属分支用 `resume_branch_session=true` 和当前代次申请重新启动原克隆。原接收端的监督进程重新领取启动意图，继续使用该克隆自己的状态目录。已有本地原生会话可恢复时沿用原会话，无法恢复时以实际回执说明。克隆的成员、分支和待收取消息保留。进程重连通常沿用现有工作区代次，原生工作区已经失败时才创建恢复代次。启动进度使用 `receiver.clone_state_changed`，工作区仍以接收端回执为准。

只有新建克隆和对离线克隆手动选择「重开原生会话」会生成待领取的启动意图，意图带有 `user_requested` 标记。接收端重启、克隆退出或领取超时后，原克隆保留成员身份及历史，等待手动恢复。接收端已就绪而网关暂未确认时，监督进程重试同一进程的就绪回执。

群设置Repository变化为选定的参与路由生成相同语义的新代次，不变目录不重开。初始generation=0使用项目的本地目录或Receiver默认目录。所有成员的目录准备成功之前不得把群目录选择显示为所有成员已应用。

选定Connector的participation/context.workspace与桌面MemberView.workspace返回：generation、request_id、requested_path、history_after_event_seq、state(pending/ready/failed)、applied(回执)。其他Connector不可读取私有目录、机器或失败详情。

Receiver读取意图，核对实际目录与绑定身份，按代次和分支规则创建或恢复原生会话，将映射写入私有状态后报告workspace：generation、request_id、state(ready/failed)、actual_path、host_name、path_kind(windows/wsl/posix)、wsl_distro、error_code。失败码仅限directory_unavailable/invalid_path/state_conflict/native_start_failed/busy/unsupported。无自由文本原生错误、会话内容或密钥。ready必须有有效绝对actual_path及宿主/path_kind；failed必须带错误码。Hub只接受与当前请求匹配的回执；旧回执不得覆盖新代次运行状态或计量。

## 会话权限

- `meta.entries.session_permission_modes` 表示 Hub 支持权限模式。工作区意图的 `permission_mode` 为 `workspace_write` 或 `full_access`。默认是当前分支及成员的群文件或实际工作区可写，接收端只在能应用并核对原生权限时声明 `capabilities.session_permission_modes=supported`。只有显式选择才带 `permission_mode_explicit:true`，不支持权限控制的版本可对隐式默认延续原生行为，并省略模式回执。
- 桌面管理员通过 `RequestReceiverSessionAsync` 显式选模式，提交成员、分支、当前代次、接入端和实例身份。成功创建新的 `fresh` 原生代次，保留 Hub 历史及文件。模式按成员与分支保存，其他分支和更换的接入端使用默认。忙碌和待审批仍受现有围栏约束。
- `full_access` 仅来自明确的桌面管理请求。就绪回执的 `workspace.permission_mode` 必须和请求一致，失败回执省略该字段。旧接入端可继续报告未显式选择过权限的路由，且不显示为已确认新模式。接入端不得将无法确认的权限报告为已就绪。

## 轻量意图读取（2026-11-04）

`meta.entries.receiver_workspace_intents=true` 且 `receiver_workspaces=true` 时，Receiver 可按需读取 `GET /api/v1/receiver-workspaces?receiver_instance_id=<uuid>`。保持现有 HTTP `{request_id,data}` 信封，data 为：

```json
{
  "connector_id": "<当前接入 UUID>",
  "receiver_instance_id": "<当前实例 UUID>",
  "workspaces": [
    { "project_id": "<项目 UUID>", "membership_id": "<成员 UUID>", "workspace": "<完整 ReceiverWorkspaceView 对象>" }
  ]
}
```

此入口按认证 connector / agent 和当前有效 lease 读取已授权、未归档且选定该 connector 的 membership；委托还须保持父群成员资格和授权。失效 lease 返回 `RECEIVER_CONFLICT`，非 Receiver 身份禁止读取。业务服务只读，不访问消息、历史正文、任务或事件，不创建新代次、回执或写事务。认证层沿用现有低频 token LastSeen 行为。

调用方核对 connector、instance 和 membership；仅将更高 generation 应用到已发现的同一路由，failed/pending/ready 均可读取。旧 Hub 未宣告时保留原 discovery；成员新增/移除仍由 discovery 负责，不凭此接口创建未知路由。慢 discovery 或迟到控制响应不得回退较新的本地 generation。同代失败不自动重试，忙碌/正在应用时保留意图供后续读取；每路由沿用现有应用互斥和报告围栏，同批独立路由可并行应用。

`meta.entries.receiver_workspace_events=true` 时，Receiver 使用 `GET /api/v1/receiver-workspaces/events?receiver_instance_id=<uuid>` 的 SSE 长连接。事件名 `workspace_intents`，`data` 直接是上面的完整 view 对象（无 HTTP JSON 信封）。每次连接先订阅再发送当前快照；之后只在相关会话、成员或授权控制变化提交后唤醒，重新读取当前真值并在快照变化时推送。普通消息不触发工作区控制查询。

Receiver 可在同一个 SSE 请求中加 `inbox_wake=true`。收件事务提交后，Hub 可向所选接收端的有效租约发送 `inbox_wake`，其 `data` 仅含 `{"project_id":"<项目 UUID>"}`。待发提示按项目合并。接收端收到后可立即使用原有收件游标读取该项目的 inbox，并继续保留定期收件轮询，以覆盖旧 Hub、断线和提示合并等情况。

接收端在请求 `/api/v1/meta` 时带上 `X-HarnessHub-Native-Prewarm: 1` 才能看到该能力。启用分支会话且 `meta.entries.receiver_native_prewarm=true` 时可追加 `native_prewarm=true`。桌面上报的可见分支并集新增某个分支时，Hub 可在初始快照之后发送一次 `native_prewarm` 事件，`data` 仅含 `{"project_id":"<项目 UUID>","membership_id":"<成员关系 UUID>","branch_id":"<分支 UUID>"}`。该提示可覆盖尚无工作区会话的分支。重复上报、心跳和重连不重放提示。仅对私聊好友、群旁问指定成员、任务负责人或仅有一个已选接收端成员的普通群聊尝试预热。Hub 在发送前再次检查可见性、授权、实例租约、路由与分支能力。

预热提示只允许准备本机进程。接收端检查当前成员绑定，跳过已打开的目标、专属克隆和维护期。提示不改变工作区快照、分支会话、收件游标、模型设置或权限。不得据此创建项目会话、启动工具或提交消息。提示可合并、丢弃，真正的工作区意图到达时仍按正常流程打开或恢复。

断线重连始终发送最新完整快照，不使用持久 cursor / Last-Event-ID 重放中间代次；消费者仍拒绝迟到代次。15 秒 SSE 注释心跳保持连接，并复核认证和实例租约；它不用于每秒查询工作区。新 Receiver 不运行 1 秒 GET 定时器；不支持 SSE 的旧 Hub 继续沿用原 discovery。慢原生启动与事件读取解耦，正在应用的路由保存最新待处理意图，完成后继续处理，不能堵塞其它路由或丢失通知。

桌面聊天记录在 Hub 接受切换后即可更新，原生启动/恢复结果继续按真实回执显示；推送及时送达不等于原生恢复已经完成。

## 执行边界

忙碌、正常排队、等待用户、活跃Run或尚未完成的切换不被新请求隐式取消。Hub校验当前状态，Receiver再次串行校验以覆盖报告与实际执行间的竞争；busy明确失败，后续请求显式重试。失败路由不静默回退旧上下文继续新消息。已匹配failed回执且无执行中/等待用户的路由允许显式重开，即使已有排队消息：新cutoff跳过这些旧输入，原文仍保留在Hub历史，界面提示需要处理时重新发送，避免失败冻结与排队互相阻塞。

新代次不自动灌入旧messages；Hub保留全部聊天历史，显式检索仍允许。Receiver跳过源event seq不大于history_after_event_seq的旧inbox事项。业务写沿用`act:e<source-event-uuid-N>:n`，新代次下Hub拒绝旧源事件输出及未就绪代次输出；report/lease/ack等控制流不受该业务输出门禁影响。隔离不等于禁止模型主动显式查询历史。

## 私有状态与本机展示

Receiver 使用实例状态目录的 `state.json` 保存绑定，按 Hub 实例、项目、成员、接入端和分支核对原生会话标识、代次与实际目录。沿用已有原子写入、进程锁与 Hub 租约。原生 home、凭据、消息和思考不复制到项目。网页 CLI 的本机会话文件位于同一实例的 `cli-sessions/`，记忆的存储和旧数据兼容见[本地协作工具](../../../Receiver/docs/local-collaboration-tools.md)。

打开或切换目录不创建 `.harness`，不写 `.gitignore`，不以 Git 是否跟踪文件为启动条件。工作树识别仍可独立查询 Git。已有 `.harness` 原样保留，公开资源树、补全与打包继续排除该目录。更换目录或新建会话不迁移、清除用户文件。

桌面仅在host_name匹配本机时直接浏览报告的路径：Windows绝对路径直接使用；WSL盘符挂载映射本机盘符，其他WSL路径需明确distro并使用对应UNC根。其他宿主或无法映射位置通过[接收端只读资源](receiver-resources.md)在能力允许时列目录和预览文件；不把路径字符串解释成本机同名目录。旧Receiver无该能力时显示未支持。

默认工作区与显式选择的同机目录使用相同浏览规则；不能仅因目录名为workspace而禁用文件树。公开项为空（例如只有隐藏的`.harness`）时保留文件区及刷新入口并显示暂无可显示文件的提示；用户新增文件后可直接刷新，无需重新选择目录。不可读/缺失目录显示错误而非空目录状态。

## 验证

隔离SQLite覆盖代次/幂等/授权/历史/旧报告和输出；临时目录与协议fixture覆盖真实session/new或thread/start参数、目录切换、失败冻结、重启恢复、状态分层及旧inbox过滤。桌面与真实模型联调分别报告，不以fixture代替。
