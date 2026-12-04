# 会话 MCP / Skill 扩展

2026-11-02 DSH增量：已核验Linux/WSL `0.2.1-rc.2`使用每route受控profile/独立ACP进程，关闭默认Skill根，将选中Skill固定为私有不可变快照，传入Hub与所选MCP。通过专用fd3观察真实原生Skill/MCP注册表，不注册额外模型工具；创建/恢复和每次输入前验证完整清单及源/阶段摘要，失败冻结。Hub协议和共享目录归属不变；原生设置/凭据仅在Receiver私有状态同步，不进入Hub或项目`.harness`。未知版本/平台不自动开放。

日期：2026-11-01。业务 1.0 可选能力。**共享 MCP 定义由 Hub 按团队统一管理**；Receiver 负责原生加载、Skill 文件、实际凭据与本机路径绑定。Hub 不启动模型、shell 或 MCP 子进程。

## Hub 团队共享 MCP

本机桌面通过 `IAdminService.GetSharedMcpsAsync(teamId)`、`CreateSharedMcpAsync(teamId,command,options)`、`UpdateSharedMcpAsync(mcpId,command,options)`、`DeleteSharedMcpAsync(mcpId,command,options)` 管理。写操作复用管理员认证、幂等与事务；更新/删除比较 expected_version。每团队最多128个未删除项，其他团队不可用；不向模型公开管理员 HTTP/MCP 工具。删除保留身份和版本用于判断旧引用，无新的执行请求。

`SharedMcpView`：`mcp_id,team_id,version,extension_id,display_name,description,mcp`。用户不手填内部 ID；extension_id 固定为 `shared-mcp-{mcp_id的32位小写N格式}-v{十进制version}`。同一个共享版本在各接收端 ID 相同；修改任何定义字段递增版本，旧引用不会静默变成新命令/地址。名字相同不当作同一个对象。

`mcp` 为 `{transport,url?,command?,args:[],bearer_token_env?,headers_env:{},env:{}}`。transport 为 `http` / `stdio`；HTTP 的 URL 不含用户信息/query/fragment，凭据只保存环境变量引用；headers_env 为请求头名→接收端来源变量名，env 为程序目标变量名→接收端来源变量名。stdio 的默认 command 可空，或为绝对路径，由接收端提供本机绑定；args 是独立参数数组，不拼 shell。无关 transport 字段必须为空/空集合，不接受字面凭据对象或未知键。

原生 env/header 名及 definition_versions 的不透明 ID 字典使用字段级 ExactStringMapConverter 保留大小写与原始键，拒绝重复键、非字符串和超限对象；全局 JSON 策略及旧请求哈希不改。Hub/系统控制变量不能借作共享 MCP 凭据或程序环境目标，本机自定义 Hub 凭据名另由各端过滤，冲突项只在该端不可用，不阻塞同团队其他正常定义。

Hub 设置是新增/编辑/删除共享定义的入口。一项 HTTP MCP 创建后，各端自动获取，无需逐端重新登记同一配置；各端只为所需变量录入自己的秘密。stdio 的本地 `shared_mcp_bindings` 按稳定 mcp_id 映射绝对命令路径，用户修改本机绑定不影响团队定义或其他机器。Skill 文件仍按接收端原生能力管理；先前本地 MCP 目录作为兼容来源保留，不自动上传私人配置。

## 添加 Skill 的保存 / 回执通道（2026-11-08）

全部设置 → 扩展与“添加 MCP”同级提供“添加 Skill”。Skill 文件位于目标接收端本机，Hub 不读取、不复制、不执行该文件，也不假定 Windows 文件选择器选出的路径在 WSL / 远程端可读。

- 桌面通过 `IAdminService.AddReceiverSkillAsync(connectorId, { path, display_name?, description? }, options)` 排队一条请求；`path` 必须是绝对路径且以 `SKILL.md` 结尾，名字 ≤200、说明 ≤1000。写操作复用管理员认证、幂等键与事务。
- 请求存 `receiver_skill_requests`：`id`、`connector_id`、`path`、`display_name`、`description`、`status`、`error`、`created_at`、`updated_at`。`status` 只允许 `pending` / `saved` / `failed` / `unsupported`；新请求固定为 `pending`。
- `GetReceiverSkillRequestsAsync(connectorId)` 按创建时间倒序返回该接收端的请求。Hub 只能在收到接收端明确回执后把状态改为 `saved` / `failed` / `unsupported`；`saved` 也只表示接收端保存了文件，不等于已经出现在目录或会话可选择。
- 接收端离线、未实现该通道或未回执时，界面显示“已发送，待同步”，不得显示“已保存 / 已导入”。保存失败保留输入和路径，重试沿用同一幂等键。
- 能力协商：`ReceiverExtensionsSync` 可选 `skill_requests_supported:true`；Hub 存入 `receiver_extension_catalogs.skill_requests_supported` 并在 `ReceiverExtensionsView` 返回。只有显式声明支持的接收端才能作为“添加 Skill”目标；在线本身不代表支持。当前只有 DSH 接线，Codex / Claude Code 目标在 UI 中禁用并说明。
- 认证 Receiver 控制通道（Connector Token + 当前 live lease，不映射 MCP / 远程管理工具）：
  - `GET /api/v1/receiver-skill-requests?receiver_instance_id=<uuid>` 只返回当前 Connector 的 pending 请求。
  - `POST /api/v1/receiver-skill-requests/report` 请求体 `{receiver_instance_id, request_id, status, error?}`；只接受 `saved` / `failed` / `unsupported`，请求必须属于当前 Connector，实例必须是当前租约持有者。
- Receiver 侧在既有扩展同步周期内拉取 pending，校验本机 `SKILL.md` 后写入自己的 `config.extensions`，再上报 `saved`；随后既有目录同步才会让会话可选。写入失败/路径不存在/不支持分别上报 `failed` / `unsupported`，不得把“已排队”当“已保存”。
- 目录同步仍走既有 `POST /api/v1/receiver-extensions/sync`。只有接收端重新上报包含该 Skill 的目录后，会话选择才能看到它；`saved` 与“目录已上报”“会话已导入”是三个不同状态。

## 协商、目录与可见性

`meta.entries.receiver_extensions=true` 后 Receiver 才发送新字段。`POST /api/v1/receiver-extensions/sync` 使用 Connector Token 和活租约认证，不是 MCP 工具，不向模型开放管理员接口。请求 `{receiver_instance_id,catalog}`；响应 `{connector_id,receiver_instance_id,catalog,online}`。身份、Token、好友、Connector、安装实例与租约均重新验证，不延长租约、不消耗 report seq。

新增共享协商 `meta.entries.receiver_shared_mcp=true`。Receiver 才可在 sync 加 `include_shared_mcp:true`，响应附 `shared_mcp:[SharedMcpView...]`，仅为该 Connector 所属团队的未删除定义；无 opt-in 时该响应字段省略。Receiver 拉取并验证团队/Hub/Connector身份后合并本地条目，再同步组合目录，确认前不宣称共享目录已就绪。缓存仅含无秘密定义，按 Hub URL/instance/Connector 身份隔离，不能在连接切换时复用别的团队目录。该控制数据不进入模型参与上下文、聊天或 MCP 工具结果。

目录 `{version,exclusive_selection,entries:[{extension_id,kind,definition_version,display_name,description}]}` 仅含无秘密元数据；kind 为 `mcp` 或 `skill`。definition_version 为本地定义/Skill 快照的 SHA256 小写hex摘要，不包含密钥值；底层配置或文件改变必须改变摘要，不能在同一目录版本下把用户选择替换为不同命令/内容。名称相同的不同 Connector 条目不能合并。`exclusive_selection` 只有 Receiver 可同时控制并验证 MCP / Skill 的排他加载时为 true；底层协议有字段、目录枚举或提示词要求均不构成支持。系统 Hub 通信固定保留，不作为普通可移除项。原生内建 shell/文件工具不属于用户导入扩展。

最多 128 项；extension_id 1–128 字符，全字符串匹配 `[a-zA-Z0-9][a-zA-Z0-9._-]*`，`harnesshub` 与 `hub` 大小写不敏感保留；display_name 1–200，description 可 null、最长 1000；禁止控制字符及非法 Unicode，不 trim 不透明值。ID 必须唯一。

目录 version 为内容规范化后的 UTF8 SHA256 小写 hex：以 `receiver-extensions-v1\n` 开头，再接 `1:`（exclusive true）或 `0:`，再接十进制项数及 `:`；按 extension_id 的 ordinal UTF16 码元顺序排序，每项依次附 id、kind、definition_version、display_name、description??空串。每个字符串以 `UTF8字节数:原字符串` 表达。顺序与 JSON 转义不影响版本，能力改变会改变版本。

本机管理员通过 `IAdminService.GetReceiverExtensionsAsync(connectorId)` 查询该端实际合并目录。未发布目录和不支持隔离的端如实显示；共享定义已创建不代表每端已加载或有凭据。Hub 管理共享 MCP 定义，Receiver 管理页只需绑定本机程序与凭据（另保留本地 Skill/历史 MCP）。不下载/分发可执行包，不创建 UI 插件运行时。

## 每会话选择与新会话

本机桌面 `RequestReceiverExtensionsAsync(projectId,command,options)` 请求包含 membership_id、expected_generation、expected_connector_id、expected_receiver_instance_id、expected_catalog_version、extension_ids。完整集合最多128个不同 ID，按 ordinal 规范化且全部属于当前目录；不支持 exclusive_selection 的端拒绝请求。权限检查、CAS、幂等、忙碌检查与新 generation 的创建在同一事务完成，目录不变，仅重建目标成员原生上下文，Hub 聊天全部保留。

绑定为 project + membership + 当前选定 Connector。普通群、私聊、独立委托会话同样适用；委托目录保持固定，目录不可用/归档/旧执行未确认时不能绕过业务门禁。忙碌、等待用户、正常排队或活跃 Run 不隐式取消，不静默延迟为某次不可知的新会话。

`participation/context.workspace.extensions`（仅本机桌面及当前选定 Connector 可见）为 `{catalog_version,extension_ids,definition_versions?}`。新请求保存已选 ID→definition_version 的快照；空选择为 `{}`，旧 map=null 沿用旧整体目录版检查。null 选择表示旧会话兼容状态；显式空集合表示用户选择不额外导入，仍固定有 Hub 通信。新原生会话默认不额外导入，不后台强制重建升级前已有上下文。普通新开会话保留已确认选择；改端/归属换代时重验。

未选共享项新增、编辑或删除不改变当前选中定义快照，不要求无关会话重开；有 definition_versions 时整体目录换版不自动使已应用回执失效。当前所选定义被修改/删除、变更本机绑定或资源时，下一个输入前须检测并冻结，用户重新选择并新开；已在执行中的回合不隐式中断。共享 ID 必须属于当前 Connector 的团队及当前共享版本，不能由 Receiver 伪造跨团队/旧版本 ready。

修改/删除期间，仅此前已接受的相同 live Connector/安装/实例/generation/request、同 ExecutionId/ActionId/StartedAt、相同旧 ready 目录与扩展快照且前一报告确实在执行的轮次，可继续上报该旧快照，保持思考与停止状态；新执行、新代次、idle准备、已停止或failed均不能用此例外复活。输入前校验拒绝若确认没有提交原生请求，事件记失败而非 unknown；保留的未提交队列可经显式新代次 cutoff 跳过，用户原文仍在聊天历史。

`receiver-model-settings` 是实例全部会话的配置，扩展选择不复用该 desired 或 revision；目录版本、原生 generation 与 request_id 共同绑定此次导入。

## 实际应用与失败

Receiver 创建/恢复前解析当前本地定义，关闭自动加载的未选 MCP / Skill，固定加入 Hub；不得用“只使用这些扩展”的提示词冒充原生限制。不支持动态安全更改时必须新开，保留原生历史不是导入前提。原生加载失败、额外工具/Skill、无法确认全集、缺少 Hub 或版本变化时不准发起新输入，不回退旧工具集。

`receivers.report.workspace.extensions` 为 `{catalog_version,extension_ids,state,error_code}`，外层 generation/request_id 绑定该回执。ready 要求 state=`applied`，目录版本及实际启用 ID 集合等于请求且 error_code=null；不能把请求原样复制就当实际证据。state=`failed` 只允许固定错误码 `unsupported/native_rejected/unconfirmed/catalog_changed/unavailable`；外层工作区同步报告 failed，使用已有安全工作区错误语义，不返回原生错误正文、路径或凭据。

旧代次、旧实例或不匹配所选定义快照的回执不能覆盖新意图；选项失效不自动切到全部。目录变更不偷偷改已应用会话，继续执行前 Receiver 必须核实当前选择，不能让原生自动发现的新文件绕过受管集合。失败回执仍能携带已失效的原选择报告终态，不能被当前删除规则卡在 pending。此功能限制加载的扩展，不是 OS 沙箱。

新增 workspace.extensions 在 null 时不序列化，保证旧请求/幂等 hash 兼容。旧 Hub 不接收新报告字段，旧 Receiver 不被显示为支持。未来兼容不以返回固定成功或空清单代替原生验证。

## 验证边界

隔离 SQLite/认证 HTTP 测试覆盖认证、活租约、CAS、完整集合、重复键、旧回执、换端、撤销、任务目录、忙碌与失败冻结。Receiver 对两个会话不同选择、默认空集合、自动全局来源、重启恢复及每次输入前核查进行验证。WPF 检查统一目录、会话选择与真实回执前状态。原生无模型合成探针与真实模型/桌面联合验收分开记录。

## 统一目录、Hub 托管 Skill 与聊天按需激活（2026-11-28）

1. **能力协商与向后兼容**：
   - `MetaEntries` 新增 `unified_extensions`（`MetaView.entries.unified_extensions`）与 `message_extension_mentions`（`MetaView.entries.message_extension_mentions`），均仅在请求携带 `X-HarnessHub-Unified-Extensions: 1` 时输出；旧客户端与旧 Receiver 仍收到兼容结构，不触犯 `UnmappedMemberHandling.Disallow`。
   - `SharedMcpView` 新增 `enabled`（默认 `true`，通过 `IAdminService.SetSharedMcpEnabledAsync` 切换，行 `version` 递增用于 CAS）与 `definition_version`（规范化定义摘要；仅启停不改变摘要），仅对 opt-in 调用方序列化。
2. **Hub 托管中央 Skill（`shared_skills` / `shared_skill_files`）**：
   - 新增 `IAdminService` CRUD/启停接口（`GetSharedSkillsAsync`、`GetSharedSkillAsync`、`CreateSharedSkillAsync`、`UpdateSharedSkillAsync`、`SetSharedSkillEnabledAsync`、`DeleteSharedSkillAsync`），以及 Receiver 鉴权包下载 `GET /api/v1/receiver-shared-skills/{skillId}/bundle?version=&receiver_instance_id=`。
   - `extension_id` 固定为 `shared-skill-{skillId:N}-v{version}`；上传/导入强制校验相对路径（拒绝路径穿越、绝对路径、符号链接、大小写冲突、缺少 `SKILL.md` 及超限文件/字节数），并计算规范化 `definition_version` SHA-256。严禁自动扫描或上传接收端本地私人 Skill。
   - 桌面设置统一展示并管理 MCP 与 Skill 的新增、编辑、本地文件夹显式导入、启停与删除；新 Hub 下聊天页隐藏旧的每会话 `ExtensionsButton`，旧 Hub 自动降级保留。
3. **聊天 `@` 扩展与按需加载**：
   - 仅已启用的 MCP 与 Skill 进入聊天 `@` 候选面板（独立分组与图标），以结构化 chip 保存并通过 `SendMessageCommand.extension_mentions`（`WhenWritingNull`）提交；服务端核验归属与当前可用状态后存入 `messages.extension_mentions_json`，不唤醒好友，且保留好友/文件/分支 `@` 语义。
   - **零提前加载**：创建、切换启用、同步、启动、重连及打开会话不预装或连接用户 MCP，也不提前下载中央 Skill 正文；系统通信工具照常可用。未显式 `@` 时仅向模型提供轻量元数据目录（无秘密与连接定义），并可通过受控本地控制面 `extension_activate` 绑定当前回合及指定定义摘要登记按需激活（允许一次有界继续，不重投原消息、不代执行外部 MCP 工具，存在活跃后台任务时不强杀）。
   - **本机缓存与会话注册分离**：同定义摘要的缓存复用不等于新会话已注册；新原生会话必须真实挂载并校验。无热加载的端（Codex / Claude Code / DSH ACP）在安全回合边界通过 `close/unsubscribe + resume` 保持历史与原权限模式并更新挂载集合，原生进程内临时授权可能需要再次审批。仅明确无历史的空会话允许换成新的原生会话；停用项允许在飞回合安全收尾，并在下一新回合前拦截/卸载。Codex 0.172.0 与 Claude Code 2.1.319（SDK 0.3.319）已通过合成 MCP/Skill 原生挂载与同 ID 历史恢复检查；Codex 的 `extraRoots` 为进程共享清单，动态模式取已挂载 Skill 根的并集，每线程仍配置所选 Skill。
   - **Antigravity 边界**：不修改全局 `mcp_config.json`；Hub 中央 Skill 通过本地校验后以内容加载方式提供（明确标注“非原生注册”并附相对资源路径）。`agy` 1.5.18 的无模型探针证实每会话 stdio MCP 能注册，但没有确认移除后的安全卸载；因此当前适配器对用户动态 MCP（含 HTTP/env）仍返回 `unsupported`。

## 内置能力 `@` 引用与消息来源标识（2026-12-03）

1. **能力协商与旧端兼容**：
   - `MetaEntries` 新增 `builtin_extension_mentions`（opt-in 请求头 `X-HarnessHub-Builtin-Extensions: 1`），同时约束 `/api/v1/meta`、`/desktop/v1/*` 及 `/api/v1/projects/{projectId}/messages`、`/messages/{messageId}`、`/snapshot`、`/participation/context` 是否序列化 `MessageView.author_kind` 与 `builtin_extension_mentions`；未声明该头的旧桌面与旧严格 `/api/v1` DTO 客户端均不接收新增 JSON 字段，满足 `UnmappedMemberHandling.Disallow`。
   - 连接不支持 `builtin_extension_mentions` 的旧 Hub 时，桌面 `@` 候选不展示内置能力（若面板已展开，能力降级后立即刷新移除）；若草稿中保留了已选内置标签，发送前保留草稿与标签并提示移除或升级 Hub，移除后降级为普通正文发送。
2. **保留内置能力 `@` 身份（`kind = "builtin"`）**：
   - `MessageExtensionMentionInput` / `MessageExtensionMentionView` 在 `"mcp"`、`"skill"` 之外新增保留类型 `"builtin"`（不新增额外 JSON 属性键，旧桌面按既有 `MessageExtensionMentionView` 反序列化并可安全降级展示）。
   - 首批内置网页草稿与作品能力固定标识：`kind = "builtin"`、`id = b17e0001-7e5b-4a8a-9c00-000000000001`、`version = 1`、`extension_id = "builtin-web-artifacts"`、`definition_version = sha256("harnesshub:builtin-web-artifacts:v1")`（小写 hex）；桌面 `@` 面板将其列入独立“内置能力”分组，与团队同名 `SharedSkill`（`kind = "skill"`）在展示、选中 chip 及服务端校验上严格区分，均不唤醒好友。
3. **消息来源分类 `author_kind`**：
   - `MessageView` 与 `message.created` 事件负载新增可空 `author_kind`（`"user"` | `"friend"` | `"system"`；未知或历史未记录行保持 `null` 并省略 JSON 字段），持久化于 `messages.author_kind` 并仅由实际创建消息的入口与认证身份决定：`messages.send` 按已认证主体写入（`author_agent_id` 非空写 `"friend"`，管理员发送写 `"user"`，含任务会话中自动附带 `task_id` 的真实用户消息），调用方填写的合法或特殊前缀 `client_message_id`（如 `resume-stop:...`）不改变来源；服务端合成入口（`ResumeReceiverTurnAsync`、`CommandService.Proposals` 引介消息及 `TaskConversations` 任务通知）显式写入 `"system"`；未由入口明确记录的历史库存行升级后保持 `author_kind = NULL`（未知），绝不按 `client_message_id` 猜测回填。
   - Receiver 请求 `/api/v1/meta` 与 `/api/v1/projects/{projectId}/messages*` 时须显式携带 `X-HarnessHub-Builtin-Extensions: 1` 才能读取 `author_kind`（未携带该头、对接旧 Hub 或遇历史缺字段行时，Receiver 按普通消息照常投递且不建立网页能力执行授权）。接收端消费 `extension_mentions` 时，仅当存在可信 `author_kind == "user"` 时放行，且内置能力不混入团队 `SharedMcp` / `SharedSkill` 目录校验流程。


## Hub 只读扩展管理与本机已安装扩展显式 `@`（2026-12-04）

1. **Hub 转为只读查看各 Receiver 已安装扩展**：
   - Hub 桌面端与服务端移除共享 MCP/Skill 新增、编辑、启停、删除与远程 `SKILL.md` 添加入口及新共享写入路径（`Create/Update/SetEnabled/DeleteSharedMcpAsync`、`Create/Update/SetEnabled/DeleteSharedSkillAsync`、`AddReceiverSkillAsync` 与 `GET /api/v1/receiver-shared-skills/{skillId}/bundle` 统一返回 `UNSUPPORTED_CAPABILITY`）。
   - 数据库表与历史行、历史消息的 `extension_mentions_json` 及各 Receiver 私有配置文件均保留不删；旧共享读接口（`GetSharedMcpsAsync` / `GetSharedSkillsAsync` / `GetReceiverSkillRequestsAsync`）保持只读兼容。
   - `/api/v1/meta` 宣告 `receiver_shared_mcp = false`，保持 `receiver_extensions = true`、`unified_extensions = true`、`message_extension_mentions = true`、`builtin_extension_mentions = true`。
   - `POST /api/v1/receiver-extensions/sync` 继续沿用既有 `catalog.entries`（`extension_id`, `kind`, `definition_version`, `display_name`, `description`，不上传本地路径/命令/env/Skill 正文）；当调用方携带 `include_shared_mcp` 或 `include_unified_extensions` 时返回空数组 `shared_mcp: []`（及 unified 时 `shared_skills: []`），不再读取旧共享表下发，亦不触发旧 Receiver `EXTENSIONS_UNCONFIRMED`。`GET /api/v1/receiver-skill-requests` 同样返回空队列 `requests: []`。
2. **显式 `@` 本机已安装扩展（零新增 wire 字段）**：
   - 保持 `MessageExtensionMentionInput`（4 字段）与 `MessageExtensionMentionView`（6 字段）wire 结构不变，完全兼容旧客户端/旧 Receiver 的 `UnmappedMemberHandling.Disallow`。
   - Receiver 已安装扩展的确定性 `id` 为：`SHA-256("harnesshub:local-extension:v1:" + kind + ":" + extension_id)` 前 16 字节置 RFC 4122 v5 位（`bytes[6] = (bytes[6] & 0x0F) | 0x50`、`bytes[8] = (bytes[8] & 0x3F) | 0x80`）按 big-endian 构 UUID，`version = 1`。
   - 发送本机 `mcp` / `skill` 显式 `@` 时，`MessageExtensionMentionInput` 必须携带明确小写 64-hex `definition_version`；服务端仅在当前会话与目标分支的活跃成员、未归档 Agent、未吊销 Connector 已上报的 `catalog.entries` 中按 `(kind, id, definition_version)` 精确匹配（排除遗留 `shared-mcp-*`/`shared-skill-*`、不按名称匹配、不跨会话/租户、不随机选版）；幂等重放 `SameMentions` 同步校验 `definition_version`。
   - 同一 `(kind, extension_id)` 在不同 Receiver 存在不同 `definition_version` 时，桌面 `@` 面板以接收端名与摘要前缀区分并作为独立候选项呈现；连接旧 Hub（`receiver_shared_mcp == true`）时桌面不发送新语义本地 `@`。`kind = "builtin"`（`builtin-web-artifacts`）路径保持不变。
