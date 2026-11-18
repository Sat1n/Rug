using System.Net;
using System.Text;
using System.Text.Json;
using Rug.Agent;
using Rug.UI.Core.Models;

static class DiscoveryTests
{
    private const string Id = "Qwen3.8-27B-UD-Q4_K_XL";
    private const string List = """{"data":[{"id":"Qwen3.8-27B-UD-Q4_K_XL","status":{"value":"unloaded","args":["do-not-run","--ctx-size","8192","--parallel=1","--model","E:/private/a.gguf","--mmproj","E:/private/b.gguf"],"preset":"never execute this"},"meta":{"n_ctx_train":262144},"architecture":{"input_modalities":["text","image"],"output_modalities":["text"]}}]}""";
    public static async Task RunAsync()
    {
        await RuntimeConfigurationAsync();
        int checks = 0, calls = 0;
        void Check(bool value, string why) { checks++; if (!value) throw new Exception(why); }
        var limits = new VlmLimits(MaxOutputTokens: 64);
        var options = new LlamaCppRouterOptions(new("http://localhost:9090/"), [new(Id, new())], Limits: limits);
        using var router = new LlamaCppRouterProvider(options, new Handler((m, _) =>
        {
            calls++; Check(m.Method == HttpMethod.Get, "discovery read-only");
            Check(m.RequestUri!.AbsolutePath=="/v1/models" ? m.RequestUri.Query=="" : m.RequestUri.Query.Contains("autoload=false")&&m.RequestUri.Query.Contains(Uri.EscapeDataString(Id)), "fixed GET/query no reload or unknown destination");
            return Task.FromResult(Http(m.RequestUri!.AbsolutePath == "/v1/models" ? (calls>2?List.Replace("unloaded","loading"):List) :
                """{"build_info":"b11706-f74e2fa6a","default_generation_settings":{"n_ctx":8192},"total_slots":1,"model_path":"E:/private/a.gguf"}"""));
        }));
        await using var discovery = new LlamaCppModelDiscovery(router, limits);
        var found = await discovery.DiscoverAsync(); var model = found.Snapshot!.Models.Single();
        Check(found.Error == VlmError.None && found.RequestId != Guid.Empty && model.LoadState == VlmModelLoadState.Unloaded, "typed discovery");
        Check(model.InputModalities!.SequenceEqual(new[] { "text", "image" }) && model.OutputModalities!.Single() == "text", "declared modalities");
        Check(model.DeclaredContextLength == 262144 && model.ListedContextSize == 8192 && model.ListedParallelism == 1, "declared vs listed context");
        Check(model.ModelFileName == "a.gguf" && !JsonSerializer.Serialize(found).Contains("private") && !JsonSerializer.Serialize(found).Contains("never execute"), "whitelisted snapshot strips paths/args/preset");
        var replaced=LlamaCppRouterProvider.ParseDiscovery(Encoding.UTF8.GetBytes(List.Replace("E:/private/a.gguf","E:/different/a.gguf")));
        var moved=JsonSerializer.Deserialize<VlmDiscoverySnapshot>(replaced.StructuredJson!)!.Models.Single();
        Check(moved.ModelFileName==model.ModelFileName&&moved.ModelPathFingerprint!=model.ModelPathFingerprint,
            "same basename cannot hide a model path/configuration change");
        var runtime = await discovery.ReadRuntimeAsync(Id);
        Check(runtime.Info is { BuildInfo: "b11706-f74e2fa6a", RuntimeContextSize: 8192, RuntimeSlots: 1 }, "runtime separate from declared context");
        Check((await discovery.ReadRuntimeAsync("other")).Error == VlmError.UnknownModel && calls == 2, "unknown runtime model never queried");
        await using var normal = new VlmRequestService([router], limits);
        var fixture = new VlmSubmission(router.Id, Id, "neutral", Image: new([1], "image/png", 1, 1));
        Check((await normal.ExecuteAsync(fixture)).Response.Error == VlmError.CapabilityUnknown && calls == 2, "discovery never promotes ordinary registration");
        Check(router.Models.Single().Capabilities.Images == VlmCapabilityState.Unknown, "registry immutable");
        var refreshed=await discovery.DiscoverAsync();
        Check(refreshed.Snapshot!.Models.Single().LoadState==VlmModelLoadState.Loading&&model.LoadState==VlmModelLoadState.Unloaded&&
            router.Models.Single().Capabilities.Images==VlmCapabilityState.Unknown, "refresh creates new snapshot, never changes old discovery/registration");
        Check(((ICollection<VlmDiscoveredModel>)found.Snapshot.Models).IsReadOnly&&((ICollection<string>)model.InputModalities!).IsReadOnly, "discovery collection ownership immutable");
        foreach (string invalid in new[] { "{}", "[]", "{\"data\":{}}", "{\"data\":[{}]}",
            "{\"data\":[{\"id\":\"x\",\"meta\":{\"context_length\":2.5}}]}",
            "{\"data\":[{\"id\":\"x\",\"architecture\":{\"input_modalities\":\"image\"}}]}",
            "{\"data\":[{\"id\":\"x\"},{\"id\":\"x\"}]}" })
            Check(LlamaCppRouterProvider.ParseDiscovery(Encoding.UTF8.GetBytes(invalid)).Error == VlmError.InvalidResponse, "malformed metadata");
        var missing = LlamaCppRouterProvider.ParseDiscovery("""{"data":[{"id":"x"}]}"""u8.ToArray());
        var unknown = JsonSerializer.Deserialize<VlmDiscoverySnapshot>(missing.StructuredJson!)!.Models.Single();
        Check(unknown.LoadState == VlmModelLoadState.Unknown && unknown.InputModalities is null && unknown.DeclaredContextLength is null, "missing remains unknown");
        var newState = LlamaCppRouterProvider.ParseDiscovery("""{"data":[{"id":"x","status":{"value":"new-server-state"}}]}"""u8.ToArray());
        Check(JsonSerializer.Deserialize<VlmDiscoverySnapshot>(newState.StructuredJson!)!.Models.Single().ReportedState == "new-server-state", "unknown state preserved bounded");
        var failedState = LlamaCppRouterProvider.ParseDiscovery("""{"data":[{"id":"x","status":{"value":"unloaded","failed":true}}]}"""u8.ToArray());
        var failedModel=JsonSerializer.Deserialize<VlmDiscoverySnapshot>(failedState.StructuredJson!)!.Models.Single();
        Check(failedModel.LoadState==VlmModelLoadState.Failed && failedModel.ReportedState=="unloaded", "failed launch differs from ordinary unloaded");

        foreach (var (status, expected) in new[] { (302, VlmError.RedirectRejected), (401, VlmError.AuthenticationFailed),
            (429, VlmError.RateLimited), (503, VlmError.ServiceUnavailable) })
        {
            using var p = new LlamaCppRouterProvider(options, new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))));
            await using var d = new LlamaCppModelDiscovery(p, limits);
            Check((await d.DiscoverAsync()).Error == expected && await d.DrainAsync(TimeSpan.FromSeconds(2)), "typed discovery error " + status);
        }
        using (var p = new LlamaCppRouterProvider(options with { Limits = limits with { MaxResponseBytes = 32 } },
            new Handler((_, _) => Task.FromResult(Http(new string('x', 33))))))
        {
            await using var d = new LlamaCppModelDiscovery(p, limits);
            Check((await d.DiscoverAsync()).Error == VlmError.ResponseTooLarge, "discovery body bound");
        }
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualClock();
        using (var p = new LlamaCppRouterProvider(options, new Handler((_, _) => { entered.TrySetResult(); return gate.Task; })))
        {
            await using var d = new LlamaCppModelDiscovery(p, limits, clock);
            var task = d.DiscoverAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); clock.Advance(TimeSpan.FromSeconds(20));
            Check((await task.WaitAsync(TimeSpan.FromSeconds(3))).Error == VlmError.DeadlineExceeded && d.Health.ActualOutstanding == 1, "discovery timeout keeps real work");
            gate.SetResult(Http(List)); Check(await d.DrainAsync(TimeSpan.FromSeconds(3)), "late discovery drains");
        }
        foreach(bool close in new[]{false,true})
        {
            var pendingBody=new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var active=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var p=new LlamaCppRouterProvider(options,new Handler((_,_)=>{active.TrySetResult();return pendingBody.Task;}));
            await using var d=new LlamaCppModelDiscovery(p,limits);using var cancel=new CancellationTokenSource();
            var pending=d.DiscoverAsync(cancel.Token);await active.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check((await d.DiscoverAsync()).Error==VlmError.Busy,"bounded discovery no wait queue");
            if(close)await d.CloseAsync();else cancel.Cancel();
            var cancelled=await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Check(cancelled.Error==(close?VlmError.Closed:VlmError.Cancelled)&&cancelled.Snapshot is null&&d.Health.ActualOutstanding==1,"discovery logical cancel/close separated from actual HTTP");
            pendingBody.SetResult(Http(List));Check(await d.DrainAsync(TimeSpan.FromSeconds(3)),"late cancelled discovery not published, transport safe to dispose");
        }

        int probeCalls = 0;
        var permit = new VlmProbePermit(fixture, limits);
        using var probe = new LlamaCppRouterProvider(options, new Handler((m, _) =>
        {
            probeCalls++; return Task.FromResult(Http("""{"choices":[{"message":{"content":"test observation"},"finish_reason":"stop"}]}"""));
        }), permit);
        await using var probeService = new VlmRequestService([probe], limits);
        Check((await probeService.ExecuteAsync(fixture)).Response.Error == VlmError.CapabilityUnknown && probeCalls == 0, "ordinary call cannot use probe provider as bypass");
        var probed = await probeService.ExecuteProbeAsync(fixture, permit);
        Check(probed.Response.Error == VlmError.None && probed.Response.FinishReason == "stop" && probeCalls == 1, "explicit bounded probe, no fake Verified descriptor");
        Check((await probeService.ExecuteProbeAsync(fixture, permit)).Response.Error == VlmError.InvalidRequest && probeCalls == 1, "single-use probe permit");
        Check(probe.Models.Single().Capabilities.Images == VlmCapabilityState.Unknown, "probe success alone does not promote descriptor");
        var otherPermit = new VlmProbePermit(fixture, limits);
        Check((await probeService.ExecuteProbeAsync(fixture with { Text = "different" }, otherPermit)).Response.Error == VlmError.InvalidRequest, "probe exact-fixture identity");
        Check(await probeService.DrainAsync(TimeSpan.FromSeconds(2)) && discovery.Health.ActualOutstanding == 0, "metadata/probe resources drained");
        foreach (var (body, valid, content) in new[]
        {
            ("{\"answer\":42,\"unit\":\"count\"}",true,true),
            ("{\"answer\":\"42\",\"unit\":\"count\"}",true,false),
            ("{\"answer\":41,\"unit\":\"count\"}",true,false),
            ("{\"answer\":42.5,\"unit\":\"count\"}",true,false),
            ("{\"color\":\"red\",\"shape\":\"circle\"}",true,false),
            ("[]",false,false),("{",false,false)
        })
            Check(Rug.Agent.Validation.FixtureJudge.JsonObject(body)==(valid,content), "JSON object validity is separate from semantic correctness");
        Check(Rug.Agent.Validation.FixtureJudge.JsonObject("{\"color\":\"blue\",\"shape\":\"square\"}","blue","square")== (true,true), "image+JSON semantic checker");
        Console.WriteLine($"PASS 4A-02 offline discovery/probe: {checks} assertions; ordinary gates/lifecycle unchanged");
    }

    private static async Task RuntimeConfigurationAsync()
    {
        const string props = """
            {"build_info":"build-test","default_generation_settings":{"n_ctx":8192},"total_slots":1,
             "model_path":"E:/private/a.gguf","modalities":{"vision":true}}
            """;
        string runtimeBody = props;
        string listedBody = List.Replace("\"--ctx-size\"", "\"--image-max-tokens=512\",\"--ctx-size\"");
        using var router = new LlamaCppRouterProvider(new(new("http://localhost:9090/"), [new(Id, new())]),
            new Handler((message, _) => Task.FromResult(Http(message.RequestUri!.AbsolutePath == "/props" ? runtimeBody : listedBody))));
        await using var discovery = new LlamaCppModelDiscovery(router);
        var baseline = await discovery.ReadRuntimeAsync(Id);
        var selected = (await discovery.DiscoverAsync()).Snapshot!.Models.Single();
        async Task CheckSample(bool expected, string scenario)
        {
            var sample = await discovery.ReadRuntimeAsync(Id);
            var listing = await discovery.DiscoverAsync();
            if (LiveValidation.MatchesRouterConfiguration(baseline, selected, sample, listing) != expected)
                throw new Exception("Unexpected runtime configuration verdict: " + scenario);
        }

        var second = await discovery.ReadRuntimeAsync(Id);
        if (baseline.Info?.VisualProcessing is null || second.Info?.VisualProcessing is null ||
            ReferenceEquals(baseline.Info.VisualProcessing, second.Info.VisualProcessing))
            throw new Exception("Expected separately parsed runtime facts.");
        await CheckSample(true, "identical response, independently parsed");
        listedBody = listedBody.Replace("unloaded", "loaded");
        await CheckSample(true, "load state is not configuration");
        foreach (var (before, after) in new[]
        {
            ("build-test", "build-other"), ("8192", "4096"), ("\"total_slots\":1", "\"total_slots\":2"),
            ("E:/private/a.gguf", "E:/different/a.gguf"), ("a.gguf", "b.gguf"), ("\"vision\":true", "\"vision\":false")
        })
        {
            runtimeBody = props.Replace(before, after);
            await CheckSample(false, before);
        }
        runtimeBody = props;
        string originalListing = listedBody;
        foreach (var (before, after) in new[]
        {
            ("image-max-tokens=512", "image-max-tokens=1024"), ("E:/private/b.gguf", "E:/different/b.gguf"),
            ("8192", "4096"), ("--parallel=1", "--parallel=2"), (Id, "other-model")
        })
        {
            listedBody = originalListing.Replace(before, after);
            await CheckSample(false, before);
        }
        Console.WriteLine("Runtime configuration PASS: repeated parsing, stable load transition and changed identity/visual settings (Fake HTTP)");
    }
    private static HttpResponseMessage Http(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage m, CancellationToken ct) => send(m, ct); }
}
