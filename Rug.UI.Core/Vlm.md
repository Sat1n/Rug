---
id: rug_vlm_contract
type: logic_node
inputs: [rug_ui_core]
outputs: [rug_agent]
tags: [vlm, contracts, bounded, phase4]
---

# 4A-01 — Host VLM contract

[4A-05 joint validation](../docs/phase4/4A-05.md) links real diagnostic HTTP
calls and window observations. Call records preserve the reported model when
available, separately from the configured model ID.

Current image extension: [4A-04 original policy](../docs/phase4/4A-04.md) pins a
versioned resource/provider budget through service, recovery and transport;
legacy no-catalog limits remain. `ImageBudgetExceeded` carries bounded typed
rejection facts; transfer/source metadata includes unchanged dimensions,
strategy fingerprint and actual known observation time. Capability gates remain.

Interfaces live in [IVlmProvider](Abstractions/IVlmProvider.cs#class:IVlmProvider);
shared immutable shapes in [Vlm models](Models/Vlm.cs#class:VlmRequest).
[Rug.Agent](../Rug.Agent/README.md) implements them. Core does not reference Agent.
This is a host API, not a Lua/Gateway operation. No new permission, automatic
input or production model registration occurs. The optional
[4A-03 executor](../docs/phase4/4A-03.md) asks for independent recovery validation;
model advice and source association cannot authorize continuation.

## Shapes and trust

- `VlmSubmission`: trusted host provider/model selection, text, optional deadline,
  owned encoded `VlmImage`, optional `VlmSource`, Text/JsonObject format. The service
  generates a new `RequestId` for **every** call (no implicit retries or dedup).
- `VlmRequest`: fixed ID, selected provider/model, text/image/source, effective
  deadline and host output-token limit. Provider receives no runtime, scheduler,
  Lua object, HWND, capture lease, Gateway or input tool.
- `VlmImage` copies encoded PNG/JPEG at construction; `CopyEncoded` returns a copy.
  No path/URL constructor. Dimensions are host-supplied metadata, not a new image
  decoder's verification. Text and record graphs are immutable; model registries
  are snapshotted. Buffers are not public mutable `ReadOnlyMemory` array aliases.
- `VlmSource`: instance, generation, optional recovery, binding, observation/frame,
  original image dimensions and optional existing `PixelTransform`. Association
  is detached provenance only. It neither authenticates a plugin's claimed source
  nor grants execution. Only trusted host callers may create submissions; future
  untrusted entry points must resolve identities from the actual host context.
- `VlmResult`: same host ID and source plus provider result. `ActualModel` is
  reported separately from requested model; missing actual identity stays null.
  Text, structured JSON, reported FinishReason and inert tool suggestions are data, never commands.
  JsonObject results retain the exact JSON string, not a `double` conversion.
- `VlmUsage`: nullable input/output/total tokens and cost/currency. Missing/null
  usage is unknown; zero is only retained when explicitly reported. llama.cpp
  adapter does not invent costs. Error text is a stable `VlmError`, not a raw
  server/exception body. Retryable/RetryAfter are hints, not retry scheduling.

Capability evidence is independently represented for images, structured output
and tools: `Unknown`, `Configured`, `ServiceDeclared`, `Verified`, `Unsupported`.
Only `Verified` permits image/JsonObject submissions. Configured or declared is
insufficient; unsupported and unknown receive different errors. Model-list
visibility does not promote evidence. Tools have a descriptor but this unit does
not accept tool definitions, dispatch tools or supply input tools to a provider.

## Limits and results

| Policy | Conservative default | Allowed host configuration ceiling |
| --- | --- | --- |
| Global concurrent requests across providers/instances in the shared host service | 1 | 8 |
| Waiting queue | 0, fail-fast Busy | Not configurable in this unit |
| Whole request duration, including scheduling/router cold load/HTTP body | 20s, earlier caller deadline wins | 2min; caller may only shorten |
| Text UTF-8 bytes | 64 KiB | 1 MiB |
| One encoded image | 4 MiB | 16 MiB, VlmImage absolute cap |
| Encoded image dimensions | Positive, <=32768 each | Fixed |
| Response body / service output data | 1 MiB | 4 MiB |
| Output tokens sent to provider | 1024 | 8192 |
| Provider/model registry | <=16 providers, <=128 models per provider; IDs <=256 chars | Fixed |
| Retained call records / diagnostic queue | Latest 256 / 32, one consumer | Fixed |

These are bounded payload limits, not an exact managed-heap budget: base64/JSON
serialization and owned copies add bounded overhead. Capacity covers active
work, including noncooperative work after logical return. Host must share one
service for global admission; constructing per-instance services is not the host
integration contract. No production service is registered by 4A-01.

Stable errors: InvalidRequest, UnknownProvider, UnknownModel, CapabilityUnknown,
CapabilityUnsupported, Busy, Closed, Cancelled, DeadlineExceeded,
AuthenticationFailed, RateLimited, ServiceUnavailable, ConnectionFailed,
RedirectRejected, InvalidResponse, EmptyResponse, ResponseTooLarge,
OutputTruncated, ProviderFailure. Non-success does not silently downgrade images
or formats. Raw remote errors, keys, destination strings and prompts are excluded
from diagnostic records. This service does not change existing RecoveryError or
RecoveryCoordinator timeout/cancellation classification.

## Completion, cancellation and ownership

`ExecuteAsync` reserves capacity before scheduling provider work. Deadline timer
uses the injected monotonic TimeProvider and original budget, not a reset on each
step. Final delivery under the same lock as close rechecks the original caller
token, UTC deadline, monotonic elapsed time and closed/interrupted state. UTC
backward jumps cannot extend the monotonic budget. ClockId/frequency identify the
service's monotonic domain; never subtract source native QPC or an arbitrary
different TimeProvider from it. Model latency does not freeze observation age.

Cancellation/deadline/close end logical waiting. Provider cancellation callbacks
run through CancelAsync outside the control lock; repeated close issues it once
per work item. Provider invocation, await and diagnostics callbacks never execute
under the admission lock. Even synchronously blocking provider implementations
are isolated on the bounded admitted worker. Actual task completion/error and
already-issued provider cancellation callbacks are observed/drained before
freeing the slot. A provider returning while its callback still runs cannot
accumulate abandoned callback tasks. No detached unbounded request queue exists.
Late results retain only their original ID/source and are not delivered into a
new call/recovery epoch. Future recovery integration must still recheck live
identity/permissions and explicitly decide whether any advice is applicable.

`CloseAsync` is nonblocking/idempotent: atomically rejects new calls, interrupts
logical waits, returns `VlmServiceHealth` including actual outstanding count.
`DisposeAsync` has the same semantics, **not** a claim of drained work. Optional
`DrainAsync(timeout<=1min)` waits actual work with a bounded caller wait; false
does not free still-used resources. Provider/transport ownership stays with the
host, which must retain them until actual drain succeeds. A remote server's GPU
work after a disconnected HTTP request is unknown; local drain is not remote
execution cancellation confirmation. No model wait is added to host shutdown.

Call records distinguish CallerReturned from WorkCompleted, each with host ID,
requested provider/model, typed error, UTC display time, scoped monotonic time,
duration, nullable usage and bounded source IDs (no transform/prompt/image).
The optional diagnostic sink is fed by a 32-item try-write channel and one worker;
full/closed queues increment drops, sink throws increment failures. A blocked
sink may retain one worker plus bounded metadata, never a request/frame/lease.
Close does not await that sink. GetCalls is a detached immutable latest-window
snapshot, not persistent complete history. No 08B trace schema or incident
archiving semantics are changed.

Implementation, protocol assumptions and validation:
[Rug.Agent index](../Rug.Agent/README.md), [4A-01 evidence](../docs/phase4/4A-01.md).

## 4A-02 discovery and live evidence

[IVlmModelDiscovery](Abstractions/IVlmModelDiscovery.cs#class:IVlmModelDiscovery)
returns bounded immutable [discovery/runtime shapes](Models/VlmDiscovery.cs#class:VlmDiscoveredModel).
Model visibility and declared modalities are not Verified. Declared context,
listed launch parameters and actual runtime properties are independent nullable
facts; filenames and opaque path fingerprints are summaries, never trusted paths.
For repeated runtime reads, `VlmRuntimeInfo.HasSameConfiguration` compares
model/build/context/slots/file identity and the contents of visual facts. Fact
order is incidental, and an absent list remains distinct from an empty list.
Same basenames in changed directories do not preserve configuration identity.
New snapshots do not mutate
existing inference registries. Discovery closes/drains under the same logical vs
actual-work contract, with its own zero-queue metadata owner.

Only the opt-in validation assembly/tests can obtain an internal fixture-bound
probe permit; this is not part of IVlmRequestService's public API. It does not set
Verified before inference or relax ownership/limits. A new formal registry is
created only after semantic checks on this run's model/configuration. No cached
capability evidence crosses runs; production composition remains disabled.
See [4A-02 results and limits](../docs/phase4/4A-02.md). Recovery defaults, ordinary
image/JSON gates, observation action eligibility and source-frame age are unchanged.
