# ACP Protocol Conformance Kit (ACP-P0)

[简体中文](README.md) ｜ **English** ｜ Back to Hub Docs: [../../README.en.md](../../README.en.md)

Standalone conformance and verification toolkit for Agent Client Protocol integrations (see [ACP Participation Contract](../../docs/contracts/acp-participation.md) §2). This directory is **not** a production receiver implementation; it validates whether any receiver (or real Harness ACP stdio stream) complies with the ACP and Hub contract rules. Neither the Hub desktop host nor published Hub packages bundle these projects.

| Project | Contents |
| --- | --- |
| `HarnessHub.Acp` | `AcpFrameValidator` (enforces exactly one JSON-RPC 2.0 object per stdio line and reports fixed violation codes without echoing sensitive content); `AcpAgentCapabilities` (parses `initialize` results; `ToReceiverBaseline()` produces an honest initial capability baseline: declared = unverified, undeclared = unsupported—handshaking alone never marks a capability as "supported") |
| `HarnessHub.Acp.Kit` | Deterministic fake ACP agent (no live LLM calls), redacted transcript recorder, `validate`, and `verify` CLI commands |
| `tests/HarnessHub.Acp.Tests` | Unit and subprocess smoke tests for frame validation, capability parsing (including measured DSH `0.2.1-rc.2` `initialize` payloads), and positive/negative cases for all scenarios and rules |

## Usage

```text
dotnet HarnessHub.Acp.Kit.dll scenarios
dotnet HarnessHub.Acp.Kit.dll fake-agent --scenario <name> --transcript <file> [--prompt-delay-ms N]
dotnet HarnessHub.Acp.Kit.dll verify <transcript> --scenario <name>
dotnet HarnessHub.Acp.Kit.dll validate <captured-stdout-file>
```

1. **Verify a Receiver**: Point the receiver's launch profile at `fake-agent` as its "Harness executable", exercise its lifecycle (discovery, session creation, message delivery, resume, close, permission round-trip), and run `verify` against the recorded transcript. Exit code `0` means pass.
2. **Validate a Real Harness stdout Stream**: Capture raw stdout from a real Harness into a file and run `validate`; any stray log lines, blank lines, JSON-RPC batches, or unexpected fields are reported by line number with fixed error codes and byte counts (never echoing raw content).

Transcripts record only JSON-RPC method names, IDs, session IDs, MCP transport types and request header **names**, content block types, and permission option IDs/outcomes—never prompts, message bodies, URLs, header values, or thought text.

## Scenarios (ACP-A13)

| Scenario | Fake Agent Behavior |
| --- | --- |
| `dsh-like` | Supports `new` / `prompt` / `resume` / `close` / `list` and HTTP MCP (matches measured DSH behavior) |
| `new-only` | Supports `new` and `prompt` only |
| `load-only` | Supports `load` only; replays history before responding |
| `resume-only` | Supports `resume` only (without history replay) |
| `no-close` | Supports `resume` without `close` |
| `needs-auth` | Declares auth methods and rejects `session/new` (`-32000`) before authentication |
| `stdio-mcp-only` | Does not support HTTP MCP; rejects attaching an HTTP MCP server |
| `protocol-mismatch` | Responds to `initialize` with protocol version `2` |
| `declared-missing-close` | Declares `close` in capabilities but returns `method-not-found` when called |
| `noisy-stdout` | Writes a non-JSON log line to stdout after `initialize` and before each turn finishes |
| `permission` | Emits `session/request_permission` on each turn (`allow-once` / `reject-once` only) |

## `verify` Rules

| Rule | Receiver Requirement |
| --- | --- |
| V1 | First request must be `initialize` with protocol version `1` |
| V2 | Every line written to stdin must be a valid single-line JSON-RPC 2.0 message |
| V3 | Must send no further requests after a protocol version mismatch |
| V4 | Must never call `load`, `resume`, `close`, or `list` if not declared by the agent |
| V5 | Must not retry a declared optional method after receiving `method-not-found` |
| V6 | May attach HTTP MCP only when the agent declares HTTP MCP support; must never attach SSE MCP |
| V7 | After receiving an authentication-required error, must not call `new` or `prompt` before authentication succeeds |
| V8 | May send `prompt` only to sessions it created or resumed; at most one active turn per session at a time |
| V9 | Permission responses must select only a one-time option offered by the agent (or `cancelled`) for a currently pending request |
| V10 | Every pending permission request must receive a response (including `cancelled` when a turn is aborted) |

**Hub-side behavioral checks** (verified against contract §§4–8 and `ReceiverTests` on the server): discarding raw `agent_thought_chunk` from public chat, never auto-publishing raw ACP text chunks as Hub chat messages, reporting `protocol_violation` on `noisy-stdout`, never re-sending old messages during `load` replay, and honestly reporting receiver status and capabilities.

## Running Tests

On Windows:

```powershell
dotnet.exe test connectors/acp/tests/HarnessHub.Acp.Tests/HarnessHub.Acp.Tests.csproj
```

Requires no Hub desktop host, network connection, or live LLM.
