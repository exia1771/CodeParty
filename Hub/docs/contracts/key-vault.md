# Key Vault（租户密钥保险库，v1）

2026-11-30 · 实施基线。为租户提供独立的凭据隔离存储、好友受控引用与权限边界、轮换/撤销及真实使用审计底座；不改变既有 Decision API 密钥与配置，不复活已废止的 `connector_secrets`，不修改 legacy `/mcp` 与 `/mcp/model` 工具清单。

## 1. 能力与边界

- 协议协商头：`X-HarnessHub-Key-Vault: 1`（`DesktopProtocol.KeyVaultHeader`）。
- 仅当调用方携带 `X-HarnessHub-Key-Vault: 1` 时，`/desktop/v1/connection` 与 `/api/v1/meta` 的 `entries.key_vault` 才返回 `true`；旧客户端未 Opt-in 时省略该字段，保持严格 JSON 兼容。
- 资产与密钥隔离：
  - Key Vault 主密钥默认位于租户数据目录同级 `harnesshub-key-vault-keys/<数据目录名>.key`（或 `--key-vault-secret-key-file` / `HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE`），禁止落入租户数据目录内，也禁止与 Decision 密钥路径（`harnesshub-decision-keys`）重合；多租户网关 `TenantWorkers` 剥离该环境变量，避免跨租户共享。
  - 采用与 Decision 相同等级的私钥文件权限校验（Windows Protected ACL / Unix `0700`/`0600`）与 AES-256-GCM 认证加密，但使用独立 AAD 域标签 `harnesshub.key-vault.secret.v1\n{entryId:N}\n{secretVersion}\n{fieldKey}`；凭据轮换递增 `secret_version` 并清除旧密文，防止跨行替换、字段调包与版本回滚。
  - Key Vault 绝不读取、引用或暴露 Decision Provider 配置与密钥，也不保存系统连接令牌或代替 Receiver 环境变量。
- **凭据存储与使用**
  - `token`、`api_key`、`username_password` 均支持加密存储、授权、轮换、撤销与审计。用户名和密码分别按字段加密，元数据通过可选的非敏感 `account_label` 区分账号。
  - 只有服务端注册的受信任业务消费者（`IKeyVaultConsumer`）可以执行凭据消费，包括下文的网站登录。服务端不提供通用出站 HTTP 代理或 Receiver 通用明文拉取接口。
- **桌面管理员查看用户名**
  - 已通过桌面鉴权的客户端同时发送 `X-HarnessHub-Key-Vault: 1` 和 `X-HarnessHub-Key-Vault-Usernames: 1` 时，`/desktop/v1/connection` 与桌面 `GetMeta()` 返回 `entries.key_vault_usernames = true`。旧桌面与连接器 `/api/v1/meta` 均不收到该字段。客户端连接旧服务时沿用掩码提示。
  - 打开普通凭据或网站账号列表时，桌面按需调用 `IAdminService.GetKeyVaultUsernamesAsync(category)`（`POST /desktop/v1/rpc/admin`）。分类必填，只接受 `general` 或 `website_account`。未协商时报 `UNSUPPORTED_CAPABILITY`，连接器令牌不能访问桌面 RPC。
  - 服务端校验管理员身份，只读取本租户指定分类中未删除的 `username_password` 条目，仅解密当前版本的 `username`。响应为 `{entry_id, secret_version, username}` 对象数组，使用 `Cache-Control: no-store`。缺失、版本不符或无法解密的用户名会跳过，查询不改变条目状态。
  - 桌面按 `entry_id` 和 `secret_version` 匹配后显示完整用户名，未匹配时回退到原提示。切换分类或关闭全部设置时，桌面取消当前读取并清除完整用户名。用户名不写入日志、审计、诊断或本地缓存。好友、连接器与 MCP 均无此查询能力。密码、Token 和 API Key 始终不回显。

## 2. 身份归属、授权与生命周期

- **条目归属**：记录创建者身份 `owner_kind`（`user` | `agent`）与团队级 `owner_agent_id`。
  - 桌面管理员（`UserAdmin`）可管理租户内所有条目、查看元数据与完整历史、批准待审核条目、配置或撤销授权范围、轮换或撤销条目、终止正在使用中的会话（租约）。
  - 好友（已认证连接器 HTTP `/api/v1/key-vault/*`）仅可：
    1. 读取**自己创建**或**当前已获有效授权**条目的非敏感元数据（`GET /api/v1/key-vault/entries` / `{entryId}`）；
    2. 创建归属自身的条目（`POST /api/v1/key-vault/entries`，写后即加密，初始状态强制为 `pending_approval`，响应不含明文秘密且不自动生成任何使用授权）；
    3. 维护自己创建的未删除/未撤销条目元数据（`PATCH /api/v1/key-vault/entries/{entryId}`，仅可改显示名、账号区分标签、说明与建议用途，不得自批、修改秘密或管理授权）；
    4. 撤回自己创建且仍处于 `pending_approval` 的条目（`POST /api/v1/key-vault/entries/{entryId}/revoke`）。
- **目录与掩码**：桌面和好友的常规目录、详情及写操作响应均不包含凭据明文。目录与详情查询不触发解密，保留存在性标记（`has_secret`、`has_username`、`has_password`）与掩码提示（`secret_hint`，桌面还可获得 `username_hint`）。凭据修改沿用三态 `keep | replace | clear`。
- **授权范围（`KeyVaultGrant`）**：必须显式绑定团队级 `agent_id`、`scope_kind`（`any_authorized_session` | `project` | `branch`）、可选 `project_id`/`branch_id`、非空 `allowed_purposes` 白名单、可选 `consumer_key` 与可选 `expires_at`。好友读取元数据（`GET /api/v1/key-vault/entries` / `{entryId}`）与消费校验统一执行严格的会话/连接器绑定校验与作用域过滤：
  - 连接器必须归属当前活跃好友，且至少拥有一个当前未归档、有活跃分支、且成员路由仍指向该连接器（或尚未绑定专用参与连接器）的有效打开会话；成员切换至其他连接器或分支会话关闭后，原连接器立即被拒绝（包括未传 `project_id`/`branch_id` 的请求）。
  - 仅返回并放行与当前会话 `(project_id, effective_branch_id)` 作用域匹配的授权与待审归属条目（`project` 授权不暴露于未传项目或其它项目会话；`branch` 授权与带有来源作用域的 `pending_approval` 条目仅在其目标项目与分支会话中可见；仅在严格匹配当前会话时返回对应授权明细）。
  - 撤销条目、撤销授权或好友归档/过期时立即阻止继续使用并终止活跃租约。

## 3. 审计与使用记录边界

- **元数据读取 vs 真实使用**：
  - 好友读取条目列表或详情仅在不可变审计表 `key_vault_audit_logs` 记录 `metadata_read`，**绝不**创建 `in_use` 租约或 `succeeded` 调用记录，也不视作凭据消费成功。
  - 仅在受信任消费者边界发起实际消费时才写入 `key_vault_usage_logs`（`in_use` → `succeeded` / `failed` / `revoked` / `expired`），并对未授权/purpose 不匹配/作用域不符/无真实消费者/已撤销/过期等拒绝动作独立记录 `denied` 及原因码。
- **不可变固定审计 vs 可编辑说明**：`key_vault_audit_logs` 保存事件发生时的固定动作摘要（`fixed_summary`）与快照字段；后续修改条目 `display_name`、`description` 或 `account_label` 不改写已发生的历史固定日志。所有记录与脱敏备注均禁止落盘秘密明文、Authorization 头或敏感请求体。
- **元数据与备注防误填校验（及能力边界）**：创建、更新、审核、授权、轮换、撤销与消费请求会在入库前拒绝已知秘密明文（含本次提交及条目当前已存秘密）及常见凭据模式（`Bearer`/`Basic`、`Authorization`/`X-Api-Key` 头、敏感查询参数、`hht.`/`hhc.`/`hhr_`/`ghp_`/`gho_`/`github_pat_`/`xoxb-`/`xoxp-`/`sk-`/`AIza`/`AKIA`/PEM 私钥等），且错误响应绝不回显被拒文本或秘密内容。**局限性说明**：正则与已知值比对无法穷尽所有未知格式的自由文本，因此不能绝对保证任意未识别字符序列中不含秘密；调用方仍须确保 `display_name`、`account_label`、`description`、`allowed_purposes` 与 `note`/`reason` 仅填写非敏感信息。

## 4. 网站账号（Browser Use 专用分类与明确 HTTPS 起源绑定）

桌面「全部设置 → Key Vault → 网站账号」支持按域名管理多个账号、查看已保存的用户名、配置网站授权范围与查看审计记录。管理员查看用户名不会触发登录，也不会授予好友使用权限。

- **能力协商与向后兼容**：
  - 请求头 `X-HarnessHub-Key-Vault-Website-Accounts: 1`（`DesktopProtocol.KeyVaultWebsiteAccountsHeader`），与 `X-HarnessHub-Key-Vault: 1` 协同工作。
  - 携带该头时 `/desktop/v1/connection` 与 `/api/v1/meta` 的 `entries.key_vault_website_accounts` 返回 `true`，且列表、条目、授权、历史及审计 DTO 包含 `category`、`site_domain`、`site_origin`、`username_hint`、`last_used_at`、`website_domains`（含 `latest_used_at`）、`site_domain_snapshot`、`site_origin_snapshot`；未携带该头的旧端省略全部新增字段，确保严格 JSON 反序列化兼容。
- **分类与域名/起源模型**：
  - 条目分类 `category` ∈ `{ "general", "website_account" }`；既有无网站绑定的 `token`、`api_key`、`username_password` 旧条目默认为 `general`（`site_domain = null`、`site_origin = null`），迁移后保留原有密文 `secret_version` 与管理/授权能力，不得为其附加网站起源。
  - `website_account` 条目强制为 `kind = "username_password"`，只写加密存储真实 `username` 与 `password`：
    - `account_label` 对 `website_account` 为**可选**非敏感区分标签（≤120 字符），禁止填入真实用户名或密码明文；省略时服务端生成稳定非敏感标识（`acct-` 加条目 ID 前 12 位十六进制），更新时省略保持原值。显式提交的标签仍在同一归一化 `site_domain` 下忽略大小写唯一（重复按 `422 VALIDATION_ERROR` 拒绝），历史标签与唯一性约束不受影响；`general` 旧条目保持 `account_label` 可选且无唯一性约束。
    - `username_hint` 为写入或轮换 `username` 时生成的不可逆固定掩码提示（例如 `a••••@••••`、`o••••1` 或短值 `••••`），仅持久化于条目元数据并在桌面端返回；**绝不**在好友端暴露 `username_hint`、原始用户名或密文。
    - `last_used_at` 与域名分组 `latest_used_at` 仅统计非 `denied` 的实际消费会话时间（无实际消费记录时为 `null`）；好友列表与元数据读取绝不推进 `last_used_at`。
  - **网站账号的地址存储（`site_origin` + `site_domain`）**：
    - 存储边界与浏览/代填边界不同：`site_origin` 接受规范 `http://` 与 `https://` 起源，包含内网私网 IPv4/IPv6、`localhost` 与 `.local`/`.internal` 等内网主机（Exia 明确的内网 HTTP 场景），默认端口省略、非默认端口保留；禁止通配符（`*`）、路径、查询串、片段、userinfo（`@`）、反斜杠、控制字符与空白，长度 `<= 270`。该地址仅用于分组与展示，**不**授予网络访问、站点浏览或凭据代填权限。
    - `site_domain` 为归一化小写主机键（域名或 IP 字面量，`<= 253` 字符）；若调用方显式提交 `site_domain`，必须与 `site_origin` 的解析主机精确一致，否则按 `VALIDATION_ERROR`（422）拒绝。
    - 授权与自动代填继续只认公网 HTTPS：`KeyVaultGrant` 的 `site_origin` 绑定、`browser_login` 的 `document_origin == form_origin == entry.site_origin` 校验均不因 HTTP 账号存储而放宽。
    - 同一 `site_domain` / `site_origin` 下允许共存多个专用账号（通过 `display_name`、可选非敏感 `account_label` 与 `entry_id` 区分）。桌面 `KeyVaultCatalogView.website_domains` 与好友 `KeyVaultFriendCatalogView.website_domains` 按 `site_domain` 汇总，且好友侧**仅统计当前会话已授权或自建待审可见的条目**，不泄露同域名未授权账号的存在性或数量。
- **起源绑定授权与变更隔离**：
  - 为 `website_account` 创建或更新 `KeyVaultGrant` 时，推荐用途常量为 `browser_login`（`KeyVaultWebsitePurposes.BrowserLogin`），且授权记录必须锁定到条目当前的 `site_origin`（若提交 `site_origin` 参数，必须与 `entry.site_origin` 规范等价，跨起源输入一律拒绝；为 `general` 条目授权时禁止传入 `site_origin`）。
  - 管理员编辑 `website_account` 修改 `site_origin` 时，服务端原子吊销该条目既有全部活跃授权（`grant_revoked`）与活跃租约（`site_origin_changed`），防止旧起源授权静默迁移到新网站。好友维护自建 `pending_approval` 条目元数据时不可更改 `category` 或 `site_origin`。
  - 使用记录（`KeyVaultUsageAudit`）与审计日志（`KeyVaultAuditLog`）持久化不可变快照 `category_snapshot`、`site_domain_snapshot`、`site_origin_snapshot` 与执行设备快照（`device_connector_id`、`device_installation_id`、`device_display_name`），支持按 `category` / `site_domain` / `site_origin` 筛选历史；本阶段与二期均不暴露通用明文密码或 Cookie 读取接口。

## 5. 二期 `browser_login` 设备绑定与受信任两步消费端

1. **授权设备绑定（独立受 `X-HarnessHub-Key-Vault-Device-Bindings: 1` 门控，不占用 `ffd8e85` 已发送的 `X-HarnessHub-Key-Vault-Website-Accounts: 1`）**：
   - `/api/v1/meta` 与 `/desktop/v1/connection` 的 `entries.key_vault_device_bindings` 仅当请求携带 `X-HarnessHub-Key-Vault-Device-Bindings: 1`（`DesktopProtocol.KeyVaultDeviceBindingsHeader`）时返回 `true`。
   - 仅当客户端协商该新头时，`ConnectorView` 才投影 `receiver_installation_id`，`KeyVaultGrantView` 才投影 `device_bindings`，`KeyVaultUsageRecordView` 与 `KeyVaultAccessLogView` 才投影 `device_connector_id`、`device_installation_id`、`device_display_name`；仅发送 `X-HarnessHub-Key-Vault-Website-Accounts: 1` 的旧桌面（`ffd8e85`）一律省略上述字段，避免触发严格 JSON 反序列化异常。
   - `SaveKeyVaultGrantCommand` 支持 `allowed_receiver_connector_ids`（绑定时要求连接器归属该好友、未撤销且已配对非空 `ReceiverEndpoint.InstallationId`，最多 `16` 台）：旧端或未开通该能力的桌面编辑既有授权时省略该字段（`null`）**保留原设备绑定不变**；仅新版桌面显式提交空数组 `[]` 时清空既有设备绑定，非空列表覆盖更新。
   - 未绑定设备的历史授权完全保留既有非 `browser_login` 权限；执行 `browser_login` 时必须命中该授权 `device_bindings` 中当前在线设备的 `(connector_id, installation_id)` 及活动租约，否则拒绝（`device_not_authorized`）。
2. **受信任两步消费边界（`receiver_browser_login`）**：
   - 已注册 `KeyVaultBrowserLoginConsumer`（`consumer_key = "receiver_browser_login"`，`kind = "username_password"`，`category = "website_account"`，`purpose = "browser_login"`）；`POST /api/v1/projects/{project_id}/key-vault/browser-login`（Connector 鉴权）校验路由、预览、授权、设备与 `controller == "agent"` 后：
     1) **Step 1（未解密前）**：通过 WS 下发 `browser_login_prepare` 并等待 `browser_login_prepared`，核验 `ready == true`、`controller == "agent"`、`control_revision` 一致、`has_password_field == true`、`has_cross_origin_iframe == false` 且规范 HTTPS `document_origin == form_origin == entry.site_origin`；任一项不通过直接拒绝并记录审计，**绝不解密**。
     2) **Step 2（复核后内存短解密）**：在独立事务中复核授权未撤销/过期、设备未变更且控制权仍属 `"agent"` / `control_revision` 未变后解密并下发一次性短 TTL `login_request`（携带 `document_origin_expected`、`form_origin_expected`、`page_generation_expected`、`control_revision_expected`）；Receiver **只代填不自动提交表单**，收到 `login_result`（成功回执**必须**返回与 `entry.site_origin` 一致的规范 HTTPS `actual_origin`，缺失或空白按未通过 `actual_origin_missing` 处理；结果中的 `actual_origin` 仅反映 Step 2 回执上报并规范化的目标起源，缺失、非法或未收到回执时为 `null`、不回退 Step 1 `document_origin`，`actual_origin_mismatch` 时保留上报的不一致起源；默认 `outcome_code = "filled"`，摘要描述 `Filled authorized website credentials...`）后在 `finally` 中立即清零内存凭据并完成终态审计，仅返回脱敏 `BrowserLoginResult`，绝不回传明文密码、用户名或 Cookie。
