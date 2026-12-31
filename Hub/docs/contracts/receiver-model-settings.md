# Receiver模型设置（RC3，2026-10-31）

2026-11-07扩展：可选 `provider`（meta `receiver_model_providers`），模型身份改为 (provider, model_id)，见文末 §Provider。不带 provider 时本页其余规则与哈希完全不变。

2026-11-04扩展：[会话级覆盖](receiver-route-model-settings.md)（meta `receiver_route_model_overrides`）。有覆盖的路由不再计入本页好友级回执的applied/pending数量；本页其余规则不变。

用户确认：Receiver每实例配置多个不透明model_id，每个模型勾选允许提供给Hub的多个思考级别；Hub好友设置单选一个模型/级别，对该Connector全部会话生效。忙碌回合/审批/工作区切换不取消，在当前回复结束后、下一轮开始前应用。Hub不解释厂商模型ID、不调用模型。

## 兼容与控制通道

`meta.entries.receiver_model_settings=true`协商。旧端不调用，桌面显示未提供；旧Hub不接收新字段。独立Connector token认证`POST /api/v1/receiver-model-settings/sync`，不映射MCP，不要求project或已有会话。请求`ReceiverModelSettingsSync`先复用receivers.renew取得现有ReceiverLease；服务端重验当前未撤销Connector/好友/凭据及实例持有活租约，其他实例/过期租约403或409。实例级同步不消耗已有report/renew seq，也不延长租约。

### 按需目录与配置读取

Receiver 用 `X-HarnessHub-Receiver-Model-Settings-Intent-Read: 1` 请求 meta。当 `meta.entries.receiver_model_settings_intent_read=true`，Receiver 可在持有活租约时调用 `GET /api/v1/receiver-model-settings/intent?receiver_instance_id=<uuid>` 读当前目标。响应包含 `connector_id`、当前 `receiver_instance_id`、`revision`、`desired`。按能力可附 `supports_branch_overrides=true` 请求 `route_overrides`；支持速度时再附 `supports_service_tiers=true`。省略这些参数视为不支持，对路由和速度配置沿用同步接口的投影规则。没有已发布目录也能读取，未设置好友级覆盖时 `desired` 为空。读取不发布目录或回执，不变更租约、目录或配置。

在相同能力下，`POST /api/v1/receiver-model-settings/sync` 可省略 `catalog`，沿用已发布目录校验回执，保留其版本、选项和速度数据。尚无已发布目录时可用空目录保存新观察到的默认模型。省略目录时可用顶层 `native_default` 报告默认证据，完整目录仍在 `catalog.native_default` 内报告。成功的显式目录刷新附完整目录。旧 Hub 继续使用原同步格式。

新克隆的接收端有独立的模型目录。对带显式速度（含 `default`）的会话，Receiver 等待原生速度查询完成后再报告结果，提交 `applied` 回执时在同一请求中附上已核实的目录，供 Hub 校验。若 Hub 拒收一批路由回执，去掉回执后的同步成功只确认其余字段，后续同步仍需报告尚未送达的回执。

### 接收端默认模型缓存

当 `meta.entries.receiver_native_model_defaults=true`，Receiver 可在 `catalog.native_default` 上报 `{model_id, provider?, reasoning_effort}`。该值独立于可选目录及其版本哈希，也独立于好友/分支覆盖与生效回执。首次连接启动后台原生默认读取（无需已有会话，不提交模型输入）；以后在取得新的默认证据时同步，包含刷新目录或确认新的未覆盖原生会话。禁止用已覆盖会话的运行模型冒充默认值。

Hub 按 Connector 持久缓存最近一次已知默认值，缺省字段或探测失败不删除缓存；新值覆盖旧值。桌面通过 `X-HarnessHub-Native-Model-Defaults: 1` 协商读取，旧桌面不接收该字段。未启动/未上报会话可预览缓存默认模型及级别，但不标记已生效、不自动创建覆盖；当前会话上报优先，显式分支或好友级设置优先于缓存。

body：`{receiver_instance_id,catalog:{version,models:[{model_id,reasoning_efforts:[]}]},receipt?}`。catalog.version是规范化目录的SHA256小写hex，model_id 1–512字符，最多32模型，级别最多16项、每项0–64字符；空级别为原生提供方默认，空列表表示无可调级别，对应选择null。拒绝重复模型/级别、控制字符、无效Unicode、非法空模型，目录顺序不作为含义；服务端验证版本与实际内容一致。无目录时models可空，关闭Hub可选入口。目录仅含配置元数据，不含密钥/路径/Prompt。

哈希规范：model_id和每模型的efforts都以ordinal（UTF-16码元）排序，不trim原生值。规范串以`receiver-model-settings-v1\n`开头，再附`模型数:`；每模型附`model_id的UTF8字节数:model_id级别数:`，每级别附`级别的UTF8字节数:级别`，对整个串的UTF8字节求SHA256小写hex。无自由分隔符或JSON编码差异。

响应`ReceiverModelSettingsView`：connector_id、receiver_instance_id、catalog、revision、desired、receipt、online。desired为`{revision,model_id,reasoning_effort}`或null。Receiver每次同步取当前意图，重启后仍取Hub持久意图，不能把本机默认反向覆盖用户选择。与现有工作区代次独立，不修改cutoff或聊天历史。

## 桌面请求与并发

仅本机IAdminService.GetReceiverModelSettingsAsync(connectorId)与RequestReceiverModelSettingsAsync(connectorId,command,options)，无远程管理路由。固定显式ConnectorId，不用“最近在线”猜写入目标。请求比较expected_catalog_version与expected_revision，目录/版本冲突409；模型与级别不属于该目录422；未提供目录或过期离线不允许提交。幂等键复用现有admin命令管线，同键相同请求返回首次意图；实际权限/撤销仍需重验。

提交模型或思考级别时 revision 单调 +1，清除旧回执，仅显示待应用；目录变化保持desired以便显式失败/重新选择，不回落本机默认，也不能将新目录下的未知旧选择发给原生。新实例的旧回执不能沿用为已生效。

## 应用与回执

receipt绑定当前活实例和revision且model/effort匹配desired；旧revision回执忽略，未来revision拒绝。state为`pending/deferred/applying/applied/failed`，applied_routes/pending_routes为0–10000。只有至少一个原生会话实际确认，所有当前会话都确认且pending_routes=0时才能applied。无会话为pending（0/0，等待首次会话）；忙碌为deferred；部分应用有已完成/等待数量，不伪装原子成功。失败error_code仅`unsupported/native_rejected/unconfirmed/catalog_changed/unavailable`，不得带原生错误正文。

Receiver每会话跟踪revision。空闲会话应用并校验原生回执，忙碌会话下一轮前优先应用，新增会话从当前desired创建并确认；任何失败不准在该路由以旧配置开启新prompt。模型切换保留已有原生历史（DSH原会话set_config_option、Codex空闲thread/resume），不重置工作区、不隐式撤销审批。原生应用失败不转换成workspace失败终态；修正后新revision可重试。原生无法继续时据实报告，不能声称已回滚。

## 验证

隔离SQLite/HTTP覆盖鉴权、活租约、跨实例/好友、无路由目录、目录哈希、CAS、幂等、旧回执、撤销与重启。接收端覆盖多会话部分/忙碌、无会话、新会话、重复/旧意图、原生拒绝、未知目录和不回落；WPF覆盖模型级别联动、目标切换与迟到完成隔离、真实回执前状态。真实模型/桌面验收与离线夹具分开记录。

## Provider（2026-11-07）

用户要求：“因为有的 harness 可以输入 provider 或者其它的，所以切换模型的时候带上 provider，没有就不显示”。

- **协商**：`meta.entries.receiver_model_providers=true` 后 Receiver 才可发送 `provider`；旧 Hub 不发布时新 Receiver 移除该字段（旧 Hub 严格 JSON 会 422）。旧 Receiver 不发，行为与此前完全一致。
- **身份**：目录项 `{provider?, model_id, reasoning_efforts}`；`provider` 缺省或 null 表示“没有 provider”，出现时 1–128 字符、非空白、无控制符、有效 Unicode。**(provider, model_id) 成对唯一**：同一 model_id 可挂在不同 provider 下，也可同时有一个无 provider 的项；三者是不同模型。
- **切换带上 provider**：`RequestReceiverModelSettingsCommand`、`RequestRouteModelOverrideCommand` 可带 `provider`；Hub 按 (provider, model_id, effort) 在当前目录中精确匹配，缺 provider 不会匹配到带 provider 的项（422）。`desired`、`route_overrides[]`、`RouteModelSettingsView.override/effective` 原样带回 provider，Receiver 据此选择原生 provider。清除会话覆盖时 provider 也必须为 null。
- **回执**：好友级 `receipt` 与 `route_receipts[]` 的 `provider` 必须与对应意图一致，否则 422；原生默认（无选择）不得带 provider。
- **哈希**：目录里没有任何 provider 时仍是 `receiver-model-settings-v1`，结果与此前逐字节相同。只要有一项带 provider，改用 `receiver-model-settings-v2\n`：模型按“无 provider 在前、再按 provider、再按 model_id”（均 ordinal）排序，每个模型先附 `provider的UTF8字节数:provider`（无 provider 写 `0:`，provider 不允许为空所以无歧义），其余与 v1 相同。Receiver 必须用同样规则计算 `catalog.version`。
- **兼容**：所有新字段为 null 时不写出，已存 JSON 与 admin 幂等哈希不变；无数据库迁移。
- **桌面显示**：有 provider 时一律显示为“provider · model”（好友设置下拉、私聊模型药丸与菜单、头像右键模型菜单、“已请求”、运行信息与执行详情的模型名），没有就只显示模型名，不显示空 provider 或占位。
- **验证**：`server/tests/HarnessHub.Server.Tests/ReceiverModelProviderTests.cs`（同名多 provider、缺 / 错 provider、回执匹配、v1 不变、v2 独立实现、非法 provider、会话覆盖与清除）；`client/tests/ChatChrome.Checks/ModelProviderChecks.cs`（`--member-model-only`）。

## 模型速度（2026-11-19）

Hub 通过 `meta.entries.receiver_model_service_tiers` 公布此能力。支持会话速度的 Receiver 在同步时发送 `supports_service_tiers=true`，同时声明分支路由覆盖。在公告缺省时按已有目录和回执格式同步。

- 目录项可带 `service_tiers`，包含原生确认可供该模型使用的额外速度 `fast` 和 `ultrafast`。标准速度 `default` 随额外速度一并可选。可选的 `default_service_tier` 表示该模型继承 Receiver 或原生设置时默认使用的速度。
- 目录可带 `speed_billing`，只接受 `chatgpt` 或 `api`。由接收端根据原生认证方式报告，缺省表示未知。模型可用速度由接收端根据原生目录及工作区权限确定。
- 带速度元数据的目录以 `receiver-model-settings-v3\n` 开头。`part` 指 UTF-8 字节数、冒号和原始值。前缀后依次附 `part(speed_billing 或空串)`、模型数和冒号。模型按 v2 的顺序处理，每个模型写 `part(provider 或空串)`、`part(model_id)`、级别数和冒号、每个排序后的级别 `part`，再写额外速度数和冒号、每个按 ordinal 排序的速度 `part`、`part(default_service_tier 或空串)`。SHA256 的输出沿用小写十六进制，旧目录沿用 v1/v2。
- 好友级 `desired` 仅含模型和思考级别。速度意图只进入[分支路由覆盖](receiver-route-model-settings.md#分支速度覆盖2026-11-19)。

### 好友资料与会话选择器共享目录

启用意图读取的接收端首次连接后，在后台用已加载的模型列表准备目录，无需会话，首条消息不等待。发现已保存的模型列表变化、Hub 实例切换或收到 Codex 账号变更通知时重新发布。Codex 的默认模型与加速能力探测共享 15 秒的原生模型列表缓存，账号变化使其失效。会话创建和重配置仍独立校验模型。

Hub 按 Connector 保存一份目录。桌面通过 `X-HarnessHub-Receiver-Model-Catalog-Refresh: 1` 协商 `receiver_model_catalog_refresh`。当前在线实例成功发布完整目录后 60 秒内，好友资料和会话选择器的读取结果可带 `catalog_fresh: true`。该标记仅在当前 Hub 进程生效，与安装、接收端实例、凭证、目录版本和加速声明匹配。只上报默认值或回执不会延长有效期。旧桌面及接收端响应不含该字段。

好友资料用 `GetReceiverModelSettingsAsync` 读取快照，会话选择器打开时用 `GetRouteModelSettingsAsync` 重新检查当前分支快照。命中有效目录时无需唤醒接收端。过期或缺失时分别通过 `RefreshReceiverModelCatalogAsync(connectorId)` 和 `RefreshRouteModelCatalogAsync` 请求刷新。手动刷新跳过 Hub 的有效期检查，定时轮询只读快照。未协商共享目录时，好友页仅查询原快照，会话选择器沿用原按需刷新逻辑。

刷新与会话选择器共用当前租约的 `model_catalog_refresh_id`。接收端读取原生默认值和允许的速度档位后再确认目录。切换好友、接收端或连接时丢弃旧响应。目录声明加速档位时显示按钮，无法保存时禁用并提示原因。

### 新会话默认速度

好友资料可以为默认接收端保存新会话速度。没有指定默认端时，仅在好友有一个可用的已配对端时允许保存。已撤销或待配对的端不计入数量。该偏好按 Connector 保存，切换默认端不会把偏好转移到其他端。

- 桌面同时携带 `X-HarnessHub-Model-Service-Tiers: 1` 与 `X-HarnessHub-New-Conversation-Service-Tier: 1`。当前实例同步声明分支和速度支持后，`GetReceiverModelSettingsAsync` 返回独立的 `new_conversation_service_tier_revision`，初值为 0。缺少版本时客户端关闭编辑。已保存速度为 `new_conversation_service_tier`，缺省时沿用原生默认速度。旧桌面和 Receiver 同步响应均不附加这两个字段。
- `RequestReceiverModelSettingsAsync` 沿用在线、目录、好友模型版本和幂等校验。修改速度须带 `expected_new_conversation_service_tier_revision`，保存后速度版本加一。可传 `default`、`fast` 或 `ultrafast`，指定版本并省略速度会恢复原生默认。两个字段都缺省时保留原偏好。
- 单改速度时发送 `model_id: null`，`provider` 和 `reasoning_effort` 均为空，保留好友模型版本、意图及回执。明确同时更改模型时在同一事务保存两项。显式速度须匹配已选模型，未选时使用可与目录匹配的 `native_default`。模型不明、思考级别无法匹配或速度不可用时拒绝保存。
- 仅在新建群聊或首次创建已选端的私聊时，按建会话当时的模型、思考级别及速度为初始分支写入一条[分支覆盖](receiver-route-model-settings.md#分支速度覆盖2026-11-19)。接收端不再是默认或唯一端、同步目录所属实例或安装 ID 与租约不符、目录不再支持该组合时，跳过初始化。打开已有会话、重建原生线程、切换接收端、邀请成员或增加分支均不追补。保存偏好不代表应用成功，仍由 Receiver 在首条输入前确认分支覆盖。
