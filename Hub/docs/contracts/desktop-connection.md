# 独立服务与桌面连接

2026-11-08 Exia 授权拆分，最终确认每电脑独立租户，服务端可持久化完整数据，同步仅预留且不实施。此架构取代单进程与无租户的全局管理令牌方案。业务 DTO / contract_version 保持；网关认证和存储布局见 [租户隔离](tenant-isolation.md)，旧根数据库不会自动导入。

## 客户端显式 HTTP 代理（2026-11-08）

`DesktopConnectionOptions.Proxy` 使用 `DesktopProxyOptions`，默认 Direct，不读取系统或环境代理；Http 模式使用显式 `http://主机:端口`，不接受账号密码、SOCKS、路径或参数。统一校验方法为 `TryNormalizeAddress`。回环目标由 `IsLoopbackTarget` 判断并始终直连。注册、探测、RPC、文件、SSE、续租和会话释放共用该代次的网络路径；选项在 Factory 创建时固定，切换配置重建 Factory。

内部 Handler 禁止自动重定向，正常验证服务证书，建连期限 10 秒；普通请求及 SSE 响应头期限 30 秒，已建立的 SSE 没有该总时长上限。生产 API 不提供跳过 TLS 验证的选项。注入 HttpClient 时禁止同时设置 Http 代理，注入对象仍由调用方拥有。

`DesktopTransportException` 保持原 `SERVICE_UNREACHABLE` 基类错误码，另提供 Error、ProxyStatusCode、UsesProxy 和 Retryable；407 与 TLS 失败暂停连接，其他 CONNECT 拒绝按实际状态区分是否可重试。后台续租经 `TransportFailed` 报告错误。客户端按连接代次接收，暂停时取消重试、退休 Factory，保留本机身份与租户，由明确重连或保存配置恢复。

客户端 `connection.json` 新增 `proxy_mode`（direct/http）和 `proxy_address`。完全缺字段的旧配置按直连；未知模式或坏代理配置暂停，不回退到环境启动配置。Direct 忽略残留 Address，保存为 null。旧版客户端会忽略新字段并直连，降级前须留意此行为。业务协议 DTO 与版本不变；只改代理不更换租户。公网部署参见 [Cloudflare Tunnel 指南](../../packaging/linux/CLOUDFLARE.md)。

## 消息确认与慢网络恢复（2026-11-09）

发送请求超时表示结果尚未确认，不能据此断言服务端未提交。客户端重试原气泡保留 ClientMessageId 和命令幂等键；已确认的消息保持 Received，后到的失败不得降级。消息页与实时事件触发的读取仅按发送标识和父消息精确认领本地气泡，不按正文匹配，避免两张空正文图片串认。

为兼容严格拒绝未知字段的旧客户端，普通 HTTP/MCP 的 MessageView JSON 不增加字段。`MessageView.ClientMessageId` 是 `[JsonIgnore]` 本地/进程内属性。新 Remote 携带 `X-HarnessHub-Message-Receipts: 1`；已鉴权的桌面 RPC 对单消息和消息分页结果使用 `DesktopMessageReadResult<T>`，包含 `desktop_receipt_version: "1"`、原始 `data` 和 MessageId→ClientMessageId 的 `client_message_ids` 映射。Remote 解包后填入本地属性。无此 Header 的旧桌面仍收原 JSON；新客户端连接旧服务也可读原 JSON，但缺标识时不会猜测确认，须依靠 RPC 回执或原气泡重试。未知回执版本报协议不兼容，认证、租户边界和业务版本不变。

模型选择器和项目快照刷新均限制为一个在途批次加一个合并意图；每批完成独立解除等待，不让后续定时轮询拖住前批，也不积累无界快照请求。关闭、切分支或后台切换仍保留原有代次围栏。此处未增加写请求自动重发，也未改变 10 秒建连 / 30 秒请求期限。

## 会话历史与审批状态（2026-11-19）

桌面客户端同时携带 `X-HarnessHub-Message-Receipts: 1` 与 `X-HarnessHub-History-Cards: 1` 时，消息分页信封可以包含 `history_cards`。它以消息 ID 为键，值与桌面单张审批查询的 `InteractionView` 一致。服务从本次分页选出的主楼消息批量取卡片，按当前租户和项目投影。客户端先用这些状态归组，再显示该页。旧服务省略此映射时，客户端按该页的卡片 ID 并发读取，失败的卡片保留原消息标题。原有分页游标继续用于读取更早记录。

普通消息 JSON、Connector HTTP/MCP 及旧桌面客户端的信封格式沿用现有契约。`MessageView.DesktopInteraction` 只用于把桌面专用状态传到界面，序列化普通消息时省略。

## 主楼与回复混排（2026-12-29）

桌面连接探测声明 `X-HarnessHub-Flat-Message-Timeline: 1`，仅在返回 `meta.entries.flat_message_timeline=true` 时调用桌面专用 `IQueryService.GetTimelineMessagesAsync(projectId, branchId, before)`。旧桌面请求省略该能力字段，新桌面连接旧网关时沿用既有查询。Connector HTTP/MCP 沿用原契约。

查询读取指定项目内尚未删除的分支，`branchId=null` 读取活动分支，无活动分支时返回空页。主楼和回复共同分页，首屏取最近一页，页内按 `(CreatedAt, MessageId)` 升序排列。旧主楼的新回复可单独进入首屏。`NextCursor` 向前读取更早消息，未绑定分支或分支不符的游标返回 `BRANCH_CONFLICT`。页面保留事件游标、回执、附件、主楼回复统计及卡片。

回复的 `ParentMessageId` 和 `ThreadId` 指向主楼，`ReplyToMessageId` 指向实际引用的消息。引用目标不在已加载页内时可按 ID 批量补取。原 `GetMessagesAsync` 和 `GetBranchMessagesAsync` 未指定 `threadId` 时仍只读主楼，指定主楼 ID 时仍分页读取单个话题，供话题弹窗使用。

## 游标一致性与按 ID 批量查（2026-12-05）

为避免首屏分页与全局 `Snapshot.EventCursor` 错序竞争导致漏消息或重复计次，新 Remote 在调用 `GetMessagesAsync` / `GetBranchMessagesAsync` 等桌面消息分页 RPC 时携带 `X-HarnessHub-Message-Cursor: 1`。服务端在同一读事务内填充 `DesktopMessageReadResult<T>.EventCursor`（REST/MCP/Connector 普通消息 JSON 保持省略，`PageResult<MessageView>.EventCursor` 为 `[JsonIgnore]` 本地传输承载属性）。无此 Header 的旧客户端仍收原分页 JSON；连接旧服务且 `EventCursor == null` 时，客户端退回旧版并发 gap 检查与延迟验证回复基线数。

桌面快通道补充只读白名单 RPC `IQueryService.GetMessagesByIdsAsync(projectId, ids, cancellationToken)`：服务端过滤空 `Guid` 并按输入顺序去重后最多取前 `50` 个（`Take(50)`，空集合返回空页），同事务项目内 Projection 返回可见的 `MessageView`（含作者、回复统计、附件、`DesktopInteraction` 与 `ClientMessageId`），并按 `(CreatedAt, MessageId)` 排序；桌面发送方单批超过 `50` 个或需全屏追赶时由自身分页/全页回退控制。不支持该能力的旧 Hub 返回 `UnsupportedCapability`、`UnsupportedContractVersion`（HTTP 404）或抛出 `NotSupportedException` 后，客户端按当前连接代次缓存降级为 `GetMessageAsync` 有限并发点查（`MaxDegreeOfParallelism = 4`）或全页回退（并发点查中的 `NotFound` 在调度线程串行清理本地未应用集合）。跨分支页面只推进对应分支局部水印，不得上推未读或全局 SSE 重放游标。

## 进程与数据

`HarnessHub.Service` 默认是租户网关，为各租户启动独立业务工作进程（SQLite、Kestrel、MCP 与会话维护）。Windows 和 Linux/WSL 运行同一无 WPF 服务。`HarnessHub.Host.exe` 只负责桌面、连接与本机 UI 状态，退出不停止网关或租户业务。

服务默认 `http://127.0.0.1:5617`。可设置 `--urls` / `HARNESSHUB_SERVER_URL`、`--data-dir` / `HARNESSHUB_DATA_DIR`、`--desktop-token-file` / `HARNESSHUB_DESKTOP_TOKEN_FILE`。服务数据目录含数据库、附件、头像与独立管理凭据；交互运行保留旧目录默认值。客户端使用 `HARNESSHUB_CLIENT_DIR` 或 `%LOCALAPPDATA%\HarnessHub\Client` 存窗口布局、配置和内容缓存，保存的凭据以当前 Windows 用户 DPAPI 保护。

开发启动：`powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Start-Dev.ps1`。它启动或认证复用独立服务，再启动客户端。单独启动/停止服务见 `Start-Server.ps1` / `Stop-Server.ps1`。脚本返回与客户端退出均不会停止服务。

## Windows 系统服务

先发布整个包：`powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-Package.ps1`。`service/` 子目录含独立服务器及安装/卸载脚本。使用管理员 PowerShell 显式安装：

```powershell
.\service\Install-ServerService.ps1 -ExecutablePath 'C:\Apps\HarnessHub\service\HarnessHub.Service.exe' -DataDirectory 'C:\ProgramData\HarnessHub' -Start
```

服务名 `HarnessHub`，延迟自动启动，使用 LocalService 身份和显式数据目录。首次启动后管理员可从该目录的 `desktop-access-token` 获取令牌，交由获授权的桌面用户在“全部配置 → 连接服务”输入。不要将令牌发入群聊、日志、截图或版本库。Windows 服务通过 `Stop-Service HarnessHub` / `Start-Service HarnessHub` 控制；卸载脚本保留数据。

安装不自动复制旧数据库。旧库必须先备份，再明确指定归属租户；不将全局旧库默认分配给第一台电脑。根级 `--bootstrap-demo` 禁用，`--backup-database` 仅为显式旧数据备份保留。服务和旧宿主不能同时操作同一数据库。

## 认证与协议

桌面入口要求 `Authorization: Bearer <tenant-token>`、`X-HarnessHub-Client-Id` 与 `X-HarnessHub-Desktop-Version: 1`。初始化令牌只能调用 bootstrap/enroll，不访问业务。各电脑租户令牌只管理本租户。默认只开放回环，非本机连接要求 HTTPS；Host/Origin 检查保留，不开放网页管理端。

`GET /desktop/v1/connection` 真正认证后返回 `DesktopProbeResult`（Meta、ApplicationInfo），客户端验证业务 contract_version，再使用缓存的同步元信息。缺失/错误管理令牌为 `DESKTOP_UNAUTHORIZED`，版本不符为 `UNSUPPORTED_CONTRACT_VERSION`。代理不可达/断流为 `SERVICE_UNREACHABLE`；是否重试依专用传输分类与 Retryable 判断，407/TLS 等须暂停。业务错误保留 code、message、details、retryable，命令原有幂等键及结果不改写；写入超时不能视为失败或另换幂等键重发。

`POST /desktop/v1/rpc/{service}` 是受认证桌面专用的共享接口映射。服务仅允许 Contracts/Desktop/DesktopProtocol 白名单的 admin、queries、commands、meta、application、resources；方法签名包含非取消参数类型以区分重载。只能按已知接口反序列化，不接受任意 CLR 类型或实现方法。取消参数由请求取消注入，不可由客户端构造。服务端独有的重启/会话维护、接收端 sync 与已退役委托写入不开放；commands 仅开放发送消息、答复互动和撤销操作审批。

好友头像详情通过桌面管理 RPC `IAdminService.GetMemberTurnHistoryAsync` 分页读取当前分支的原生轮次。Remote 发送 `X-HarnessHub-Member-Turn-History: 1`，客户端根据 `entries.member_turn_history` 判断可用性。旧网关缺少该字段时默认不支持。另以 `X-HarnessHub-Member-Turn-Snapshots: 1` 协商 `entries.member_turn_snapshots`，支持时才请求对应原生轮次的可选详情。详见[成员历史轮次](chat-timeline-activities.md#成员历史轮次)。

分支用量通过桌面管理 RPC `IAdminService.GetBranchUsageAsync(projectId, branchId, cancellationToken)` 读取。Remote 单独发送 `X-HarnessHub-Branch-Usage: 1`，收到 `entries.branch_usage = true` 后才调用。缺少请求头或版本不匹配时，桌面连接、元数据 RPC 和 HTTP 元数据均省略此字段。旧网关缺少该字段时按不支持处理。

- 仅统计该团队、项目和分支内已记账的原生轮次。项目已归档、分支已删除或不属于该项目时返回 `NOT_FOUND`。清除历史沿用[成员历史轮次](chat-timeline-activities.md#成员历史轮次)的投递证据和序号边界。已离开成员和分身在该分支的历史仍计入，无明确分支的记录不计入。
- 按账本键 `(connector_id, entry_id)` 每轮计一次，保留 Run 覆盖的轮次，不另加 Run、请求、会话累计或生命周期费用。输入输出直接汇总各轮对应计数，缓存和推理子项不重复累加。
- 仅返回 `project_id`、`branch_id`、`history_cleared_after_seq`、`turn_count`、`input_tokens`、`output_tokens`、`cost_by_currency` 和 `cost_completeness`。各计数独立标记完整性，费用按币种精确求和。所有轮次均有完整数据时为 `complete`，只有部分数据时为 `partial`，无已知数据时为 `unknown`（计数值为空或费用列表为空）。明确上报的零保留为零。客户端按项目、分支和清除边界核对返回值。

`GET /desktop/v1/projects/{id}/events?after=<seq>` 为管理身份 SSE，保留全局持久事件游标与心跳。断流代理抛异常，调用方从最后已处理 seq 重连；客户端丢失连接不改变服务会话状态。专用桌面投影可以提供用户可见活动等信息，原有 Harness HTTP/MCP 的权限和私有思考边界保持不变。

每个远程连接使用独立 `X-HarnessHub-Desktop-Session` 标识。成功连接后每 10 秒向 `/session/renew` 续租；前台分支属于该桌面会话，45 秒未续租自动清除，只按原后台空闲规则维护，不停止服务或中止正在运行的回合。多个客户端的前台状态取并集。正常异步释放通过 `DELETE /desktop/v1/session` 尽力清除；客户端崩溃也会过期。切换服务器必须取消旧连接并创建新的固定目标 Factory，连接恢复后重新报告当前窗口前台分支。

## 文件传输

`GET /desktop/v1/projects/{id}/attachments?storage_ref=...` 验证附件确实属于该项目；`GET /desktop/v1/files?storage_ref=...` 供完整管理身份获取已知头像/已入库附件。引用仅允许固定格式内容 hash，不允许路径、目录遍历或链接。消息附件使用已有内联 data_base64，不传客户端本地路径给服务端。

`PUT /desktop/v1/avatars/{avatar_ref}` 接收 PNG，最多 10 MiB 和 256×256 像素，验证 PNG 结构、校验和、有界解压及内容 hash，原子发布。头像保持现有 `avatar:<32hex>.png` 格式，旧文件无需改名。PNG 验证依据 [W3C PNG 规范](https://www.w3.org/TR/png-3/)；客户端导入会预先归一化。上传后取消保存可能留下未引用的内容文件，保留它们以避免并发引用被误删，本轮不进行自动回收。

## 验证边界

在临时目录、独立端口执行真实服务/客户端启动、关客户端后就绪、重新连接、停止服务后离线启动等检查。Windows SCM 安装、开机重启及干净机器安装须另在管理员或测试机验证；构建成功不能替代这些验收。
