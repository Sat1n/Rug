---
id: rug_agent
type: logic_node
inputs: [rug_ui_core]
outputs: [rug_ui]
tags: [vlm, providers, http, phase4]
---

# Rug.Agent — VLM foundation and controlled router verification

Dependencies: UI → Agent → UI.Core → Native Core. Agent has no direct Native,
Lua VM, scheduler or Gateway access in providers/executors. The UI project only
references this assembly; App's composition root does not create/register a model
service/provider. No requests happen unless a trusted host explicitly configures
and calls a service. 4A-01/offline tests require no model; 4A-02 uses a separate
explicit [live validation harness](../Rug.Agent.Validation/README.md).

| Symbol | Responsibility |
| --- | --- |
| [VlmRequestService](VlmRequestService.cs#class:VlmRequestService) | Shared host capacity, fixed request/source IDs, deadlines, logical vs actual completion, bounded diagnostic snapshots |
| [LlamaCppRouterProvider](LlamaCppRouterProvider.cs#class:LlamaCppRouterProvider) | Owned no-redirect HttpClient, one nonstreaming completion, bounded parser, typed/sanitized errors |
| [LlamaCppRouterOptions](LlamaCppRouterProvider.cs#class:LlamaCppRouterOptions) | Trusted origin/model/credential/temperature/limits; ToString redacts credentials |
| [LlamaCppModelDiscovery](LlamaCppDiscovery.cs#class:LlamaCppModelDiscovery) | Bounded immutable list/runtime facts; no automatic registry promotion |
| [VlmRecoveryExecutor](VlmRecoveryExecutor.cs#class:VlmRecoveryExecutor) | Explicit detached image/JSON advice, ordinary service gates, independent host verification; [4A-03](../docs/phase4/4A-03.md) |
| [VlmRecoveryScene](VlmRecoveryExecutor.cs#class:VlmRecoveryScene) | Optional bounded host rule scoped to an exact installation and scenario; [4A-05 joint sample](../docs/phase4/4A-05.md) |
| [VlmSemanticTargetSelector](VlmSemanticTargetSelector.cs#class:VlmSemanticTargetSelector) | Strict versioned candidate ID selection through the shared image/JSON gates; [4A-06A preview](../docs/phase4/4A-06A.md) |
| [VlmImageConfiguration](VlmImageConfiguration.cs#class:VlmImageConfiguration) | Bounded versioned local JSON, atomic explicit reload, information-only discovery association; [4A-04](../docs/phase4/4A-04.md) |
| [Shared interfaces](../Rug.UI.Core/Abstractions/IVlmProvider.cs#class:IVlmProvider) / [data](../Rug.UI.Core/Models/Vlm.cs#class:VlmRequest) | Provider-independent boundary in Core |

Full [contract, limits and lifecycle](../Rug.UI.Core/Vlm.md);
[offline suite](../Rug.Agent.Tests/README.md);
[validation evidence and unrun items](../docs/phase4/4A-01.md).

4A-04 sends original pixels/bytes with immutable host/provider image budgets,
separate processing facts and exact JSON-body checks. Recovery has no fixed1024
gate; [configuration/CLI/defaults](../docs/phase4/4A-04.md) are explicitly opt-in,
without changing capability evidence or production enablement.

[4A-06B](../docs/phase4/4A-06B.md) uses the existing semantic selection reply.
Action authorization, fresh localization, input, and business verification are
owned by the host.

[4A-06C](../docs/phase4/4A-06C.md) adds a live matrix with the same selector
and shared router preflight. The sample-only response tap retains the bounded
final answer for evidence.

## llama.cpp router protocol assumptions

Reference consulted: upstream [llama.cpp server README](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md),
sections [chat completions](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md#post-v1chatcompletions-openai-compatible-chat-completions-api)
and [routing requests](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md#routing-requests).
This is a protocol reference, not a lock on a running server. A concrete router
build/version and actual model IDs must be recorded during future live testing;
this unit does not claim compatibility with every llama.cpp revision.

The adapter sends one POST `/v1/chat/completions`, `stream:false`, `n:1`, exact
configured `model`, bounded `max_tokens` and configured `temperature`. Text is
one user message; verified image support adds an inline PNG/JPEG base64 data URI.
Verified structured support adds `response_format:{type:"json_object"}`. No
server-side tools are enabled. Returned tool suggestions are bounded inert data.

`Qwen3.8-27B-UD-Q4_K_XL` was a user-supplied unverified name in 4A-01, never a
hardcoded production default. 4A-02 verifies only the explicitly configured local
installation on controlled samples; [evidence](../docs/phase4/4A-02.md) is per-run,
not universal model support. Production descriptors still default Unknown.
Read-only discovery never promotes an existing inference registry.

Host `BaseUri` must be an HTTP(S) origin with root path, no embedded credentials,
query or fragment. It is fixed at construction, not taken from model/plugin data.
Completion path is protocol-fixed. Per-request credentials come only from that
host configuration. Production constructs its own SocketsHttpHandler with
redirects/cookies disabled and bounded headers; 3xx is RedirectRejected, never
followed. Only friend offline tests can inject the in-memory handler. No endpoint
change, download, process launch, model load/unload/switch management call or
automatic retry exists. The router may itself cold-load under its server policy;
that wait consumes the same request deadline, with no client extension.

Responses are read with ResponseHeadersRead, reject oversized Content-Length and
also enforce a streamed byte cap. Compressed encodings are not accepted. Parsing
uses depth<=16, one choice, explicit finish_reason. `length` is OutputTruncated;
malformed/empty/unknown result shapes are typed errors. Actual model and reported
usage remain separate from configured model; omitted usage/cost remains unknown.
Error bodies are never returned or logged. 401/403, 429, 5xx, connection and 3xx
have distinct codes; a 404 maps UnknownModel (endpoint/model not distinguished by
this minimal adapter). Valid bounded Retry-After is a hint only. No recovery or
input decision consumes a model's “resolved” assertion.

## Ownership / current capability coverage

- Text + inline image + JsonObject protocol construction/parsing: offline verified.
- Registry/feature evidence gates, zero queue, defaults 1 concurrent/20s, actual
  work retained after cancellation: offline verified. Limits are in Core contract.
- 4A-02: real text, two-image semantics, JsonObject, image+JSON and local HTTP
  cancellation pass on the recorded build/configuration; Tools remains Unknown.
  Remote GPU cancellation, other models/configurations and real credentials are
  unverified. Historical 4A-01 NOT RUN results remain in its evidence document.
- Streaming, schema-constrained arbitrary schemas, tool execution, retries,
  model management, Ollama/other adapters, MCP/notifications: **not implemented**.
- Observation qualification, frame age and arbitration remain unchanged.
  [4A-03](../docs/phase4/4A-03.md) connects advice to the existing independent
  recovery verifier; advice/source association alone cannot approve Lua resume.

Transport lifetime belongs to the host: close request service first, inspect/drain
actual tasks, only then Dispose the provider. Never dispose a transport still in
use just to make shutdown appear complete. Optional diagnostic delivery does not
block service close and does not persist images or prompts.

## 4A-02 metadata and restricted probes

`LlamaCppModelDiscovery` uses its own zero-queue, bounded request-service owner
for GET /v1/models and exact-model /props?model=...&autoload=false, sharing the
router's no-redirect transport. List cap128, modalities cap16, args cap256;
unknown/missing fields stay unknown and malformed fields fail. Only model IDs,
state, modality declarations, context numbers, filenames and opaque path-string
fingerprints are exposed;
args/preset/paths are not logged or executed. Runtime n_ctx/slots/build remain
separate from declared context length and listed launch args. Metadata refresh
does not mutate provider Models or any already-constructed service snapshot.

Internal one-shot permits allow only fixture-bound image/JsonObject **probes**,
not business bypasses: <=1MiB/1024px image, <=8KiB text, <=256 output tokens and
<=2min, normal transport/admission/cancellation limits unchanged. Actual semantic
checks, not 200/listing/mmproj presence, justify the new harness registry.
`FinishReason` now preserves the reported finish marker. Optional host
EnableThinking emits chat_template_kwargs only when explicitly set; default null
preserves 4A-01 wire behavior. The harness explicitly uses off to isolate final
answers; it never records reasoning_content.
