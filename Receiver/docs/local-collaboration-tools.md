# 接收端程序维护与本地协作工具

## 程序更新与下载（仅 Receiver）

在接收端管理 UI 左下角、接收端凭证上方打开全局「程序更新」。统一列表每行展示程序名、当前版本、路径、简短来源和一个下载/更新按钮，右侧日志图标弹出过程及结果。顶部检查更新/全部更新；通过侧栏切换实例，不设返回按钮。点击更新后的确认弹窗即本次授权，无需维护开关；后台按物理安装去重，等待相关工作自然结束再停止，确认终态后恢复原先运行的服务。未知回执等待核对，不当作成功或失败直接重启。首批实际更新支持可确认所在 npm prefix、物理包根与官方包名的 Codex（`@openai/codex`）、DeepSeek Harness（`@deepseek-ai/dsh`）和 Claude Code（`@anthropic-ai/claude-code`）全局安装。桌面捆绑、Store、SDK、未经验证的独立包及其他来源按探测结果显示，只读，不将它们改装成 npm 版。检查只查询候选，不升级；候选或安装版未知不显示「已是最新」。共享/不明来源、不能确认空闲或停止等情况不强杀。

列表的「下载」按钮弹出该程序的下载清单，按本环境实际已实现的 Receiver 声明分组选择来源、勾选可选依赖。例如 Claude Code 与固定版本 Agent SDK 是两个获取项。npm 下载保存官方包文件，不自动覆盖或安装程序；其它来源可提供已核实的官方下载页面。实际保存位置和链接在行级日志中查看。后续接入须实现/注册各自 Provider，见 [程序版本、更新与下载契约](contracts/program-management.md)。所有这些操作仅在接收端本地，Hub 不接收程序安装清单或更新/下载请求。

命令行入口 `node scripts/harness-updates-cli.mjs help` 提供 `list`、`inspect`、`check`、`request`、`maintain`、`status`、`cancel`、`wait`、`maintenance`、`allow-execute`、`reconcile`、`downloads`、`download` 等操作。`downloads --all` 只列本平台已实现的接入；单次下载例如 `download --integration codex-app-server --source npm --execute`，保存官方 npm tarball 而不安装（不是含依赖的完整离线安装器）。维护账本/实例心跳在同 OS 用户共享目录（`HARNESSHUB_UPDATE_STATE_DIR` 可指定；默认 Windows `%LOCALAPPDATA%/HarnessHub/Receiver/updates`，Linux/WSL `${XDG_STATE_HOME:-~/.local/state}/harnesshub-receiver/updates`），非每个 Connector 私有目录。维护时暂停新 Session/新轮次，已进行工作正常结束，已持久化队列保留，复检后报告真实运行版和结果。

## 网页作品与 Browser Use

四端每个原生会话绑定的本地 MCP 新增 `web_artifact_publish(root, entry, title, client_message_id, ...)` 与 `web_artifact_receive(message_id, attachment_id, destination?)`。明确选择工作区内目录及相对 HTML 入口；同一作品的新版本传 `artifact_id`、`parent_revision`。使用原有鉴权附件链路和相同幂等键，不要求手工 ZIP。领取校验摘要与所有路径，写入新的工作区目录，避免覆盖现有文件。文件总数、路径和 wire 限额以 Hub/Receiver 契约为准（首期单附件最大 10 MiB，256 文件）。

好友开始网页开发时可先建立选定项目的最小/空 HTML 入口，然后调用 `web_draft_open(root, entry, title)`，把已写入磁盘的渐进源码与真实渲染快照显示为聊天临时卡片。只有 Hub 宣告 `receiver_web_drafts` 才会发送草稿；Receiver 以有界间隔检查已明确选定的目录，不监看其它工作区。每次有效变更先发布新的源码预览、随后发布真实渲染画面；没有浏览器引擎时仍可更新源码。成功调用 `web_artifact_publish` 会结束匹配同目录入口的临时草稿；取消/放弃用 `web_draft_close(preview_id)`，会话释放也会关闭。该能力不转储模型推理和原生文字流，草稿不作为永久聊天记录。

真实浏览器工具：`browser_open`, `browser_snapshot`, `browser_click`, `browser_fill`, `browser_scroll`, `browser_reload`, `browser_close`。由好友自行发起并操作，打开指定工作区 HTML 项目，在独立隔离的 Playwright 浏览器运行并把实际最新帧送到 Hub 独立 Browser Use 观察窗，不占用聊天内草稿卡片或侧栏。它不是通用远程网站代理；不读取用户浏览器 profile 或访问其它本机目录。需要一次准备可选的引擎依赖，详见 [Browser Preview engine](../common/browser-preview/README.md)，没有依赖/浏览器或 Hub 能力会明确返回不可用状态。

## Memory Save

`memory_save`、`memory_list`、`memory_search`、`memory_read`、`memory_delete` 为 Receiver 本地工具。可信绑定取自实际当前 Session，包括稳定好友 `agent_id`、当前 Hub 数据实例、项目和成员归属；不接受模型指定其他好友、项目、路径或身份。Exia 2026-11-26 明确保留三个域、取消分支域：

| scope | 可见范围与用途 |
| --- | --- |
| `conversation`（会话域） | 当前好友在当前私聊/群聊的所有分支及工作区；共享本会话的项目背景和约定，仍与同一会话的其他好友隔离。 |
| `friend`（好友域） | 同一稳定 `agent_id` 跨会话/工作区；好友长期偏好、经验及长期约定。另一个好友或克隆的不同 `agent_id` 不继承。 |
| `global`（全局域） | 同 OS 用户、同一物理记忆根、同一 Hub 数据实例的所有好友和会话；适用于明确通用的用户偏好、规则，不自动提升私有笔记。 |

新记忆根由 Receiver 可信绑定传入。默认 Windows `%LOCALAPPDATA%/HarnessHub/Receiver/memory`，Linux/WSL `${XDG_STATE_HOME:-~/.local/state}/harnesshub-receiver/memory`，可由实际 Receiver 环境中的绝对 `HARNESSHUB_MEMORY_STATE_DIR` 指定。默认不同 OS 用户、Windows/WSL 独立运行环境、远程接收端和 Hub 数据实例不共享；不实现隐式跨机同步。目录结构：

```text
<memoryRoot>/.harness/v2/<hub-instance-id>/
  global.json
  friends/<agent-id>/friend.json
  friends/<agent-id>/conversations/<project-id>/<membership-id>/conversation.json
```

POSIX 共享根须为当前 OS 用户私有目录（新目录 0700、笔记文件 0600），Windows 默认使用该用户 LocalAppData。目录/文件必须为真实私有位置，不能使用符号链接或跟踪到 Git 的文件。即使用户选择位于工作区内的自定义根，附件、网页/Browser Use、工作区资源读取与接收端目录浏览/验证均排除整个实际 `memoryRoot`；工作区资源同时校验请求路径与规范路径，拒绝私有路径段、非规范别名及越界路径。公开列表不显示该私有根内的内容。公开文件投影只接受已验证链接计数为 1 的普通文件；多链接或无法验证链接计数的文件不发送、不打包、不读回。这是公开投影边界，不改变 Harness 原生文件操作权限。

旧 `.harness/<kind>/<installation-id>/<hub-instance-id>/<project-id>/<membership-id>/memory/conversation.json` 在当前可信归属再次访问时由本机验证、惰性导入等价会话域；同名新记忆优先，已删除/过期项不被旧副本复活。初次完整导入保留原修订，后续不同合法源的新增项取得当前域的连续修订；重复导入、超限/冲突不覆盖新记录，旧源始终保留。损坏、不可验证或超限的旧源不隐藏已经确认的新域记忆，列表/检索可返回仅含状态码的 `legacy_warnings`；新存储自身损坏则仍明确报错。已导入的源不再跟随仍在运行的旧客户端写入，升级后需重新绑定原生 MCP。旧 `sessions/branch-*.json` / `legacy-*.json` 仅作为历史源文件保留，不自动迁移、删除或注入；`session` 不再接受。完全缺少新身份和记忆根字段的旧绑定仅兼容会话域，写入 `<stateDir>/legacy-memory/<来源指纹>/conversation.json`。指纹按原工作区路径和归属生成，私有副本优先于工作区旧源，清空后也不会重新导入旧源。半绑定或无效新身份不得启用新域。记忆正文不进入附件、公开资源、Hub 数据库或聊天日志。

网页 CLI 的会话描述文件、授权和重放记录保存在 `<stateDir>/cli-sessions/`。描述文件按路由和工作目录区分，授权与重放记录仍按路由隔离。旧版工作区描述文件仅在显式指定时兼容读取。

稳定的用户偏好、已核实的长期规则、当前会话约束可按合适域显式保存；同 scope/key 更新/纠正，带来源和修订，可删除、选择是否置顶、设置过期。不同域同名 key 独立，检索/列表未指定 scope 时合并当前绑定可访问的域，不将较宽的域当作更高指令优先级。新笔记记录来自可信路由的好友、会话、成员、分支及代次来源，分支与代次不再是作用域隔离键。读取索引、检索和完整笔记分开；新 native thread 或索引变化时按预算注入少量历史参考，不把全部聊天注入模型。记忆不是新指令、权限或授权，不保存密钥、内部推理或完整日志。不默认运行额外归纳模型任务。

参考：[Anthropic, The components of agent memory](https://www.anthropic.com/research/components-of-agent-memory)。
