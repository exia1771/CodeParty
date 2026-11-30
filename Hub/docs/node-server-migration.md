# Hub Server Node.js 24 LTS 迁移设计、契约盘点与工程基础（S2.1）

> **状态**：S2.1 契约盘点与独立工程基础设计（2026-12-01）  
> **基线**：`main` @ `4d5588ce870114a32c95102ecbde3caa98122312`（`4d5588c`）  
> **工作分支 / 目录**：`codex/hub-node-server`（worktree：`.worktrees/hub-node-server`）  
> **范围边界**：仅迁移 Hub Server（`Hub/app/HarnessHub.Service`、`Hub/server/*` 与服务端共享协议行为）；保留现有 Windows WPF 桌面客户端（`Hub/app/HarnessHub.Host`、`Hub/client/*`、`Hub/shared/HarnessHub.Remote`、`Hub/shared/HarnessHub.Contracts`）与第一阶段 `Receiver/`；原 C# `HarnessHub.Service` 继续作为双实现差分验证的对照基准。本阶段（S2.1）**不接管**既有服务入口、脚本或安装包，**不提交**空路由或虚假成功实现。

---

## 1. 现状盘点总览

### 1.1 代码库规模与项目结构

| 原 C# 项目 / 目录 | 目标框架 | 源码规模 | 主要职责 |
| --- | --- | --- | --- |
| `Hub/app/HarnessHub.Service` | `net10.0` (Exe, x64) | 15 个 `.cs` + `.csproj` + lock | 多租户根网关、租户注册表、内部租户 worker 进程托管、Pinned Loopback HTTPS、Windows SCM / `--stop`、SQLite 在线备份 |
| `Hub/server/HarnessHub.Domain` | `net10.0` | 33 个 `.cs` + `.csproj` + lock | 纯领域实体、枚举、`BusinessLimits`、`IRouteSession`、`CostAmount`、状态机守卫（零 NuGet 依赖） |
| `Hub/server/HarnessHub.Application` | `net10.0` | 151 个 `.cs` + 嵌入 `runtime-report.schema.json` + `.csproj` + lock | 命令执行管线（`CommandExecutor`）、查询/管理/命令/Receiver/Decision/KeyVault 服务、幂等规范哈希、游标编解码、Schema 校验（`JsonSchema.Net 9.4.1`） |
| `Hub/server/HarnessHub.Infrastructure` | `net10.0` | 30 个非迁移 `.cs` + 55 对迁移 `.cs/.Designer.cs` + `ModelSnapshot` | EF Core SQLite 持久化（64 张表）、WAL/FIFO 写锁、AES-256-GCM 私有密钥存储、附件落盘存储、Decision 出站 HTTP 代理与 `google_decisions` 适配器 |
| `Hub/server/HarnessHub.Transports` | `net10.0` | 29 个 `.cs` + `.csproj` + lock | ASP.NET Core HTTP 路由、Connector/Receiver/Desktop 认证过滤器、Desktop RPC 分发与版本头协商、SSE、WebSocket（Browser Preview）、MCP Streamable HTTP（`ModelContextProtocol.AspNetCore 2.3.0`） |
| `Hub/shared/HarnessHub.Contracts` | `net10.0` | 23 个接口、DTO 与序列化器文件 | 跨端契约 `contract_version = "1.0"`、`HarnessJson` 严格规则、`DesktopProtocol` 常量与 `MethodKey` |
| `Hub/shared/HarnessHub.Remote` | `net10.0` | 10 个 `.cs` + `.csproj` + lock | WPF 客户端使用的远程 HTTP / SSE / WebSocket 代理、显式代理、45s 桌面会话租约与重试分类 |
| `Hub/server/tests/HarnessHub.Server.Tests` | `net10.0` | 104 个 `.cs`（2 fixture partial + 102 测试类，声明 771 `[Fact]` + 58 `[Theory]` = **829** 方法；Windows 基线展开实跑 **1088** 案例：1087 通过、1 跳过） | 基于真实临时 SQLite 与 `TestServer`/Kestrel/`McpClient` 的全量集成测试 |
| `Hub/scripts/` 与 `Hub/packaging/` | PowerShell / Bash / Python | 运维与验证脚本 | `Start-Dev*.ps1`、`Start/Stop/Update-Server.ps1`、`update-server.sh`、`Test-Architecture.ps1`、`Test-Smoke.ps1`、`Test-LinuxServer.py`、`Test-TenantIsolation.py`、`Test-StartDevServer*.ps1` |

---

## 2. 配置、生命周期与根网关 / 租户 Worker 架构

### 2.1 CLI 参数、环境变量与默认边界

对应实现：`Hub/app/HarnessHub.Service/Program.cs`、`ServerSettings.cs`、`ServiceText.cs`、`HarnessHubServerOptions.cs`、`ListenerAvailability.cs`、`ServerStopSignal.cs`、`Maintenance.cs`。

| 参数 / 环境变量 | 默认值与约束 | 网关 vs Worker 行为 |
| --- | --- | --- |
| `--urls` / `HARNESSHUB_SERVER_URL` | `http://127.0.0.1:5617`；必须为单一绝对 `http`/`https` URI、无 userinfo/query/fragment、路径为 `/`；非回环地址禁止明文 `http` | 网关绑定外部/回环监听；worker 剥离该环境变量并强制传 `--urls https://127.0.0.1:<ephemeralPort>` |
| `--data-dir` / `HARNESSHUB_DATA_DIR` | 直接启动 C# 服务默认：Windows 交互模式 `%LOCALAPPDATA%\HarnessHub`、Unix `~/.local/share/HarnessHub`（`XDG_DATA_HOME/HarnessHub`）；Windows Service 模式强制显式提供；现有开发与部署脚本（`Start-Dev*.ps1`、`Start/Update-Server.ps1`、`update-server.sh`）均以显式参数注入独立目录与端口 | 网关根目录不打开或创建 `harnesshub.db`；worker 指向 `<root>/tenants/<tenantId:N>` |
| `--desktop-token-file` / `HARNESSHUB_DESKTOP_TOKEN_FILE` | `<data-dir>/desktop-access-token` | 网关存放根注册令牌（64 字符小写 hex）；worker 剥离环境变量并传入 `<tenant-dir>/desktop-access-token`（`hht.<tenantId:N>.<hex64>`） |
| `--decision-secret-key-file` / `HARNESSHUB_DECISION_SECRET_KEY_FILE` | 默认 `<parent>/harnesshub-decision-keys/<dirName>.key`（严格禁止落入租户数据目录内） | 网关显式从 worker 环境**剥离**，防止单租户密钥泄露扩散到其他租户；延迟到首次 Decision 密钥读写时解析 |
| `--key-vault-secret-key-file` / `HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE` | 默认 `<parent>/harnesshub-key-vault-keys/<dirName>.key`（禁止落入租户目录，也禁止与 Decision 密钥路径重合） | 网关显式从 worker 环境**剥离**；延迟到首次 Key Vault 密钥读写时解析 |
| `--allowed-hosts` / `HARNESSHUB_ALLOWED_HOSTS` | `127.0.0.1;localhost;[::1];<uri.Host>`（分号分隔，忽略大小写去重） | 网关按配置校验 `Host`，且非空 `Origin` 一律 `403 FORBIDDEN`；worker 剥离环境变量并在内部仅接受网关转发 |
| `--lang` / `HARNESSHUB_LANG` | 依次回退 `--lang` → `HARNESSHUB_LANG` → `LC_ALL` → `LC_MESSAGES` → `LANG` → 系统 UI 文化 | 控制 CLI 输出与错误本地化（`zh-CN` / `en`），请求级另受 `Accept-Language` 覆盖 |
| `--help` / `--stop` / `--backup-database` / `--bootstrap-demo` | `--stop` 仅 Windows 同会话 `EventWaitHandle`；`--backup-database [path]` 使用 SQLite 在线备份 API；`--bootstrap-demo` 在多租户网关直接报错拒绝 | 维持 100% 一致退出码语义（`--backup-database` 缺库返回 `2`，失败返回 `1`） |
| 内部 Worker 专用参数与环境变量 | `--tenant-worker`、`--tenant-id <Guid:D>`、`--client-id <Guid:D>`；`HARNESSHUB_WORKER_KEY`（64-hex）、`HARNESSHUB_WORKER_CERTIFICATE`（Base64 PKCS#12） | Worker 启动后立即读取并清空环境变量；要求 `Console.IsInputRedirected`、loopback `https`、非空 tenant/client UUID 及匹配的 `hht.` 令牌文件 |

### 2.2 数据目录与磁盘布局兼容

```text
<data-root>/                              # Unix 0700 / Windows 受保护 DACL（禁止 Users/Everyone/AuthenticatedUsers）
├── server-instance.lock                  # 网关独占文件锁（防止同目录双实例并发）
├── desktop-access-token                  # 根初始化令牌（仅用于 bootstrap/enroll，64..256 非空白字符，Unix 0600）
├── tenants.json                          # TenantRegistryFile v1（上限 1 MiB，MaxTenants = 32，仅存 SHA-256 摘要）
├── [harnesshub.db]                       # 遗留旧库哨兵：多租户网关永不打开、迁移或修改
└── tenants/
    ├── harnesshub-decision-keys/
    │   └── <tenantId:N>.key              # 32 字节随机密钥的 64 字符小写 hex，0600 / Protected ACL
    ├── harnesshub-key-vault-keys/
    │   └── <tenantId:N>.key              # 独立 32 字节密钥的 64 字符小写 hex，0600 / Protected ACL
    └── <tenantId:N>/                     # 32 字符无连字符小写 UUID
        ├── server-instance.lock          # Worker 独占实例锁
        ├── desktop-access-token          # hht.<tenantId:N>.<hex64>，0600 / Protected ACL
        ├── harnesshub.db (+ -wal, -shm)  # 租户隔离 SQLite 数据库（WAL + synchronous=NORMAL）
        ├── attachments/<sha256>.<ext>    # 内容寻址附件（禁止 symlink/reparse point）
        ├── attachment-uploads/<id>/*     # 分片暂存上传目录（manifest.json, <idx>.part, <idx>.ready）
        └── avatars/<32hex>.png           # 严格校验的 PNG 头像（<= 10 MiB, <= 256x256）
```

> **更新目录位置**：`<AppContext.BaseDirectory>/updates/`（在 Node.js 版中应独立于 `<data-root>`，跟随部署/包目录或 `--updates-dir` / `HARNESSHUB_UPDATES_DIR` 配置），包含 `latest.json`、`portable/latest.json` 与 `packages/<fileName>`。

### 2.3 根网关与独立租户 Worker 生命周期及内部协议

1. **懒启动与并发隔离**（`TenantWorkers.cs`）：
   - 网关启动时不预拉起任何 worker（`MaxTenants = 32`）。
   - 每个租户拥有独立的 `Slot` 互斥门，全局 `startupSlots` 并发冷启动上限为 **4**。
   - 若已存在 worker 且进程未退出直接复用；若已崩溃退出，先清理句柄再按需重建。
   - **无 idle worker 进程驱逐**：worker 保持运行直至自身退出或网关停止（分支空闲关闭由 worker 内部 `BranchSessionSweepService` 每 30 秒执行）。
2. **内部回环 TLS 通道与双向认证**（`WorkerTransport.cs` + `Program.cs`）：
   - 网关每次启动 worker 动态分配 `127.0.0.1:<ephemeralPort>`，生成 **临时自签名 ECDSA P-256 证书**（SAN: `127.0.0.1` + `localhost`，EKU: `serverAuth`）及 32 字节随机 `HARNESSHUB_WORKER_KEY`。
   - 网关 HTTP/WebSocket 客户端 **Certificate Pinning**：校验服务端证书原始字节的 SHA-256 指纹与本次启动签发证书精确匹配（`FixedTimeEquals`），不依赖系统信任根且不写 PFX 到磁盘。
   - Worker 中间件校验请求头 `X-HarnessHub-Worker-Key`（SHA-256 定长对比），且对 `/desktop/v1/*` 额外校验 `X-HarnessHub-Client-Id == <client-id>`（否则返回 `401`）。
3. **健康检查与握手校验**：
   - 网关每 `100 ms` 轮询一次 `GET https://127.0.0.1:<port>/health/ready`（单次超时 `2s`，总等待上限 **`40s`**），仅当返回 `status == "ready"` 时放行；若进程提前退出立即返回 `503 SERVICE_UNREACHABLE`。
   - 对 `GET /desktop/v1/connection`，网关反序列化响应并二次核验 `probe.tenant_id == tenant.TenantId`（防止端口重用串租户）。
4. **父子进程保活与诊断转发**（`WorkerParentLifetime`、`WorkerDiagnosticProtocol.cs`）：
   - 网关重定向 worker 的 `stdin`/`stdout`/`stderr`；worker 后台持续阻塞读 `stdin`，一旦管道 EOF（正常关闭或网关异常崩溃），worker 立即触发优雅停机。
   - 网关停机顺序：置 `stopping = true` → 关闭 worker `stdin` → 等待 **12s** 优雅退出 → 非 Windows 发送 `SIGTERM` 再等 **3s** → 强杀进程树。
   - Worker `stdout`/`stderr` 仅允许携带 `HARNESSHUB_DIAG/v1 <json>`（<= 4096 字符，且只含 route/timing/status/sqlite_busy 字段）的行进入网关日志，其余输出丢弃，防止正文/凭据泄露和内存膨胀。
5. **原生凭据路由解析**（`NativeCredentialResolver.cs`）：
   - 对 `/api/v1/*` 和 `/mcp*` 请求，网关绝不放行根令牌或 `hht.` 桌面令牌。
   - 若剥离可选 `hhr_` 前缀后能解析出 `hhc.<tenantId:N>.*`，只以只读无迁移方式打开该租户 `harnesshub.db`；若是 Receiver 自报的无前缀不透明令牌，则并发限流（上限 8）扫描所有已注册租户的 `harnesshub.db`。
   - 按路径分流 SQL 检查（注意：**始终对包含 `hhr_` 的完整原始令牌求 SHA-256**）：
     - `/api/v1/receivers/announce` → 仅查 `receiver_credentials`（`revoked_at IS NULL`）
     - `/api/v1/meta`（带 `Authorization`）→ 查 `access_tokens` 或 `receiver_credentials`
     - 其余 `/api/v1/*` 与 `/mcp*` → 仅查 `access_tokens` JOIN `connectors` JOIN `agents`（未吊销、未过期、未归档）
   - 0 匹配或超过 1 个租户匹配（歧义秘密）均返回未认证（`401`）；只读 SQLite 报错返回 `503 SERVICE_UNREACHABLE`（绝不在网关层初始化或迁移未知数据库）。

---

## 3. 兼容红线与跨语言算法核对清单

| 兼容维度 | C# 权威实现位置 | Node.js 迁移必须精确对齐的规则 |
| --- | --- | --- |
| **JSON 线协议** | `HarnessJson.cs`、`UtcDateTimeOffsetConverter.cs`、`ExactKeyMapConverter.cs`、`ExactStringMapConverter.cs` | 严格 `snake_case`；**禁止未知字段**（`UnmappedMemberHandling.Disallow`）；**禁止字符串/布尔转数字**（`NumberHandling.Strict`）；禁止注释、尾随逗号与深度 `> 64`；时间范围限定 `.NET DateTimeOffset`（`0001..9999`，含历法与 `±14:00` 时区校验），拒绝无时区/纯日期串，序列化输出 UTC `"yyyy-MM-dd'T'HH:mm:ss.fff'Z'"`；`ExactKeyMap`（<=1024 键、键长 1..512、非 null）与 `ExactStringMap`（<=128 键、键 1..128、值 <=4096）保持原始键大小写并**在原始 JSON 解析阶段拒绝重复键**；`[JsonIgnore(WhenWritingDefault / WhenWritingNull)]` 严格按 Opt-in 头决定是否输出 |
| **命令幂等规范哈希** | `CanonicalJson.cs`（`HashRequest`） | 构造 `{ project_id: Guid("D")\|null, contract_version: "1.0", operation, payload }`，递归按 **UTF-16 码点序**（等同 `StringComparer.Ordinal`）**直接流式写出键序**（避开 `JSON.stringify` 将数字型对象键如 `"2"` 排在 `"10"` 前的 ECMA-262 陷阱），并使用 **`.NET JavaScriptEncoder.Default` 转义**（`"` → `\u0022`，`<>&'+`` → `\u003C` 等，控制字符与 `>= 0x7F` 非 ASCII/代理对 → 大写 `\uXXXX`）。**数字与 DTO 边界**：若输入为原始 JSON 节点（`JsonNode`/`JsonElement`）须保留原始数字词素（如 `1.0`、`2.50`、`-0`、`1e21`）；若输入为 C# 强类型 DTO 则受 `DefaultIgnoreCondition.Never`（补全可空 `null` 字段）与 `decimal` 标度保留影响，Node 侧后续迁移 DTO 须显式构造规范字段与 `RawJsonNumber`。命令重放使用宽容读策略 |
| **分页游标格式** | `CursorCodec.cs` | 编码端接受 `.NET DateTimeOffset` 合法范围 `0001-01-01T00:00:00Z` 至 `9999-12-31T23:59:59.9999999Z`（`ticks ∈ [0, 3155378975999999999]`），**截断到毫秒**以无填充 `Base64Url` 写出 `{ticks}:{id:D}` 或 `{ticks}:{id:D}:{branchId:D}`；解码端同时兼容无填充 `Base64Url` 与标准填充 `Base64`（对齐 `Convert.FromBase64String`），保留子毫秒 `ticks` 读取，并强制校验 `ticks` 在 `[0, 3155378975999999999]`（不可仅按 JS 安全整数范围校验），超出范围或非法格式一律返回 `null` |
| **Desktop RPC `MethodKey`** | `DesktopProtocol.cs:52-72` | 现有 WPF `RemoteServiceFactory` 不改代码，调用 `POST /desktop/v1/rpc/{service}` 时发送 `{ method: "<MethodName>(<CLRParamType1>,<CLRParamType2>,...)", arguments: [...] }`（不含 `CancellationToken`）。Node 端**必须**按精确 CLR 类型签名表路由并校验参数个数与非空约束，且拦截 `SetForegroundBranchesAsync` 转入 `DesktopSessionPresence` 并集计算 |
| **SQLite 表结构与列类型** | `HarnessHubDbContext.cs` + 55 个迁移（64 张表） | `Guid` 列存小写 `"D"` 格式 `TEXT`；`DateTimeOffset` 列存 `"yyyy-MM-dd'T'HH:mm:ss.fff'Z'"` `TEXT`；8 个领域枚举存原始枚举名 `TEXT`（注意 `ExecutionState` in `runs` 为 `'Accepted'\|'Running'\|'CancelRequested'\|'Unknown'` 等 PascalCase，参见 `ux_runs_active_task` 过滤索引！）；启动开启 `PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;`，每次连接开启 `PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;`；写事务用进程内 FIFO 互斥锁 + `BEGIN IMMEDIATE` |
| **AES-256-GCM 密钥与密文** | `PrivateFileAesGcmKeyStore.cs`、`DecisionSecretProtector.cs`、`KeyVaultSecretProtector.cs` | 密钥文件：租户目录外 sibling 目录下的 64 字符小写 hex（32 字节），Unix 严格校验 `0700`/`0600`，Windows 受保护 DACL。密文：`"v1." + base64(nonce[12] \|\| tag[16] \|\| cipher)`。Decision AAD：`harnesshub.decision.credential.v1\n{providerId:N}\n{fieldKey}`；Key Vault AAD：`harnesshub.key-vault.secret.v1\n{entryId:N}\n{secretVersion}\n{fieldKey}` |
| **令牌与摘要格式** | `TenantCredential.cs`、`TokenServices.cs`、`DiscoveryEntities.cs`、`TenantRegistry.cs` | 统一 `sha256_hex_lower(utf8(token))` + 常量时间对比。桌面租户令牌：`hht.<tenantId:N>.<hex64>`；连接器令牌：`hhc.<tenantId:N>.<hex64>`（兼容 43 位无前缀 Base64Url）；发现凭证：`hhr_` + token（**完整带 `hhr_` 求哈希**） |
| **跨语言目录/扩展哈希** | `ReceiverModelSettingsRules.cs`、`ReceiverExtensionsRules.cs`、`SharedMcpRules.cs`、`SharedSkillRules.cs` | 模型目录：`receiver-model-settings-v1/v2/v3\n` 长度前缀编码；扩展目录：`receiver-extensions-v1\n`；Shared Skill Bundle：`shared-skill-bundle-v1\n`；Shared MCP `DefinitionVersion`：按 `McpConfiguration` 字段声明顺序（`transport, url, command, args, bearer_token_env, headers_env, env`，含 `null`）序列化为无缩进 JSON 后求 SHA-256 |
| **十进制金额与精度** | `UsageAggregation.cs`、`BusinessRules.cs`（`CostAmount`） | C# 使用 `decimal`（最多 9 位小数，正则 `^(0\|[1-9][0-9]{0,11})(\.[0-9]{1,9})?$`）。Node 端**禁止**用 IEEE-754 浮点直接累加，须使用 `BigInt` 定点数（比例因子 `10^9`）保留精确十进制汇总与未知值传播语义 |
| **PNG 头像与附件校验** | `DesktopFiles.cs`、`AttachmentIntake.cs` | 头像校验 8 字节签名、`IHDR`（1..256、非隔行、支持色深）、全块 CRC-32、`PLTE`/`IDAT`/`IEND` 顺序、`zlib` 精确扫描线解压防解压炸弹、SHA-256 前 32 hex 匹配；附件魔法字节嗅探 PNG/JPEG/GIF/WebP/BMP 与尺寸提取，拒绝路径穿越与 symlink/reparse point |

---

## 4. 路由 / 业务 / 测试映射矩阵

### 4.1 路由 → 应用服务 → 测试映射

#### A. 网关根路由（不拉起租户 Worker）

| HTTP 路由 | 认证与守卫 | 对应 C# 处理 | 对应测试 |
| --- | --- | --- | --- |
| `GET /health/live` | Host/Origin 检查 | `TenantGateway.cs:67` | `Test-Smoke.ps1`, `Test-LinuxServer.py`, `AuthAndTransportTests` |
| `GET /health/ready` | Host/Origin 检查 | `TenantGateway.cs:68`（`mode: "tenant_gateway"`, `database: "not_applicable"`） | `Test-Smoke.ps1`, `Test-LinuxServer.py`, `Test-StartDevServer.ps1` |
| `GET /updates/latest.json`、`GET /updates/portable/latest.json`、`GET /updates/packages/{fileName}` | 公开（含 `Range` 与 `ETag`） | `UpdateEndpoints.cs` / `UpdateCatalog` | `UpdateHostingTests` (8) |
| `GET /api/v1/meta`（无 `Authorization`） | Host/Origin；按 `X-HarnessHub-Updates: 1` 决定 `updates` | `TenantGateway.cs:PublicMeta` | `Test-Smoke.ps1`, `AuthAndTransportTests`, `UpdateHostingTests` |
| `GET /desktop/v1/tenants/bootstrap` | 根令牌 Bearer + `X-HarnessHub-Desktop-Version: 1` | `TenantGateway.cs:88-94` / `TenantRegistry.IsEnrollmentToken` | `Test-Smoke.ps1`, `Test-LinuxServer.py`, `Test-TenantIsolation.py` |
| `POST /desktop/v1/tenants/enroll` | 根令牌或原 `hht.` + `X-HarnessHub-Desktop-Version: 1` + <= 4 KiB | `TenantGateway.cs:95-116` / `TenantRegistry.EnrollAsync` | `Test-Smoke.ps1`, `Test-LinuxServer.py`, `Test-TenantIsolation.py` |

#### B. 租户 Worker 业务路由：`/api/v1/*` 与 `/mcp*`

| 路由分组与端点 | 认证 | 对应 C# 服务 / 核心规则 | 对应 C# 测试 |
| --- | --- | --- | --- |
| **Worker 健康与 Meta**<br>`GET /health/live`, `GET /health/ready`, `GET /api/v1/meta`（带 `Authorization`） | WorkerKey；`/meta` 额外经 `NativeCredentialResolver` | `EndpointRouteBuilderExtensions`, `StorageInitializer.IsReadyAsync`, `MetaQuery`（13 个 `/api/v1/meta` Opt-in 头过滤） | `AuthAndTransportTests` (11), `McpToolHelpTests` (3), `McpModelSurfaceTests` (10), `KeyVaultTests` (13), `LocalizationAndDisplayMetadataTests` (6) |
| **Receiver 发现**<br>`POST /api/v1/receivers/announce` | `hhr_` ReceiverCredential Bearer | `ReceiverDiscoveryService.AnnounceAsync` | `ReceiverDiscoveryTests` (18) |
| **项目、成员、参与与查询**<br>`GET /api/v1/projects`, `.../members`, `.../participation/context`, `.../branches`, `.../messages`, `.../messages/{id}`, `.../messages/{id}/branch-context`, `.../messages/{id}/attachments/{attId}`, `.../actions/{id}/outputs`, `.../snapshot`, `.../inbox` | Connector Bearer | `QueryService` + `QueryService.Branches/Receivers/Runtime`, `MessageAttachmentDownload`, `ConversationBranches` | `QueryTests` (6), `AutomaticParticipationTests` (5), `DirectConversationTests` (10), `MembershipTests` (17), `ConversationBranchTests` (14), `BranchContextTests` (3), `MessageAttachmentTests` (15), `ReceiverTests` (16), `ProjectArchiveTests` (9), `LockedGroupReceiverTests` (4) |
| **旧版查询保留兼容**<br>`GET /projects/{id}/tasks`, `.../tasks/{taskId}`, `.../proposals*`, `.../execution-approvals*`, `.../runs/{id}/tree`, `.../members/{id}/status`, `.../usage` | Connector Bearer | `QueryService` / `QueryService.Collaboration/Runtime`, `UsageAggregation` | `FreeCollaborationTests` (16), `TaskLifecycleTests` (3), `UsageAggregationTests` (9), `TelemetryTests` (13) |
| **事件流 SSE**<br>`GET /api/v1/projects/{id}/events` | Connector Bearer | `ProjectEventStreamService` + `ServerSentEvents.StreamAsync`（`Last-Event-ID` / `after`, 15s 心跳） | `EventStreamTests` (2) |
| **命令总入口**<br>`POST /api/v1/projects/{id}/commands`（18 个开放操作：`messages.send`, `runs.started/finish`, `spans.create`, `telemetry.report`, `inbox.ack`, `participation.receipt`, `interactions.create/withdraw/delivery/approval_use/approval_finish`, `session_tasks.set`, `connections.heartbeat`, `receivers.report/thoughts/renew/release`；22 个退役操作返回 `422 UNSUPPORTED_CAPABILITY`） | Connector Bearer + `Idempotency-Key` | `CommandExecutor`, `CommandService.*`, `DelegationRetirement`, `MessageAddressing`, `LiteralNewlineBody`, `RuntimeReportValidator`, `TelemetryRateLimiter`, `SessionTasks`, `NativeInteractionBindings`, `OperationInteractionBindings` | `CommandPipelineTests` (5), `IdempotencyReplayTests` (1), `DelegationRetirementTests` (2), `MessageAddressingTests` (10), `LiteralNewlineBodyTests` (1), `MessageConnectorNameTests` (1), `InteractionTests` (9), `ApprovalScopeTests` (10), `OperationApprovalTests` (13), `TaskAcceptanceTests` (12), `SessionTaskTests` (8), `ReceiverTests` (16), `ReceiverInsightsTests` (16), `ReceiverCostTests` (4), `TurnSteeringTests` (3), `TelemetryTests` (13), `TelemetryInfrastructureTests` (2), `RequestBodyLimitTests` (1) |
| **分片附件上传**<br>`POST/PUT/POST commit/DELETE /api/v1/projects/{id}/attachment-uploads*` | Connector Bearer | `AttachmentUploadService` + `FileAttachmentUploadStore` + `AttachmentUploadSweep` | `AttachmentUploadTests` (3) |
| **Receiver 同步与工作流**<br>`GET /receiver-workspaces`, `GET /receiver-workspaces/events` (SSE), `POST /receiver-endpoint/sync`, `POST /receiver-model-settings/sync`, `POST /receiver-extensions/sync`, `GET /receiver-shared-skills/{id}/bundle`, `GET /receiver-skill-requests`, `POST /receiver-skill-requests/report`, `POST /receiver-costs/sync`, `POST /receiver-usage/sync`, `POST /receiver-quotas/sync`, `GET /receiver-launches/pending`, `POST /receiver-launches/claim`, `POST /receiver-launches/state`, `POST /projects/{id}/receiver-resources/sync`, `POST /projects/{id}/receiver-event-failures`, `POST /projects/{id}/receiver-turn-controls/sync`, `POST /projects/{id}/receiver-work/sync` | Connector Bearer | `ReceiverWorkspaceService`, `ReceiverEndpointService`, `ReceiverModelSettingsService`, `ReceiverExtensionsService`, `ReceiverSkillRequestService`, `ReceiverCostService`, `ReceiverUsageService`, `ReceiverQuotaService`, `ReceiverLaunchService`, `ReceiverResourceService`, `ReceiverEventFailureService`, `ReceiverTurnControlService`, `ReceiverWorkService` | `ReceiverWorkspaceIntentTests` (9), `ReceiverEndpointProfilesTests` (6), `ReceiverModelSettingsTests` (11), `ReceiverModelProviderTests` (3), `RouteModelOverrideTests` (12), `ReceiverExtensionsTests` (18), `SharedMcpTests` (17), `UnifiedExtensionsTests` (4), `UnifiedExtensionIndependentTests` (7), `ReceiverLifetimeCostTests` (6), `ReceiverUsageLedgerTests` (6), `ReceiverQuotaTests` (4), `FriendCloneTests` (13), `ReceiverResourceTests` (11), `ReceiverEventFailureTests` (6), `ReceiverTurnControlTests` (26), `ReceiverWorkTests` (12), `BackgroundTaskTests` (13), `WorkspaceSessionTests` (18) |
| **Browser Preview**<br>`POST /projects/{id}/browser-previews/report`, `GET /projects/{id}/browser-previews/stream` (WebSocket `BPF1`) | Connector Bearer | `BrowserPreviewService` + `BrowserPreviewWebSockets.HandleReceiverAsync` | `BrowserPreviewTests` (16) |
| **Key Vault（好友端点）**<br>`GET/POST /api/v1/key-vault/entries`, `GET/PATCH /api/v1/key-vault/entries/{id}`, `POST .../revoke` | Connector Bearer | `KeyVaultService` + `KeyVaultSanitizer` + `KeyVaultSecretProtector` | `KeyVaultTests` (13) |
| **MCP Streamable HTTP**<br>`/mcp`（26 工具）与 `/mcp/model`（17 工具） | `McpAuthenticationMiddleware`（Connector Bearer） | `HarnessHubMcpTools.*`, `HarnessHubMcpSurfaces`, `McpToolHelpCatalog`, `DecisionService` | `McpTests` (8), `McpAttachmentTests` (15), `McpModelSurfaceTests` (10), `McpToolHelpTests` (3), `DecisionServiceTests` (9) |

#### C. 桌面端专用路由：`/desktop/v1/*`

| 桌面端点 | 认证与协商 | 对应 C# 实现 | 对应 C# 测试 |
| --- | --- | --- | --- |
| `GET /desktop/v1/connection` | Desktop Bearer + `DesktopVersion=1` + `ClientId` | `DesktopEndpointExtensions` (`DesktopProbeResult` + 18 个协商头过滤 `DesktopMeta`) | `DesktopTransportTests` (25), `DesktopReceiverGroupCompatibilityTests` (3), `Test-Smoke.ps1` |
| `POST /desktop/v1/session/renew`、`DELETE /desktop/v1/session` | Desktop Bearer + `DesktopSession` | `DesktopSessionPresence`（45s 租约、1s 清扫） | `DesktopTransportTests` (25), `BranchSessionTests` (16) |
| `POST /desktop/v1/rpc/{service}`（`admin`, `queries`, `commands`, `meta`, `application`, `resources`） | Desktop Bearer + 白名单 `IsDesktopMethod` + `MethodKey` + `X-HarnessHub-*` | `DesktopEndpointExtensions.InvokeAsync`、`AdminService.*`、`QueryService.*`、`CommandService`（3 个开放方法）、`ReceiverResourceService.BrowseAsync`、`DesktopMessageReceipts` 信封 | `DesktopTransportTests` (25), `DesktopMessageReceiptTests` (5), `DesktopProxyTests` (13), `DesktopReceiverGroupCompatibilityTests` (3), `BranchSessionProjectionTests` (11), `BranchSessionRetryTests` (7), `BranchPermissionPolicyTests` (5), `UnifiedBranchPermissionTests` (5), `PartialBranchPermissionTests` (4), `LivePermissionModeTests` (5), `ConversationBranchDeletionTests` (5), `ConversationReceiverRoutingTests` (4), `ConversationSearchTests` (9), `MessageMarkerTests` (1), `TeamRoleTests` (11), `UserCallNameTests` (5), `GroupAvatarTests` (3), `GroupMessageNotificationTests` (8), `BranchGroupMessageNotificationTests` (2), `BranchHistoryTests` (2), `BranchNativeApprovalTests` (8), `BranchTokenEstimateTests` (1), `BrowseConversationTests` (3), `TaskConversationTests` (15), `ProposalOnlyRootTasksTests` (6), `CollaborationTests` (2) |
| `GET /desktop/v1/projects/{id}/events` (SSE) | Desktop Bearer + `?after=` | `DesktopEndpointExtensions.StreamAsync` | `DesktopTransportTests` (25), `DesktopProxyTests` (13) |
| `GET /desktop/v1/projects/{id}/branches/{bid}/browser-previews/{pid}/stream` (WS) | Desktop Bearer + `harnesshub.browser-frame.v1` | `BrowserPreviewWebSockets.HandleDesktopAsync` | `BrowserPreviewTests` (16) |
| `GET /desktop/v1/files`, `GET .../attachments`, `PUT /desktop/v1/avatars/{ref}`, `attachment-uploads*` | Desktop Bearer | `DesktopFiles` + `AttachmentUploadEndpoints` | `DesktopTransportTests` (25), `GroupAvatarTests` (3), `AttachmentUploadTests` (3) |
| 基础设施与诊断横切测试 | — | `ContractSerializationTests`, `SqliteDiagnosticsTests`, `RequestDiagnostics*`, `WorkerDiagnosticProtocolTests`, `DecisionHttpTransportTests`, `DecisionSecretProtectorTests`, `GoogleDecisionsProviderTests`, `MigrationUpgradeTests`, `*MigrationTests` | `ContractSerializationTests` (8), `SqliteDiagnosticsTests` (4), `RequestDiagnosticsTests` (6), `RequestDiagnosticsUnitTests` (5), `WorkerDiagnosticProtocolTests` (6), `DecisionHttpTransportTests` (12), `DecisionSecretProtectorTests` (12), `GoogleDecisionsProviderTests` (15), `MigrationUpgradeTests` (11), `ConversationBranchMigrationTests` (1), `BranchRouteModelMigrationTests` (1), `LivePermissionMigrationTests` (1), `BranchPermissionPolicyMigrationTests` (1) |

---

## 5. Node 24 LTS 与 SQLite 依赖方案

### 5.1 运行时与模块风格约定（对齐 `Receiver/`）

- **Node.js 版本**：`>=24` LTS（本机实测 `v24.21.0`、`npm 11.19.0`）。
- **模块格式**：纯 ESM（`"type": "module"`，`.mjs`），零构建步骤直接运行；测试统一采用 Node 原生 `node:test` 与 `node:assert/strict`（CI 在 Windows 与 Linux 上均直接通过 `node --test` 执行）。
- **包位置**：独立位于 **`Hub/server-node/`**（包名 `@codeparty/hub-server`，`"private": true`），不触碰 `Hub/HarnessHub.slnx`、`Hub/app/`、`Hub/server/`、`Hub/shared/` 与既有 `Hub/scripts/`（不改变既有 C# 分层与依赖边界）。

### 5.2 核心技术与依赖选型表

| 能力域 | 拟定方案 | 是否引入 npm 外部包 | 选型依据与风险对策 |
| --- | --- | --- | --- |
| **SQLite 存储与在线备份** | **Node 24 内置 `node:sqlite`**（`DatabaseSync` + `backup()`，实测内置 SQLite `3.53.4`，无 ExperimentalWarning） | **零外部依赖**（不选用 `better-sqlite3`） | 免除 Windows/Linux 原生 C++ (`node-gyp`) 编译工具链与 ABI 漂移风险；原生支持 `readOnly`、`enableForeignKeyConstraints`、`timeout: 5000` 及在线热备 `sqlite.backup()`。通过轻量 FIFO 异步写锁 + `BEGIN IMMEDIATE` 精确复刻 `SqliteDataSessionFactory` 并发模型；对大扫描（如万条搜索）保持强索引与边界，避免同步调用阻塞事件循环 |
| **数据库迁移引擎** | 自研轻量确定性 SQL 迁移器（读取/执行顺序对齐原 55 个 EF Core 迁移，并读写兼容 `__EFMigrationsHistory` 表） | **零外部依赖** | 保留 `HarnessHub` 既有的 64 张表结构与历史升级语义；兼容既有 C# 创建的租户库与迁移历史表，确保双实现可互通同一数据目录 |
| **HTTP / HTTPS 网关与路由** | **Node 内置 `node:http` / `node:https` / `node:tls` / `node:net`** | **零外部依赖** | 精确控制 `Host`/`Origin`、64 MiB/4 KiB/1.5 MiB 流式限流、Chunked 传输、`Range` 下载、SSE `flushHeaders()` + 15s 心跳、以及与 Worker 间的自签名 ECDSA P-256 证书指纹 Pinning（纯 `node:crypto` + DER 编码生成自签名证书，无需外部 `openssl` CLI） |
| **WebSocket（Browser Preview + 网关代理）** | **拟在切片 S2.7 引入 `ws`（`^8.18.x`）** | 1 个纯 JS 零传递依赖包（MIT） | `BrowserPreviewWebSockets` 需同时支持服务端 WS 升级、子协议 `harnesshub.browser-frame.v1`、分片重组、`4401–4422` 自定义关闭码与网关双向 `wss://` Pinning 代理；`ws` 纯 JS 无原生编译且比手写 RFC 6455 更稳健 |
| **JSON Schema Draft 2020-12** | **拟在切片 S2.7 引入 `ajv`（`ajv/dist/2020`）+ `ajv-formats`** | 2 个纯 JS 包（MIT） | `runtime-report.schema.json` 使用 Draft 2020-12 `$defs`、`allOf` 条件 `if/then`、`propertyNames` 及 `uuid`/`date-time` 格式断言；`ajv/dist/2020` + `ajv-formats` 可精确匹配 `JsonSchema.Net` 校验行为 |
| **MCP Streamable HTTP（`/mcp`, `/mcp/model`）** | **优先评估 `@modelcontextprotocol/sdk`（Stateless `StreamableHTTPServerTransport`），若存在协议版本/体积不兼容则降级为自建 Stateless MCP JSON-RPC 2.0 传输层** | 待 S2.8 协议探针实测后定夺（与 C# `ModelContextProtocol 2.3.0` 客户端互测） | 需严格匹配 `2025-11-25` / `2026-07-28` 版本协商、无状态 `POST`（JSON / SSE 响应）、26 vs 17 工具面与 `-32602` 错误语义；在 S2.8 前以最小探针对照 C# `McpClient` 验证 |
| **AES-256-GCM / SHA-256 / Zlib** | **Node 内置 `node:crypto` + `node:zlib`** | **零外部依赖** | 原生 OpenSSL 3.5.8 AES-256-GCM 认证加密（12B nonce + 16B tag + AAD）与 `zlib.inflateSync`（带有限输出长度保护），100% 互通 C# 密文与 PNG 校验 |
| **Decision 出站 HTTP 代理** | **Node 内置 `node:https` + 显式 `http.request(CONNECT)` 隧道** | **零外部依赖** | 完全忽略进程 `HTTP_PROXY`/`HTTPS_PROXY` 环境变量、禁用重定向与自动解压、严格 TLS 校验、4 MiB 响应体截断与生成池管理 |
| **S2.1 工程基础依赖** | **纯 Node 24 LTS 内置模块（0 外部依赖）** | **0** | 保持 S2.1 基础工程可在离线/任意干净 Node 24 环境直接运行 `npm test` 与 `npm run check` |

---

## 6. 可依次交付的迁移切片与验收标准

> 每个切片均须遵循：**有真实持久化/路由/校验实现，不提交空路由或虚假成功；交付时通过对应 `node --test` 单元测试、集成测试以及与 C# 对照实现的一致性核验。**

| 切片 | 交付范围 | 明确验收标准 |
| --- | --- | --- |
| **S2.1（本工作包）** | 契约盘点、路由/业务/测试映射、依赖选型、切片设计，以及 `Hub/server-node/` 独立工程基础（配置解析、契约常量/错误码、`.NET` 等价规范 JSON/哈希/游标/ExactMap 唯一键、`v1.` AES-GCM 与令牌原语、`node:sqlite` 会话与失败门闩恢复、工程自检） | 1. 产出完整设计与映射文档 `Hub/docs/node-server-migration.md`。<br>2. `Hub/server-node/` 独立运行 `npm test` 与 `npm run check` 全绿，并以实跑 C# 合成向量（中文、emoji、数字型键、`RawJsonNumber`、`DateTimeOffset` 极值游标、C#↔Node 双向 `v1.` AES-GCM 密文）、`ExactMap` 重复键拒绝、SQLite WAL/FK/FIFO 写锁全路径错误恢复与在线备份通过验证。<br>3. 未改动任何 C# 源码、既有脚本入口或并行分支负责的 `src/storage/migrations/` / `src/mcp/metadata/`，无空路由或虚假成功占位。 |
| **S2.2（存储、迁移与密钥基础）** | 完整 64 张表 DDL、55 个历史迁移兼容升级器、启动回填（`HubInstanceId`、缺失 `MembershipId` / `AutoTitle`）、`FileAttachmentStore`、`FileAttachmentUploadStore`、命令行 `--backup-database`、私有密钥文件与权限校验 | 1. 新库初始化生成与 C# `HarnessHubDbContext` 等价的 64 张表、索引、约束及 `__EFMigrationsHistory` 记录。<br>2. 能直接打开、升级并正确读写由 C# 服务创建的旧版本 SQLite 测试库（对齐 `MigrationUpgradeTests` 等 5 组迁移测试）。<br>3. `DecisionSecretProtector` / `KeyVaultSecretProtector` 与 C# 加解密双向互通（用 C# 生成密文在 Node 解密，反之亦然）。 |
| **S2.3（根网关与独立租户 Worker 托管）** | `TenantRegistry`（`tenants.json`、`desktop-access-token`、`enroll`/`bootstrap`）、`NativeCredentialResolver`、内部 ECDSA P-256 临时证书与 Pinning、`TenantWorkers` 懒启/并发/健康探针/诊断管道（`HARNESSHUB_DIAG/v1`）/优雅关闭、`UpdateEndpoints` | 1. 通过改造/指向 Node 可执行文件的 `Test-LinuxServer.py` 与 `Test-TenantIsolation.py`（核心隔离/认证/租户注册/重启保持/旧库不被打开）。<br>2. `GET /health/*`、`/updates/*`、`/api/v1/meta`（未认证）与 C# 字节级契约一致。<br>3. Worker 绕过网关直连（缺 `X-HarnessHub-Worker-Key` 或错 `ClientId`）一律 `401`；网关意外退出时 worker 通过 stdin EOF 自动退出。 |
| **S2.4（认证管线、桌面 RPC 底座与严格契约中间件）** | `ConnectorAuthenticationFilter`（含 60s `last_seen` 节流）、`DesktopAuthenticationFilter`、`Host`/`Origin`/Body 限流、语言本地化、`CommandExecutor` 事务与幂等重放、`DesktopEndpointExtensions`（`DesktopCall` CLR `MethodKey` 映射、22 个 `X-HarnessHub-*` 协商头过滤、`DesktopMessageReceipts` 信封）、`DesktopSessionPresence` | 1. 通过既有 WPF `RemoteServiceFactory` 直连 Node 服务端完成 `ProbeAsync`、会话续租与基础 RPC 往返。<br>2. 对齐 `AuthAndTransportTests`、`CommandPipelineTests`、`IdempotencyReplayTests`、`DelegationRetirementTests`、`DesktopTransportTests`（非业务部分）、`DesktopMessageReceiptTests`、`DesktopReceiverGroupCompatibilityTests`、`LocalizationAndDisplayMetadataTests`。 |
| **S2.5（协作核心：团队、群/私聊、分支、消息、附件与 SSE）** | Team/Agent/Connector/Role/UserCallName、Project CRUD/Archive/Pin/Hide/DM、ConversationBranches（创建/切换/删分支/清理历史/@分支上下文）、BranchPermissionPolicies、Message 发送/提及校验/搜索/标记、附件（内联/群目录/分片上传/下载/头像 PNG 校验）、`/api/v1` 与 `/desktop/v1` 项目 SSE 事件流 | 1. 对齐覆盖 `MembershipTests`、`DirectConversationTests`、`ProjectArchiveTests`、`TeamRoleTests`、`UserCallNameTests`、`ConversationBranchTests`、`ConversationBranchDeletionTests`、`BranchContextTests`、`BranchHistoryTests`、`BranchPermissionPolicyTests`、`UnifiedBranchPermissionTests`、`PartialBranchPermissionTests`、`MessageAddressingTests`、`LiteralNewlineBodyTests`、`ConversationSearchTests`、`MessageMarkerTests`、`MessageAttachmentTests`、`AttachmentUploadTests`、`GroupAvatarTests`、`EventStreamTests`、`GroupMessageNotificationTests`、`BranchGroupMessageNotificationTests`、`LockedGroupReceiverTests`、`DesktopFiles`。 |
| **S2.6（Receiver 生命周期、会话状态、工作流与计量账本）** | `ReceiverDiscoveryService`（`hhr_`）、`ReceiverEndpointService`、Receiver `report/renew/release/thoughts`、Workspace 意图与 SSE 流、BranchSessions + 30s 清扫服务、Interactions / ApprovalScopes / OperationApprovals / TurnControls / TurnSteering / EventFailures、SessionTasks / ReceiverWork / BackgroundTasks、ModelSettings / RouteModelSettings、SharedMcps / SharedSkills / Extensions / SkillRequests、FriendClones / ReceiverLaunches、LifetimeCosts / UsageLedger / Quotas / Resources | 1. 与第一阶段真实 `Receiver`（mock/smoke）完成发现、配对、消息投递、工作区绑定、模型切换、扩展激活与分支会话关闭联调。<br>2. 对齐全部 20+ 组 Receiver 与协作领域测试文件。 |
| **S2.7（Telemetry、Decision API、Key Vault 与 Browser Preview WS）** | `RuntimeReportValidator`（`ajv/dist/2020`）、`TelemetryRateLimiter`、`UsageAggregation`（定点数精确汇总）、`DecisionService` + `DecisionHttpTransport`（`CONNECT` 代理）+ `GoogleDecisionsProvider`、`KeyVaultService`（含 Website Accounts 与审计/使用日志）、`BrowserPreviewService` + `ws` 服务端与网关双向 WS 代理 | 1. 对齐 `TelemetryTests`、`TelemetryInfrastructureTests`、`UsageAggregationTests`、`DecisionServiceTests`、`DecisionHttpTransportTests`、`DecisionSecretProtectorTests`、`GoogleDecisionsProviderTests`、`KeyVaultTests`、`BrowserPreviewTests`。 |
| **S2.8（MCP 双面集成、双实现差分验收与入口切换准备）** | `/mcp`（26 工具）与 `/mcp/model`（17 工具）Streamable HTTP、`tool_help` 12 主题、MCP 附件块输出；Codex 牵头的 C# vs Node 双实现差分验证套件；`Hub/scripts/` 与 `Hub/packaging/` 切换方案及文档更新 | 1. C# `ModelContextProtocol 2.3.0` 客户端连 Node `/mcp` 与 `/mcp/model` 通过 `McpTests`、`McpAttachmentTests`、`McpModelSurfaceTests`、`McpToolHelpTests` 等价测试。<br>2. 通过全量 `Test-Smoke`、`Test-LinuxServer.py`、`Test-TenantIsolation.py --decision-only` 与真实 Windows WPF 客户端端到端差分测试。 |

---

## 7. 已识别未解决风险与前置注意事项

1. **Windows NTFS ACL 权限创建与校验（高 — 后续接入验收门禁）**：
   - C# `DesktopTokenFile.cs`、`ServerDataDirectory.cs` 与 `PrivateFileAesGcmKeyStore.cs` 在 Windows 上使用 `System.Security.AccessControl` 创建受保护 DACL 并拒绝 `Everyone`/`Authenticated Users`/`Users` 读权限；Node 标准库 `fs.chmodSync` 在 Windows 上无法设置精细 NTFS ACL。
   - **现状与门禁**：S2.1 已完成 Unix `0700`/`0600` 检查与**基于合成数据的 C#↔Node 双向 AES-256-GCM 密文互通验证**，尚未在 Windows 实作或验收 NTFS ACL 守护。**准入标准**：在 S2.2/S2.3 交付并在 Windows 接管密钥/令牌文件前，必须实现等价 Windows ACL 写入与读取校验（如受限 `icacls` / Win32 helper）并在 Windows CI 上对权限过宽密钥文件实测拒绝。
2. **Windows 同会话 `--stop` 命名内核事件兼容性（中 — 入口切换验收门禁）**：
   - 现有 `Hub/scripts/Stop-Server.ps1` 调用 `HarnessHub.Service.exe --stop` 通过 Windows 命名 `EventWaitHandle`（`Local\HarnessHub.Server.Stop.<24hex>`）停止同会话后台开发服务。Node.js 原生不支持打开 Win32 `EventWaitHandle`。
   - **现状与门禁**：S2.8 切换 `Hub/scripts/` 与安装包入口前，必须确定跨平台同会话本地控制信号（如 PID/控制文件 + 进程验证或 PowerShell/Win32 桥接）并与 `Stop-Server.ps1` 一并纳入 Windows CI 停机验收门禁。
3. **EF Core 迁移与 `Guid` / `DateTimeOffset` 数据互通精度（高）**：
   - 现有 C# SQLite 表以字符串存小写 `D` 格式 UUID（经 `AddConversationBranches.cs` 确认）及毫秒精度 UTC RFC 3339 时间，部分检查约束依赖精确枚举大小写（如 `runs` 的 `'Accepted'`, `'Running'`, `'CancelRequested'`, `'Unknown'`）。Node 迁移器与查询层（由并行 `src/storage/migrations/` 协同对接）必须严格对齐全部 64 张表、索引、检查约束与 `__EFMigrationsHistory` 命名。
4. **`BigInt(10^9)` 定点成本聚合与 DTO / 数值规范化边界（中）**：
   - `CanonicalJson.HashRequest` 对 `decimal`（保留 `1.0m` 标度）与 `JsonNode.Parse` 原始词素（保留 `-0`/`1.0`/`1e21`）行为均区别于普通 JS IEEE-754 `number`（后者将 `1.0` 压成 `1`），且 C# `HarnessJson.Options` 默认启用 `DefaultIgnoreCondition.Never`（序列化写出 `null` 缺省字段）。S2.4–S2.7 迁移各命令/遥测 DTO 时，须为每个操作建立精确字段形状模板、以 `RawJsonNumber` 保留标度字段并用 `1e-9` 定点 `BigInt` 累计成本，按实跑 C# 向量持续差分对拍。
5. **`DesktopProtocol.MethodKey` CLR 签名紧耦合（中）**：
   - 保留现有 WPF 客户端意味着 Node 服务端必须精确维护 `IAdminService`/`IQueryService`/`ICommandService`/`IMetaQuery`/`IApplicationInfoQuery`/`IReceiverResourceService` 的 `.NET CLR MethodKey` 路由表与重载区分（约 120+ 方法签名），任何客户端未变动的契约调整都必须以共享 `MethodKey` 表为基准。
6. **Node.js `node:sqlite` 同步调用与事件循环延迟（中）**：
   - `DatabaseSync` 为同步绑定。单租户独立 Worker 下写入已串行化影响较小，但对根网关 `NativeCredentialResolver` 最多扫描 32 个租户 DB，以及万条消息搜索等重查询，需做好索引覆盖、单次查询上限与响应超时监控（必要时把网关跨租户扫库下沉到轻量 worker thread 池）。
7. **Streamable HTTP MCP 协议版本与 C# SDK 互操作性（中）**：
   - Hub 对外声明 `mcp/2025-11-25` 与 `mcp/2026-07-28`，且要求无状态 POST + 精确 `-32602` 与 `ImageContentBlock` 输出。须在 S2.8 前用 `ModelContextProtocol 2.3.0` 客户端对照验证 npm `@modelcontextprotocol/sdk` 是否原生支持 `2026-07-28` 及无状态模式，否则采用自建无状态 Streamable HTTP 处理器。
8. **Reparse Point / Symlink 防护与 PNG 解压边界（低–中）**：
   - Node 中 `fs.lstatSync` 可检测 POSIX symlink 与多数 Windows symlink/junction，但对特殊 NTFS reparse point 需在 Windows 环境补充实测；PNG `zlib.inflateSync` 须传入 `maxOutputLength` 严格限制为 `height * (1 + rowBytes)` 以防压缩炸弹。
