> 2026-11-04 用户决定退役委托功能：桌面移除委托入口与决策；HTTP 委托写命令和 MCP 委托工具撤下。`meta.entries.delegation_retired=true`，`task_conversations=false`，`task_acceptance_cards=false`。新接收端在普通会话分支响应用户明确授权的工作，不再要求先创建提案。本文以下保留为旧数据和内部兼容说明，不再代表对外可用能力；底层历史不清除。

# 独立委托会话（TI，2026-11-01）

状态：本轮实施契约；实际验证结果见任务交接。业务版本保持1.0，新增能力须显式协商。

## 1. 身份与隔离

每个根委托拥有独立的`conversation_kind=task` Project，`group_project_id`指向来源群，`root_task_id`指向唯一业务根委托。Task及其后续子任务属于这个Project，子任务不再建立根会话。来源群的提案确认建立根委托；任务内不允许新建根提案绕过该门禁。

Project、membership、inbox、原生会话代次、审批、运行报告、工具写入围栏和Token统计继续使用现有Project路由身份。Receiver负责原生session和cwd，Hub不持有厂商会话、不调用模型。新scope必须新建membership，不恢复来源群session，不复制群聊天/思考/审批授权。

新scope仅加入执行者（未指定时选择可用提案者/参与端），不预先把全群加入。结构化委派、转交、评审、提问或显式提及时，在同一事务校验来源群当前成员、选定端及已验证能力，并按需加入目标；失败回滚成员与业务修改。成员名单可从来源群单独查询，不得借此加载群聊天。真实任务请求投影成定向公开消息唤醒对方；子任务消息携带其实际task_id，根标识和scope Project不变。

这是上下文和业务路由隔离，不改变同一Connector现有凭据权限模型。模型不得把其他scope的记录自动加入当前上下文；公开历史仍按现有授权读取规则受控。

## 2. 协商与兼容

- Hub通过`meta.entries.task_conversations=true`声明能力。
- 支持的Receiver报告`capabilities.task_conversations.state=supported`。缺少或未验证能力的接收端不能参与新委托scope。
- `GET /projects`默认不包含task scope；新版Receiver仅在meta开启时使用`?include_task_conversations=true`。桌面群/私聊列表不显示隐藏scope。
- `ProjectView`新增可选`group_project_id`、`root_task_id`、`task_description`、`task_history`、`task_directory_unavailable`（默认false）、`task_archived_at`；`active_task_conversation_count`为服务端完整活动根委托数量。
- `TaskSummaryView`新增`description`、`conversation_project_id`和`archived_at`。`project_id`始终是真实业务所属Project；来源群的任务查询聚合本群scope与旧委托，不跨群。
- `ProposalView.conversation_project_id`指向确认后的scope。`DecideProposalCommand.workspace_path`非空时启用独立委托，桌面确认入口必须提供；省略时维持旧调用兼容语义，不能声称获得上下文隔离。
- `workspace_path`为空时序列化省略，显式null反序列化后同样省略，保持旧提案确认请求的持久幂等哈希；真实非空目录仍进入哈希，不同目录复用同键必须冲突。Demo初始化读取提案当前状态后复用已确认Task，不把旧命令的pending回执当成现状。

## 3. 固定目录与失效

新委托在确认时选择非空绝对目录，默认来源群当前目录；没有群目录时单独选择。scope的repository和所有成员的期望目录固定，禁止群设置、工作区重开或成员入口换绑路径。群目录变更不修改scope。

只固定路径，不固定目录内容：文件树持续使用刷新机制。Receiver每次原生执行前复核目录，不将不存在目录当作空目录创建；真实失败回执`workspace.state=failed/error_code=directory_unavailable`触发服务端只读锁。桌面发现本地目录失效也可以上报锁定。网络/权限暂不可读不伪装成功。

`task_directory_unavailable`是服务端持久事实；消息、领取、新执行等写入口统一拒绝。历史仍可读，取消、归档、执行停止回执等收尾仍允许。后续ready报告不能自动清除锁。

恢复只能由桌面显式请求，保持原路径，创建新代次并等待真实回执。目录再次失败继续锁定；恢复动作不自动重启已取消执行，不恢复旧代次审批。

## 4. 删除与旧数据

删除先请求取消活动任务/执行，再设置`task_archived_at`从默认委托列表隐藏。取消请求与原生已停止分别显示，不能伪造停止确认。保留聊天、成果、费用和审计；已归档筛选可浏览。Project不使用普通项目物理删除或清空历史。

旧根委托在统一卡片中保留。继续时通过桌面`OpenTaskConversationAsync`按任务版本CAS创建独立scope，将该委托业务树迁入scope，不复制整群。活动执行必须先结束/隔离，旧输出不得借旧群身份进入新scope。默认只带委托说明；`include_history=true`为用户明确选择，仅导入本委托及子任务最近50条公开消息、最多32,000字符，通过`task_history`进入每个新原生会话首个输入，不包含思考或其他群消息。同原生session恢复不重复注入，Receiver状态仅保存已应用session标识，不落历史正文。原消息仍保留原timeline，由独立历史查询按需浏览。

只有新提案确认会在独立scope生成真正可见的委托说明初始消息、定向通知执行者，从而保持确认后开始工作的现有体验；来源群的确认事件不再把执行通知送入群原生上下文。旧委托开独立会话和目录恢复不自动发起执行。

## 5. 桌面入口与命令

桌面新增`IAdminService`方法，不映射HTTP/MCP远程管理入口：

| 方法 | 输入 | 返回 |
| --- | --- | --- |
| OpenTaskConversationAsync | 来源群，task_id、expected_version、workspace_path、include_history | CommandResult&lt;ProjectView&gt; |
| ArchiveTaskConversationAsync | 来源群，task_id、expected_version | 同上 |
| RestoreTaskConversationAsync | 来源群，task_id、expected_version | 同上 |
| MarkTaskDirectoryUnavailableAsync | scope，expected_version（Project版本） | 同上 |

全部使用现有CommandOptions幂等键，命令提交前重验身份/归属/版本。TaskConversationCommand的版本为根Task版本，目录失效上报的版本为scope Project版本。失效或归档不绕过租约、代次和权限校验；失败不得返回伪成功。无新任意操作MCP工具。

`IQueryService.GetTaskMessagesAsync(groupProjectId, taskId, before)`仅桌面可用，按本委托及子任务过滤原群/当前scope中的公开消息，包含话题回复、使用独立分页，不扫描整个群正文或读取思考。新scope聊天与原委托历史分开浏览，是否查看原历史不等于同意将其带入模型。

群头委托按钮气泡仅显示**当前真实执行中的根委托数**，列表仍包含待开始、待处理与历史记录。按未归档、未终结根去重：本任务树存在真实Run.Running，或独立scope存在当前选端/活租约/代次可信的responding ActiveTurn且无精确已中断/已结束回执。Ready、Accepted、Unknown、仅CancelRequested或仅waiting_user本身不增加计数；多个子执行仍只计一个根，群聊天忙碌不推断为委托执行。客户端不得用全部未完成卡片数量覆盖服务端计数。

卡片显示标题、说明、真实参与人的状态与当前独立原生会话Token；未报告显示未知，恢复换代次后重新计数，不冒充迁移前/跨代次累计。详情复用scope聊天与固定目录资源树；成果与相关控制集中到委托详情，来源群不再重复展示。主群不展示委托的思考姓名、状态或停止详情，只保留执行数量；委托自身详情仍可打开自己的思考状态窗口。来源群暂停分派继续限制scope领取任务，执行/评审策略更新同步到scope；目录保持固定。

## 6. 验证

2026-11-01会话UI返修：详情/旧历史复用左右气泡，多个实际Harness显示群聊头像与作者，单Harness隐藏重复身份；说明与成果固定一行摘要+放大镜，在当前来源内查看全文。目录与详情的处理/查看同行；处理只留取消（原因确认框）、重试和用户直接验收，删除评审人、裁定、交接、指定提问对象表单及ReviewPolicy设置。Harness按[会话卡片格式](harness-cards.md)自由组织Markdown/选项，验收在会话卡片里直接点同意，服务端原子完成；新开关允许发验收卡，默认true、源群实时约束scope。旧独立裁定不再阻挡用户验收，目录/归档/根提案及原生工具审批边界保留。

临时SQLite与临时Receiver状态验证：两个委托/来源群的session与inbox独立；同委托续聊和子任务不误建根委托；群换目录不改scope；失效锁的消息/执行拒绝及显式恢复；归档取消与晚到写入；旧委托迁移与选择性历史；旧接收端不发现新scope；Token不与群累计混算。完整构建、架构检查及真实WPF交互分别记结果，不把编译或原生假provider测试当真实模型验收。
