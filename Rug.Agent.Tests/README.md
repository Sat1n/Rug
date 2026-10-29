---
id: rug_agent_tests
type: logic_node
inputs: [rug_agent, rug_ui_core]
outputs: []
tags: [vlm, tests, offline]
---

# 4A-01 offline tests

4A-04 `OriginalImageTests` adds synthetic1920x1080/2560x1440 and >4MiB PNG
roundtrips through actual service/router with Fake HTTP, byte/pixel/dimension
checks, strict local configuration, token/batch separation, request-body overhead,
host/provider/service limits and in-flight snapshot isolation. [Evidence](../docs/phase4/4A-04.md).

4A-03 adds `RecoveryAdviceTests`: strict two-field JSON advice, duplicate/type/
wrapper rejection and monotonic shared-budget/UTC-jump checks. Actual Lua
integration lives in the [script harness](../tests/Rug.UI.Core.Script.Tests/README.md)
with `--vlm-recovery-tests`; [evidence](../docs/phase4/4A-03.md) stays explicitly offline.

4A-02 adds `DiscoveryTests`: Fake HTTP metadata parsing, missing/unknown/failed
states, declaration vs runtime context, immutable refresh, path/args exclusion,
capacity/cancel/deadline/close, one-shot exact-fixture permits and independent JSON
format/content checks. Referencing the validation assembly calls pure fixture
judges only; the executable's live entry is never invoked by this suite. Current
results: [4A-02](../docs/phase4/4A-02.md).

Console assertions use the actual VlmRequestService and llama.cpp adapter with
in-memory HttpMessageHandler / Fake Provider; no server, model, desktop, keyboard
or mouse needed. Tests do not replace the adapter's parser with success injection.
ManualClock and TaskCompletionSource barriers control ordering; bounded real-time
waits only detect hangs, not establish race order.

```powershell
dotnet build Rug.Agent.Tests/Rug.Agent.Tests.csproj -c Debug -p:Platform=x64 -warnaserror
dotnet run --project Rug.Agent.Tests/Rug.Agent.Tests.csproj -c Debug -p:Platform=x64 --no-build
# repeat both commands with -c Release
```

Coverage: exact text/image/JsonObject wire format/model/host ID; detached source;
buffer mutation before/during async send; model snapshot mutation; independent
capability evidence; text/image bounds; HTTP authentication/rate/server/connect/
redirect and no retries; malformed/empty/truncated/oversized declared or streamed
bodies; nullable usage/cost and exact small JSON numbers; inert tool suggestions;
Busy across providers/instances; original cancellation even with propagation
blocked; timer callback delayed past deadline; backward UTC; caller timeout versus
actual completion/failure; close/return and repeated close; noncooperative provider
task/cancellation callback; old recovery generation cannot receive late results;
bounded in-memory diagnostics, throwing/blocked consumer and queue loss. Actual
capacity also remains held after provider return while cancellation callbacks
are still running; callback faults are observed without exposing their message.

Assertions distinguish logical result, actual work and drain. Models marked
Verified in fixtures are **test-only evidence**; this does not promote production
model capabilities. No Gateway input or Lua resume service is reachable from
these APIs. [Validation record](../docs/phase4/4A-01.md) separates builds,
regressions, initial environment failures and unrun real integrations.
