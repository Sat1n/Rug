using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Rug.Agent;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

await OfflineSuite.RunAsync();
await DiscoveryTests.RunAsync();
RecoveryAdviceTests.Run();
await OriginalImageTests.RunAsync();

static class OfflineSuite
{
    private const string Model = "Qwen3.8-27B-UD-Q4_K_XL";
    private static readonly VlmCapabilities Verified = new(VlmCapabilityState.Verified, VlmCapabilityState.Verified,
        VlmCapabilityState.Unknown);
    private static readonly VlmModel[] Models = [new(Model, Verified)];
    private const string Good = """{"model":"router-actual-id","choices":[{"message":{"content":"已解决 (advice only)"},"finish_reason":"stop"}]}""";
    private static int _checks;
    public static async Task RunAsync()
    {
        await WireAsync();
        await RefusalsAsync();
        await HttpFailuresAsync();
        await BodiesAsync();
        await LifetimeAsync();
        await CompletionBoundariesAsync();
        await NoncooperativeCallbacksAsync();
        await CallbackOwnershipAsync();
        await DiagnosticsAsync();
        Console.WriteLine($"PASS 4A-01: {_checks} assertions; Fake Provider/HTTP only; real model/network/UI/input NOT RUN");
    }
    private static void Check(bool test, string message)
    { _checks++; if (!test) throw new Exception(message); }
    private static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<T> End<T>(Task<T> task) => await task.WaitAsync(TimeSpan.FromSeconds(5));
    private static LlamaCppRouterOptions Options(VlmLimits? limits = null) => new(new("http://localhost:9090/"), Models,
        ApiKey: "secret-never-log", Temperature: 0.3, Limits: limits);
    private static HttpResponseMessage Http(string body = Good, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static VlmSource Source(long generation = 1) => new(Guid.NewGuid(), generation, Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 640, 480,
        new("image", "client", new(0, 0, 640, 480), new(0, 0, 640, 480), 1, 1, 0, 0));

    private static async Task WireAsync()
    {
        string? body = null; Uri? uri = null; string? authorization = null, requestId = null;
        using var provider = new LlamaCppRouterProvider(Options(), new Handler(async (m, ct) =>
        {
            Check(m.Method == HttpMethod.Post, "POST"); uri = m.RequestUri;
            body = await m.Content!.ReadAsStringAsync(ct); authorization = m.Headers.Authorization?.Parameter;
            requestId = m.Headers.GetValues("X-Request-ID").Single(); return Http();
        }));
        await using var service = new VlmRequestService([provider]);
        var source = Source();
        var result = await service.ExecuteAsync(new("llama.cpp", Model, "text prompt", Source: source));
        Check(result.Response.Error == VlmError.None && result.Response.ActualModel == "router-actual-id", "text/actual model");
        Check(result.Response.Usage is null, "usage missing is unknown");
        Check(uri == new Uri("http://localhost:9090/v1/chat/completions") && authorization == "secret-never-log", "configured destination/key");
        Check(Guid.Parse(requestId!) == result.RequestId && result.RequestId != Guid.Empty && result.Source == source, "host identity/provenance");
        using (var json = JsonDocument.Parse(body!))
        {
            var root = json.RootElement;
            Check(root.GetProperty("model").GetString() == Model && !root.GetProperty("stream").GetBoolean(), "exact configured model/nonstream");
            Check(root.GetProperty("max_tokens").GetInt32() == 1024 && root.GetProperty("temperature").GetDouble() == 0.3, "host output/temperature");
            Check(!root.TryGetProperty("tools", out _) && !root.TryGetProperty("instanceId", out _) &&
                !body!.Contains("secret-never-log"), "no tools or host runtime data/credentials in JSON");
        }
        byte[] bytes = [137, 80, 78, 71, 1, 2, 3];
        var image = new VlmImage(bytes, "image/png", 640, 480);
        bytes[0] = 0; image.CopyEncoded()[1] = 0;
        result = await service.ExecuteAsync(new("llama.cpp", Model, "image prompt", Image: image, Source: source));
        using (var json = JsonDocument.Parse(body!))
        {
            string data = json.RootElement.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString()!;
            Check(data == "data:image/png;base64,iVBORwECAw==", "owned image copy/data URI; no remote/file input");
        }
        Check(service.GetCalls().All(c => c.Source?.FrameId == source.FrameId && c.Source?.ImageToClient is null), "bounded source IDs in call records");
        Check(service.GetCalls().All(c => c.ClockId != Guid.Empty && c.TimestampFrequency > 0 && c.Elapsed >= TimeSpan.Zero), "monotonic scoped clock");
        Check(!Options().ToString().Contains("secret-never-log"), "configuration ToString redacts key");

        var sending = Gate<bool>(); var sendRelease = Gate<bool>(); byte[] submitted = [3, 4, 5];
        var owned = new VlmImage(submitted, "image/jpeg", 2, 2);
        VlmModel[] mutableModels = [new(Model, Verified)];
        using var delayedProvider = new LlamaCppRouterProvider(Options() with { Models = mutableModels }, new Handler(async (m, ct) =>
        {
            sending.SetResult(true); await sendRelease.Task;
            string posted = await m.Content!.ReadAsStringAsync(ct);
            Check(posted.Contains("data:image/jpeg;base64,AwQF"), "submitted bytes immutable during async send"); return Http();
        }));
        mutableModels[0] = new("changed-config", new());
        await using var delayedService = new VlmRequestService([delayedProvider]);
        var submittedTask = delayedService.ExecuteAsync(new("llama.cpp", Model, "owned", Image: owned));
        await End(sending.Task); submitted[0] = 99; owned.CopyEncoded()[1] = 99; sendRelease.SetResult(true);
        Check((await End(submittedTask)).Response.Error == VlmError.None, "host model registry snapshot stable");

        using var structuredProvider = new LlamaCppRouterProvider(Options(), new Handler(async (m, ct) =>
        {
            var text = await m.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            Check(doc.RootElement.GetProperty("response_format").GetProperty("type").GetString() == "json_object", "structured request");
            return Http("""{"choices":[{"message":{"content":"{\"n\":1e-40}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":4,"total_tokens":7}}""");
        }));
        await using var structured = new VlmRequestService([structuredProvider]);
        result = await structured.ExecuteAsync(new("llama.cpp", Model, "json", Format: VlmOutputFormat.JsonObject));
        Check(result.Response.Error == VlmError.None && result.Response.StructuredJson == "{\"n\":1e-40}" &&
            result.Response.Usage is { InputTokens: 3, OutputTokens: 4, TotalTokens: 7, Cost: null, Currency: null }, "exact structured text/usage/cost unknown");
        Console.WriteLine("Wire PASS: text/image, host model/parameters, immutable bytes, scoped source, structured and unknown usage");
    }

    private static async Task RefusalsAsync()
    {
        var provider = new Fake((_, _) => Task.FromResult(new VlmProviderResult("ok")));
        await using var service = new VlmRequestService([provider]);
        Check((await service.ExecuteAsync(new("other", Model, "x"))).Response.Error == VlmError.UnknownProvider, "unknown provider");
        Check((await service.ExecuteAsync(new("fake", "unknown", "x"))).Response.Error == VlmError.UnknownModel, "unknown model no substitution");
        Check((await service.ExecuteAsync(new("fake", Model, new string('x', 65537)))).Response.Error == VlmError.InvalidRequest, "text cap");
        Check((await service.ExecuteAsync(new("fake", Model, "x", Image: new(new byte[4 * 1024 * 1024 + 1], "image/png", 1, 1)))).Response is { Error: VlmError.ImageBudgetExceeded, ImageRejection.Rule: "encodedBytes" }, "image cap with typed budget rejection");
        Check((await service.ExecuteAsync(new("fake", Model, "x", Source: Source() with { RunGeneration = 0 }))).Response.Error == VlmError.InvalidRequest, "invalid host provenance");
        foreach (var evidence in Enum.GetValues<VlmCapabilityState>().Where(x => x != VlmCapabilityState.Verified))
        {
            var p = new Fake((_, _) => Task.FromResult(new VlmProviderResult("unreachable")), [new(Model, new(evidence, evidence))]);
            await using var s = new VlmRequestService([p]);
            VlmError expected = evidence == VlmCapabilityState.Unsupported ? VlmError.CapabilityUnsupported : VlmError.CapabilityUnknown;
            Check((await s.ExecuteAsync(new("fake", Model, "x", Image: new([1], "image/png", 1, 1)))).Response.Error == expected, "image evidence gate " + evidence);
            Check((await s.ExecuteAsync(new("fake", Model, "x", Format: VlmOutputFormat.JsonObject))).Response.Error == expected, "structured evidence gate " + evidence);
            Check(p.Calls == 0, "no provider invocation on unsupported feature");
        }
        Check(provider.Calls == 0 && service.Health.ActualOutstanding == 0, "refused requests hold no slot");
        Console.WriteLine("Admission PASS: explicit capabilities, unknown registry and all request size/identity bounds");
    }

    private static async Task HttpFailuresAsync()
    {
        foreach (var (status, error) in new[] { (401, VlmError.AuthenticationFailed), (403, VlmError.AuthenticationFailed),
            (429, VlmError.RateLimited), (503, VlmError.ServiceUnavailable), (400, VlmError.InvalidRequest), (302, VlmError.RedirectRejected) })
        {
            int calls = 0;
            using var p = new LlamaCppRouterProvider(Options(), new Handler((m, _) =>
            {
                calls++; var response = Http("secret-never-log image-private", (HttpStatusCode)status);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                response.Headers.Location = new("https://untrusted.invalid/"); return Task.FromResult(response);
            }));
            await using var service = new VlmRequestService([p]);
            var result = await service.ExecuteAsync(new("llama.cpp", Model, "private prompt"));
            Check(result.Response.Error == error && calls == 1 && result.Response.Text is null, "typed/redacted/no retry " + status);
            if (status == 429) Check(result.Response.Retryable && result.Response.RetryAfter == TimeSpan.FromSeconds(7), "retry hint only");
            Check(!JsonSerializer.Serialize(service.GetCalls()).Contains("secret-never-log"), "diagnostics redact remote error");
        }
        using var broken = new LlamaCppRouterProvider(Options(), new Handler((_, _) => throw new HttpRequestException("secret uri/prompt")));
        await using var s = new VlmRequestService([broken]);
        Check((await s.ExecuteAsync(new("llama.cpp", Model, "x"))).Response is { Error: VlmError.ConnectionFailed, Text: null }, "network typed/redacted");
        Console.WriteLine("HTTP errors PASS: authentication/rate/server/connect/redirect; no automatic retry or remote error text");
    }

    private static async Task BodiesAsync()
    {
        foreach (var (body, error) in new[]
        {
            ("{", VlmError.InvalidResponse), ("{}", VlmError.InvalidResponse), ("[]", VlmError.InvalidResponse),
            ("""{"choices":[{"message":{"content":" "},"finish_reason":"stop"}]}""", VlmError.EmptyResponse),
            ("""{"choices":[{"message":{"content":"partial"},"finish_reason":"length"}]}""", VlmError.OutputTruncated),
            ("""{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2.5}}""", VlmError.InvalidResponse),
            ("""{"choices":[{"message":{"content":"ok"},"finish_reason":null}]}""", VlmError.InvalidResponse)
        })
        {
            using var p = new LlamaCppRouterProvider(Options(), new Handler((_, _) => Task.FromResult(Http(body))));
            await using var s = new VlmRequestService([p]);
            Check((await s.ExecuteAsync(new("llama.cpp", Model, "x"))).Response.Error == error, "body failure " + error);
        }
        var limits = new VlmLimits(MaxResponseBytes: 128);
        foreach (bool declared in new[] { true, false })
        {
            using var p = new LlamaCppRouterProvider(Options(limits), new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = declared ? new StringContent(new string('x', 129)) : new StreamContent(new MemoryStream(new byte[129])) })));
            await using var s = new VlmRequestService([p], limits);
            Check((await s.ExecuteAsync(new("llama.cpp", Model, "x"))).Response.Error == VlmError.ResponseTooLarge, "bounded declared/stream body");
        }
        using var toolProvider = new LlamaCppRouterProvider(Options(), new Handler((_, _) => Task.FromResult(Http(
            """{"choices":[{"message":{"content":"resolved","tool_calls":[{"function":{"name":"click","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}"""))));
        await using var tools = new VlmRequestService([toolProvider]);
        var toolResult = await tools.ExecuteAsync(new("llama.cpp", Model, "help"));
        Check(toolResult.Response is { Error: VlmError.None, ToolSuggestionsJson: not null } && tools.Health.ActualOutstanding == 0, "tools are inert returned data");
        Check(typeof(IVlmProvider).GetMethods().All(m => m.Name != "Resume" && m.Name != "Click"), "no execution API on provider boundary");
        Console.WriteLine("Parsing PASS: malformed/empty/truncated/oversize/usage; suggestions have no execution path");
    }

    private static async Task LifetimeAsync()
    {
        foreach (string mode in new[] { "cancel", "timeout", "close", "earlier-deadline", "utc-backward" })
        {
            var entered = Gate<VlmRequest>(); var release = Gate<VlmProviderResult>(); var clock = new ManualClock();
            int invocations = 0;
            var p = new Fake((r, _) => { if (Interlocked.Increment(ref invocations) == 1) { entered.TrySetResult(r); return release.Task; }
                return Task.FromResult(new VlmProviderResult("new request only")); });
            await using var s = new VlmRequestService([p], clock: clock);
            using var cancellation = new CancellationTokenSource();
            var origin = Source();
            Task<VlmResult> task = s.ExecuteAsync(new("fake", Model, "x",
                mode == "earlier-deadline" ? clock.GetUtcNow() + TimeSpan.FromSeconds(2) : null, Source: origin), cancellation.Token);
            var request = await End(entered.Task);
            Check(request.RequestId != Guid.Empty && request.Source == origin && request.Deadline <= clock.GetUtcNow() + TimeSpan.FromSeconds(20), "fixed request/deadline");
            VlmError expected;
            switch (mode)
            {
                case "cancel": cancellation.Cancel(); expected = VlmError.Cancelled; break;
                case "close": await s.CloseAsync(); expected = VlmError.Closed; break;
                case "earlier-deadline": clock.Advance(TimeSpan.FromSeconds(2)); expected = VlmError.DeadlineExceeded; break;
                case "utc-backward": clock.ShiftUtc(TimeSpan.FromDays(-1)); clock.Advance(TimeSpan.FromSeconds(20)); expected = VlmError.DeadlineExceeded; break;
                default: clock.Advance(TimeSpan.FromSeconds(20)); expected = VlmError.DeadlineExceeded; break;
            }
            var logical = await End(task);
            Check(logical.Response.Error == expected && s.Health.ActualOutstanding == 1, "logical return keeps actual slot " + mode);
            var nextOrigin = origin with { RunGeneration = 2, RecoveryId = Guid.NewGuid() };
            var second = await s.ExecuteAsync(new("fake", Model, "second", Source: nextOrigin));
            Check(second.Response.Error == (mode == "close" ? VlmError.Closed : VlmError.Busy) && p.Calls == 1, "no accumulation/cross-generation " + mode);
            Check(!await s.DrainAsync(TimeSpan.Zero), "noncooperative task not falsely drained");
            Check(s.GetCalls().All(x => x.Phase != VlmCallPhase.WorkCompleted), "caller return not actual completion");
            release.TrySetResult(new("late resolved", ToolSuggestionsJson: "[]"));
            Check(await s.DrainAsync(TimeSpan.FromSeconds(3)), "real completion drains");
            Check(logical.Response.Text is null && s.GetCalls().Any(x => x.Phase == VlmCallPhase.WorkCompleted && x.RequestId == logical.RequestId), "late completion recorded but not delivered");
            if (mode != "close")
            {
                var next = await s.ExecuteAsync(new("fake", Model, "new", Source: nextOrigin));
                Check(next.RequestId != logical.RequestId && next.Source == nextOrigin && next.Response.Text == "new request only",
                    "old result cannot be delivered to next recovery generation");
            }
        }
        var failGate = Gate<VlmProviderResult>(); var failEntered = Gate<bool>();
        var failed = new Fake((_, _) => { failEntered.TrySetResult(true); return failGate.Task; });
        await using var late = new VlmRequestService([failed]);
        using var cts = new CancellationTokenSource(); var pending = late.ExecuteAsync(new("fake", Model, "x"), cts.Token);
        await End(failEntered.Task); cts.Cancel(); await End(pending); failGate.SetException(new Exception("private late error"));
        Check(await late.DrainAsync(TimeSpan.FromSeconds(3)), "late exception observed/drained");
        Check(late.GetCalls().Any(x => x.Phase == VlmCallPhase.WorkCompleted && x.Error == VlmError.ProviderFailure), "late error separately visible");
        Console.WriteLine("Lifecycle PASS: raw cancellation, monotonic shared deadline, bounded close, actual work held and late result/exception isolation");
    }

    private static async Task CompletionBoundariesAsync()
    {
        // Cancel directly before provider return; publication must check the original token, not a linked callback.
        using var cts = new CancellationTokenSource();
        var clock = new ManualClock();
        var p = new Fake((_, _) => { cts.Cancel(); return Task.FromResult(new VlmProviderResult("must not publish")); });
        await using var service = new VlmRequestService([p], clock: clock);
        Check((await service.ExecuteAsync(new("fake", Model, "x"), cts.Token)).Response.Error == VlmError.Cancelled, "cancellation before delivery");
        Check(await service.DrainAsync(TimeSpan.FromSeconds(3)), "cancelled completion actual drain");

        using var raw = new CancellationTokenSource(); using var rawBlocked = new ManualResetEventSlim();
        var rawEntered = Gate<bool>(); var rawRelease = Gate<VlmProviderResult>(); var callbackEntered = Gate<bool>();
        await using var original = new VlmRequestService([new Fake((_, _) => { rawEntered.SetResult(true); return rawRelease.Task; })]);
        var rawTask = original.ExecuteAsync(new("fake", Model, "x"), raw.Token); await End(rawEntered.Task);
        using var blocker = raw.Token.Register(() => { callbackEntered.SetResult(true); rawBlocked.Wait(); });
        Task cancelling = Task.Run(raw.Cancel);
        try
        {
            await End(callbackEntered.Task); rawRelease.SetResult(new("must not publish"));
            Check((await End(rawTask)).Response.Error == VlmError.Cancelled && raw.IsCancellationRequested,
                "blocked cancellation propagation still prevents delivery");
        }
        finally { rawBlocked.Set(); await cancelling.WaitAsync(TimeSpan.FromSeconds(5)); }
        Check(await original.DrainAsync(TimeSpan.FromSeconds(3)), "blocked-cancel actual drain");

        var finalClock = new ManualClock();
        await using var elapsed = new VlmRequestService([new Fake((_, _) =>
        { finalClock.AdvanceWithoutTimers(TimeSpan.FromSeconds(21)); return Task.FromResult(new VlmProviderResult("expired")); })], clock: finalClock);
        Check((await elapsed.ExecuteAsync(new("fake", Model, "x"))).Response.Error == VlmError.DeadlineExceeded,
            "expired actual result cannot beat delayed timer callback");
        var entered = Gate<bool>(); var release = Gate<VlmProviderResult>();
        var closeP = new Fake((_, _) => { entered.TrySetResult(true); return release.Task; });
        await using var closing = new VlmRequestService([closeP]);
        var task = closing.ExecuteAsync(new("fake", Model, "x")); await End(entered.Task);
        await closing.CloseAsync(); await closing.CloseAsync(); release.SetResult(new("late"));
        Check((await End(task)).Response.Error == VlmError.Closed && await closing.DrainAsync(TimeSpan.FromSeconds(3)), "close wins against return, idempotent");
        Check((await closing.ExecuteAsync(new("unknown", "x", "x"))).Response.Error == VlmError.Closed, "closed rejects all new requests");

        var globalGate = Gate<bool>(); var globalFinish = Gate<VlmProviderResult>(); int otherCalls = 0;
        using var other = new LlamaCppRouterProvider(Options(), new Handler((_, _) => { otherCalls++; return Task.FromResult(Http()); }));
        await using var shared = new VlmRequestService([new Fake((_, _) => { globalGate.SetResult(true); return globalFinish.Task; }), other]);
        var first = shared.ExecuteAsync(new("fake", Model, "x", Source: Source())); await End(globalGate.Task);
        Check((await shared.ExecuteAsync(new("llama.cpp", Model, "x", Source: Source(2)))).Response.Error == VlmError.Busy && otherCalls == 0,
            "global admission shared across providers/instances/recovery epochs");
        globalFinish.SetResult(new("ok")); await End(first);
        Console.WriteLine("Publication PASS: original cancellation/closing wins; no stale result reuse");
    }

    private static async Task NoncooperativeCallbacksAsync()
    {
        using var unblock = new ManualResetEventSlim(); var callback = Gate<bool>(); var entered = Gate<bool>(); var finish = Gate<VlmProviderResult>();
        var p = new Fake(async (_, ct) =>
        {
            using var registration = ct.Register(() => { callback.TrySetResult(true); unblock.Wait(); });
            entered.TrySetResult(true); return await finish.Task;
        });
        await using var service = new VlmRequestService([p]);
        var task = service.ExecuteAsync(new("fake", Model, "x")); await End(entered.Task);
        try
        {
            var closed = await End(service.CloseAsync()); await End(callback.Task);
            Check(closed.Closed && closed.ActualOutstanding == 1 && (await End(task)).Response.Error == VlmError.Closed,
                "provider cancellation callback cannot block host close/logical return");
            for (int i = 0; i < 8; i++) await End(service.CloseAsync());
            Check(!await service.DrainAsync(TimeSpan.Zero), "repeated close shares actual unfinished work");
        }
        finally { unblock.Set(); finish.TrySetResult(new("late")); }
        Check(await service.DrainAsync(TimeSpan.FromSeconds(3)), "callback/actual resource drain");
        Console.WriteLine("Callbacks PASS: noncooperative cancellation cannot block close; repeated close bounded");
    }

    private static async Task DiagnosticsAsync()
    {
        var called = Gate<bool>();
        await using var service = new VlmRequestService([new Fake((_, _) => Task.FromResult(new VlmProviderResult("ok")))],
            diagnostics: new Sink(_ => { called.TrySetResult(true); throw new IOException("fake disk failed"); }));
        var r = await service.ExecuteAsync(new("fake", Model, "private prompt"));
        await End(called.Task);
        Check(r.Response.Error == VlmError.None, "diagnostic throw cannot change decision");
        for (int i = 0; i < 140; i++) await service.ExecuteAsync(new("fake", Model, "x"));
        Check(service.GetCalls().Count == 256 && service.Health.DiagnosticFailures > 0, "bounded memory and failed sink health");
        Check(!JsonSerializer.Serialize(service.GetCalls()).Contains("private prompt"), "no prompt in diagnostics");

        using var unblock = new ManualResetEventSlim(); var sinkEntered = Gate<bool>();
        await using var blocked = new VlmRequestService([new Fake((_, _) => Task.FromResult(new VlmProviderResult("ok")))],
            diagnostics: new Sink(_ => { sinkEntered.TrySetResult(true); unblock.Wait(); }));
        try
        {
            await blocked.ExecuteAsync(new("fake", Model, "x")); await End(sinkEntered.Task);
            for (int i = 0; i < 40; i++) await blocked.ExecuteAsync(new("fake", Model, "x"));
            var health = await End(blocked.CloseAsync());
            Check(health.ActualOutstanding == 0 && health.DiagnosticDrops > 0 && health.Closed, "blocked sink cannot hold input/runtime/provider or close");
        }
        finally { unblock.Set(); }
        Console.WriteLine("Diagnostics PASS: bounded records/queue, missing usage, failed or stuck sink cannot alter execution/close");
    }

    private static async Task CallbackOwnershipAsync()
    {
        using var releaseCallback = new ManualResetEventSlim();
        var entered = Gate<bool>(); var callbackEntered = Gate<bool>(); var providerEnded = Gate<bool>();
        var finish = Gate<VlmProviderResult>();
        var p = new Fake(async (requestData, ct) =>
        {
            // Deliberately keep registration alive after CompleteAsync returns.
            _ = ct.Register(() => { callbackEntered.SetResult(true); releaseCallback.Wait(); });
            entered.SetResult(true);
            var result = await finish.Task;
            providerEnded.SetResult(true); return result;
        });
        await using var service = new VlmRequestService([p]);
        using var cts = new CancellationTokenSource();
        var request = service.ExecuteAsync(new("fake", Model, "x"), cts.Token); await End(entered.Task);
        cts.Cancel(); Check((await End(request)).Response.Error == VlmError.Cancelled, "callback wait never blocks logical cancel");
        await End(callbackEntered.Task); finish.SetResult(new("late")); await End(providerEnded.Task);
        try
        {
            Check(service.Health.ActualOutstanding == 1 && !await service.DrainAsync(TimeSpan.Zero), "ended provider with live callbacks still owns capacity");
            Check((await service.ExecuteAsync(new("fake", Model, "new"))).Response.Error == VlmError.Busy,
                "no unbounded cancellation callback accumulation");
        }
        finally { releaseCallback.Set(); }
        Check(await service.DrainAsync(TimeSpan.FromSeconds(3)) && service.Health.ActualOutstanding == 0, "slot released only after callback really exits");

        var failEntered = Gate<bool>(); var failFinish = Gate<VlmProviderResult>();
        var fail = new Fake((requestData, ct) =>
        { _ = ct.Register(() => throw new IOException("callback private detail")); failEntered.SetResult(true); return failFinish.Task; });
        await using var fault = new VlmRequestService([fail]);
        var task = fault.ExecuteAsync(new("fake", Model, "x")); await End(failEntered.Task);
        await fault.CloseAsync(); await End(task); failFinish.SetResult(new("late"));
        Check(await fault.DrainAsync(TimeSpan.FromSeconds(3)) && fault.GetCalls().Any(c =>
            c.Phase == VlmCallPhase.WorkCompleted && c.Error == VlmError.ProviderFailure), "cancellation callback faults observed separately");
        Console.WriteLine("Callback ownership PASS: completed provider cannot abandon live callbacks or leak capacity/tasks");
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
    private sealed class Fake(Func<VlmRequest, CancellationToken, Task<VlmProviderResult>> run, IReadOnlyList<VlmModel>? models = null) : IVlmProvider
    {
        public string Id => "fake";
        public IReadOnlyList<VlmModel> Models { get; } = models ?? OfflineSuite.Models;
        public int Calls;
        public Task<VlmProviderResult> CompleteAsync(VlmRequest request, CancellationToken cancellationToken)
        { Interlocked.Increment(ref Calls); return run(request, cancellationToken); }
    }
    private sealed class Sink(Action<VlmCallRecord> record) : IVlmDiagnostics
    { public void Record(VlmCallRecord value) => record(value); }
}

/// <summary>Deterministic test timer, no wall-clock sleeps to establish race order.</summary>
sealed class ManualClock : TimeProvider
{
    private long _ticks = 1;
    private DateTimeOffset _utc = new(2026, 10, 28, 0, 0, 0, TimeSpan.Zero);
    private readonly List<Timer> _timers = [];
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public override DateTimeOffset GetUtcNow() => _utc;
    public void ShiftUtc(TimeSpan value) => _utc += value;
    public void Advance(TimeSpan value)
    { _ticks += value.Ticks; _utc += value; foreach (var t in _timers.ToArray()) t.Fire(_ticks); }
    public void AdvanceWithoutTimers(TimeSpan value) { _ticks += value.Ticks; _utc += value; }
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    { var t = new Timer(this, callback, state); _timers.Add(t); t.Change(dueTime, period); return t; }
    private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long _due;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        { _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock._ticks + dueTime.Ticks; return true; }
        public void Fire(long now) { if (now < _due) return; _due = long.MaxValue; callback(state); }
        public void Dispose() => _due = long.MaxValue;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
