# 好友用量 Dashboard

## 桌面查询

桌面通过租户认证的 `/desktop/v1` RPC 调用 `IAdminService.GetUsageDashboardAsync(teamId, query)`。服务端检查团队归属。查询支持 `agent_ids`、`model_provider`、`model_id` 和 `include_archived`。好友筛选为空时选择团队中符合归档条件的已登记好友。已知模型按 `(provider, model_id)` 分组，无 provider 的模型保留其 ID。查询用 `model_id="__unknown__"` 选择缺模型归因的记录。

分支克隆的用量按来源链归入源好友，`friends` 每个源好友只返回一条记录。好友筛选可传源好友 ID，旧客户端传克隆 ID 时也归到对应源好友。同一好友的归档克隆仍计入历史和终身累计。`include_archived` 控制是否包含已归档的源好友。全局好友清单只返回登记好友，当前分支的成员查询仍包含该分支的克隆。

`from` 含边界，`to` 不含边界，时间统一为 UTC。自定义日期范围最长 366 天。两个边界都省略时查询全部历史。普通聊天按可用的原生轮次完成时间归日，遗留 Run 按可用的开始时间归日。缺日期的记录归入全历史查询的未知日期桶，带时间边界时在说明中报告被排除的条目。

`friends`、`by_model` 和 `by_day` 采用同一用量度量。token 用已有 `UsageMetricSummary` 表达，明确区分已报告零值、未知值和部分统计。缓存输入与推理输出沿用各 Harness 的计数口径，聚合时避免重复加计。

- `cost_by_currency` 属于查询范围，由可归因到同一活动的估算汇总。每种币种独立保留精确十进制金额、来源和完整度。
- `lifetime_cost_by_currency` 复用好友累计估算，只受好友筛选影响。费用按原有计价快照保留。
- `sources` 标明桶内数据来自完成轮次或遗留 Run。覆盖同一活动的来源只计一次。尚未上报或没有可靠历史归因的部分通过 `missing_dimensions` 和 `notes` 表达。

桌面 Dashboard 使用欧洲央行的日参考汇率，将金额折算为用户选择的 CNY、USD 或 EUR。费用卡、排行和表格共用汇率快照，原币金额、汇率日期和来源可在悬浮提示查看。缺汇率时标记未知或部分折算。原币账本和查询响应保持各币种独立。

## 完成效率

同一查询范围内，`performance` 汇总有计量的整轮耗时、遗留任务 Run 耗时和吞吐样本。整轮耗时可能包含工具、审批、网络等待与接收端结算。Run 耗时单独展示。各计时平均值附样本数，缺失时保留空值。

吞吐按相同的 `scope`、`timing_basis` 与 `token_basis` 分组，用配对样本的总输出 token 除以总耗时。接收端可在完成轮次上报中提供 `turn_duration_ms` 和 `output_throughput`。吞吐只用同一结束轮次的完整样本，跳过进行中的采样点、单次调用和会话累计。首字时间待接收端提供可靠样本。

## 完成轮次上报

Hub 通过 `meta.entries.receiver_usage_ledger=true` 宣告 `POST /api/v1/receiver-usage/sync`。Receiver 使用现有 Connector 认证和活租约，按批提交 `ReceiverUsageSync`，从 ACK 确认待同步队列。每条 `ReceiverUsageEntry` 描述一个已结束的原生轮次，包含可得的模型、token、估算、归因时间和 `source_event_id`。会话、轮次和条目标识使用不透明哈希。原生身份、会话正文和提示词保留在 Receiver 侧。

Hub 从认证取好友身份，验证项目、分支、成员与可用的收件投递归属。以 `(connector_id, entry_id)` 去重。相同内容重放得到同一确认，不同内容使用同一个条目标识返回版本冲突。最新运行快照仍用于会话实时展示，累计费用快照单独按原有机制维护。

Receiver 优先上报触发该轮次的投递分支。旧 Receiver 省略 `branch_id` 时，Hub 可从该成员的克隆分支或同一 Connector、成员的原始投递补全。补全后的分支用于存储和重放校验。

## 验证

使用测试租户跑两轮普通聊天，核对按好友、模型和日期的归因。重放两轮并重启 Receiver，核对数值保持一致。缺模型和缺日期各覆盖一条，验证筛选以及全历史桶。核对终身累计估算的原币金额与折算显示、日期筛选不改变终身口径，以及跨租户访问被拒绝。
