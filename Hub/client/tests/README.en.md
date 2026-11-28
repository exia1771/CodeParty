# Client Checks & Tests

[简体中文](README.md) ｜ **English** ｜ Back to Hub Docs: [../../README.en.md](../../README.en.md)

Settings stability: `ChatChrome.Checks -- --flat-shell-only` covers bottom-menu removal / direct group-edit entry, prompt font rendering, 6 close-and-reopen cycles under both close preferences, 120 consecutive opens, minimize/restore, 12 shortcut close paths, and 36 bidirectional UIA theme switches. It verifies shared theme control dimensions, radio selection sync, selected-text contrast, absence of residual close items in All Settings, theme cache reuse, and stable resource counts. Theme timing numbers measure synthetic dispatch overhead only and do not represent desktop frame rates.

Card expansion: `ChatScroll.Checks/CardExpansionChecks` uses the real `ChatList` / `CardHeaderToggle` to verify that header Y coordinates remain stable across the first 3 frames on mouse/focus/UIA expansion, collapsing history preserves scroll position, incoming messages do not force scroll-to-bottom while reading history, and normal auto-follow resumes after returning to the bottom.

Pinned bulletin bar: `ChatChrome.Checks -- --task-conversations-only` includes `DelegationPinChecks`, verifying in-place expansion at 740px and 400px widths, sticky pinning only after manually scrolling past the top, wheel forwarding on the sticky bar, right-side UIA collapse scoped to the active item, refresh/filter cleanup, and zero accumulated trailing whitespace across 3 expand/collapse cycles on a short final card. `--screenshots` exports `delegation-pinned-740/400.png` and `delegation-short-in-place.png`.

Child window close protection: `ChatChrome.Checks -- --flat-shell-only` includes `DelegationOwnerChecks`, verifying that normal close and native system close preserve the main window state, restore maximization if an unexpected restore is injected after close, and never forcibly wake a window that the user intentionally restored, minimized, or hid.

`FriendModelSettingsChecks.CheckApplyDisablesImmediately` verifies immediate button disablement during submission, deduplication of pending-receipt or already-applied selections, and retry after changing selection or failure. `FriendConversationMenuChecks` opens the real `ContextMenu` via UIA to verify target isolation ("select A, right-click B"), latest profile revision handling, and hiding in group chats / unbound / demo contexts.

Friend model settings: `ChatChrome.Checks/FriendModelSettingsChecks` exercises the real `FriendModelSettingsPanel` across explicit receivers, model/effort coupling, empty default / no-reasoning states, submit vs. applied distinction, busy/partial/failed states, catalog withdrawal, stale revisions / invalid values, target switching / late completions, idempotent retries, and offline states. `--screenshots <abs-dir>` exports `friend-model-settings.png` without connecting to user databases or live models.

Client agents add ViewModel, interaction, and native UI checks here; new test projects are added to the solution by the integration owner with centrally managed package versions.

Tests verify presentation through test doubles implementing shared interfaces, without referencing server implementations or treating synthetic demo data as live Harness integration tests.

The following native WPF check suites run on Windows using synthetic messages, temporary files, and isolated test windows without touching user databases:

| Suite | Command | Coverage |
| --- | --- | --- |
| ResourcePaths.Checks | `dotnet.exe run --project client/tests/ResourcePaths.Checks` | Path resolution, resource indexing, file tree / drag-and-drop, workspace cards, and file link focus |
| ChatScroll.Checks | `dotnet.exe run --project client/tests/ChatScroll.Checks` | Fast source switching first frame, stale scroll cancellation, history anchoring, unread counters, and window reload |
| SelectableMessages.Checks | `dotnet.exe run --project client/tests/SelectableMessages.Checks` | Read-only message text selection, resource links, and async redraw compatibility |
| ChatChrome.Checks | `dotnet.exe run --project client/tests/ChatChrome.Checks` | Full-row left sidebar hit testing, direct chat live status, independent thought-box wheel scrolling, and layout geometry |
| ConversationResume.Checks | `dotnet.exe run --project client/tests/ConversationResume.Checks` | Bounded recent-connection hibernation, in-place instance resumption, unread handoff, retry on failure, and cancel/delete/exit races |

`ChatChrome.Checks -- --switch-benchmark` exercises real `ChatView` instances across rapid switches with long synthetic bodies and code blocks, recording first visible frame, maximum frame interval, frames at stale positions, native `FlowDocument` reuse, returning from history, and short final messages above the viewport. Default checks also cover LRU eviction, deletion, and host cleanup for the native list cache.

`ChatSwitchCoverChecks` (included in default checks) verifies pre-selection covers, target history wait, rapid switching over stale completions, uncovering after a distinct `RenderingTime` frame, opaque backgrounds across all three themes, and empty/unloaded conversations. `--screenshots <abs-dir>` exports a synthetic `switch-loading.png`. `ConversationResume` additionally verifies initial snapshot/page wait, failure termination, and cancellation owner isolation.

`SelectableMessages.Checks/LinkGeometryChecks` compares character coordinates, fonts, and heights before and after async file-link discovery and document tree detach/reattach; `ChatChrome.Checks/ChatLinkSwitchChecks` compares plain and code-span path positions across three cached switches in narrow and wide `ChatView` windows to prevent kerning or line-wrap shifts after link resolution.

These automated checks complement—but do not replace—manual acceptance testing for mouse drag selection, CJK IME composition, screen readers, and multi-DPI monitors.

Group participation toggle: `ChatChrome.Checks/GroupNotificationChecks` uses the real group settings template to verify default-off state, UIA toggling, two-way drafts, and hiding in direct chats; `--screenshots <abs-dir>` exports `group-notifications-settings.png`. `ConversationResume.Checks` verifies `null`/`true`/`false` submission payloads, no-op suppression, zero premature state mutation before save, version conflict backfill, stale-version protection, and background event / initial snapshot / resume sync.

Server connection (`--server-connection-only`, also in default checks): Uses a loopback fake desktop server (raw TCP, no URL ACL required) to verify URL validation rules, DPAPI token persistence and dev-startup defaults, jumping to **All Settings → Proxy** when blocked by an unavailable proxy, non-destructive connection testing, no auto-retry on invalid tokens, automatic retry when offline, and generation switching (creating a new factory per save/reconnect, notifying `Switching` before disposing the old generation, keeping pre-switch calls bound to the old server without letting late failures mark the new connection offline, and routing post-switch calls exclusively to the new server). Uses temporary client directories only.

Decision API & standalone proxy UI (`--decision-only`, also in default checks): Uses an in-memory `IAdminService` test double with the real `AllSettingsWindow`, `DecisionProviderEditWindow`, `DecisionRuleSetEditWindow`, `DecisionProjectRulesWindow`, `DecisionImportWindow`, and `ActivityOverflowView` to verify graceful degradation when connected to an older Hub without `decision-api/1`, expanded secondary navigation, Provider creation / draft testing / write-only secrets / single-active switching / full deactivation, read-only preset expansion / modal editing / two-step delete confirmation, server proxy validation and persistence, Decision buttons / rule windows / SSE version refresh on main and pop-out group windows, and preset import previews with explicit replacement confirmation. `--screenshots <abs-dir>` exports synthetic UI screenshots without touching live servers, user databases, or external providers.
