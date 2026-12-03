# 好友接收端与会话路由

## 好友配对

在目标机器创建接收端实例，再从「好友编辑 → 接收端 → 生成配对 Token」取得该实例的一次性展示的凭据。每次签发创建一个待连接的接入端，初始项目授权为空。将 Token 填入接收端并启动，接收端就绪后上报名称和默认工作区。好友页刷新后可查看接入端，只有在线端可以用于新群。

接收端用 `X-HarnessHub-Receiver-Group-Workflows: 1` 读取 `GET /api/v1/meta`。在 `entries.receiver_endpoint_profiles` 开启时调用 `POST /api/v1/receiver-endpoint/sync`。请求使用接入端 Bearer Token，并提交 `installation_id`、`receiver_instance_id`、`profile` 和可选 `receipt`。Hub 核对租约与对应实例，并将首次成功注册的安装 ID 与该接入端绑定。更换安装时重新生成一把配对 Token。

`profile` 包含 `display_name`、`default_workspace`、`path_kind`（`windows` 或 `posix`）和最多 16 个绝对目录 `browse_roots`。Windows 可附带 `device_fingerprint`，即固定前缀 `harnesshub-workspace-device-v1\n` 加上去空格、转小写的 MachineGuid 所得的十六进制 SHA-256。桌面用相同算法识别同一 Windows 文件系统，WSL 通过接收端浏览。

## 建群选端与目录

客户端用 `CreateProjectWithInvitesCommand.LockReceivers` 创建群，按成员提交接入端 ID 和可选 `workspace_path`。同机 Windows 行可以使用底部本地默认目录，逐行指定的目录优先。远端空目录继承该接收端的默认工作区。选定端和初始工作区按成员持久化，后续分支沿用相同接入端；只有在线端可用于邀请。默认私聊条目由普通群入口取代，已有私聊按原项目和分支访问。

桌面管理员在创建前可通过 `BrowseReceiverDirectoriesAsync` 选择远端目录。Hub 最多等待 12 秒，绑定选中的接入端、安装 ID 和当前租约实例。选中的绝对目录随后作为对应成员的工作区意图交回接收端。目录选择只返回单层目录名，最多 500 项，禁止读取文件内容及访问接入端私有状态目录。

桌面与接入端通过 `X-HarnessHub-Receiver-Directory-V2: 1` 请求新增能力。

- `receiver_directory_absolute` 开启时，支持新版浏览的接入端在 `profile` 中上报 `supports_absolute_browse: true`。桌面用 `absolute_path` 查询接入端运行账号可访问的目录，并将 `root` 和 `relative_path` 留空。接入端将请求路径规范化，回传 `canonical_path`，每个子项的 `relative_path` 只包含单层目录名。目录快捷入口可以来自已发布根；绝对路径不受这些根限制。旧接入端收到绝对查询时由 Hub 返回 `browse_unsupported`，继续支持已公布根和相对路径。旧模式仍禁止根外路径。
- `receiver_endpoint_wait` 开启时，空闲接入端可以在同步请求中传 `wait_ms`，上限 8000 毫秒。Hub 核实身份、释放数据库会话，再等待同一个租约实例的新目录浏览或核对请求，请求入队时立即唤醒。回执同步立即返回。未发送此字段的接入端继续定期查询。

已认证好友消息保存发送时的接收端名称。成员状态卡读取对应分支、接入端和会话代次的运行摘要，在当前缺少实时数据时显示上次上报时间与数据。

新桌面用 `X-HarnessHub-Receiver-Group-Workflows: 1` 协商新增响应字段。旧桌面收到原有响应结构。

## 既有会话路由

「会话接收端」由群成员或私聊好友的菜单打开。每个会话里的好友成员记录独立保存手动或自动设置。工作区来自当前会话分支，未指定时继承群目录。为新接入端登记本机目录时，使用接收端能访问的 Windows 盘符或 UNC 绝对路径。同一个好友若在一个群的不同分支间换到另一台机器，群内该好友会在空闲后切换接入端并重新打开分支原生会话。

自动模式在定向投递前核对本租户给该好友登记的目录范围和接收端租约。目录匹配按 Windows 路径分段，子目录匹配根目录，同前缀的相邻目录不匹配。唯一在线匹配时选用该端。`workspace_required`、`no_match`、`offline` 或 `ambiguous` 阻止定向投递，桌面可以查看原因或手动指定。已开启自动的路由不会将新文件夹的路径发给不匹配的旧端。

桌面 API 为 `GetConversationReceiverAsync` 和 `SetConversationReceiverAsync`，由 `conversation_receiver_routing` 能力标识。写入核对成员 ID、会话分支和设置 revision，校验端点归属、当前工作、接入授权及会话状态。更换接入端时撤销原端在此会话的项目授权、关闭该端的原生会话并重置该成员历史分支会话代次。新端收到新输入时开启新代次并使用新的历史截止序号。Hub 聊天历史由原会话承载。

- 桌面携带 `X-HarnessHub-Conversation-Receiver-Workspaces: 1` 时，Hub 在 `meta.entries.conversation_receiver_workspaces` 中宣告支持，且 `ConversationReceiverView` 额外返回 `branch_workspace_path` 与 `connector_workspaces`（严格按分支隔离，不外泄到其他分支；若分支已有显式路径，不得被隐式 `Guid.Empty` 默认值覆盖）。`SetConversationReceiverCommand` 与 `OpenDirectConversationCommand` 仅在 `meta.entries.conversation_receiver_workspaces` 开启时提交可选 `workspace_path` / `use_default_workspace`（自动模式或与默认目录冲突的组合由 Hub 拒绝）；连接旧版 Hub 时新桌面隐藏选径 UI 并省略这些请求字段以兼容严格反序列化。未携带该协议头的旧桌面不接收 `conversation_receiver_workspaces` 与新增响应字段。私聊切端在无映射时默认使用目标端登记的 `default_workspace`（不可用时拒绝而非无限排队）；非锁定群聊保留群/分支共享目录与其余成员目录，当目标端路径格式、可读根或设备指纹与共享目录不兼容且无既有映射时返回 `workspace_selection_required`，要求为该成员明确选目录。

## 好友默认接收端（2026-12-03）

- **能力协商与兼容**：
  - 请求头 `X-HarnessHub-Friend-Default-Connector: 1`（`DesktopProtocol.FriendDefaultConnectorHeader`）；新版桌面在 `RemoteServiceFactory` 请求头中统一携带。
  - `/desktop/v1/connection` 与 `/api/v1/meta` 仅在请求携带该头时返回 `meta.entries.friend_default_connector: true`（`MetaEntriesView.FriendDefaultConnector`，`WhenWritingDefault`）。
  - 未携带该头的旧桌面或旧 HTTP 调用方不收到 `friend_default_connector`；所有 `/desktop/v1/rpc/{service}` 响应（含嵌套 `AgentAdminView`）对未携带该头的连接自动剥离 `AgentAdminView.default_connector_id`，确保严格反序列化的旧客户端不受影响。普通好友 Connector HTTP / MCP 不暴露该字段。
  - 新桌面连接未宣告 `meta.entries.friend_default_connector` 的旧版 Hub 时，编辑好友其余字段仍照常可用并省略 `UpdateAgentCommand.default_connector_id`；尝试设置或清除默认接收端会在桌面端拦截并提示升级 Hub，不向旧服务发送未识别字段。
- **字段与持久化（迁移 `AddAgentDefaultConnector`）**：
  - `AgentAdminView.default_connector_id`（`Guid?`，`WhenWritingNull`）：返回当前好友已配置的默认接收端 ID，未设置时省略或为 null。
  - `UpdateAgentCommand.default_connector_id`（`Guid?`，`WhenWritingNull`）：省略时保持原默认接收端不变（改名、改角色/权限或开关思考等操作不覆盖默认值）；传入非空 `Guid` 为设置目标默认接入端；传入 `Guid.Empty`（`00000000-0000-0000-0000-000000000000`）为显式清除默认设置。
- **校验与撤销联动（`AdminService`）**：
  - 目标接入端必须归属该好友（否则 `422 VALIDATION_ERROR`，`field=default_connector_id`）。
  - 已归档好友（含同命令置 `archived=true`）、已撤销接入端，以及尚未完成配对绑定 `installation_id` 的待配对接入端，均拒绝设为默认接收端并返回 `422 INVALID_TRANSITION`。
  - `RevokeConnectorAsync` 删除/撤销某接入端时，若它正被所属好友设为默认接收端，在同一写事务内自动清空 `Agent.DefaultConnectorId`。
- **客户端默认值消费**：
  - 好友编辑（接收端与模型设置）、建群选端、打开私聊选端及“会话接收端”弹窗优先预选好友 `default_connector_id`；模型设置页切换或应用默认接收端时按该端实时上报的 `NativeDefault` 加载默认模型与思考级别，未上报时留空等待，不伪造默认值。
