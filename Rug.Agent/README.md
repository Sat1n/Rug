---
id: rug_agent
type: logic_node
inputs: [rug_ui_core]
outputs: [rug_ui]
tags: [vlm, providers, http, phase4]
---

# Rug.Agent — 4A-01 offline request foundation

Dependencies: UI → Agent → UI.Core → Native Core. Agent has no direct Native,
Lua, scheduler, recovery coordinator or Gateway dependency. The UI project only
references this assembly; App's composition root does not create/register a model
service/provider. No requests happen unless a trusted host explicitly configures
and calls a service. No real model is required for this unit's acceptance.

| Symbol | Responsibility |
| --- | --- |
| [VlmRequestService](VlmRequestService.cs#class:VlmRequestService) | Shared host capacity, fixed request/source IDs, deadlines, logical vs actual completion, bounded diagnostic snapshots |
| [LlamaCppRouterProvider](LlamaCppRouterProvider.cs#class:LlamaCppRouterProvider) | Owned no-redirect HttpClient, one nonstreaming completion, bounded parser, typed/sanitized errors |
| [LlamaCppRouterOptions](LlamaCppRouterProvider.cs#class:LlamaCppRouterOptions) | Trusted origin/model/credential/temperature/limits; ToString redacts credentials |
| [Shared interfaces](../Rug.UI.Core/Abstractions/IVlmProvider.cs#class:IVlmProvider) / [data](../Rug.UI.Core/Models/Vlm.cs#class:VlmRequest) | Provider-independent boundary in Core |

Full [contract, limits and lifecycle](../Rug.UI.Core/Vlm.md);
[offline suite](../Rug.Agent.Tests/README.md);
[validation evidence and unrun items](../docs/phase4/4A-01.md).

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

`Qwen3.8-27B-UD-Q4_K_XL` is the **user-supplied, unverified name**, also used as an
offline routing fixture; it is not a hardcoded production default or verified
router ID. Production capability descriptors default Unknown. No model-list
query is implemented yet; discovery, when added, must not promote capabilities.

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
- Real router/model vision quality, tool/structured support, latency, remote
  cancellation and real credentials: **NOT RUN / unverified**.
- Streaming, schema-constrained arbitrary schemas, tool execution, retries,
  model management, Ollama/other adapters, MCP/notifications: **not implemented**.
- Observation qualification, frame age, arbitration and recovery/Lua contracts:
  unchanged. Source association alone cannot approve any action or Lua resume.

Transport lifetime belongs to the host: close request service first, inspect/drain
actual tasks, only then Dispose the provider. Never dispose a transport still in
use just to make shutdown appear complete. Optional diagnostic delivery does not
block service close and does not persist images or prompts.
