# 原生轮次状态与手动停止（2026-11-01）

本轮实现契约；验证与运行装载边界见任务。业务版本1.0，所有新增字段与行为须显式协商。

## 协商与当前状态

Hub声明`meta.entries.receiver_turn_controls=true`。Receiver在原生端可精确中断当前输入时报告`capabilities.turn_controls.state=supported`。旧端不声明能力，桌面明确显示不支持；Hub不调用原生进程或厂商接口。

`ReceiverReportCommand.active_turn`（空值序列化省略，保持旧report幂等哈希）包含：`execution_id`（每次原生输入全新UUID，含发布提醒）、`action_id`（`e`加来源事件UUID的N格式）、`started_at`（本次尝试创建时间，原义不变）、以及可选的`native_progress_at`（首次观察到E5有意义原生工作进展的UTC时间；仅在`meta.entries.receiver_turn_progress=true`且到达E5时发送，缺失省略不伪造；同轮只记首次可靠E5、不随后续分片或迟到帧覆盖，active_turn替换/结束/代次关闭/租约过期清空；不用于控制、停止/插话或权限判定）。只允许当前已投递inbox且晚于会话cutoff的来源；报告必须有in_flight并处于responding/waiting_user。这里没有原生Prompt/思考/工具参数、不新增reasoning内容或时间。

协议兼容门控：读取端可带请求头`X-HarnessHub-Receiver-Turn-Progress: 1`；未携带该头的旧客户端/HTTP读取端，将在`/api/v1/meta`、`/desktop/v1/connection`以及顶层、`branch_sessions[]`与嵌套返回值投影中严格省略`meta.entries.receiver_turn_progress`与`active_turn.native_progress_at`（兼容`UnmappedMemberHandling=Disallow`；SSE事件载荷本身不含`active_turn`）。该门控仅作协议兼容，不代表权限。

`ReceiverStatusView.active_turn`仅来自当前选端、实例活租约、membership及workspace代次匹配的报告。中间公开消息不是原生完成回执，不能结束该状态。原生输入没有总执行deadline；Receiver独立续租/处理控制，并每15秒强制发送活跃状态，不能被await prompt/inbox阻塞。

`ProjectSnapshotView.active_receiver_turns`提供独立控制目标：ProjectId/Name、RootTaskId、AgentId/Name、MembershipId、ConnectorId、ReceiverInstanceId、Generation、ActiveTurn、CanStop以及只匹配当前执行的TurnStop。群包含自身及有权可见的关联委托scope；私聊/委托仅自身。不得把委托状态写进群成员的另一条Runtime/工作区/Token/费用。ReceiverStatus保留当前身份下最新停止回执，供已结束轮次的停止确认读取。

## 停止意图

仅桌面`IAdminService.RequestReceiverTurnStopAsync`，不映射远程管理或模型MCP。输入固定`membership_id/expected_connector_id/expected_receiver_instance_id/expected_generation/expected_execution_id/expected_action_id`，所有身份与正在活动轮次均重验；CommandOptions幂等管线照常执行。同一轮pending/成功重复请求返回同一个RequestId，失败后显式新键可新建请求。

`ReceiverTurnStopView`保存RequestId、上述实际身份、State、RequestedAt、CompletedAt与固定ErrorCode；状态只允许：

| 状态 | 含义 |
| --- | --- |
| requested | 已记录停止请求，未证明原生停止 |
| interrupted | Receiver确认相应原生输入实际以中断终止 |
| already_finished | 精确轮次已自然结束或不再是本地活动轮，不宣称发生中断 |
| failed | 无法确认停止；错误仅interrupt_unconfirmed/control_unavailable，可显式重试 |

请求提交即围栏该来源Action后续业务写入并关闭对应等待审批，旧操作grant/use及晚到输出不能续跑。真实RunFinish/遥测/Receiver报告/停止回执仍可收尾。停止当前输入不取消整个Task、不伪造业务完成、不重置原生会话，不影响后续不同Action。

## 独立控制通道

认证`POST /api/v1/projects/{projectId}/receiver-turn-controls/sync`，无额外幂等header，身份与RequestId/终态CAS保证重复安全。body为`membership_id/receiver_instance_id/generation`、可选完整`execution_id/action_id`、可选receipt；receipt为`request_id/execution_id/action_id/state/error_code?`。返回`{stop_request: ReceiverTurnStopView|null}`。

每次同步重验当前Token、选端、membership、实例租约、代次与权限，逻辑归档/目录只读scope仍允许真实停止收尾。终态只由精确receipt更改，不因报告空闲或sync声明的current IDs不同而自动改为已结束。这样延迟旧poll不能吞掉新轮次的请求，先到空闲报告也不能抢占真实interrupted回执。

服务端优先返回与本包声明当前执行匹配的pending请求，否则返回同身份最旧pending请求。Receiver收到HTTP响应后重新读取**当时真实本地轮次**，不使用发包前快照：精确匹配才调用原生cancel，不匹配只为旧请求产生already_finished回执。Codex等待turn/interrupt及真实terminal；ACP发session/cancel后等待该输入的终止。自然完成竞态依据真实terminal判定，不因取消RPC写成功就报interrupted。回执传输失败以原RequestId重试，终态不可改写。

## 超时边界

移除Codex/ACP原生prompt的总时限，旧`prompt_timeout_ms`/`promptTimeoutMs`仍可读取但不再终止思考执行；新模板不生成该设置。网络、初始化、控制RPC、清理和审批等待保留各自边界。新端原生启动/控制RPC超时使用`native_request_timeout`（新meta开启才发送，旧Hub回退internal），不再冒充总prompt超时。历史`prompt_timeout`仍可读取。停止确认等候超时是failed/未确认，不自动杀掉原生工作或伪造停止。

## 委托流程与界面

群中的普通聊天不是Task；明确持续实施/项目执行/文件修改请求先提出结构化提案，用户确认后在独立委托scope执行。不按自然语言或后台忙碌伪造委托卡片，不静默回填用户库。私聊原行为和委托内子任务不受此提案门禁影响。

2026-11-01用户追加UI要求取代内联停止面板：主聊天仅保留固定一行“姓名/省略摘要 + 思考中”交互状态，点击状态文字打开该来源会话唯一、可复用的非模态窗口，详细当前状态/时间/请求/回执/失败/未确认信息在可滚动窗口中显示，停止使用有tooltip和UIA名称的图标按钮。多好友不得增加输入区高度。私聊沿用标题第二行的状态入口，不重复显示输入区状态；等待审批/停止待确认也可从简短准确状态进入详情。

协议保留授权的跨scope活动投影，当前WPF对控制模型再次限制ProjectId==来源会话：原群不显示委托思考姓名、状态和停止信息；委托仅从自己的详情进入状态窗口，原群只显示真实执行委托数。不把委托工作区/Token/费用或轮次混进群成员自己的报告。

停止请求中仍保持真实活动；目标消失、换端/换代、掉线都不自动当成已停止。旧回执作为窗口内历史结果，不能让下一轮停止按钮失效；未确认原因仅在状态窗显式显示。原群任务与委托计量互不混算。状态窗随来源会话切换/关闭或控件卸载关闭，不保留错源操作入口。

## 暂停与继续（2026-11-01追加）

暂停按钮改为两根实心竖线，继续按钮为实心右三角，使用WPF几何图形绘制，不依赖字体字形。沿用34px点击区域、逐人tooltip与UIA名称。暂停仍通过原生真实中断回执确认，不承诺挂起进程或冻结业务任务；暂停当前轮不会重置原生会话。

仅桌面`IAdminService.ResumeReceiverTurnAsync(projectId, ResumeReceiverTurnCommand { StopRequestId }, options)`，结果为`CommandResult<SendMessageResult>`，不映射HTTP/MCP。服务端加载该停止记录完整身份并对当前membership/选端/实例活租约/代次重验。只允许本路由最新、已确认`interrupted`、尚未继续且当前原生会话ready/空闲、无排队/执行/等待输入的记录；归档、失效目录、业务终结或有更新输入均不能恢复旧轮。即使新的输入后来已结束，旧暂停也不能再次恢复。

继续在原Project创建一条可见的用户消息“继续刚才暂停的工作。”，仅定向对应好友；继承被暂停来源的TaskId（含子任务）。复用现有message.created/inbox/Receiver通道，在同一原生session开始新的event/action/execution，不解除旧来源action围栏，不重发旧工具调用，不改变业务Task状态。旧Action晚到输出仍然拒绝。

消息`ClientMessageId=resume-stop:{StopRequestId:N}`持久去重；同写事务确保不同幂等键/重试也只创建一个输入，已创建返回同一个MessageId。客户端传输不确定时保留原key与payload，成功受理只显示已请求继续，不伪造原生已开始。`ReceiverTurnStopView`新增`CanResume`（默认false，桌面读取时计算）与可选`ResumeMessageId`（空时省略）；暂停真实终态仍为`interrupted`，新字段不改变原Receipt状态机或Receiver能力协议。私聊/群/委托暂停后可从紧凑“已暂停”状态重新进入详情，继续只能作用于该来源会话。

## 验证

隔离SQLite/HTTP覆盖身份/租约/代次、pending≠interrupted、重复/失败重试、延迟旧poll、自然结束、旧回执、晚到业务写入与审批、锁定scope控制、真实RunFinish和独立跨scope投影。Receiver覆盖无总deadline、心跳与精确原生取消/自然完成/下一轮竞态；WPF覆盖中途公开消息、3分钟活动、路由选择/身份、传输重试、未确认/失败/换端和窄窗。

隔离的协议联调通过真实Connector/认证HTTP/临时SQLite，固定native provider持有两个委托输入至少16秒（旧配置仅1ms），验证心跳、只停止A、B不受影响、A排队输入使用同session、晚到旧输出被拒绝。实际模型与安装服务装载状态独立记录，不把此模拟原生端联调当真实模型验收。
