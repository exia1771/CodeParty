# Hub 已连接设备 · 直连 v1 与 Wi-Fi v2

本轮范围是 Windows 生成邀请、核对申请、查看与解绑，以及 Hub 对附属设备的只读会话访问。原有[独立租户注册](tenant-isolation.md)和桌面令牌保持原样。配对在已有空间内添加设备，不创建租户，也不复制数据库。

## Windows 入口

使用已保存且当前在线的连接，在「全部设置 → 连接服务 → 已连接设备」查看设备。连接表单中未保存的地址和令牌不参与配对。已有受信任的远程 HTTPS 入口时，平板直接连接同一地址。连接回环地址时，选择电脑的内网 IPv4，确认网络可信后主动开启 Wi-Fi 连接，再点「添加设备」。不转发回环地址本身，不修改 WSL 服务、路由器或防火墙。

选择「添加设备」，用支持该协议的客户端扫描。核对两端设备名称及六位数字，仅在一致时点「允许连接」。数字保留前导零，不是独立的登录凭据。取消或关闭时客户端尝试撤销本次邀请，服务端独立检查到期时间。直连模式下关闭桌面端不会中断附属设备。Wi-Fi 模式需要桌面客户端保持运行，可收至托盘。解绑终止该设备的在线请求和事件流，无法擦除离线副本。

## Wi-Fi 入口

仅在手动开启后，Windows 客户端监听选定内网地址的 TCP 5647，限制同一 IPv4 子网和同一租户。只转发匿名元数据、申请、设备连接、查询和项目事件流。原 Hub 仍验证设备身份及只读权限。关闭弹窗不关闭入口。主动关闭入口、切换服务或退出程序会停止转发。重开程序后需再次开启入口。

Wi-Fi 二维码含数字版本 2、server_url、invitation_token 和标准 Base64 编码的 certificate_der。只允许内网 IPv4 HTTPS 地址和显式端口。设备仅为该入口信任二维码指定的证书，验证有效期、IP SAN 和证书一致性，禁用重定向。Windows 使用当前用户 DPAPI 保护密钥，不向系统安装根证书。地址或证书变化时重新扫码。设备解绑仍在电脑上执行。

## 消息顺序

路径相对 `/desktop/v1/devices`。所有请求使用 `X-HarnessHub-Desktop-Version: 1`。除 claim 外，管理请求均需原桌面 Bearer 与对应的 `X-HarnessHub-Client-Id`。返回使用 HarnessJson 的 snake_case，时间为 UTC。

| 请求 | 行为 |
| --- | --- |
| GET 根路径 | 返回 scope（当前仅 chat_read）、devices 和可空 pending。设备含 client_id、name、approved_at。无设备返回空数组。旧网关不支持时禁用新增，不能降级为注册 |
| POST /invitations | 返回 invitation_id、invitation_token、expires_at。每租户最多 16 台，其余 409。每两秒至多签发一次，过快返回 429。新邀请使此前未完成的邀请失效 |
| POST /claim | 以一次性 invitation_token 为 Bearer。请求体为含 name 的 JSON 对象，显式 Content-Length，最多 4096 字节。名称去除首尾空格后 1–64 字符。返回 tenant_id、服务分配的 client_id、access_token、code、expires_at。此时凭据尚未激活 |
| GET 根路径 | 原桌面轮询，pending 包含 invitation_id、client_id、name、code、expires_at。只处理本次 invitation_id 匹配的申请 |
| POST /invitations/{invitation_id}/approve/{client_id} | 核对数字后提交，成功 204。只激活该申请绑定的凭据。另一租户、过期、旧邀请和重复确认均返回 404 |
| DELETE /invitations/{invitation_id} | 取消未完成的邀请及其申请，成功 204 |
| DELETE /{client_id} | 解绑一台已批准设备，成功 204。列表已无该设备时返回 404，可重新读取列表核对 |

直连二维码是本地编码的 UTF-8 JSON，只含 version（数字 1）、server_url 和 invitation_token。不能传入初始化令牌、桌面凭据或 Receiver 凭据。申请端必须校验地址和 TLS，不将令牌转交重定向地址。邀请为 90 秒有效的随机值，服务端内存只留摘要。首次申请即消耗兑换机会，响应丢失需新邀请。过期、取消、被替换或网关重启后，未完成的申请无法再批准。

申请端保管本机独立凭据，使用返回的 client_id 和 access_token 访问 GET /desktop/v1/connection。桌面批准前返回 401，等待期间有界退避，超时停止。成功时核对 tenant_id 与实例；批准后正常重连复用设备凭据。服务端仅持久化批准记录及凭据摘要，文件为租户私有目录下的 linked-devices.json。凭据、邀请码和配对画面不得进入日志。

## chat_read 访问范围

- 采用桌面协议版本头和设备本人的 Client-Id、Bearer。新凭据前缀为 hhd，邀请为 hhi，不可用于 enroll 或原生接收端。网关去除外部内部身份头，以已认证的私有工作进程通道转发设备身份。工作进程按端点标记及解析出的 RPC 方法双重限制。
- GET /desktop/v1/connection 用于确认空间，返回的桌面能力不扩大设备权限。POST /desktop/v1/rpc/queries 仅允许 IQueryService 的 GetProjectsAsync、GetConversationBranchesAsync、GetMessagesAsync、GetBranchMessagesAsync、GetTimelineMessagesAsync、GetMessagesByIdsAsync、GetMessageAsync、GetMessageContextAsync。消息页回执与精确游标沿用现有协商头。
- GET /desktop/v1/projects/{projectId}/events?after={seq} 只转发 message.* 和 conversation.branch_* 事件引用，payload 为空对象。序号可跳跃，按 ID 拉取正文。重连后核对分支与历史清理位置。
- 附属设备不创建或续期桌面前台租约。写入、审批、模型修改、管理、文件下载、预览 WebSocket 和其他服务均未授权。后续扩权需要独立能力与相应的授权、在途撤销、幂等及兼容验证。

## 验证入口

Windows Release 构建后运行 scripts/Test-TenantIsolation.py，加 --check-invite-expiry 可覆盖真实 90 秒过期。桌面端使用 ChatChrome.Checks 的 --server-connection-only、--settings-usability-only 和 --localization-only。测试只使用合成身份和独立数据目录。
