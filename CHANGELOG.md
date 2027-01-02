# Changelog

All notable changes to the `CodexFlow.QueryRuntime.Engine` and
`CodexFlow.QueryRuntime.Models` packages are documented here. Versions follow
[Semantic Versioning](https://semver.org/); prerelease builds use
`-preview.N`.

## [0.27.4]

- Upgrade the verified SDK to VllmChatClient **2.0.46**. Adds explicit Google OpenAI-compatible endpoint recognition (`/v1beta/openai`, `/chat/completions`), standard OpenAI `response_format`, top-level `temperature`/`top_p`/`max_tokens`, and `VllmChatOptions` thinking/reasoning mapping for `VllmGemini3ChatClient`; strips non-standard `format` and `extra_body.structured_outputs` on Aliyun/DashScope Qwen and Claude Chat Completions structured-output requests; ignores unsupported `ReasoningEffort` on `qwen3.8*` when `ThinkingEnabled` is `false`. Updates `QreTransportCapabilityMatrix` and offline diagnostics tests accordingly.

## [0.27.3]

- Upgrade the verified SDK to VllmChatClient **2.0.45**. Chat Completions now streams text following a citation while retrieval tools remain available. Add coverage for citations split across provider frames.

## [0.27.2]

- Consume VllmChatClient **2.0.44** and pin it as the verified SDK version. Adds Qwen4 (`qwen4*`) support on `VllmQwen3NextChatClient`, improves Bailian/vLLM Responses API streaming (`response.reasoning_text.delta` and non-streaming `reasoning_text` content parts, W3C SSE metadata lines `id:`/`retry:`/`event:`, `response.incomplete`/`response.failed` handling), forwards `enable_thinking`/`preserve_thinking`/`chat_template_kwargs`/`reasoning.effort`, and omits `structured_outputs` when `text.format` is set (preventing HTTP 400 conflicts on vLLM Responses endpoints).
- Update `QreTransportCapabilityMatrix` to remove `structured_outputs_extra_field` from `Responses` cells, and extend `QreSemanticProjector.ResponsesFields` to recognize `enable_thinking`, `preserve_thinking`, and `chat_template_kwargs`.

## [0.27.1]

- Consume VllmChatClient **2.0.43** and pin it as the verified SDK version. All `Responses` API providers (including Qwen / DashScope gateways, Claude, GLM, Kimi, etc.) now emit standard OpenAI Responses `text.format` instead of top-level `response_format`, preventing HTTP 400 rejections on strict Responses API endpoints.
- `QreSemanticProjector.Responses(...)` now prioritizes `text.format` (`SourcePath = "text.format"`) when present and falls back to `response_format` only when absent.

## [0.27.0]

- **Model-visible tool errors & safe artifact fallback**: `MeaiRuntimeProtocolAdapter` now renders failed `RuntimeToolResult` observations with `Text == null` as compact structured JSON (`{"ok":false,"error":{"category","code","message"},"outcome"}`) instead of passing `null`, and degrades `RuntimeArtifactItem` entries to readable `[artifact: ...]` text instead of throwing.
- **Session-scoped `Serial` tool locks**: `RuntimeAgentLoop` now keys `RuntimeToolConcurrency.Serial` locks by `SessionId` and tool name, eliminating cross-session blocking and nested sub-agent deadlocks while preserving cross-session `ExclusiveWorkspace` isolation.
- **Head+tail tool output truncation**: `RuntimeToolExecutionPipeline.BoundResult` now preserves ~75% head and ~25% tail across UTF-8 `Rune` boundaries with an explicit truncation notice when `MaxOutputBytes >= 256`.
- **Fallback compaction & summary hardening**: `RuntimeContextManager.Select()` protects mandatory `System` and latest `User` messages from summary-reserve eviction, closes over multi-tool call/result pairs atomically with post-selection integrity verification, maps unshrinkable budget failures to `RuntimeErrorCategory.ContextOverflow`, preserves distinguishing filename tails/arguments in compaction summaries (up to 64 tokens), and marks `[truncated]` tool results.
- **Reactive compaction on provider `ContextOverflow`**: Added `RuntimeContextOptions.MaxReactiveCompactionsPerStep` (default `1`) so `RuntimeAgentLoop` can re-compact to a tighter budget and retry within the same Step when `TruncationPolicy == Allow` and `MaxModelRetries` permits, preserving strict audit replay invariants.
- **Schema alignment & safe argument coercion**: `RuntimeToolArgumentNormalizer` now supports `$defs`, `definitions`, local `$ref`, `anyOf`, and `oneOf`, plus opt-in `RuntimeToolArgumentValidationMode.CoerceSafe` on `NormalizeAndValidate` and `RuntimeToolExecutionPipeline`.
- **Resilience & loop guard**: Added opt-in `RuntimeRetryPolicy.RetryEmptyResponse` (`empty_model_response` bounded retry) and `RuntimeDuplicateToolCallPolicy` (`WarnAfterCount` / `BlockAfterCount`, restored across `ResumeAsync` and verified by strict replay).

## [0.26.6]

- Update VllmChatClient to **2.0.42** so Gemini native streams deliver all tool calls and text before
  emitting the finish reason.

## [0.26.5]

- Preserve provider-signed tool calls across the runtime and MEAI adapter so Gemini can continue after a tool result.
  The signature stays outside tool arguments and public presentation events.

## [0.26.4]

- Consume VllmChatClient **2.0.41** and pin it as the verified SDK version. Gemini native tool calls preserve JSON
  Schema constraints and send function results with a supported content role.

## [0.26.3]

- Consume VllmChatClient **2.0.40** and pin it as the verified SDK version. That release fixes multimodal `ContentParts`
  serialization in `Responses` and `AnthropicMessages` modes (including `VllmQwen3NextChatClient`) so image inputs are
  sent as structured `input_image` (with `detail: "auto"`) and Anthropic `image` blocks instead of serialized JSON strings.

## [0.26.2]

- The context budget now learns how far the token estimate is from the provider's count. `RuntimeTokenEstimator` counts UTF-8
  bytes / 4, which is two to three times too few for text a tokenizer splits finely (Chinese, and above all JSON that writes
  Chinese as unicode escapes). In a live run nine 42 KB tool results were estimated at 116,631 tokens, never compacted, and
  refused by the provider at 262,145. The agent loop now reads the input tokens the provider reported for the Steps already
  taken, compares them with the estimate the Step was prepared with, and passes the largest ratio (at most 4) to the new
  `IRuntimeContextManager.Prepare(..., estimateScale)` overload; `RuntimeContextManager` divides its budget by it, so the history
  is compacted before the provider's window is reached. The scale never goes below 1, so a model whose text the estimator
  counts right is unaffected, and a run that has taken no Step yet is budgeted exactly as before. The overload is a default
  interface method that ignores the scale, so existing `IRuntimeContextManager` implementations keep working unchanged.

## [0.26.1]

- Consume VllmChatClient **2.0.39** and pin it as the verified SDK version. That release makes the Responses API mode of
  the OpenAI GPT provider work through OpenRouter-style gateways: with 2.0.37 every `--api-mode responses` request to
  such a host was rejected with "Invalid Responses API request" (`reasoning`: expected object, received boolean), and
  structured output was sent as `response_format` instead of `text.format`.

## [0.26.0]

- Context compaction now keeps a stable boundary instead of re-selecting the most recent messages on every Step. Once the
  projection exceeds `MaxContextTokens`, everything after a boundary is kept verbatim and the boundary moves only when the
  projection overflows again (about once per 2/5 of the window), so consecutive Steps send the same prefix and a provider
  prompt cache keeps hitting. Before, the window slid by one message per Step and every request after the first compaction
  missed the cache. The boundary is a function of the history alone, so `Prepare` stays deterministic. A compacted
  projection now holds as much recent history as fits, not at most `RecentTrajectoryMessages` messages; that option
  applies only to the fallback used when no boundary fits.
- A tool activated through `tool_search` is now appended after the tools already exposed instead of being sorted in by
  name, so the tool declarations sent on earlier Steps stay an unchanged prefix. The initial set keeps its name order.
- Add `RuntimeAgentLoopRequest.KeepToolDeclarationsOnToolFreeSteps` (off by default). A Step that must expose no tools
  (finalization or `ContinueWithoutTools`) then still declares the tools of the last Step that exposed any, through the new
  `RuntimeModelRequest.DeclaredOnlyTools`, and `MeaiRuntimeModelClient` sends them with the tool choice unchanged. Dropping
  the tool definitions changed the start of the provider request, so the final and largest request of a Turn missed the
  prompt cache; sending them with a "none" tool choice does not help, because providers then leave them out of the prompt.
  The Step still exposes no tools to the Runtime: only the instruction in the history tells the model not to call one, and
  a call it emits anyway is handled by `ToolCallHandling` as before. The option is skipped when the Step requests JSON
  output. The `qre` CLI turns it on.

- A compaction summary now follows the leading system messages instead of preceding them. The system prompt never
  changes, so it stays a cacheable prefix when the summary is rewritten.
- Add `RuntimeUsage.CachedInputTokens` and `RuntimeUsageTotals.CachedInputTokens`: the input tokens a provider served
  from its prompt cache, read from the usage counts (`RuntimeUsageKeys.CachedInputTokens`, with the provider spellings
  as fallback). `MeaiRuntimeModelClient` also takes the value from MEAI's `UsageDetails.CachedInputTokenCount`.
  `qre run --json` prints `cachedInputTokens`. The properties are computed and not serialized.
- Add `qre run --prompt-cache on|auto|off`. Anthropic Messages caches nothing unless the request asks for it, so the CLI
  now sends the SDK's `cache_control` opt-in for every model served through that API mode (`on`, the default). `auto`
  sends it for Claude models only, for a third-party gateway that rejects the field; `off` never sends it. Other API
  modes cache on their own and are unaffected.

- A tool call whose id repeats an earlier one in the Turn no longer fails the Turn. Some providers number tool calls per
  response (for example `read_section:0`), so the same id came back in a later Step: `AgentRuntime` then failed with
  `tool_preparation_failed` ("An item with the same key has already been added"), and without that the history replaced
  the second call and its result with a "duplicate omitted" placeholder. A repeated id, across Steps or within one
  response, is now given a unique id before the output is committed and reported as a `tool_call_id_reassigned` warning.

- The compaction summary now lists finished tool calls under `CompletedToolCalls` as
  `tool {arguments} => result snippet`, keeps the most recent entries when a section is long, and puts a call under
  `OutstandingTasks` only when it has no result. Every omitted call used to be listed as an outstanding task by id
  alone, so after compaction a model repeated work it had already done (a 14-file read took 29 tool calls).
- `qre diff latest` now shows the patch of the latest v2 run. It looked only for legacy traces, never found the run's
  `diff.patch`, and fell back to `git diff`, which does not show files the run created.

- `tool_search` no longer offers a tool that has a descriptor but no implementation in the current profile. Such a tool
  was listed in the deferred catalog and reported as activated, but was never exposed, so a model kept selecting it
  until the step budget ran out.
- `qre run --json` prints `errorMessage` next to `errorCode` when a Turn fails.
- Add `scripts/qre-e2e-live.py`, an end-to-end release check that drives a built `qre` binary against a live model
  through eight scenarios (lookup, replay, compaction, tool search, kill and resume, verify, repair, JSON output).

- A long Turn no longer fails with `checkpoint_write_failed` ("Checkpoint payload exceeds the 16777216 byte quota").
  Every Step kept its full model request and context projection in the checkpoint, each up to a whole context window,
  so the file grew with the square of the Step count and passed 16 MiB after about 36 Steps. A checkpoint now keeps
  those messages for the last Step only; earlier Steps keep their identity, tools, output and tool invocations.
  Recovery reads the canonical history, and the audit still records every request.

## [0.25.10]

- The `qre` CLI now reads and writes UTF-8 (no byte order mark) instead of the system ANSI code page. On a Chinese Windows the .NET console
  encoded redirected output as GBK, so Chinese text reached pipes, files and UTF-8 terminals (Git Bash, editors, scripts) as mojibake, while
  the JSON and audit files the CLI itself writes were already UTF-8. An interactive console gets its previous encodings back on exit.

## [0.25.9]

- Consume VllmChatClient **2.0.37** and pin it as the verified SDK version. That release sends structured output
  (`json_object` / `json_schema`) to OpenAI's own Responses API as `text.format` instead of the Chat Completions
  `response_format`, which the Responses API rejects.

## [0.25.8]

- Consume VllmChatClient **2.0.36** and pin it as the verified SDK version. That release makes `VllmOpenAiGptClient` work
  against OpenAI's own API (`api.openai.com`, Chat Completions and Responses); earlier versions sent fields OpenAI rejects
  with `400 unknown_parameter`.
- Route OpenAI's own model ids (`gpt-*`, e.g. `gpt-6.1-terra`) to the OpenAI GPT provider. Before, only the
  `openai/gpt-` prefix was recognised, so a real `gpt-*` id fell through to a generic client. `gpt-oss` is still selected
  first.

## [0.25.7]

- Consume VllmChatClient **2.0.35** and pin it as the verified SDK version.
- Add opt-in provider-side strict tool schemas:
  `MeaiRuntimeModelClientOptions.ToolStrict = MeaiToolStrictMode.WhenSchemaCompatible`
  (CLI: `--strict-tools`). Tools whose input schema satisfies the OpenAI strict
  subset (`additionalProperties: false`, every property `required`, checked
  recursively) are sent with `strict: true`; others are sent unchanged and
  reported once per call as a `tool_strict_downgraded` warning. Default is off,
  so requests are unchanged.
- Register `tool_strict_field` / `tool_strict_dropped` in the transport
  capability matrix, verified for every provider and API mode against the real
  SDK (Gemini drops the flag).
- This is a request, not a guarantee. A live check against vLLM 0.28.0
  (`qwen3.8-27b-fp8`) accepted `strict` but still returned an out-of-enum tool
  argument in `auto`, `required` and named modes, while `response_format`
  json_schema was enforced. Keep validating tool arguments.

## [0.25.6]

- Upgrade all SDK consumers and examples to published VllmChatClient **2.0.34**,
  including GLM-5.3-Flash low-thinking compatibility and the 2.0.33 usage fixes.
- Change the project and NuGet package license to **MPL-2.0**; include the
  license text and third-party notices in both published packages, and update
  English/Chinese license documentation. Dependency licenses remain unchanged.
- Revalidate transport diagnostics and pin the verified SDK version to 2.0.34.

## [0.25.5]

- Consume VllmChatClient **2.0.32**. Existing JSON Schema callers targeting
  `deepseek-v4.1-flash-1017` use SDK JSON Object compatibility with the original
  schema in system instructions; tool schemas and generation call sites stay
  unchanged. Provider-side strict schema validation is not guaranteed.
- Pin updated SDK diagnostics/version contracts and verify the real QRE
  factory's outgoing formats and preserved response metadata with fake transport.

## [0.25.4]

- Consume VllmChatClient **2.0.31** with native Sonnet 5.5 thinking and signed
  reasoning replay support. Preserve opaque reasoning data intact through context
  history; reject oversized data atomically with `opaque_reasoning_item_too_large`.
- Verify real SDK/protocol/Engine history round trips in all three streaming modes
  and non-retryable forced-tool rejection before HTTP. Native Sonnet callers must
  select Auto explicitly when they need a tool action.
- The initial comparison run uses user-authorized local NuGet builds while the
  public SDK package is validating; local provenance is recorded separately.

## [0.25.3]

- Consume the published VllmChatClient **2.0.30** package. Explicit DeepSeek V4
  family names, including `deepseek-v4.1-flash-1017`, select its V4 client;
  V3/R1 and unspecified families keep their existing client.
- The V4 adapter removes leaked `ds_safety` blocks from answer/reasoning text
  and outgoing reasoning history. Raw provider captures remain unchanged;
  tool names, invocation IDs and argument values are not filtered.
- Reverify outbound transport capabilities against SDK 2.0.30. The provider-level
  DeepSeek matrix is exercised with V3; V4 request shapes and filtering have
  separate model-specific tests rather than a blanket provider transform.
- SDK 2.0.29 failed three history-replay gates and was not adopted. Published
  2.0.30 passes regular/streaming Chat and Anthropic replay, including JSON-string
  reasoning and native assistant replay blocks. Opaque signed/redacted blocks
  remain untouched; Responses replay and inherited usage/signature/streamed-text
  mappings are not claimed as fixed.

## [0.25.2]

- Upgrade runtime and example references to published VllmChatClient **2.0.28**.
- Native Anthropic JSON Schema now reaches `output_config.format` in regular and
  streaming requests. Diagnostics recognize this path as the registered
  `anthropic_json_schema_output_config_format` transform rather than a lost format.
- Verify the capability matrix against SDK 2.0.28. Native schema-free JsonObject
  requests now fail before HTTP with `NotSupportedException`; supply a schema or
  remove the format. The adapter preserves schemas and does not rewrite unsupported
  constraints. Other API modes retain their existing behavior.
- With `ClassifyProviderErrors`, SDK `NotSupportedException` is a non-retryable protocol request
  rejection (`provider_request_rejected`), rather than a transport stream failure.
- Wait for local process termination after a successful timeout/cancellation kill
  before returning, avoiding Windows working-directory cleanup races.

## [0.25.1]

- Upgrade all runtime and example references to VllmChatClient **2.0.27**. Ordinary
  JSON-array message text now stays a string instead of becoming multimedia
  content parts; typed media and native tool history retain their protocols.
- Re-verify all 27 provider/API-mode capability cells against the published SDK
  and align the diagnostics matrix and offline fixtures with 2.0.27.
- No QRE agent-loop policy or public protocol changes.

## [0.25.0]

First published release containing the ia-engine bundle integration work
previously shipped only as the local `0.24.1-ia.20261019.2`–`.4` prereleases
(details below): opt-in context hard-cap protection, durable tool-call recovery,
single-count tool-budget admission, and safe finalization/persistence of
accounted tool-budget denials. Defaults are unchanged when the new options are
not enabled.

## [0.24.1-ia.20261019.4] (local prerelease, not published)

- With an explicit AfterToolCalls finalization policy, a fully accounted hard-cap
  denial can hand over to the existing tool-free final step. The cap, denied
  results, call/result pairs, remaining-step and deadline guards stay in force.
  Without the policy or with another fatal error, failure behavior is unchanged.
- Persist and resume that finalized tool-batch boundary only with a matching
  explicit policy, recorded ToolCallBudget reason, exact hard cap, a remaining
  step and valid denied/error pairs. Durable write/read/resume performs no tool
  replay; malformed or forged boundaries remain rejected. No API/schema change.

## [0.24.1-ia.20261019.3] (local prerelease, not published)

- Fix ToolPipeline budget admission counting a prepared invocation twice. The
  transition to Executing already reserves it in ToolCallCount. Batched calls
  can use exactly the declared limit; genuine overflow remains denied and each
  admitted invocation executes at most once. No API, limit or replay change.
- Fixed-input incident sequence 3/2/3/1/1/2 now reaches twelve tool calls and
  tool-free finalization; genuine overflow and recorded replay remain checked.

## [0.24.1-ia.20261019.2] (local prerelease, not published)

Opt-in additions for the ia-engine bundle integration. With none of them enabled,
requests, audit envelopes and checkpoints serialize byte-for-byte as in 0.24.0.

- **`RuntimeContextTruncationPolicy.FailClosedOnHardCaps`** (E1): any hard cap
  or large-result replacement of any item fails closed with
  `context_truncation_rejected` before the next model request; projection
  compaction that leaves the initial messages intact stays allowed.
  Normalization still happens at append time; the guarantee is that truncated
  evidence is never sent. Every non-`Allow` policy now persists and requires
  durable history normalization events.
- **`RuntimeToolCallRepairPolicy`** (E2 / Q6) via
  `RuntimeAgentLoopRequest.ToolCallRepair`: after `malformed_tool_call` or
  `invalid_tool_call_identity`, and only when the sample accepted no tool call,
  one tool-free JSON repair request per Step (repairs plus continuations at
  most `MaxPerTurn`, 1 or 2). The reservation is recorded in
  `RuntimeTurnProgress.ToolCallRepair`, audited and checkpointed (a repeated
  `StepPrepared`) before the request, so recovery never re-opens the quota.
  Only an exact registered `ReadOnly` tool with schema-valid arguments, or a
  tool-free final JSON object, is accepted; the call then runs through the
  normal tool pipeline. Enabling it writes audit and checkpoint schema 2
  (`RuntimeAuditSchema.EnhancedVersion`, `RuntimeCheckpointSchema.EnhancedVersion`);
  readers accept 1 and 2, 0.24.0 readers reject 2. New audit kind
  `ToolCallRepairAttempted` (reservation and outcome phases).
- **`RuntimeToolRegistry(tools, allowMixedCaseNames)`**: the one-argument
  constructor keeps lower-case names; `true` also accepts ASCII upper case and
  keeps the original name everywhere (no lower-casing; case-only collisions
  still rejected).
- **Nullable unions in tool schemas**: a `type` of exactly two distinct members,
  `null` plus one of object/array/string/integer/number/boolean, in either
  order. `null` matches the union (enum still applies); non-null values are
  validated recursively as before. Other unions are rejected at registration.

## [0.24.0]

Embedded structured-extraction support for hosts that run a read-only tool
conversation and need one schema-shaped answer (driven by the ia-engine bundle
review integration, see
[docs/ia-engine-integration-work-plan.zh-CN.md](docs/ia-engine-integration-work-plan.zh-CN.md)
and [ADR-010](docs/adr/ADR-010-embedded-structured-extraction.md)).

Every new capability is opt-in. With no new parameter set, requests, model
calls, retries, context projection, checkpoints and audit records are unchanged.

### Added

- **Host `AIFunction` tools** (`Models`): `RuntimeAIFunctionTool` and
  `RuntimeAIFunctionToolOptions` register an `AIFunction` as an Engine v2
  `IRuntimeTool` with declared side effect, idempotency, concurrency, limits,
  capabilities and sandbox. Results: `string` verbatim, `JsonElement` raw text,
  other values serialized with the function's `JsonSerializerOptions`; non-ASCII
  text is never `\uXXXX`-escaped. Exceptions other than caller cancellation
  become model-visible `ToolFailed` observations.
- **First-class structured output** (`Protocol`): `RuntimeModelParameters.ResponseFormat`
  with `RuntimeResponseFormat` (`Text` / `JsonObject` / `JsonSchema`) and
  `RuntimeResponseFormatScope` (`AllSteps` / `ToolFreeStepsOnly`). The Engine
  records the format in effect for each Step; `MeaiRuntimeModelClient` maps it
  to `ChatResponseFormat` and overrides the options factory's value. The
  `model_request` audit payload adds `responseFormatKind` and
  `responseFormatSchemaSha256` (public audit records the kind only), and
  recorded replay verifies both. Outbound diagnostics recognize `json_schema`
  at the Runtime stage and flag a schema downgraded to `json_object`.
- **Budget-driven tool finalization** (`Engine`): `RuntimeAgentLoopRequest.ToolFinalization`
  (`RuntimeToolFinalizationPolicy`) moves the Turn into tool-free Steps once a
  tool-call count, a fraction of a deadline, or the last Step of the budget is
  reached, appending a host instruction. Tool calls returned on a tool-free
  Step are ignored with a warning (`IgnoreAndUseText`) or rejected
  (`FailClosed`). The decision is stored in `RuntimeTurnProgress.FinalizationReason`,
  checkpoints and a new `ToolFinalizationTriggered` audit event, so recovery
  and replay never re-read the clock.
- **`RuntimeTerminationDecision.ContinueWithoutTools(feedback)`**: a continuation
  whose next Step exposes no tools (so a `ToolFreeStepsOnly` format applies),
  for repairing invalid final JSON. Recorded as a `TerminationDecided` audit
  event (`continue_without_tools`).
- **Provider error classification** (`Models`): `QreModelErrorClassifier` maps
  SDK exceptions to typed `RuntimeModelClientException` errors (429 rate limit,
  408/5xx/network/HTTP-timeout transport — retryable; 401/403 authentication,
  400/404/422 protocol — terminal). Enabled per client with
  `MeaiRuntimeModelClientOptions.ClassifyProviderErrors`.
  `QreModelHttpErrorCaptureHandler` records the HTTP status and `Retry-After`
  for SDKs that drop them (`VllmChatClient` 2.0.25 reports every HTTP error as
  `InvalidOperationException("Vllm error: …")`). `RuntimeError.RetryAfter` is new.
- **Model retry backoff** (`Engine`): `RuntimeAgentLoopRequest.ModelRetryPolicy`
  (`RuntimeRetryPolicy`) waits with exponential backoff, injectable jitter and
  `Retry-After` between retries, using the Runtime `TimeProvider`; each retry
  adds a `model_retry` warning to the Step output.
- **Non-streaming and empty-stream fallback** (`Models`):
  `MeaiRuntimeModelClientOptions.StreamingMode` = `Streaming` (default),
  `NonStreaming`, or `StreamingWithNonStreamingFallbackOnEmpty` (resends once
  without streaming when the stream ends with no content, warning
  `empty_stream_fallback`). Diagnostics distinguish streaming and
  non-streaming calls.
- **Context budget presets and truncation policy** (`Engine`):
  `RuntimeContextOptions.ForModelWindow(maxContextTokens)` and
  `RuntimeContextOptions.TruncationPolicy` (`Allow` / `FailClosedOnInitialMessages`
  / `FailClosedOnAny`, error `context_truncation_rejected`). See the technical
  guide §5.11.
- Example `examples/EmbeddedStructuredExtraction` (offline and live) and its
  regression test in `scripts/test-examples.py`.

### Compatibility and migration

- `VllmChatClient` is upgraded to **2.0.26** across the runtime and examples.
  Array-valued tool results remain strings on the wire, and streaming tool
  calls finish only after all content and usage have been emitted.
- Fail-closed context policies retain history normalization evidence in
  checkpoints, so resuming cannot bypass an earlier evidence truncation.
  Legacy checkpoints remain resumable under `Allow`; strict policies reject
  checkpoints without the required evidence with `checkpoint_context_history_missing`.
- A content-free transient failure during empty-stream fallback remains
  retryable. The fallback warning is emitted once the resend returns events.
- Structurally equal response-format schemas now have equal hash codes even
  when object properties or numeric spellings differ. The diagnostic SHA-256
  retains its existing property-order-sensitive definition.

- **Schema versions are unchanged** (`RuntimeAuditSchema`, `RuntimeCheckpointSchema`
  and `QueryRuntimeProtocolSchema` remain `1`). New fields are optional and
  omitted when unset, so data written without the new features is
  byte-identical and readable by 0.23 readers. Recordings that use
  finalization or `ContinueWithoutTools` contain the new audit event kinds
  `ToolFinalizationTriggered` / `TerminationDecided` (payload types
  `tool_finalization` / `termination_decision`), which 0.23 readers cannot
  parse; 0.24 reads all v1 data.
- No binary-breaking change: new members are `init` properties, new types,
  new enum members, and overloads (`RuntimeStateReducer.RecordContinuation(session, requiredToolName, withoutTools)`,
  `MeaiRuntimeModelClient(chatClient, optionsFactory, MeaiRuntimeModelClientOptions, …)`).
  Source note: a call that passes a literal `null` as the third
  `MeaiRuntimeModelClient` constructor argument is now ambiguous; name the
  argument (`diagnostics: null`).
- Code that switches over `RuntimeTerminationDecisionKind` or
  `RuntimeAuditEventKind` should handle the new members
  (`ContinueWithoutTools`, `ToolFinalizationTriggered`, `TerminationDecided`).
- `RuntimeModelParameters.RequireJsonObject` is kept with unchanged behavior
  (still interpreted by the host options factory). Prefer
  `ResponseFormat = RuntimeResponseFormat.JsonObject()`; setting both is
  rejected with `RuntimeRequestValidationException` (`response_format_conflict`),
  which derives from `ArgumentException`. It is not marked `[Obsolete]` in
  this release.
- When a Runtime `ResponseFormat` is set, `MeaiRuntimeModelClient` overwrites
  `ChatOptions.ResponseFormat` from the options factory; without one the
  factory value is kept.
- `RuntimeCheckpointRequestSnapshot` now captures `ToolFinalization`, so a
  checkpoint written with a finalization policy must be resumed with the same
  policy (`ToLoopRequest()` restores it).
- `CodexFlow.QueryRuntime.Experimental` (not packaged) now references `Models`
  and uses `RuntimeAIFunctionTool`; tool results and failure codes are unchanged.

## [0.23.2]

Log management and NuGet trusted publishing. See the git history for earlier
releases.
