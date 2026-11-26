# 好友累计费用（RC2补充）

- 日期：2026-10-31
- 用户要求：“另外给一个累计费用，挂载到这个好友上的，一直到被删除之前的全部费用。”
- 范围：同一好友ID下全部接收端、群聊/私聊、原生会话和代次的已记录费用。改价不重算，币种不换汇。重开、换目录、隐藏/归档会话、移出群和撤销接收端均不清零。删除好友按既有归档语义冻结；恢复同一个ID保留累计，新增好友新ID重新累计。

## 同步契约

独立 `meta.entries.receiver_lifetime_costs=true` 协商 `POST /api/v1/receiver-costs/sync`。沿用Connector Bearer认证和活ReceiverLease，不要求项目权限/当前路由，不开放MCP或远程管理。实例ID必须是当前lease，好友/Connector/Token有效，身份从认证取，不接受调用方指定Agent。

```json
{
  "receiver_instance_id": "00000000-0000-0000-0000-000000000001",
  "scopes": [{"scope_id": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "revision": 1,
    "estimate": {"amounts": [{"currency":"USD","amount":"0.01"}],"quality":"estimated","completeness":"partial","source":"receiver.configured_prices"}}]
}
```

每批0–64个唯一scope；scope_id为不透明64小写hex，revision为1–9007199254740991安全整数。estimate沿用[费用估算契约](receiver-cost-estimates.md)的金额/币种/质量规则，且是会话累计，不提供model_id/pricing_version。响应 `data.connector_id` 为当前认证Connector，`data.accepted:[{scope_id,revision}]` 是Hub已保存水位。Receiver每次启动/Hub变化先以空scopes取得身份，只导出匹配的历史scope；后续回执身份必须一致。批次在同一写事务全部验证/写入；重复相同revision+相同内容幂等，同revision不同内容409 VERSION_CONFLICT；旧revision不覆盖，返回已存水位。新revision已知币种/金额不得消失或减少，partial不得升级complete。

Receiver scope身份包含Hub实例、安装实例、Connector、项目、membership、workspace代次及原生session；每个scope持久保存revision和当前累计，即使原路由不再存在也可同步。费用变化递增revision，未知不能清掉已知小计。每次启动/Hub变更重新同步全部当前Hub/Connector历史scope，再按变化同步，不仅报当前会话；失败不丢待同步状态，ACK只确认对应revision。

Hub单独持久化每个Connector/scope的最新累计及好友归属，不依赖receiver_reports和项目是否仍存在。按scope去重后按好友和币种相加，不把latest_turn和session同时相加，不进委托usage_groups/预算。金额采用精确固定点整数求和，不能经float/decimal窄化。

## 桌面读取与生命周期

`AgentAdminView.lifetime_cost`及仅桌面 `MemberView.lifetime_cost` 为 `AgentLifetimeCostView {estimate,updated_at,is_frozen}`。其他Connector的成员查询不提供跨接收端累计。无已知费用为unknown/unknown/空amounts，不假造免费。已有费用显示已知小计；好友终身范围可能缺少启用前/未上报历史，保守标partial，说明“累计已记录估算，缺失用量未计入”。不同币种分别显示，金额不静默截断。桌面好友合计是多个合法scope的精确和，整数位和币种数可以超过单scope写入上限；这不放宽Receiver入参约束。

删除好友后鉴权立即拒绝，拒绝后续同步，已存金额冻结，恢复后保留；新建同名好友不能继承。记录离开/重开会话前的最后已同步值，不推测尚未上报费用。客户端好友资料和成员详情均提供“累计费用”，不绑定当前聊天runtime，不因选端/换会话/清runtime而消失。

## 兼容与错误

旧Hub不发gate，新Receiver不调用；旧Receiver不提供快照，新Hub显示未知，不能将旧runtime当前快照反复作为增量。401/403/409/422沿既有错误契约；响应不回显秘密或原生内容。验证跨群/接收端/代次、重复/乱序/重启、改价/未知/溢出、归档与恢复、撤销与删除、权限和真实SQLite迁移；真实模型计量缺口仍按RC2边界表达。
