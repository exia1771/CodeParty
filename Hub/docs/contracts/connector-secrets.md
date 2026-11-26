# 接入端密钥契约（S-C1 / v1.0）

- 日期：2026-10-23
- 状态：**已废止（2026-10-24）**。用户决定 Hub 不再保管模型 Key（“如果 receiver 掌管 api key，那么 hub 的模型密钥删除，毕竟是 harness hub 不是 LLM hub”）：接口、表 `connector_secrets` 与桌面“模型密钥”界面已删除（迁移 `RemoveConnectorSecrets`），模型 Key 由接收端自己保管。下文仅作历史记录，见 `receiver-discovery.md` §6
- DTO：`shared/HarnessHub.Contracts/Secrets/ConnectorSecretDtos.cs`

## 1. 目标与边界

本机用户在 Hub 里为某个**接入端（Connector）**保存模型 API Key 等密钥；该接入端的外部接收端启动时，如果需要，用自己的 Connector Token 经 HTTP 按名字取回，放进它启动的原生 Harness 进程环境。

- Hub 只做加密保管和认证后的交付。它**不调用模型、不启动 Harness、不判断某个 Harness 需要哪些 Key**（acp-participation C0-5）。要不要读、什么时候读、读不到怎么办，都由接收端决定。
- 密钥属于接入端，不属于好友（Agent）：同一好友的 Windows 接入端和 WSL 接入端各存各的。
- Connector Token 仍是团队协作凭据，不是模型 Key；两者用途不同，也不能互相代替。

## 2. 对象

一条密钥 = `(connector_id, name)` 唯一，保存：

| 字段 | 说明 |
| --- | --- |
| `connector_id` | 所属接入端 |
| `name` | 槽位名，就是 Harness 期望的环境变量名，正则 `^[A-Z][A-Z0-9_]{0,63}$`（例如 `DEEPSEEK_API_KEY`） |
| 密文 | Windows DPAPI（当前用户范围）加密；附加熵绑定 `connector_id` 与 `name`，把一行密文挪到别的接入端或别的名字下无法解密 |
| `updated_at` | 最近一次设置时间 |
| `last_read_at` | 接收端最近一次成功读取时间；**替换值时清空**，用来确认新值是否已被取走 |

- 值：UTF-8 编码后 1–8192 字节；不得含控制字符（U+0000–U+001F、U+007F，包括换行和制表符）。服务端不修剪空白，客户端在提交前去掉首尾空白（粘贴常带换行）。
- 每个接入端最多 32 个名字；第 33 个返回 422 `VALIDATION_ERROR`（`field=name`）。
- 只存在本机数据目录的 SQLite 表 `connector_secrets` 里（与数据库同目录、非同步目录）。数据库里没有明文列。

### 状态 `state`

| state | 含义 | 界面 |
| --- | --- | --- |
| `set` | 本机当前用户能解密 | “已设置 · 更新时间 · 最近读取时间” |
| `unreadable` | 解密失败：数据目录被复制到另一台机器 / 另一个 Windows 用户、从备份恢复、或密文损坏 | “需要重新填写”；不报错、不崩溃，重新设置即恢复 |

总览查询会在本机试解密一次以判断 `state`，解出的明文立即丢弃，不返回、不缓存。

## 3. 桌面命令（仅本机管理员）

`IAdminService` 上的两个命令只在 WPF 进程内可用；HTTP / MCP **不路由**，远程调用一律无入口。都走既有命令管道（幂等、`BEGIN IMMEDIATE` 事务），**不写事件**（密钥不属于任何群，也不该出现在 SSE 里）。

### 3.1 `admin.connectors.secrets.set`

`SetConnectorSecretAsync(connector_id, { name, value }, options)` → `ConnectorSecretView`

- 接入端不存在 404 `NOT_FOUND`；已撤销 422 `INVALID_TRANSITION`。
- `name` / `value` 按 §2 校验，失败 422 `VALIDATION_ERROR`（`details.field` 为 `name` 或 `value`；消息不回显值）。
- 同名已存在即替换：写新密文、`updated_at=now`、`last_read_at=null`。
- 结果只有名字、`state=set` 和时间，**不含值**；命令记录 `commands.response_json` 因此也不含值。
- 幂等：`request_hash` 由 `connector_id`、`name` 和**值的 SHA-256 摘要**计算，`commands` 表不保存请求体。同键同内容重放返回原结果；同键不同值 409 `IDEMPOTENCY_CONFLICT`。
- 非 Windows 平台无法使用 DPAPI：422 `UNSUPPORTED_CAPABILITY`。

### 3.2 `admin.connectors.secrets.clear`

`ClearConnectorSecretAsync(connector_id, name, options)` → `OkResult`

- 接入端不存在、名字不存在 404 `NOT_FOUND`；`name` 格式错误 422 `VALIDATION_ERROR`。
- 删除后接收端再读得 404。

### 3.3 撤销接入端

`admin.connectors.revoke` 在同一事务里删除该接入端的全部密钥。撤销后接收端的 Token 失效，读取得 401 `TOKEN_REVOKED`；密钥已不在库里。

好友归档不删密钥（取消归档后恢复使用）；归档期间该好友所有 Token 认证失败，读取同样 401。

### 3.4 总览 `GetTeamConnectorSecretsAsync(team_id)`

→ `ConnectorSecretsResult { secrets: ConnectorSecretView[] }`，按好友名、接入端、名字排序；只返回名字、`state` 和时间。仅桌面管理员；团队不存在 404。接入弹窗按 `connector_id` 过滤同一结果。

## 4. 接收端读取（仅 HTTP）

```http
GET /api/v1/connector/secrets/{name}
Authorization: Bearer <connector token>
```

成功 200：

```json
{ "request_id": "req-…", "data": { "name": "DEEPSEEK_API_KEY", "value": "sk-…" } }
```

- 只能读**认证主体自己的接入端**的密钥；没有 `connector_id` 参数，也就无法指定别人的接入端。要求 Token 有效、接入端未撤销、好友未归档（与所有业务入口相同的认证）。
- 一次只读一个名字；**没有列出名字或批量取值的接口**，名字列表只在桌面总览里能看到。
- 成功读取更新 `last_read_at`，**不写事件、不写命令记录、不进收件箱**。
- 所有响应（含错误）带 `Cache-Control: no-store`。
- 不加 MCP 工具：模型看不到这个能力。

### 错误

| 场景 | 状态 / code |
| --- | --- |
| 未带 Token / Token 无法识别 | 401 `UNAUTHENTICATED` |
| Token 撤销或过期、接入端已撤销、好友已归档 | 401 `TOKEN_REVOKED` |
| 非接入端主体（进程内的本机管理员调用 `IQueryService`） | 403 `FORBIDDEN` |
| `name` 格式非法 | 422 `VALIDATION_ERROR`（`field=name`） |
| 该接入端没有这个名字 | 404 `NOT_FOUND` |
| 解密失败（换机器 / 换用户 / 备份恢复） | 409 `SECRET_UNREADABLE`，`retryable=false`；需要用户在 Hub 里重新填写 |

接收端遇到 401 / 403 / 404 / 409 都不要循环重试；按自己的约定报认证缺失（例如 ACP 的 `auth_required`）并退出或等用户处理。

## 5. 隐私（硬性）

明文只出现在三处：用户输入时的客户端内存；读取请求里 DPAPI 解密后写进 HTTP 响应的瞬间；接收端进程内存 / 原生子进程环境。

- 不进：数据库明文、日志、事件、SSE、快照、命令幂等记录、错误详情、截图和测试快照。
- 共享 DTO 里携带值的类型（`SetConnectorSecretCommand`、`ConnectorSecretValue`）重写 `ToString()`，不打印值。
- 客户端输入用 `PasswordBox`，保存后和关闭弹窗时清空；保存后只显示“已设置 · 更新时间 · 最近读取时间”，**不回显、不显示末几位**。替换和清除需要二次确认。

### 已知限制：同一信任域

接收端和它启动的模型共用一台机器、一个 Connector（C0-10）。模型若能在那台机器上读到 Connector Token，也就能经 HTTP 取到 Key——这个 Key 本来就在 Harness 进程环境里。Hub **不宣称**能防住同机模型自取；能做的是：不进 MCP 工具面、不进日志 / 事件 / 快照，并在界面显示最近读取时间，便于发现异常读取。

## 6. Meta 与兼容

- `contract_version` 保持 `1.0`。`GET /api/v1/meta` 的 `entries.connector_secrets=true` 表示本构建提供 §4 的读取端点；旧 Hub 没有这个字段（视为 `false`），读取端点返回 404。
- 新表用 EF 迁移添加，不回填；旧数据库升级后没有任何密钥。
- 现有接收端不受影响：不读就没有任何变化；环境变量方式继续可用。建议接收端配置 `api_key_source: "env" | "hub"`，选 `hub` 时只在启动时按名字读取一次，失败即报认证缺失。
- 共享 DTO 增加：`SetConnectorSecretCommand`、`ConnectorSecretView`、`ConnectorSecretsResult`、`ConnectorSecretValue`、`ConnectorSecretStates`；错误码 `SECRET_UNREADABLE`（409）；`MetaEntriesView.ConnectorSecrets`；`IAdminService.SetConnectorSecretAsync / ClearConnectorSecretAsync / GetTeamConnectorSecretsAsync`；`IQueryService.GetConnectorSecretAsync`。

## 7. 验收对照

| 编号 | 场景 | 预期 |
| --- | --- | --- |
| S-A1 | 为接入端保存 `DEEPSEEK_API_KEY` | 显示“已设置 · 时间”，不回显；数据库 / 日志 / 事件里搜不到明文 |
| S-A2 | 该接入端的接收端读取 | 返回值，`last_read_at` 更新，无事件 |
| S-A3 | 其他接入端 / 管理员 / MCP 读取 | 404 / 403 / 无此工具 |
| S-A4 | 替换、清除、撤销 | 新值生效且 `last_read_at` 清空 / 读取 404 / 读取 401 且密钥已删 |
| S-A5 | 数据目录换用户或机器 | 读取 409 `SECRET_UNREADABLE`，总览 `state=unreadable`，不崩溃 |
| S-A6 | 接收端 `api_key_source: hub` | 启动时读取并真实回复；失败报 `auth_required`，不重试刷请求（DeepSeek S-H1） |
