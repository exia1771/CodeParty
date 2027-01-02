# 每电脑独立租户

独立注册仍按每台电脑一个租户处理。2027-01-02 新增显式[附属设备配对](linked-devices.md)，只读访问原空间，不合并租户。

2026-11-08 原始决策：服务放在 Linux/WSL，服务端可以保存数据，但每台电脑使用独立租户；未来可扩展同步，本轮不实施同步。早先客户端唯一聊天数据库 / 无持久化中继的候选方案取消。

## 归属与目录

网关根目录包含私有初始化令牌 `desktop-access-token`、`tenants.json`（身份与摘要）和实例锁。每租户目录 `tenants/<tenantId N 格式>/` 含自己的 `harnesshub.db`、头像、附件和桌面租户凭据。数据库、认证、群成员、消息、事件、命令幂等、互动、分支、收件箱、运行历史、费用及原生会话状态全部分开，不依赖只在 UI 中过滤。

每个活跃租户有独立业务进程，防止进程静态前台状态、SDK 会话或内存缓存跨租户。关闭客户端不停止服务，网关退出会回收子进程；网关异常退出时工作进程通过父管道 EOF 退出。只对实际使用的租户启动进程，注册容量当前为 32。

“电脑”指独立客户端数据目录中的身份，不采集硬件指纹。设置不同 `HARNESSHUB_CLIENT_DIR` 也会产生不同租户；本机目录默认 `%LOCALAPPDATA%\HarnessHub\Client`。客户端保存连接、草稿、已读位置、浏览分支和文件缓存，业务历史在服务端本租户保存。

## 注册与登录

1. 本机持久生成公开 ClientId 和 32 字节随机 EnrollmentKey；后者用当前 Windows 用户 DPAPI 保护，不显示、不记录日志。
2. `GET /desktop/v1/tenants/bootstrap` 只验证服务初始化令牌，不创建租户。
3. `POST /desktop/v1/tenants/enroll` 使用初始化令牌及版本头，JSON 为 `client_id`、`client_name`、`enrollment_key`；若发送 ClientId 头则必须与正文一致。
4. 服务返回 TenantId、ClientId、Name 和 `hht.<tenantId>.<secret>`。客户端检查身份一致，只保存 DPAPI 保护的租户令牌，丢弃本次初始化令牌。
5. 相同 ClientId 重新注册必须证明同一个 EnrollmentKey；服务仅保存其 SHA-256 摘要。公开 ClientId 与初始化令牌不足以取回原租户凭据。
6. 后续请求带本机 ClientId 和租户令牌；被拒时显示失效/不属于本机，不自动新建空租户。重启复用原身份和数据，不重新注册。

服务所有接口均做认证与租户选择。给 token 换 tenantId、只复制 ClientId、猜项目或文件 ID 都不能访问其他租户。根初始化令牌不读取租户业务。租户隔离保护不同客户端之间的访问边界；它不是针对拥有服务操作系统权限的管理员的端到端加密，服务数据目录和备份仍需保护。

## Harness 与 Receiver

每租户自行配置好友和接收端，凭据由该租户签发。生成的 Connector token 包含 `hhc.<tenantId>.<secret>`；ReceiverCredential 另有 `hhr_` 标记。自动发现时接收端可能提议不带租户前缀的随机 token，路由必须按完整凭据摘要找到唯一租户，不能只信前缀或公开 ID。被撤销、过期、错种类或歧义凭据必须拒绝；各业务进程仍执行原有完整认证与权限检查。

网关与工作进程使用私有回环通道；工作进程另要求随机内部凭据，桌面还核对本租户 ClientId。进程启动握手须在发送凭据前证明对端身份，防止临时端口重用被误认成业务进程。公共接口不开放内部控制路径。

各租户有独立 HubInstanceId、Connector、membership、branch 和 generation。没有跨租户原生会话接管，也不为同步建立共享执行身份。原生 Harness 自身的私有日志仍由 Harness 管理，Hub 不自动复制到其他电脑。

## Linux / WSL

Linux / WSL2 上只从源码构建并运行 `HarnessHub.Service`（使用 `scripts/update-server.sh` 或 `dotnet publish app/HarnessHub.Service/HarnessHub.Service.csproj -c Release -r linux-x64 --self-contained true -p:NuGetLockFilePath=obj/packages.linux-x64.lock.json`），不构建 WPF，也无需更换 global.json，也不再发布预构建 Linux Release 发行包。将产物置于 Linux 原生目录并给 `HarnessHub.Service` 执行权限。systemd 示例为 `packaging/linux/harnesshub-server.service`（名称不能与 apphost 仅大小写不同，否则 Windows builds 会覆盖文件）。

新数据目录 0700，令牌文件 0600；`Type=simple`、私有 StateDirectory、SIGTERM 和 restart-on-failure。配置和实际安装步骤见 [Linux 说明](../../packaging/linux/README.md)。Windows 客户端通常连接 `http://127.0.0.1:5617`；WSL 自启/存活由系统环境负责，未在本轮安装 systemd 或改 WSL 配置。

## 旧数据与未来同步

旧根 `harnesshub.db`、WAL、头像和附件保持原样，不自动打开、迁移或分配。迁移需明确一个归属租户：正常停止旧实例、备份完整数据；先注册该电脑，再在服务停止时导入该租户，保留新租户的身份凭据，不覆盖注册表或租户 token。迁移后重新核对好友接入凭据及原生会话绑定。当前没有一键迁移器，也不会悄悄删除旧数据。

保留 TenantId、独立架构和版本化协议供未来显式导入/同步设计使用。独立租户之间没有同步 API、后台复制或跨租户开关，不把“拿到别人的凭据”当成同步入口。保管本机 ClientId、DPAPI 保护的注册密钥和连接配置；清空客户端身份会成为新安装，不能自动接管旧租户。

## 验证

`scripts/Test-TenantIsolation.py` 用真实可执行程序、两个设备、动态端口和固定合成数据验证注册、冒用、跨租户读取/文件、原生凭据、物理 SQLite 分离、重启保持、旧库不变及工作进程清理。报告仅包含用例名称和统计，凭据位于私有 runtime 目录。Linux 补充运行检查见 `scripts/Test-LinuxServer.py`；WPF 的设备注册/DPAPI/UI 状态由 `ChatChrome.Checks --server-connection-only` 验证。

2026-11-26 Decision API 的配置仍按租户隔离。每个 worker 默认使用数据目录同级 `harnesshub-decision-keys/<租户目录名>.key`；独立目录不随单租户数据库备份混放，网关不会将自己的 `HARNESSHUB_DECISION_SECRET_KEY_FILE` 环境变量传给所有 worker。`Test-TenantIsolation.py --decision-only` 可单独验证双租户 Decision 持久化、密钥保护和实际服务重启，使用合成凭据，不调用外部 Provider。见 [Decision API 契约](decision-api.md)。
