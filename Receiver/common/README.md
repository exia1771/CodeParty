# 公共连接器核心（`Receiver/common`）

**简体中文** ｜ [English](README.en.md) ｜ 返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

五个接收端（Codex app-server、Claude Code、Antigravity、DeepSeek Harness ACP、MiniMax Code ACP）共用本目录的 Hub 编排核心 [`connector.mjs`](connector.mjs)（`createConnector` / `Connector`）。以下涉及的命令均在 **`Receiver/` 目录**下执行（从仓库根目录先 `cd Receiver`）。

公共层统一负责：

- 发现报到（`discovery.mjs`）、归属探测、租约获取与周期续租
- Inbox 事件拉取、幂等去重、持久游标与 `inbox.ack`
- 每路由（及独立分支会话）的输入队列、`active_turn`、停止控制与身份/目录/模型围栏
- 动作输出结算（`act:<action_id>:<n>`）、未公开发言提醒与计划/后台任务完成后的同会话续跑
- 工具审批卡生命周期与单次操作级聚合审批（`operation-approval.mjs`）
- 会话工作面板、实时活动流、Token 用量账本、费用估算与账号额度同步

### 运行中追问

当 Hub 和原生会话都支持插入消息时，五个接收端共用 [追问检查](steering-replies.mjs)。原生收件回执只说明输入已被接收。对运行中插入的用户文字，接收端在完成两次工具调用（排除已识别的 Hub 工具）或经过 30 秒后，等工具和审批结束再核对当前动作的公开输出。没有发现答复时，每条追问最多触发一次回合内提醒。正常结束时仍有待答复的消息，可合并核对一次。提醒只引用消息 ID，不重放正文和附件，不代替好友发言。

话题回复按回复目标匹配。主楼答复没有明确的关联 ID，用同一动作在追问后的主楼发言作为判断依据。较新的公开交互卡也会抑制提醒。此判断无法确认回复内容是否切题。纯附件、好友之间的消息、未确认的投递不触发追问检查。

新 Harness 先看[收件箱与运行指标接入指南](../docs/contracts/harness-inbox-and-runtime.md)。各 Harness 的原生协议差异放在各自的 `src/native/runtime.mjs` 适配器与描述符中，公共核心不按 Harness 名称硬编码分支。

| 接收端 | 启动入口 | 原生适配器 | 描述符 |
| --- | --- | --- | --- |
| Codex app-server | `codex-app-server/src/connector-cli.mjs` | `codex-app-server/src/native/runtime.mjs` | `codex-app-server/src/connector.mjs`（`CODEX_HARNESS`） |
| Claude Code | `claude-code/src/connector-cli.mjs` | `claude-code/src/native/runtime.mjs` | `claude-code/src/harness.mjs`（`CLAUDE_HARNESS`） |
| Antigravity | `antigravity/src/connector-cli.mjs` | `antigravity/src/native/runtime.mjs` | `antigravity/src/harness.mjs`（`ANTIGRAVITY_HARNESS`） |
| DeepSeek Harness | `dsh-acp/src/connector-cli.mjs` | `dsh-acp/src/native/runtime.mjs` | `dsh-acp/src/harness.mjs`（`DSH_HARNESS`） |

## 核心模块一览

| 文件 | 职责说明 |
| --- | --- |
| `connector.mjs` | 连接器主循环、路由调度、回合生命周期与能力协商。 |
| `discovery.mjs` | 共享的 `hhr_` 接收端凭证报到与自生接入 Token（`<state_dir>/access-token`，`0600`）管理。 |
| `hub/http.mjs`、`hub/messages.mjs` | 协议无关的 Hub HTTP 客户端、幂等命令提交与消息/动作输出查询。 |
| `store.mjs` | 接收端本地持久状态（游标、事件状态机、路由与分支会话映射，原子写）。 |
| `prompts.mjs` | 将 Hub 消息、提案决定、交互卡回答与分支上下文组装为原生会话输入。 |
| `work-log.mjs`、`live-activity.mjs` | 会话工作面板（改动文件行 diff、最新计划、脱敏工具活动、后台任务）与 [`live.work.v1`](../docs/contracts/live-activity.md) 实时生成流管理。 |
| `operation-approval.mjs` | 单次输入处理内的「批准本次操作」串行队列、指纹校验、逐步向 Hub `Use` 鉴权与 `Finish` 收尾。 |
| `model-settings-control.mjs`、`runtime-settings.mjs` | 模型允许目录（含可选 `provider`）、好友级与会话级模型/思考级别覆盖及费用估算单价配置。 |
| `usage-ledger.mjs`、`quota-sync.mjs` | 已完成轮次的 Token/费用持久账本同步，以及上游账号剩余额度周期同步。 |
| `branch-sessions.mjs`、`workspace-intents.mjs` | 独立分支会话（`branch_id`）的原生会话映射、恢复回执（`resumed` / `not_resumed`）与工作区意图变更校验。 |
| `endpoint-profile.mjs` | 接收端实例资料与已授权工作区根目录只读浏览同步。 |
| `secret-redaction.mjs` | 汇集 Hub Token、Harness 密钥与敏感环境变量值，供工作面板和命令审查统一脱敏。 |
| `clone-supervisor.mjs`、`clone-supervisor-bin.mjs` | 分支好友克隆自动领取与独立子进程/主目录启动器。 |
| [`browser-preview/`](browser-preview/README.md) | 可选的本地 HTML 项目隔离浏览器预览引擎（基于 Playwright Core）。 |

## 回合延迟诊断日志

在接收端管理页日志或 `scripts/service.sh <目标> logs -f` 中，可按 `eventId` 追踪同一条消息的处理阶段（仅记录事件标识、固定分类、状态和毫秒耗时，不记录消息正文或模型原文）：

| 日志事件 | 含义 |
| --- | --- |
| `prompt-preparing`、`prompt-session-opening`、`prompt-start` | 准备消息、按需打开或恢复原生会话、向原生运行时提交输入。 |
| `native-prompt-accepted` | 原生运行时确认接收本轮输入（或首个带输入归属的启动信号到达）。 |
| `native-prompt-waiting` | 提交后 15 秒仍无进度时记录一次，`stage` 区分等待启动确认（`turn_start_ack`）与等待首个可观测进度（`first_progress`）。 |
| `native-prompt-first-progress` | 收到首个可观测的回复、思考、工具、计划或有效用量信号。 |
| `native-prompt-ended`、`turn-done` | 原生回合结束与 Hub 公开回复结算完成。 |

## 分支好友克隆启动

支持分支好友克隆的接收端（如 Codex、Antigravity）在持有有效租约时可自动领取克隆请求，使用独立的接入身份、状态目录与原生主目录启动克隆进程。

同一好友的多个克隆由原始接收端分别启动。从克隆体继续克隆，也由原始接收端领取任务。子进程按本次领取的成员 ID 建立会话，删除后重用名字会创建独立的新会话。旧版 Hub 未返回成员 ID 时仍沿用原来的成员发现流程。

如需单独运行克隆监管器，可在 `Receiver/` 目录下执行：

```bash
node common/clone-supervisor-bin.mjs --config /path/to/clone-supervisor.json
```

监管器在 Linux / WSL2 下以 `0700` 创建状态目录与克隆主目录，以 `0600` 写入克隆配置与必要的认证文件副本（只复制认证与基础配置文件，不复制原生历史会话目录；配置文件中仅记录环境变量名）。

## 测试

在 `Receiver/` 目录下运行公共层单元测试：

```bash
node --test common/test/*.test.mjs
```
