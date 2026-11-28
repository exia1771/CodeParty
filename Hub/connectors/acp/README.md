# ACP 协议测试套件（ACP-P0）

**简体中文** ｜ [English](README.en.md) ｜ 返回 Hub 文档：[../../README.md](../../README.md)

通用接入校验工具（见 [ACP 接入契约](../../docs/contracts/acp-participation.md) §2）。这里**不是**接收端实现，而是检验任何接收端（DeepSeek 自己写的、以后别的 Harness 写的、或将来的 C# 参考实现）是否守 ACP 与 Hub 契约规矩的工具。Hub 宿主不引用这些项目，也不随 Hub 打包。

| 项目 | 内容 |
| --- | --- |
| `HarnessHub.Acp` | `AcpFrameValidator`（stdio 每行恰好一个 JSON-RPC 2.0 对象，否则给出固定违规码，不回显内容）；`AcpAgentCapabilities`（解析 initialize 结果，`ToReceiverBaseline()` 给出诚实的接收报告能力起点：声明过的 = 未验证，没声明的 = 不支持，握手不会让任何能力变成“支持”） |
| `HarnessHub.Acp.Kit` | 确定性假 ACP agent（不调用模型）、脱敏 transcript、`validate`、`verify` 命令 |
| `tests/HarnessHub.Acp.Tests` | 校验器、能力解析（含 DSH 0.2.1-rc.2 实测 initialize）、全部场景与规则的正反例、真实子进程冒烟 |

## 用法

```text
dotnet HarnessHub.Acp.Kit.dll scenarios
dotnet HarnessHub.Acp.Kit.dll fake-agent --scenario <名称> --transcript <文件> [--prompt-delay-ms N]
dotnet HarnessHub.Acp.Kit.dll verify <transcript> --scenario <名称>
dotnet HarnessHub.Acp.Kit.dll validate <捕获的 stdout 文件>
```

1. **检验接收端**：把接收端的启动 profile 指向 `fake-agent`（当作“Harness 可执行文件”），跑一遍它的正常流程（发现、建会话、收消息、恢复、关闭、权限回传），然后对 transcript 运行 `verify`。退出码 0 = 通过。
2. **检验真实 Harness 的 stdout**：把真实 Harness 的 stdout 原样存成文件，运行 `validate`；任何日志行、空行、批量、多余字段都会按行号列出（只报码和字节数，不输出内容）。

transcript 只记录方法、ID、会话 ID、MCP 传输类型与请求头**名称**、内容块类型、权限选项 ID 与结果；不记录提示词、消息正文、URL、请求头值或思考内容。

## 场景（ACP-A13）

| 场景 | 假 agent 的行为 |
| --- | --- |
| `dsh-like` | new / prompt / resume / close / list，HTTP MCP（对应实测 DSH） |
| `new-only` | 只有 new 和 prompt |
| `load-only` | 只能 load，load 先回放历史再应答 |
| `resume-only` | 只能 resume（不回放） |
| `no-close` | 有 resume，没有 close |
| `needs-auth` | 声明认证方法，认证前拒绝 session/new（-32000） |
| `stdio-mcp-only` | 不支持 HTTP MCP，挂 Hub MCP 会被拒 |
| `protocol-mismatch` | initialize 回协议版本 2 |
| `declared-missing-close` | 声明了 close 但调用返回 method-not-found |
| `noisy-stdout` | initialize 后、每轮结束前往 stdout 写一行日志 |
| `permission` | 每轮先发 `session/request_permission`（只有 allow-once / reject-once） |

## `verify` 规则

| 规则 | 接收端必须 |
| --- | --- |
| V1 | 第一个请求是 `initialize`，协议版本 1 |
| V2 | 写出的每一行都是合法 JSON-RPC |
| V3 | 版本不一致后不再发任何请求 |
| V4 | 不调用 agent 没声明的 load / resume / close / list |
| V5 | 声明过的方法返回 method-not-found 后不再重试 |
| V6 | 只在 agent 声明 HTTP MCP 时挂 HTTP MCP；从不挂 SSE |
| V7 | 收到“需要认证”后，认证成功前不再 new / prompt |
| V8 | 只对自己建或恢复的会话发 prompt；同一会话同一时间只有一轮 |
| V9 | 权限应答只选 agent 提供的一次性选项，或 cancelled，且对应仍挂起的请求 |
| V10 | 每个权限请求都要应答（取消一轮时也要回 cancelled） |

**线上看不到、要在 Hub 侧核验的**：是否丢弃 `agent_thought_chunk`、是否把 ACP 文本另发成 Hub 消息、遇到 `noisy-stdout` 是否报告 `protocol_violation`、load 回放期间是否重发旧消息、是否如实上报接收报告与能力。这些对照契约 §4–§8 与服务端 `ReceiverTests` 的行为核验。

## 验证

Windows：`dotnet.exe test connectors/acp/tests/HarnessHub.Acp.Tests/HarnessHub.Acp.Tests.csproj`。不需要 Hub 宿主、网络或模型。
