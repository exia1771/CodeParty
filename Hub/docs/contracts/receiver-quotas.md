# 好友剩余额度（RQ-C1）

- 日期：2026-11-07
- 状态：Hub 已实现（2026-11-07：同步入口、`receiver_quota_states` 表、桌面投影已交付，`meta.entries.receiver_quotas = true`；桌面槽位已就位）；各 Receiver 的取数待各自实现
- 用户要求：“显示不同好友的剩余额度，但是不同 harness 的获取方式不同，显示也不同，有的就是余额，有的是5小时额度，周额度，还有积分啥的，但是显示希望可以统一，只需要做出合约，并在前端留下对应的显示槽位，具体的数据获取方式我会让各个 harness 自己实现。hub 显示的位置至少得是在头像悬浮提示，详情界面，其它位置你看着来。”
- 调用方：Receiver（写，经 Connector 认证的独立同步入口）；桌面（读，经既有好友 / 成员查询）。
- 共享 C#：`shared/HarnessHub.Contracts/Receivers/ReceiverQuotaDtos.cs`、`IReceiverQuotaService`、`MetaEntriesView.ReceiverQuotas`、`AgentAdminView.Quota`、`MemberView.Quota`。

## 1. 目标与边界

额度是**账号级**的展示数据：一个 Harness 登录的订阅 / API 账号还剩多少可用量。它不属于某个群、会话或回合，所以不挂在路由级的 `receivers.report.runtime` 上，而是像[好友累计费用](friend-lifetime-costs.md)一样按 Connector 同步、按好友投影。

- 只做展示：不进入用量账本、费用合计、预算或调度，不阻止发送消息，Hub 不据此自动停用好友。
- Hub 不认识任何厂商：不解析原生日志、不调用厂商 API、不内置“5 小时”“周”之类的规则。Receiver 把原生来源映射成本文的**额度项**，Hub 只校验结构并原样投影。
- 未知不显示为 0。没有上报就不显示额度槽位；某一项拿不到数值时 `remaining` 为 null，桌面写“未知”。
- 不上报账号邮箱、账号 ID、密钥、组织名或原生错误正文。`label` / `plan` 只是给人看的短文字。

## 2. 统一模型：额度快照 + 额度项

各家的“余额”“5 小时额度”“周额度”“积分”在桌面上都画成同一种东西，即一个**额度项**（meter）：

> 名称 · 剩余（数值 + 单位）· 可选的上限 → 进度条 · 可选的重置时间 · 紧张程度 · 数据质量

```json
{
  "observed_at": "2026-11-07T08:00:00Z",
  "plan": "Max 套餐",
  "stale_after_seconds": 900,
  "meters": [
    {"id": "five_hour", "label": "5 小时", "kind": "window", "unit": "percent",
     "remaining": "37", "resets_at": "2026-11-07T10:12:00Z", "window_seconds": 18000, "quality": "reported"},
    {"id": "weekly", "label": "本周", "kind": "period", "unit": "percent",
     "remaining": "82", "resets_at": "2026-11-10T00:00:00Z", "window_seconds": 604800, "quality": "reported"},
    {"id": "balance", "label": "余额", "kind": "balance", "unit": "currency", "currency": "CNY",
     "remaining": "12.5", "level": "low", "quality": "reported"},
    {"id": "credits", "label": "积分", "kind": "credits", "unit": "credits", "unit_label": "积分",
     "remaining": "1200", "limit": "2000", "resets_at": "2026-12-01T00:00:00Z", "quality": "estimated"}
  ],
  "error": null
}
```

### 2.1 快照 `ReceiverQuotaSnapshot`

| 字段 | 必填 | 规则 |
| --- | --- | --- |
| `observed_at` | 是 | RFC 3339，Receiver 取得这份快照的时间；不得晚于 Hub 时间 5 分钟以上 |
| `plan` | 否 | 套餐 / 账户类型的显示名，1–32 字符，无控制符；不含账号标识 |
| `stale_after_seconds` | 否 | 60–86400，缺省 900。超过 `observed_at + stale_after_seconds` 的数据桌面标“过期” |
| `meters` | 是 | 0–16 项，`id` 唯一；**数组顺序就是展示顺序**，Receiver 把最重要的放前面 |
| `error` | 否 | 最近一次刷新失败（见 2.3）；为 null 表示最近一次成功 |

`meters` 为空且 `error` 为 null 表示“这个账号没有额度概念”（例如自带 Key 不限量），桌面显示“未提供额度”，不显示进度条。

### 2.2 额度项 `ReceiverQuotaMeter`

| 字段 | 必填 | 规则 |
| --- | --- | --- |
| `id` | 是 | `^[a-z0-9][a-z0-9_.-]{0,63}$`，同一 Connector 跨次同步保持稳定（桌面用它保持行身份） |
| `label` | 是 | 显示名，1–24 字符，无控制符；如“5 小时”“本周”“本周 · Opus”“余额”“积分” |
| `kind` | 是 | `window`（滚动窗口，如 5 小时）/ `period`（固定周期，如日 / 周 / 月重置）/ `balance`（预付余额）/ `credits`（积分 / 点数）/ `other` |
| `unit` | 是 | `percent` / `currency` / `tokens` / `requests` / `credits` |
| `currency` | unit=currency 时必填 | ISO 4217 三位大写；其他 unit 不得出现 |
| `unit_label` | 否 | 仅 unit=credits，1–8 字符，如“积分”“点”；缺省显示“积分” |
| `remaining` | 否 | 剩余量，十进制字符串，可带前导 `-`（欠费 / 超额），最多 18 位整数、12 位小数，无指数；null 或缺席 = 未知 |
| `limit` | 否 | 本周期上限，非负十进制字符串，规则同上；null = 没有上限或不知道（余额通常没有） |
| `resets_at` | 否 | 下次重置 / 恢复的时间，RFC 3339 |
| `window_seconds` | 否 | 窗口或周期长度，1–31622400；仅用于说明文字（“5 小时窗口”），桌面不据此推算重置时间 |
| `level` | 否 | `normal` / `low` / `critical` / `exhausted`，Receiver 的紧张程度判断；缺席时桌面按 2.4 推算 |
| `quality` | 是 | `reported`（原生 / 提供方直接给出的数）/ `estimated`（Receiver 自己按本地用量推算的数） |
| `observed_at` | 否 | 这一项单独的取得时间（各项来源刷新频率不同时用）；缺席沿用快照的 `observed_at`，不得晚于它 |

附加约束：

- unit=percent：`remaining` 在 0–100 之间，`limit` 必须缺席（隐含 100）。提供方只给“已用 x%”时，Receiver 报 `100 - x`。
- 其他 unit：只知道已用量和上限时，Receiver 自己算出 `remaining = limit - used`，Hub 不接收 `used`。`remaining` 可以大于 `limit`（赠送额度），桌面进度条封顶在满格。
- 只有确实观测到零才报 `"0"`。

### 2.3 刷新失败 `error`

`{"code": "unavailable" | "unauthorized" | "rate_limited" | "unsupported", "at": "RFC 3339"}`。

刷新失败时 Receiver **照常同步**：`meters` 放上次成功取得的各项（保留它们原来的 `observed_at`），并带上 `error`。桌面照常显示旧值，按时间标“过期”，并加一句“最近一次刷新失败：未授权 / 暂时取不到 / 被限流 / 不支持”。`unsupported` 表示这个账号或版本根本拿不到额度，通常和空 `meters` 一起出现。不得携带原生错误正文。

### 2.4 桌面的统一推导（Hub 不落库这些值）

- **比例**：`unit=percent` 时为 `remaining / 100`；其他 unit 在 `remaining` 和 `limit` 都已知、且 `limit > 0` 时为 `remaining / limit`；否则未知，进度条画成空的虚线槽，不画成满或空。
- **紧张程度**：有 `level` 就用 `level`；否则 `remaining ≤ 0` 视为 `exhausted`，比例 < 10% 视为 `critical`，< 25% 视为 `low`，其余为 `normal`；比例未知且没有 `level` 时不判断（中性色，不标“紧张”）。
- **过期**：当前时间超过 `observed_at + stale_after_seconds`；或 `resets_at` 已经过去（额度大概率已经恢复，等待新快照）。过期项照常显示，但标“过期”或“已到重置时间”，不参与紧凑槽位的“紧张”提醒。
- **离线**：Connector 当前没有活租约时，整份快照标“离线前”，仍显示。
- **紧凑槽位**选择：在所有来源、所有未过期的项中取紧张程度最高的一项；同级取比例最低者；再同级取数组靠前者。

## 3. 写入：`POST /api/v1/receiver-quotas/sync`

只有 `meta.entries.receiver_quotas = true` 时 Receiver 才调用；旧 Hub 不发布这个 gate 时 Receiver 不调用，界面与现在一致。

当 `meta.entries.receiver_display_metadata = true` 时，`ReceiverQuotaMeter` 可额外携带可选 `label_key` 与 `label_subject` 供桌面按当前语言渲染系统额度名称；未携带 `X-HarnessHub-Receiver-Display-Metadata: 1` 的读取响应会省略这两个字段。

- 认证：Connector Bearer Token，同[好友累计费用](friend-lifetime-costs.md)：实例 ID 必须持有当前活 ReceiverLease，好友 / Connector / Token 有效；身份从认证取，不接受调用方指定好友。不要求项目权限或当前路由，不映射 MCP，不开放远程管理。
- 不消耗 report / renew 的 seq，也不延长租约。

请求 `ReceiverQuotaSync`：

```json
{"receiver_instance_id": "00000000-0000-0000-0000-000000000001", "snapshot": { "...": "见 2.1" }}
```

- `snapshot` 为 null：清除这个 Connector 的额度（例如账号已登出、改为不支持）。
- **整份覆盖**：每次同步替换该 Connector 的全部额度项，没有部分更新。
- 顺序：`observed_at` 早于已存快照的请求不覆盖，返回已存水位；相同或更晚的覆盖（同一时间重复提交幂等）。
- 响应 `ReceiverQuotaSyncResult`：`{"connector_id": "...", "accepted_observed_at": "..." | null}`，`accepted_observed_at` 是 Hub 当前保存的快照时间（清除后为 null）。

建议的同步节奏（不是 Hub 的强制规则）：启动 / Hub 变化后同步一次；每个原生回合结束后若额度变化则同步；空闲时按 `stale_after_seconds / 2` 左右刷新；两次同步间隔不少于 30 秒。Hub 可以对过密的请求返回既有 429。

错误：结构、范围、枚举、重复 `id`、unit / currency 组合非法 → 422 `VALIDATION_ERROR`，只描述字段规则，不回显输入；认证 / 租约 → 既有 401 / 403 / 409。

## 4. 读取：桌面投影

```json
"quota": {
  "sources": [
    {"connector_id": "...", "harness_name": "Claude Code", "live": true,
     "received_at": "2026-11-07T08:00:02Z", "snapshot": { "...": "见 2.1" }}
  ]
}
```

- `AgentAdminView.quota` 与仅桌面的 `MemberView.quota` 都是 `AgentQuotaView`：好友全部**未撤销** Connector 中同步过额度的来源，按 `received_at` 从新到旧排列。Connector 级的成员查询不提供这个字段。
- `live`：该 Connector 现在持有活租约。`harness_name` 取自 Connector 自报的 Harness 名，可为 null。
- Hub 实现了本契约后，桌面查询总是返回非 null 的 `quota`（没有来源时 `sources` 为空）；`quota` 为 null 只表示旧 Hub 或受限查询，桌面不得据此清掉已显示的额度。
- 桌面把成员当前参与的 Connector 排在第一位展示，其余来源随后（客户端自己排序，Hub 不需要按群排序）。

生命周期：撤销 Connector 后它的来源从投影中消失；删除好友后整份额度删除（额度是即时数据，不像累计费用那样冻结保留）；租约过期只把 `live` 置 false，保留最后一份。Hub 只存每个 Connector 的最新一份，不保存历史。

## 5. 桌面显示（槽位已在客户端就位）

统一样式：每个额度项一行，名称 + 剩余文字 + 细进度条 + 重置时间；紧张程度用颜色**和**文字一起表达（“紧张”“告急”“已用尽”）；`estimated` 标“估算”，过期标“过期”，离线标“离线前”。剩余文字按 unit：`剩 37%`、`CNY 12.5`、`剩 1.2M / 5M Token`、`剩 45 / 50 次`、`1,200 / 2,000 积分`；重置写“2 小时 14 分后重置”或“11-10 周一 08:00 重置”。

| 位置 | 内容 |
| --- | --- |
| 聊天里名字 / 头像的悬浮提示（`RuntimeTip`） | “额度”小节，最多 3 项，多出写“另有 N 项，点头像查看” |
| 全景好友坞的头像悬停卡 | 同上 |
| 成员详情对话框 | “剩余额度”卡：全部来源、全部项、套餐名、更新时间、过期 / 离线 / 刷新失败说明；没有上报时写明“没有上报额度，不显示也不算作 0” |
| 好友资料页 | 同成员详情 |
| 左侧好友列表 | 仅当紧凑槽位那一项为紧张 / 告急 / 已用尽时，在名字后显示小徽标（如“5 小时 剩 8%”），平时不占位 |

## 6. 给 Harness 实现者：映射示例（非规范）

以下只是示意怎么套进统一模型，字段名以各 Harness 实际能拿到的来源为准：

| 原生情况 | 映射 |
| --- | --- |
| 订阅制，给出 5 小时窗口和周窗口的“已用百分比”与重置时间 | 两项：`kind=window, unit=percent, remaining=100-已用, window_seconds=18000` 和 `kind=period, unit=percent, window_seconds=604800`，都带 `resets_at` |
| 某个模型单独有周限额 | 再加一项 `id=weekly_opus`、`label="本周 · Opus"` |
| 预付费 API，只能查余额 | `kind=balance, unit=currency, currency=CNY, remaining=余额`，无 `limit`；Receiver 按自己的阈值给 `level` |
| 多币种余额 | 每个币种一项（`balance_cny`、`balance_usd`） |
| 积分 / 点数，月初发放 | `kind=credits, unit=credits, unit_label="积分", remaining, limit=本月发放量, resets_at=下月初` |
| 只知道本地已用 Token，没有官方额度 | 若配置了上限：`unit=tokens, limit=配置值, remaining=上限-已用, quality=estimated`；没有上限就不报这一项 |
| 账号拿不到额度（自带 Key、版本太旧） | `meters: []`，`error.code=unsupported`；或干脆不同步 |

## 7. 兼容与验证

- 旧 Receiver 不同步：桌面不显示额度槽位（详情卡写“未上报”），行为与现在一致。旧 Hub 不发布 gate：新 Receiver 不调用。
- 新增字段都可选；不改变 `receivers.report`、`runtime`、费用估算或累计费用的任何语义。
- 服务端验证（已有）：`server/tests/HarnessHub.Server.Tests/ReceiverQuotaTests.cs` 经真实 HTTP、Connector 认证和隔离 SQLite 覆盖活租约 / 他实例 409、gate、整份覆盖、旧观测忽略、null 清除、刷新失败保留旧项、全部字段规则 422 且不回显输入、多 Connector 按 `received_at` 排序、仅桌面可见、撤销 Connector / 删除与恢复好友 / 租约过期后的投影；迁移 `AddReceiverQuotas` 仅新增一张表。
- 桌面检查（已有）：`client/tests/ChatChrome.Checks/FriendQuotaChecks.cs` 覆盖各 unit 的文字、比例与紧张程度推导、未知不为 0、过期与已到重置时间、离线、刷新失败、乱序刷新不回退，以及四处槽位渲染与截图。
- 没有真实 Harness 联调前，不得称为“额度显示已验收”。
