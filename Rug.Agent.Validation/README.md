---
id: rug_agent_validation
type: logic_node
inputs: [rug_agent, rug_ui_core]
outputs: []
tags: [vlm, live, harness, opt-in]
---

# Opt-in local router validation (4A-02)

4A-04 adds the separate **offline** [ImagePolicyCli](ImagePolicyCli.cs#class:ImagePolicyCli):
`--show-image-policy --image-config <path> --provider <id> --model <id>`.
It loads bounded JSON and prints effective budgets/facts without constructing
transport or loading a model. [Example and commands](../docs/phase4/4A-04.md).

[Fixed matrix, results and limits](../docs/phase4/4A-02.md).
[LiveValidation](Program.cs#class:LiveValidation) invokes the actual service and
router transport. [Fixtures](Fixtures.cs#class:Fixtures) generates two seeded
512×512 PNGs; [FixtureJudge](Fixtures.cs#class:FixtureJudge) separates valid JSON
objects from semantic/type correctness. `--help` is offline; `--live` is required.

Pre-registration and final checks share the same configuration comparison. Runtime
identity and visual facts compare by content across separate reads. The selected
model, listed launch settings, model/projector path fingerprints and local file
identities are checked at both boundaries. A load-state transition is expected.

```powershell
dotnet restore Rug.Agent.Validation/Rug.Agent.Validation.csproj -p:Platform=x64 -p:NuGetAudit=false
dotnet build Rug.Agent.Validation/Rug.Agent.Validation.csproj -c Debug -p:Platform=x64 --no-restore -warnaserror
.\tests\run_vlm_live_probe.ps1 -Configuration Debug -BaseUri http://127.0.0.1:9090/ -ModelId Qwen3.8-27B-UD-Q4_K_XL -OutputRoot artifacts/4a02 -WarmupSeconds 120 -TimeoutSeconds 20 -MaxTokens 128 -Thinking off
```

CLI additionally accepts explicit `--model-file` / `--projector-file` (trusted
host paths for identifier checks only). Discovery paths are never opened.
Each invocation creates a GUID directory, stores plan.json before inference,
and preserves previous runs. The wrapper records CLI/listener evidence separately
from HTTP runtime build_info and checks listener PID/start identity afterward.

The internal probe permit binds one detached fixture, host request ID and wire
call. It is not a Verified registry and cannot alter ordinary public admission.
Only the explicit validation assembly and offline tests can use the internal
probe API. Semantic successes create a new per-run formal registry; runtime,
listed configuration and file identifiers are checked before that publication
and at the end. Sampling cannot prove continuous server immutability or resident
weights identity. No persistent capability cache or tool execution is added.

Independent acceptance reports may retain synthetic prompts/final answers, never
reasoning content. General diagnostics receive no prompts, images or full list.
Committed evidence filters discovery to the exact selected model. Raw args and
preset are neither executed nor treated as file-access instructions.

Formal failure/NOT RUN produces exit1; bad CLI/absent opt-in produces exit2.
Cancellation needs both an actually pending HTTP Task and canceled Task at local
completion. Actual work must drain before transport disposal. If not drained,
retain the bounded owner, stop subsequent cases and report failure. Local HTTP
cancel/drain is not remote GPU acknowledgement. No model is unloaded on exit.
