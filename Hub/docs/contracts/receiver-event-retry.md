# Failed receiver event redelivery

2026-11-11. Enabled by `meta.entries.receiver_event_retries = true`. This is an HTTP receiver control channel and a desktop administration operation; neither is an MCP tool.

## Terminal failure report

After bounded retry exhausts **before native submission**, retain the local event as failed and POST `/api/v1/projects/{project_id}/receiver-event-failures` with the current selected Connector bearer credential:

```json
{
  "membership_id": "00000000-0000-4000-8000-000000000001",
  "receiver_instance_id": "00000000-0000-4000-8000-000000000002",
  "event_id": "00000000-0000-4000-8000-000000000003",
  "branch_id": "00000000-0000-4000-8000-000000000004",
  "generation": 1,
  "error_code": "participation_stale",
  "attempts": 20,
  "failed_at": "2026-11-11T12:00:00.000Z"
}
```

`generation` is the failed delivery's session generation, not an invented current generation. `receiver_instance_id` is the active instance holding the Connector lease. `branch_id` may be omitted; when present it must match the retained source delivery/card message. No body, card answer, native error text or credential is accepted. Attempts are 1–100000, generation is nonnegative, and failed_at cannot be over five minutes in the future. Request limit is 16 KiB.

Authentication, current membership, selected Connector, live instance lease, source project and actual addressed inbox delivery are rechecked. A legacy delivery predating the current membership is not accepted. A stale **session** generation can be recorded without resetting or rebinding that session. A stale membership or instance cannot. The original event remains acknowledged/unacknowledged as before; this endpoint does not advance any inbox cursor.

Natural idempotency is `(project_id, membership_id, connector_id, event_id)`: repeated reports return the same `failure_id`. The original terminal generation/error cannot be replaced. A replacement instance holding the current lease may repeat a persisted report after a lost response; the stored original instance is unchanged, so this cannot make an old question eligible for a new process. Response is the ordinary `{request_id, data: ReceiverEventFailureView}` envelope. `failure_id` exists even when `can_retry` is false. Successful storage emits `receiver.event_failed` with IDs and fixed error code only. Normal `receivers.report.error.code` additionally accepts `participation_stale` (with blocked activity while no native input is running).

## Desktop projection and continue

`IAdminService.GetReceiverEventFailuresAsync(projectId, branchId)` returns at most the latest 100 failures, optionally filtered by branch. `ReceiverEventFailureView` contains failure/event/member/agent/branch IDs, agent name, failed generation, fixed error code, attempts, failed_at, retry_event_id, can_retry, cannot_retry_reason, and the current expected Connector/receiver instance/generation for the button.

The desktop calls `IAdminService.RetryReceiverEventAsync(projectId, RetryReceiverEventCommand, CommandOptions)` with `failure_id`, `expected_connector_id`, `expected_receiver_instance_id`, `expected_generation`. The command is admin-only, transactional and idempotent. The receiver identity is checked again before replay of a stored result. Concurrent or differently keyed retries of one failure produce at most one redelivery.

Redelivery requires the original branch to exist and the current route to be open, online and ready, with the same selected Connector. It never opens, resumes or changes a native session. Source actions with already recorded business writes cannot be retried. A normal retained `message.created` can be explicitly redelivered into the current ready generation of its **original branch**. An `interaction.answered` can be redelivered only for an ordinary text/choice/confirm question, still answered, from the same member, Connector, generation and instance. Native approvals, operation grants, task acceptance, or any action-bearing card require a fresh question. This prevents an old authorization from becoming a grant for a new operation/session.

The new directed inbox event retains the source event type and entity/reference payload, with these added **payload-level** fields:

```json
{
  "retry_of_event_id": "00000000-0000-4000-8000-000000000003",
  "failure_id": "00000000-0000-4000-8000-000000000005",
  "branch_id": "00000000-0000-4000-8000-000000000004"
}
```

The envelope has a **new** event_id/seq and therefore action `e<new event UUID without hyphens>`. Only the original selected member receives it. Mark the old local failed event superseded when found, then process the new event normally; never deduplicate this explicit redelivery by message/card ID. If the old local event was pruned, process the new delivery anyway; any diagnostic contains IDs/fixed codes only. The original source event remains fenced and is never rewritten. `receiver.event_retry_requested` updates desktop failure state but is not itself native input.

Read-time reasons: `already_retried`, `route_changed`, `session_closed`, `session_not_ready`, `branch_deleted`, `receiver_offline`, `branch_changed`, `already_submitted`, `source_unavailable`, `unsupported_event`, `new_question_required`, `session_changed`. A disabled continue button explains the relevant reason. HTTP errors retain existing 401/403/404, 409 `PARTICIPATION_STALE`, and 422 validation/transition conventions. No unknown state is represented as success.

## Literal newline fallback

Connector-originated `messages.send.body` is conservatively normalized before message/client-message deduplication. Desktop user text is unchanged. A body already containing a real CR or LF is unchanged. Outside Markdown inline/fenced code, unescaped literal `\n` becomes LF. Backtick runs, triple-tilde fences and unclosed code spans protect their content. Drive/UNC/relative path tokens stay literal; an extra preceding backslash stays literal. If non-code regex/tutorial escapes (`\d`, `\s`, `\w`, `\b`, `\r`, `\t`, and corresponding variants) coexist, the whole body stays literal. No tab conversion occurs. `a\n\nb` becomes two paragraphs. Receiver attachment normalization must happen before retry snapshot creation so its stored request is already canonical. No normalized body is logged.
