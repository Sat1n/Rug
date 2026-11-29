using System.Text.Json;
using Rug.Agent;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    private const string PreviewScenario = "controlled-ready";
    private const string PreviewRule = "Choose Retry only if the current panel indicates a retry is needed.";
    private const string UntrustedPreviewContext = """{"path":"../not-a-template.png","threshold":0,"decision":"click"}""";
    private const string HumanSelection = """{"schemaVersion":1,"decision":"needs_human","candidateId":null,"summary":"Inspect scene"}""";
    private static readonly SemanticTargetDefinition[] Targets =
    [
        new("retry_button", "Retry", "Retry the failed step.", "retry.png", .85f),
        new("close_dialog", "Close dialog", "Dismiss the current dialog.", "close.png", .90f)
    ];

    private sealed class PreviewMatcher : ITemplateMatchService
    {
        public Func<CapturedFrame, string, float, CancellationToken, Task<IReadOnlyList<TemplateMatchResult>>>? Handle;
        public int Calls;
        public Task<IReadOnlyList<TemplateMatchResult>> MatchAsync(string targetImagePath, string templateImagePath,
            float threshold, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<TemplateMatchResult>> MatchFrameAsync(CapturedFrame frame, string path,
            float threshold, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Handle?.Invoke(frame, path, threshold, cancellationToken) ??
                Task.FromResult<IReadOnlyList<TemplateMatchResult>>([new(0, 0, .95)]);
        }
    }

    private static VlmSemanticTargetSelector PreviewSelector(VlmRequestService service) =>
        new(service, new("diagnostic", "model", "fixture", "fixture",
            new(VlmCapabilityState.Verified, VlmCapabilityState.Verified)));

    private static async Task<Fixture> PreviewFixture(SemanticTargetRegistry registry, PreviewMatcher matcher,
        VlmRequestService service, bool vision = true, RecoveryOptions? options = null,
        Action<Capture>? configureCapture = null, bool register = true, bool input = true)
    {
        var script = Script(true).Replace("bounded business context", UntrustedPreviewContext);
        if (input) script = script.Replace("rug.set_state('before',", "rug.press_key(65,1); rug.set_state('before',")
            .Replace("rug.set_state('after',", "rug.press_key(66,1); rug.set_state('after',");
        var fixture = await Fixture.CreateAsync(script, input: input, options: options, configureCapture: configureCapture,
            previews: new(registry, matcher, PreviewSelector(service)), visionMatch: vision);
        if (register)
        {
            foreach (var target in Targets) File.WriteAllText(Path.Combine(fixture.Installation.Directory, target.TemplateResource), "offline matcher fixture");
            registry.Register(fixture.Installation, PreviewScenario, PreviewRule, Targets);
        }
        return fixture;
    }

    private static Guid[] CandidateIds(VlmRequest request)
    {
        const string start = "\nTrusted candidate list:\n";
        int offset = request.Text.IndexOf(start, StringComparison.Ordinal) + start.Length;
        using var json = JsonDocument.Parse(request.Text[offset..request.Text.IndexOf('\n', offset)]);
        Check(json.RootElement.EnumerateArray().All(c => c.EnumerateObject().Select(p => p.Name).SequenceEqual(
            new[] { "candidateId", "name", "description" })), "Model candidates exposed host-only data");
        return json.RootElement.EnumerateArray().Select(c => c.GetProperty("candidateId").GetGuid()).ToArray();
    }

    private static string Selection(Guid candidate) => JsonSerializer.Serialize(new
    { schemaVersion = 1, decision = "select_target", candidateId = candidate, summary = "Retry the failed step." });

    private static async Task<SemanticTargetPreview> AwaitPreview(Fixture fixture, TaskExecutionContext run)
    {
        await Until(() => run.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        Check(fixture.Read(run, "before") == 1 && fixture.Read(run, "after") == 0 &&
            fixture.Inputs.All(i => i.KeyDownCalls == 1 && i.KeyUpCalls == 1),
            "Preview replayed or continued Lua input");
        return run.Snapshot.Recovery!.SelectionPreview ?? throw new Exception("Missing host preview");
    }

    public static async Task RunSemanticPreviewAsync()
    {
        await SemanticSelectionAsync();
        await SemanticNoCandidatesAsync();
        await SemanticIdentityAsync();
        foreach (var mode in new[] { "supersede", "stop", "revoke", "target", "shutdown" })
            await SemanticInterruptionAsync(mode);
        await SemanticMatcherTimeoutAsync();
        await SemanticSharedCapacityAsync();
        await SemanticPermissionAsync();
        await SemanticMatcherFailureAsync();
        Check(ObservationFramePool.Shared.Usage is { Frames: 0, Operations: 0, Sessions: 0, ReservedBytes: 0, ResidentBytes: 0 },
            "Semantic preview leaked frame resources");
        Console.WriteLine("4A-06A PASS: OFFLINE Lua/coordinator, same-frame matching, strict selector, identity/replacement and resource drain");
    }

    private static async Task SemanticSelectionAsync()
    {
        var registry = new SemanticTargetRegistry();
        var matcher = new PreviewMatcher();
        var matched = new List<CapturedFrame>();
        matcher.Handle = (frame, path, threshold, _) =>
        {
            var target = Targets[matched.Count];
            Check(Path.GetFileName(path).Equals(target.TemplateResource, StringComparison.OrdinalIgnoreCase) &&
                threshold == target.Threshold, "Untrusted context supplied a template or threshold");
            matched.Add(frame);
            return Task.FromResult<IReadOnlyList<TemplateMatchResult>>([new(matched.Count, 1, .96)]);
        };
        var provider = new DiagnosticProvider();
        provider.Handler = (request, _) =>
        {
            Check(matched.Count == 2 && ReferenceEquals(matched[0], matched[1]) &&
                OriginalImageFixtures.SamePixels(request.Image!.CopyEncoded(), matched[0]), "Matching and PNG used different pixels");
            Check(ObservationFramePool.Shared.Usage.Frames == 0 && request.Text.Contains(PreviewRule) &&
                !request.Text.Contains("retry.png") && request.Format == VlmOutputFormat.JsonObject, "Unsafe model payload or held frame");
            return Task.FromResult(new VlmProviderResult(Text: Selection(CandidateIds(request)[1])));
        };
        await using var service = new VlmRequestService([provider]);
        var frame = new CapturedFrame(Enumerable.Repeat((byte)128, 3 * 16).ToArray(), 3, 3, 16);
        var archiveFrame = new CapturedFrame(new byte[3 * 16], 3, 3, 16);
        await using var f = await PreviewFixture(registry, matcher, service, configureCapture: c =>
            c.AsyncFactory = (call, _) => Task.FromResult<CapturedFrame?>(call == 2 ? frame : archiveFrame));
        var validator = new Validator();
        using var validation = f.Registry.Register(f.Installation, PreviewScenario, validator);
        var run = await f.StartAsync();
        var preview = await AwaitPreview(f, run);
        var request = provider.Last!;
        var snapshot = preview.Snapshot!;
        Check(preview.Status == SemanticPreviewStatus.Selected && preview.TargetId == "close_dialog" &&
            preview.RequestId == request.RequestId && snapshot.FrameId == request.Source!.FrameId &&
            snapshot.ObservationId == request.Source.ObservationId && snapshot.InstanceId == run.InstanceId &&
            snapshot.TargetBindingId == run.TargetBindingId && snapshot.RecoveryId == run.Snapshot.Recovery!.RecoveryId &&
            snapshot.Positions![preview.CandidateId!.Value].X == 2 && preview.SourceAge >= TimeSpan.Zero &&
            validator.Calls == 0 && f.Captures[0].Calls == 2 && provider.Calls == 1, "Preview lost identity or triggered verification");
        await f.Scheduler.StopTaskAsync(run.InstanceId);
        Check(f.Logger.Stops == 1 && f.Captures[0].Disposed, "Preview Stop leaked resources");

        Guid other = Guid.NewGuid();
        var candidates = snapshot.Candidates;
        string valid = Selection(candidates[0].CandidateId);
        string[] invalid = [Selection(other), valid[..^1], "```json\n" + valid + "\n```", "[]",
            valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":1.5"),
            valid.Insert(1, "\"x\":10,"), valid.Insert(1, "\"command\":\"test\","), valid.Insert(1, "\"path\":\"a\","),
            valid.Insert(1, "\"tools\":[],"), valid.Insert(1, "\"summary\":\"duplicate\","), VerifyAdvice,
            valid.Replace("select_target", "click"), HumanSelection.Replace("null", "\"unexpected\""),
            valid.Replace("Retry the failed step.", "\\uD800")];
        foreach (string response in invalid)
            Check(VlmSemanticTargetSelector.Parse(request.RequestId, response, candidates).Status == SemanticPreviewStatus.Rejected,
                "Invalid selection accepted: " + response);
        Check(VlmSemanticTargetSelector.Parse(request.RequestId, valid, candidates).Status == SemanticPreviewStatus.Selected &&
            VlmSemanticTargetSelector.Parse(request.RequestId, HumanSelection, candidates).Status == SemanticPreviewStatus.NeedsHuman &&
            !VlmRecoveryExecutor.Parse(valid.Insert(1, "\"unused\":1,")).Valid &&
            !VlmRecoveryExecutor.Parse(VerifyAdvice.Insert(1, "\"candidateId\":null,")).Valid &&
            VlmRecoveryExecutor.Parse(VerifyAdvice).Valid, "Selection widened diagnostic contract");
        Console.WriteLine("4A-06A selection PASS: PNG/matches share frame, strict contract, no verification or continuation");
    }

    private static async Task SemanticNoCandidatesAsync()
    {
        IReadOnlyList<TemplateMatchResult>[] samples = [[], [new(0, 0, .2)], [new(0, 0, .96), new(0, 0, .97)],
            Enumerable.Repeat(new TemplateMatchResult(0, 0, .99), ITemplateMatchService.ResultCapacity).ToArray()];
        var provider = new DiagnosticProvider();
        await using var service = new VlmRequestService([provider]);
        for (int i = 0; i < samples.Length; i++)
        {
            var registry = new SemanticTargetRegistry();
            var matcher = new PreviewMatcher { Handle = (_, _, _, _) => Task.FromResult(samples[i]) };
            await using var f = await PreviewFixture(registry, matcher, service);
            var run = await f.StartAsync();
            var preview = await AwaitPreview(f, run);
            Check(preview.Status == SemanticPreviewStatus.NoCandidates && preview.RequestId is null &&
                preview.Snapshot!.Matches.All(hit => hit.Status == (SemanticTargetMatchStatus)(i + 1)) &&
                preview.Snapshot.Candidates.Count == 0 && provider.Calls == 0, "Ambiguity or missing hits sent a model request");
        }
        Console.WriteLine("4A-06A no-candidate PASS: no hit, low score, multi-hit, saturated result");
    }

    private static async Task SemanticIdentityAsync()
    {
        var registry = new SemanticTargetRegistry();
        var matcher = new PreviewMatcher();
        var provider = new DiagnosticProvider { Handler = (_, _) => Task.FromResult(new VlmProviderResult(Text: HumanSelection)) };
        await using var service = new VlmRequestService([provider]);
        await using var f = await PreviewFixture(registry, matcher, service, input: false);
        var first = await f.StartAsync();
        await Until(() => first.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        var preview = first.Snapshot.Recovery!.SelectionPreview!;
        Check(preview.Status == SemanticPreviewStatus.NeedsHuman && preview.CandidateId is null &&
            f.Read(first, "after") == 0, "needs_human created a selection or resumed");
        Guid externalCandidate = preview.Snapshot!.Candidates[0].CandidateId;
        provider.Handler = (_, _) => Task.FromResult(new VlmProviderResult(Text: Selection(externalCandidate)));
        var second = await f.StartAsync();
        await Until(() => second.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        Check(second.Snapshot.Recovery!.SelectionPreview is { Status: SemanticPreviewStatus.Rejected } rejected &&
            rejected.Snapshot!.SnapshotId != preview.Snapshot.SnapshotId && f.Read(second, "after") == 0 &&
            f.Inputs.All(input => input.KeyDownCalls == 0 && input.KeyUpCalls == 0), "Cross-run candidate replay accepted");

        var registration = registry.Find(f.Installation, PreviewScenario)!;
        var snapshot = preview.Snapshot;
        var request = new RecoveryRequest(snapshot.RecoveryId, first.PluginId, first.InstanceId, first.RunGeneration,
            first.TargetBindingId, f.Installation, snapshot.RecoveryGeneration, 1, PreviewScenario, string.Empty);
        var now = DateTimeOffset.UtcNow;
        var observation = new ObservationEnvelope(1, snapshot.ObservationId, Guid.NewGuid(), "", new(first.PluginId,
            first.InstanceId, first.RunGeneration, first.TargetBindingId), new(1, 1, 4, 4),
            new(Guid.NewGuid(), 1, "test", now, now, now, 1, 1, 1), new());
        var composition = new SemanticTargetPreviewComposition(registry, matcher, PreviewSelector(service));
        var mismatch = await composition.SelectAsync(registration, request,
            new(new VlmImage([1], "image/png", 1, 1), observation), snapshot,
            new RecoveryAttemptBudget(TimeSpan.FromSeconds(5)), default);
        Check(mismatch is { Status: SemanticPreviewStatus.Rejected, Error: VlmError.InvalidRequest } && provider.Calls == 2,
            "A mismatched diagnostic image frame was sent to the selector");
        Console.WriteLine("4A-06A identity PASS: needs_human, cross-run candidate replay, mismatched frame");
    }

    private static async Task SemanticInterruptionAsync(string mode)
    {
        var registry = new SemanticTargetRegistry();
        var matcher = new PreviewMatcher();
        var entered = Signal();
        var release = Signal();
        var provider = new DiagnosticProvider();
        provider.Handler = async (request, _) =>
        {
            var id = CandidateIds(request)[0];
            entered.TrySetResult();
            await release.Task;
            return new(Text: Selection(id));
        };
        await using var service = new VlmRequestService([provider]);
        await using var f = await PreviewFixture(registry, matcher, service);
        var run = await f.StartAsync();
        try
        {
            await Bound(entered.Task);
            var old = registry.Find(f.Installation, PreviewScenario)!;
            if (mode == "supersede")
            {
                var invalid = Targets[0] with { TemplateResource = "../retry.png" };
                try { registry.Register(f.Installation, PreviewScenario, PreviewRule, [invalid]); throw new Exception("Traversal accepted"); }
                catch (ArgumentException) { }
                Check(ReferenceEquals(old, registry.Find(f.Installation, PreviewScenario)), "Invalid registration partly published");
                var newer = registry.Register(f.Installation, PreviewScenario, "New trusted rule", Targets);
                release.TrySetResult();
                var preview = await AwaitPreview(f, run);
                Check(preview.Status == SemanticPreviewStatus.Superseded && preview.TargetId is null &&
                    preview.Snapshot!.RegistrationVersion == old.Version && old.Fingerprint != newer.Fingerprint,
                    "Late choice reinterpreted using the new registration");
                await Bound(f.Scheduler.StopTaskAsync(run.InstanceId));
            }
            else
            {
                Task stop;
                if (mode == "shutdown") stop = f.Scheduler.DisposeAsync().AsTask();
                else if (mode == "stop") stop = f.Scheduler.StopTaskAsync(run.InstanceId);
                else
                {
                    if (mode == "revoke") f.Auth.Revoke(f.Installation, [Permission.VisionMatch]);
                    else f.Windows.Valid = false; // Simulate replacement/invalidated window identity.
                    stop = run.Completion;
                }
                if (mode != "target")
                {
                    await Bound(stop);
                    Check(service.Health.ActualOutstanding == 1, "Noncooperative model released shared capacity");
                }
                release.TrySetResult();
                await Bound(stop);
                Check(run.Snapshot.Recovery?.SelectionPreview is null &&
                    run.TaskStatus == (mode == "target" ? AutomationTaskStatus.Faulted : AutomationTaskStatus.Stopped),
                    "Late model reply crossed the run boundary");
            }
            Check(await service.DrainAsync(TimeSpan.FromSeconds(5)) && !service.Health.Closed &&
                f.Read(run, "after") == 0 && f.Inputs[0].KeyDownCalls == 1 && f.Inputs[0].KeyUpCalls == 1 &&
                f.Logger.Stops == 1 && f.Captures[0].Disposed, "Preview interruption lost resources or permitted new input");
        }
        finally { release.TrySetResult(); }
        Console.WriteLine("4A-06A interruption PASS: " + mode);
    }

    private static async Task SemanticMatcherTimeoutAsync()
    {
        var registry = new SemanticTargetRegistry();
        var entered = Signal();
        var release = Signal();
        var matcher = new PreviewMatcher { Handle = async (_, _, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return [new(0, 0, .98)];
        }};
        var provider = new DiagnosticProvider();
        await using var service = new VlmRequestService([provider]);
        await using var f = await PreviewFixture(registry, matcher, service, options: new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)));
        var run = await f.StartAsync();
        try
        {
            await Bound(entered.Task);
            var preview = await AwaitPreview(f, run);
            Check(preview is { Status: SemanticPreviewStatus.Cancelled, Error: VlmError.DeadlineExceeded } &&
                ObservationFramePool.Shared.Usage.Frames == 1 && f.Coordinator.AdviceInFlight == 1 &&
                provider.Calls == 0, "Logical timeout disposed actual matching resources");
            var stop = f.Scheduler.StopTaskAsync(run.InstanceId);
            await Until(() => run.TaskStatus == AutomationTaskStatus.Stopping);
            Check(!stop.IsCompleted && !f.Captures[0].Disposed &&
                File.Exists(Path.Combine(f.Installation.Directory, Targets[0].TemplateResource)), "Stop released live matching resources");
            release.TrySetResult();
            await Bound(stop);
            await Until(() => f.Coordinator.AdviceInFlight == 0);
            Check(matcher.Calls == 1 && f.Captures[0].Disposed && provider.Calls == 0 &&
                run.Snapshot.Recovery!.SelectionPreview == preview && run.LastError is null,
                "Late matcher began another target or rewrote preview");
        }
        finally { release.TrySetResult(); }
        Console.WriteLine("4A-06A matcher timeout PASS: actual lease/work retained through logical timeout");
    }

    private static async Task SemanticSharedCapacityAsync()
    {
        var registry = new SemanticTargetRegistry();
        var entered = Signal();
        var release = Signal();
        var provider = new DiagnosticProvider { Handler = async (request, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return new(Text: Selection(CandidateIds(request)[0]));
        }};
        await using var service = new VlmRequestService([provider]);
        await using var f = await PreviewFixture(registry, new PreviewMatcher(), service, input: false);
        var first = await f.StartAsync();
        try
        {
            await Bound(entered.Task);
            var second = await f.StartAsync();
            await Until(() => second.TaskStatus == AutomationTaskStatus.AwaitingHuman);
            Check(second.Snapshot.Recovery!.SelectionPreview is { Status: SemanticPreviewStatus.Busy, Error: VlmError.Busy } &&
                provider.Calls == 1, "Concurrent previews queued or bypassed shared capacity");
            await Bound(f.Scheduler.StopTaskAsync(first.InstanceId));
            Check(service.Health.ActualOutstanding == 1 && !service.Health.Closed, "Stop altered shared service ownership");
            release.TrySetResult();
            Check(await service.DrainAsync(TimeSpan.FromSeconds(5)) && first.Snapshot.Recovery!.SelectionPreview is null &&
                second.Snapshot.Recovery.SelectionPreview!.Status == SemanticPreviewStatus.Busy &&
                f.Read(second, "after") == 0, "Late reply crossed instance or extended capacity");
        }
        finally { release.TrySetResult(); }
        Console.WriteLine("4A-06A shared capacity PASS: Busy, late reply isolation, actual drain");
    }

    private static async Task SemanticPermissionAsync()
    {
        var registry = new SemanticTargetRegistry();
        var matcher = new PreviewMatcher();
        var provider = new DiagnosticProvider();
        await using var service = new VlmRequestService([provider]);
        await using var f = await PreviewFixture(registry, matcher, service, vision: false);
        var run = await f.StartAsync();
        await Bound(run.Completion);
        Check(run.TaskStatus == AutomationTaskStatus.Faulted && run.LastError is UnauthorizedAccessException &&
            matcher.Calls == 0 && provider.Calls == 0 && f.Inputs[0].KeyDownCalls == 1,
            "Registration conferred template permission or swallowed a permission fault");

        await using var unmatched = await PreviewFixture(registry, matcher, service, register: false);
        var other = await unmatched.StartAsync();
        await Until(() => other.TaskStatus == AutomationTaskStatus.AwaitingHuman);
        Check(other.Snapshot.Recovery!.SelectionPreview is null && provider.Calls == 0 && matcher.Calls == 0,
            "Registration leaked to another installation");
        Console.WriteLine("4A-06A permissions PASS: no implicit grant, exact installation");
    }

    private static async Task SemanticMatcherFailureAsync()
    {
        var invalidHits = new[] { new TemplateMatchResult(-1, 0, .98), new TemplateMatchResult(0, 0, double.NaN) };
        var provider = new DiagnosticProvider();
        await using var service = new VlmRequestService([provider]);
        foreach (var hit in invalidHits)
        {
            var registry = new SemanticTargetRegistry();
            var matcher = new PreviewMatcher { Handle = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<TemplateMatchResult>>([hit]) };
            await using var f = await PreviewFixture(registry, matcher, service);
            var run = await f.StartAsync();
            await Bound(run.Completion);
            Check(run.TaskStatus == AutomationTaskStatus.Faulted && run.LastError is InvalidDataException &&
                f.Captures[0].Disposed && f.Logger.Stops == 1 && provider.Calls == 0,
                "Invalid matcher evidence hid a fault or reached the model");
        }
        Console.WriteLine("4A-06A matcher failure PASS: invalid coordinates/confidence remain faults");
    }
}
