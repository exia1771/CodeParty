# 会话级模型与思考级别覆盖（RC4，2026-11-04）

2026-11-07：覆盖、`route_overrides[]`、`effective`、路由回执与 `RequestRouteModelOverrideCommand` 增加可选 `provider`，按 (provider, model_id) 匹配，规则见 [receiver-model-settings.md §Provider](receiver-model-settings.md#provider2026-11-07)。§2 的 `model_override_json` 相应为 `{provider?, model_id, reasoning_effort}`。

2026-11-19 更新桌面预选与 Receiver 生效时机。当前分支路由见 [branch-sessions.md](branch-sessions.md)。

扩展[Receiver模型设置](receiver-model-settings.md)。用户确认：私聊输入框旁切换模型/思考级别**只影响当前会话**，不影响同一好友在群聊或其他会话中的设置。DTO：`shared/HarnessHub.Contracts/Receivers/RouteModelSettingsDtos.cs`，并在`ReceiverModelSettingsSync/View`增量字段。Hub不解释模型ID、不调用模型。

## 1. 决定

| 编号 | 决定 |
| --- | --- |
| RO-1 | 覆盖作用于一条路由=（Project, membership）。目录仍按Connector；好友级desired仍是默认。有效选择=路由覆盖 ?? 好友级desired ?? 原生默认。 |
| RO-2 | 覆盖按会话持久，**跨分支不变**；切换/新建分支或重开原生会话后，新/恢复的原生会话按当前有效选择应用。 |
| RO-3 | 契约允许任意路由（群、私聊、委托scope）；当前界面只在私聊输入框显示选择器。 |
| RO-4 | 清除覆盖=路由重新继承好友级设置。修改好友级设置不影响已覆盖的路由。 |
| RO-5 | 应用时机、忙碌延后、失败语义、无回落与receiver-model-settings一致；仅桌面可写，不映射HTTP/MCP。 |

## 2. 存储与意图

- `project_members`增加`model_route_revision`（long，初始0）、`model_override_json`（可空：`{model_id, reasoning_effort}`）、`model_route_receipt_json`（可空）。
- 每次设置或清除`model_route_revision`+1（与好友级一致：每个新请求都+1，即使值相同）；设置新值清除旧路由回执。
- 选定参与端变化（`SelectParticipationConnector`换端）、成员移出/重邀：覆盖与回执清空、revision保留单调（换端时+1）。目录变化：覆盖保留，不回落，Receiver报`catalog_changed`。
- 路由的会话代次变化（新开原生会话、分支新建/切换）时清除该路由回执（覆盖保留），直到Receiver对新原生会话重新确认。

## 3. Receiver同步通道扩展

`meta.entries.receiver_route_model_overrides=true`协商。旧端不发新字段，旧Hub不接收（新字段带上即严格JSON 422）。

请求`ReceiverModelSettingsSync`新增（均空时省略，保持旧请求不变）：

- `supports_route_overrides: true`：本实例实现本契约。Hub在Connector模型设置行记录声明它的实例；换实例未声明则视为不支持。
- `route_receipts`：0–200条`RouteModelReceipt`，只发自上次成功同步以来变化的路由；同一请求内`(project_id, membership_id)`重复→422（`field=route_receipts[i]`）。需`supports_route_overrides=true`，否则422。

响应`ReceiverModelSettingsView`新增`route_overrides`：仅当本实例声明支持时返回；列出本Connector作为**当前选定参与端**、成员未归档的所有`model_route_revision>0`路由（`model_id`为null表示已清除、继承）。revision=0的路由不列出，即继承。Receiver每次同步以响应为准，重启后仍取Hub持久意图，不得以本机默认覆盖。

Hub 保存或清除会话设置时会写入 `receiver.model_override_requested`，包含 `membership_id`、`branch_id` 和 `revision`，无收件人。现有接收端工作区事件快照可附带可选的 `model_settings_version`。它代表当前接收端可见的模型设置版本，变化时立即读取模型设置同步端点。接收端仍保留定时同步，以便兼容旧 Hub 或事件流暂时断开。

匹配当前会话与版本的回执有变化时，Hub 会写入 `receiver.model_override_updated`。事件仅携带 `membership_id` 和 `branch_id`，无收件人。桌面收到后重读对应会话的设置，包括选择器已经关闭的情况。

开启新的原生会话设置操作前，接收端通过同一同步端点重新读取会话覆盖，并可提交 `applying`。如果响应已经包含更新的覆盖版本，接收端放弃尚未开始的旧切换并处理最新设置。重复应用当前会话已经确认的相同配置，可以直接确认新版本。

### 3.1 路由回执校验

| 条件 | 处理 |
| --- | --- |
| 路由不存在、本Connector非选定端、成员已移出 | 忽略该条（不报错），其余照常 |
| `route_revision`<当前 | 忽略（旧回执） |
| `route_revision`>当前 | 422 |
| 当前为覆盖 | `model_id/reasoning_effort`必须等于覆盖，`connector_revision`必须为null |
| 当前为继承且好友级desired存在 | `connector_revision`必须等于当前desired.revision（更小则忽略，更大422），模型/级别等于desired |
| 当前为继承且无desired | `connector_revision`与`model_id`为null（原生默认） |
| state | `pending/deferred/applying/applied/failed`；failed必须带`unsupported/native_rejected/unconfirmed/catalog_changed/unavailable`之一，其他状态不得带error_code |

回执绑定当前活实例（与同步同实例）；新实例的旧回执不沿用。每路由只存最新匹配回执。

### 3.2 好友级回执口径

好友级`receipt.applied_routes/pending_routes`与`applied`判定**只统计继承路由**；有覆盖的路由由各自路由回执表示，不阻止好友级applied。所有路由都有覆盖时好友级为pending（0/0）。

## 4. 桌面读取与请求

- `IAdminService.GetRouteModelSettingsAsync(projectId, membershipId)`→`RouteModelSettingsView`：catalog（Connector当前目录）、connector_desired、route_revision、override、effective（source=`override`/`connector`/`native_default`）、receipt（仅当与当前有效意图匹配：route_revision相同，继承时connector_revision也相同）、online、supported。无选定端时connector_id=null、supported=false。
- `IAdminService.RequestRouteModelOverrideAsync(projectId, RequestRouteModelOverrideCommand, options)`：
  - `membership_id`属于本Project且未归档，`expected_connector_id`等于当前选定端，否则409 `PARTICIPATION_CONFLICT`/404。
  - 设置：需目录存在、实例在线且声明支持（不支持422 `UNSUPPORTED_CAPABILITY`；离线/无目录409 `RESOURCE_BUSY`）；`expected_catalog_version`、`expected_route_revision`不符409 `VERSION_CONFLICT`；模型/级别不在目录422 `VALIDATION_ERROR`。
  - 清除（`model_id=null`且`reasoning_effort=null`）：只校验成员/端/`expected_route_revision`，离线也允许（Receiver下次同步后继承）；`model_id=null`而带级别→422。
  - 现有admin幂等管线；同键同请求返回首次结果。不可映射远程管理。
- 群聊和私聊的模型选择器按当前分支保留每位好友的草稿。按 Esc 退出选择器会丢弃本次所有好友的草稿，不影响已提交的切换。子菜单打开时，Esc 先关闭子菜单。点击外部、失焦或以其他方式关闭时，分别校验和提交改动。未编辑的好友不提交。保存失败时恢复原选择，在会话输入区提示对应好友和失败原因。迟到的结果不得覆盖其他分支或接收端的选择。
- 保存成功后仍以 Receiver 回执为准。变更模型或思考级别时等本轮及相关工作结束。Codex 单独变更速度时可以在忙碌中确认，匹配的 `applied` 回执表示后续新回合将使用该速度。选择器里的闪电表示所选速度，活动列表里的闪电只表示已经确认的速度。

## 5. Receiver应用

- 每路由的目标=覆盖 ?? 好友级desired；跟踪`(route_revision, connector_revision)`与当前原生会话标识，任一变化即重新应用。
- 空闲会话应用后校验原生确认。DSH 在原会话调用 `session/set_config_option`，Codex 通过 `thread/resume` 或 `thread/start` 应用。
- 对已初始化的会话，Receiver 等待该好友的运行、等待审批、可处理的排队工作、后台任务和续跑，再应用会话级覆盖。未结清时报告 `deferred`，并用当前原生设置处理已有工作。当前模型已确认失败的独立会话保留自己的队列，其他会话继续处理各自可执行的工作。
- 未初始化的会话在首次输入前配置。即使原生会话已就绪并确认过默认模型，只要本次打开或恢复后尚未提交首个输入，也必须先确认最新覆盖，不能让首条排队消息沿用旧模型。独立原生线程可以在该好友的其他线程忙碌时应用自己的设置。同一原生线程的回合和配置操作保持隔离。
- 原生确认后保留已应用状态，Hub 状态与回执在出现暂时性上报故障时重试。原生应用失败时报告失败回执，受影响会话的后续输入等待恢复。
- 新开、恢复（分支切换）或重开的原生会话在首个prompt前按当前目标应用并重新回执。
- 不重置工作区、不清聊天历史、不隐式撤销审批；无法继续时如实报告，不声称回滚。

### 同步模型目录

接收端启动时在后台上报模型目录，运行中重新读取已保存的配置并上报目录变更。网页导入先写入草稿，保存设置后接收端才会读到更新。Hub 按 Connector 将目录持久化到租户数据库。使用同一 Connector 的好友资料、会话和分支[共享目录与有效期](receiver-model-settings.md#好友资料与会话选择器共享目录)，打开选择器时优先使用有效目录，手动刷新可跳过 Hub 缓存。

桌面通过 `RefreshRouteModelCatalogAsync` 请求当前好友的接收端刷新。Hub 在该接收端的 workspace intents 中发送 `model_catalog_refresh_id`。接收端读取已保存的目录，并通过模型同步接口提交 `catalog_refresh`，其中包含请求 ID 和读取是否成功。目录同步和原生会话应用独立进行。配置读取失败时保留上次有效目录。Hub 验证租约并提交目录后，返回当前分支的模型视图。

## 6. 验证

| 方 | 必测 |
| --- | --- |
| 服务端 | 协商与旧请求哈希不变；声明支持/换实例；route_overrides只含选定端路由；回执各组合校验、重复/超200/旧/未来；好友级回执只计继承路由；CAS/幂等/离线清除；换端清空；代次变化清回执；跨会话（同好友群/私聊）互不影响。 |
| Receiver | 继承→覆盖→清除切换；好友级变化不影响覆盖路由；忙碌deferred；多路由；独立线程配置和失败队列隔离；原生确认后的上报重试；新开/恢复会话前重应用；目录变化catalog_changed不回落；重启取持久意图；旧Hub不发新字段。 |
| 客户端 | 私聊输入框发送键旁选择器（模型/级别联动、来源标签、待应用/延后/失败、恢复好友设置）；离线/不支持禁用并说明；切换会话迟到隔离；键盘/UIA/窄窗/高对比度。真实模型验收另记。 |


## 2026-11-04 群聊模型入口

群聊消息头像与成员面板的右键菜单打开同一模型选择窗口，并预选对应好友。应用目标由当前项目、成员和分支确定，继续使用目录校验、版本比较和 Receiver 回执。

## 分支速度覆盖（2026-11-19）

`RequestRouteModelOverrideCommand` 和已保存的覆盖可带 `service_tier`。当前目录需支持所选 `(provider, model_id, reasoning_effort)` 与速度。`default` 明确选择 Standard，缺省继承 Receiver 或原生默认速度。清除整项覆盖时省略速度。目录能力及版本见[模型速度](receiver-model-settings.md#模型速度2026-11-19)。

建会话时若有[新会话默认速度](receiver-model-settings.md#新会话默认速度)，初始分支使用版本 1 的普通路由覆盖，并等待原生确认。此后调整默认速度不会改写该分支，用户仍可单独切换或清除分支覆盖。

Codex 普通好友和分支克隆在已加载会话的 Provider、模型和思考级别不变时，可直接更新该分支的速度。无需等待当前回合、排队输入、后台任务或其他分支空闲，也不关闭、恢复或替换原生线程。已开始的回合（含 `turn/steer` 追加输入）保持原速度；从下一次 `turn/start` 起按最新选择发送 `serviceTierForTurn`。同时变更模型、Provider 或思考级别仍按原有空闲切换处理。

回执带上与当前意图一致的 `service_tier`，其中 `applied` 还需目录继续支持该速度。资格被撤回后保留覆盖，旧生效回执失效，支持此能力的 Receiver 可报 `catalog_changed`。旧 Receiver 的同步响应略过带显式速度的覆盖，针对这些覆盖的旧格式回执被忽略。更换回支持速度的 Receiver 后重新确认。

桌面选择器显示原生目录中可选的速度。继承原生默认且没有显式模型时，速度与模型、思考级别使用同一个已匹配的目录项；当前会话上报优先，未启动或未上报时预览缓存的接收端默认模型。只有目录项声明额外速度才显示闪电按钮，预览不创建覆盖、不标记已生效。点击闪电按钮直接轮换速度草稿，保存时一次提交该好友的模型、思考级别和速度，按 Esc 退出时一起丢弃。仅修改速度后轮换回原有默认速度不留下草稿。悬停说明按认证方式和模型显示可核实的速度与用量费率。

远程桌面通过 `X-HarnessHub-Model-Service-Tiers: 1` 读取速度元数据和意图。未带该标头的严格旧桌面客户端继续读取原有结构，目录版本保留用于比较和提交。

## 未启动分支与忙碌切换

桌面通过 `X-HarnessHub-Route-Model-Session: 1` 读取 `session_active` 和 `receiver_busy`。前者表示当前分支有原生会话，后者来自所选 Receiver 已确认的活跃回合、队列或后台工作，可跨分支和会话。未带标头时省略这两个字段。旧服务不返回 `session_active` 时，桌面沿用已加载的分支会话列表处理未开启或已关闭的会话。

桌面通过 `X-HarnessHub-Route-Model-Applied: 1` 读取 `applied_receipt`，用于在存在延后/待生效模型切换时保留当前活跃会话实际正在运行的已生效配置；未带标头时省略该字段。在切换尚未开始（非 `applying`）前，若用户重新切回当前活跃会话已生效的同一配置，Hub 推进 `route_revision` 并立即恢复 `applied` 回执，Receiver 在忙碌状态下命中相同原生配置也会直接确认新版本而不再排期切换；若改选其他模型，则按最后一次提交的最新版本在完全空闲后生效。

未启动或已关闭的分支可以保存模型覆盖。写入成功后桌面保留选择，等待会话启动。Receiver 在首个输入前读取并应用最新覆盖，原生确认后才上报 `applied`。已有工作的 Receiver 保留正在使用的模型，待活跃回合、已排队工作及后台工作结束后应用最新覆盖。
