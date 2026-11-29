using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rug.Agent;
using Rug.UI.Core.Models;
using Rug.Agent.Validation;

if (args.Contains("--show-image-policy")) return ImagePolicyCli.Run(args);
return await LiveValidation.RunAsync(args);

internal static class LiveValidation
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private const string ImagePrompt = "Identify the prominent nonwhite shape. Reply with exactly two lowercase English words: its color then its shape. No explanation.";
    private const string JsonPrompt = "Return a JSON object with exactly keys answer (integer result of 17 + 25) and unit (string count). No other text.";
    private const string CombinedPrompt = "Describe the prominent nonwhite shape. Return a JSON object with exactly lowercase English string keys color and shape. No other text.";
    internal sealed record FileIdentity(string Name, long Length, DateTime LastWriteUtc, string Sha256First1MiB);
    private sealed class Case
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required string Prompt { get; init; }
        public string? SampleId { get; init; }
        public string? SampleSha256 { get; init; }
        public int TimeoutSeconds { get; init; }
        public int MaxTokens { get; init; }
        public Guid? RequestId { get; set; }
        public VlmError? Error { get; set; }
        public string? ActualModel { get; set; }
        public string? FinishReason { get; set; }
        public VlmUsage? Usage { get; set; }
        public string? FinalText { get; set; }
        public bool? JsonValid { get; set; }
        public bool? ContentCorrect { get; set; }
        public bool Passed { get; set; }
        public string Verdict { get; set; } = "NOT RUN";
        public DateTimeOffset? StartedUtc { get; set; }
        public double? CallerMs { get; set; }
        public double? ActualWorkMs { get; set; }
        public bool? PendingImmediatelyBeforeCancel { get; set; }
        public bool? HttpTaskCancelled { get; set; }
        public bool Drained { get; set; }
        public bool TransportDisposed { get; set; }
    }
    // Exceptional noncooperation: keep bounded owners alive, stop the matrix and report failure.
    private static readonly List<object> Undrained = [];
    internal static async Task<int> RunAsync(string[] args)
    {
        if (!args.Contains("--live"))
        { Console.WriteLine("Opt-in required: --live --base-uri http://127.0.0.1:9090/ --model Qwen3.8-27B-UD-Q4_K_XL --output-root artifacts/4a02 --warmup-seconds 120 [--timeout-seconds 20 --max-tokens 128 --thinking off]"); return args.Contains("--help") ? 0 : 2; }
        var values = new Dictionary<string,string>(StringComparer.Ordinal);
        for (int i=0;i<args.Length;i++)
        {
            if(args[i]=="--live") continue;
            if(i+1>=args.Length || !values.TryAdd(args[i],args[++i])) { Console.Error.WriteLine("Invalid CLI arguments."); return 2; }
        }
        string[] allowed = ["--base-uri","--model","--output-root","--warmup-seconds","--timeout-seconds","--max-tokens","--thinking","--environment-evidence","--model-file","--projector-file"];
        if(values.Keys.Except(allowed).Any() || !values.ContainsKey("--base-uri") || !values.ContainsKey("--model") || !values.ContainsKey("--output-root")) return 2;
        int Number(string key,int fallback,int max) => !values.TryGetValue(key,out var s) ? fallback : int.TryParse(s,out int n) && n>0 && n<=max ? n : throw new ArgumentException("Invalid bounded number.");
        string root = "";
        List<Case> cases = [];
        LlamaCppRouterProvider? metadataTransport=null;
        LlamaCppModelDiscovery? discovery=null;
        try
        {
            int seconds=Number("--timeout-seconds",20,20),warmSeconds=Number("--warmup-seconds",20,120),tokens=Number("--max-tokens",128,256);
            bool? thinking=values.GetValueOrDefault("--thinking","off") switch {"off"=>false,"on"=>true,"default"=>null,_=>throw new ArgumentException("Invalid thinking setting.")};
            string model=values["--model"]; var origin=new Uri(values["--base-uri"]);
            string modelFile=values.GetValueOrDefault("--model-file",@"E:\LLM\GGUF\Qwen3.8-27B-UD-Q4_K_XL\Qwen3.8-27B-UD-Q4_K_XL.gguf");
            string projectorFile=values.GetValueOrDefault("--projector-file",@"E:\LLM\GGUF\Qwen3.8-27B-UD-Q4_K_XL\mmproj-BF16.gguf");
            root=Path.Combine(Path.GetFullPath(values["--output-root"]),"router-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            var limits=new VlmLimits(MaxOutputTokens:tokens,RequestTimeout:TimeSpan.FromSeconds(seconds));
            var options=new LlamaCppRouterOptions(origin,[new(model,new())],Temperature:0,Limits:limits,EnableThinking:thinking);
            var fixtures=new[]{Fixtures.Create(0,root),Fixtures.Create(1,root)};
            Case Add(string id,string kind,string prompt,Fixture? image=null,int? timeout=null)
            { var c=new Case{Id=id,Kind=kind,Prompt=prompt,SampleId=image?.Id,SampleSha256=image?.Sha256,TimeoutSeconds=timeout??seconds,MaxTokens=tokens}; cases.Add(c);return c; }
            var warm=Add("W00","explicit-warmup","Reply with exactly READY.",timeout:warmSeconds);
            var text=Add("F01","formal-text","Return only the decimal result of 17 + 25.");
            var imageProbes=fixtures.Select((f,i)=>Add("P0"+(i+2),"probe-image",ImagePrompt,f)).ToArray();
            var jsonProbe=Add("P04","probe-json",JsonPrompt);
            var formalImages=fixtures.Select((f,i)=>Add("F0"+(i+5),"formal-image",ImagePrompt,f)).ToArray();
            var formalJson=Add("F07","formal-json",JsonPrompt);
            var combined=Add("F08","formal-image-json",CombinedPrompt,fixtures[1]);
            var cancel=Add("C09","real-http-cancel","List all integers from 1 through 1000, separated by commas. No explanation.");
            var next=Add("F10","formal-after-cancel","Return only the decimal result of 11 + 13.");
            object? environment=null;
            if(values.TryGetValue("--environment-evidence",out string? env))
            { if(new FileInfo(env).Length>65536) throw new ArgumentException("Environment evidence too large."); environment=JsonDocument.Parse(await File.ReadAllBytesAsync(env)).RootElement.Clone(); }
            var identities=new[]{Identify(modelFile),Identify(projectorFile)};
            var plan=new {schemaVersion=1,matrixRevision=3,configuration=AppContext.BaseDirectory.Contains("Release")?"Release":"Debug",baseUri=origin,model,
                seconds,warmSeconds,tokens,thinking,defaultsUnchanged=true,noAutomaticRetries=true,
                fixtures=fixtures.Select(f=>new{f.Id,f.Seed,f.Width,f.Height,f.Sha256,expected=new{f.Color,f.Shape},generator="RGBA8 PNG; seed1729+index; colored disk/square on white; Fixtures.cs"}),
                identities,environment,cases};
            await Save(root,"plan.json",plan); // Persist fixed matrix BEFORE discovery/inference.
            VlmDiscoveryResult? before=null,after=null; VlmRuntimeResult? runtime=null,afterRuntime=null;
            VlmRuntimeResult? runtimeBeforeFormal=null; VlmDiscoveryResult? discoveryBeforeFormal=null;
            DateTimeOffset? imagesProbedUtc=null,jsonProbedUtc=null;
            bool gatePassed=false,imagesVerified=false,jsonVerified=false,configStable=false;
            string? configFingerprint=null;
            async Task Report(string status)
            {
                foreach(var item in cases) await Save(root,item.Id+".json",item);
                await Save(root,"report.json",new{schemaVersion=1,status,plan.configuration,baseUri=origin,model,
                formalTimeoutSeconds=seconds,warmupTimeoutSeconds=warmSeconds,maxOutputTokens=tokens,thinking,
                environment,identities,before,after,runtime,runtimeBeforeFormal,discoveryBeforeFormal,afterRuntime,configFingerprint,configStable,gatePassed,
                evidence=new{Images=new{State=imagesVerified?"Verified":"NOT VERIFIED",Probes=imageProbes.Select(c=>c.RequestId),Samples=fixtures.Select(f=>f.Sha256),AtUtc=imagesProbedUtc},
                    StructuredOutput=new{State=jsonVerified?"Verified":"NOT VERIFIED",Probe=jsonProbe.RequestId,AtUtc=jsonProbedUtc},
                    Tools="Unknown / NOT RUN",scope="this run/configuration only; no persistent cache"},cases,
                localUndrainedOwners=Undrained.Count,remoteGpuStopped="UNKNOWN - local HTTP cancellation is not remote GPU acknowledgement"});
            }
            metadataTransport=new LlamaCppRouterProvider(options);
            discovery=new LlamaCppModelDiscovery(metadataTransport,limits);
            before=await discovery.DiscoverAsync(); await Report("discovered");
            var selected=before.Snapshot?.Models.SingleOrDefault(m=>m.Id==model);
            if(before.Error!=VlmError.None || selected is null) {await Report("BLOCKED: discovery/model missing");return 1;}
            using(var ordinary=new LlamaCppRouterProvider(options))
            {
                await using var service=new VlmRequestService([ordinary],limits);
                var img=await service.ExecuteAsync(new(ordinary.Id,model,ImagePrompt,Image:fixtures[0].Image));
                var obj=await service.ExecuteAsync(new(ordinary.Id,model,JsonPrompt,Format:VlmOutputFormat.JsonObject));
                gatePassed=img.Response.Error==VlmError.CapabilityUnknown&&obj.Response.Error==VlmError.CapabilityUnknown&&service.GetCalls().All(c=>c.Phase!=VlmCallPhase.WorkCompleted);
            }
            await RunCase(warm,options with{Limits=limits with{RequestTimeout=TimeSpan.FromSeconds(warmSeconds)}},null,false,false,root);
            warm.ContentCorrect=warm.FinalText?.Trim().TrimEnd('.')=="READY"; Decide(warm,model,warm.ContentCorrect==true);
            await Report("warmup completed");
            if(!warm.Passed){await Report("BLOCKED: first loading/warmup request failed; no implicit retry");return 1;}
            runtime=await discovery.ReadRuntimeAsync(model);
            if(runtime.Error!=VlmError.None || string.IsNullOrWhiteSpace(runtime.Info?.BuildInfo) ||
                runtime.Info.RuntimeContextSize!=selected.ListedContextSize || runtime.Info.RuntimeSlots!=selected.ListedParallelism ||
                selected.ListedContextSize!=8192 || selected.ListedParallelism!=1 ||
                selected.ModelFileName!=identities[0].Name || selected.ProjectorFileName!=identities[1].Name ||
                runtime.Info.ModelFileName!=identities[0].Name ||
                selected.ModelPathFingerprint!=LlamaCppRouterProvider.PathFingerprint(modelFile) ||
                selected.ProjectorPathFingerprint!=LlamaCppRouterProvider.PathFingerprint(projectorFile) ||
                runtime.Info.ModelPathFingerprint!=selected.ModelPathFingerprint)
            { await Report("BLOCKED: service build/runtime/model identifiers not confirmed for fixed environment");return 1; }
            configFingerprint=Hash(JsonSerializer.Serialize(new{origin,model,thinking,tokens,seconds,environment,identities,runtime.Info,
                selected.ListedContextSize,selected.ListedParallelism,selected.ModelFileName,selected.ProjectorFileName,
                selected.ModelPathFingerprint,selected.ProjectorPathFingerprint,selected.VisualProcessing}));
            bool ConfigurationMatches(VlmRuntimeResult sampledRuntime, VlmDiscoveryResult sampledDiscovery) =>
                MatchesRouterConfiguration(runtime, selected, sampledRuntime, sampledDiscovery) &&
                identities.SequenceEqual(new[]{Identify(modelFile),Identify(projectorFile)});
            await RunCase(text,options,null,false,false,root);text.ContentCorrect=text.FinalText?.Trim()=="42";Decide(text,model,text.ContentCorrect==true);
            for(int i=0;i<2;i++)
            { await RunCase(imageProbes[i],options,fixtures[i],true,false,root);imageProbes[i].ContentCorrect=ImageCorrect(imageProbes[i].FinalText,fixtures[i]);Decide(imageProbes[i],model,imageProbes[i].ContentCorrect==true);await Report("image probe completed"); }
            imagesVerified=imageProbes.All(c=>c.Passed)&&imageProbes[0].FinalText!=imageProbes[1].FinalText;
            if(imagesVerified)imagesProbedUtc=DateTimeOffset.UtcNow;
            await RunCase(jsonProbe,options,null,true,true,root);CheckJson(jsonProbe,null);Decide(jsonProbe,model,jsonProbe.JsonValid==true&&jsonProbe.ContentCorrect==true);jsonVerified=jsonProbe.Passed;
            if(jsonVerified)jsonProbedUtc=DateTimeOffset.UtcNow;
            runtimeBeforeFormal=await discovery.ReadRuntimeAsync(model);discoveryBeforeFormal=await discovery.DiscoverAsync();
            if(!ConfigurationMatches(runtimeBeforeFormal,discoveryBeforeFormal))
            {imagesVerified=false;jsonVerified=false;await Report("BLOCKED: configuration changed before formal capability registration");return 1;}
            var capabilities=new VlmCapabilities(imagesVerified?VlmCapabilityState.Verified:VlmCapabilityState.Unknown,
                jsonVerified?VlmCapabilityState.Verified:VlmCapabilityState.Unknown,VlmCapabilityState.Unknown);
            var formal=options with{Models=[new(model,capabilities)]};
            for(int i=0;i<2&&imagesVerified;i++)
            {await RunCase(formalImages[i],formal,fixtures[i],false,false,root);formalImages[i].ContentCorrect=ImageCorrect(formalImages[i].FinalText,fixtures[i]);Decide(formalImages[i],model,formalImages[i].ContentCorrect==true);await Report("formal image completed");}
            if(jsonVerified){await RunCase(formalJson,formal,null,false,true,root);CheckJson(formalJson,null);Decide(formalJson,model,formalJson.JsonValid==true&&formalJson.ContentCorrect==true);}
            if(imagesVerified&&jsonVerified){await RunCase(combined,formal,fixtures[1],false,true,root);CheckJson(combined,fixtures[1]);Decide(combined,model,combined.JsonValid==true&&combined.ContentCorrect==true);}
            await RunCase(cancel,formal,null,false,false,root,cancelHttp:true);
            cancel.Passed=cancel.Error==VlmError.Cancelled&&cancel.PendingImmediatelyBeforeCancel==true&&cancel.HttpTaskCancelled==true&&cancel.Drained;
            cancel.Verdict=cancel.Passed?"real local HTTP cancelled while pending; actual local work drained":"NOT COVERED or failed; no retry";
            await RunCase(next,formal,null,false,false,root);next.ContentCorrect=next.FinalText?.Trim()=="24";
            Decide(next,model,next.ContentCorrect==true&&next.RequestId!=cancel.RequestId);
            afterRuntime=await discovery.ReadRuntimeAsync(model);after=await discovery.DiscoverAsync();
            configStable=ConfigurationMatches(afterRuntime,after);
            await discovery.CloseAsync(); bool discoveryDrained=await discovery.DrainAsync(TimeSpan.FromSeconds(5));
            bool passed=gatePassed&&configStable&&discoveryDrained&&cases.All(c=>c.Passed)&&Undrained.Count==0;
            await Report(passed?"PASS":"FAIL / NOT RUN items retained");
            Console.WriteLine($"LIVE {(passed?"PASS":"FAIL")}: report={Path.Combine(root,"report.json")}; images={imagesVerified}; json={jsonVerified}; tools=Unknown");
            return passed?0:1;
        }
        catch(Exception error)
        { Console.Error.WriteLine("Validation failed: "+error.GetType().Name);if(root.Length>0)await Save(root,"failure.json",new{error=error.GetType().Name,cases,undrained=Undrained.Count});return 1; }
        finally
        {
            if(discovery is not null)
            {
                await discovery.CloseAsync(); bool drained=await discovery.DrainAsync(TimeSpan.FromSeconds(5));
                if(drained){metadataTransport?.Dispose();await discovery.DisposeAsync();}
                else{Undrained.Add(discovery);if(metadataTransport is not null)Undrained.Add(metadataTransport);}
                if(root.Length>0)await Save(root,"cleanup.json",new{metadataDrained=drained,metadataTransportDisposed=drained,
                    retainedOwners=Undrained.Count,allStartedCaseTransportsDisposed=cases.Where(c=>c.StartedUtc is not null).All(c=>c.Drained&&c.TransportDisposed)});
            }
            else metadataTransport?.Dispose();
        }
    }
    private static async Task RunCase(Case c,LlamaCppRouterOptions options,Fixture? image,bool probe,bool json,string root,bool cancelHttp=false)
    {
        if(Undrained.Count!=0){c.Verdict="NOT RUN: prior actual work undrained";return;}
        var limits=options.Limits!;var submission=new VlmSubmission(options.ProviderId,options.Models.Single().Id,c.Prompt,
            Image:image?.Image,Format:json?VlmOutputFormat.JsonObject:VlmOutputFormat.Text);
        var permit=probe?new VlmProbePermit(submission,limits):null;
        var provider=permit is null?new LlamaCppRouterProvider(options):new LlamaCppRouterProvider(options,permit);
        var service=new VlmRequestService([provider],limits);
        var sent=new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.HttpStarted=(_,task)=>sent.TrySetResult(task);
        using var cancel=new CancellationTokenSource();
        c.StartedUtc=DateTimeOffset.UtcNow;var watch=Stopwatch.StartNew();Task? http=null;
        try
        {
            var pending=permit is null?service.ExecuteAsync(submission,cancel.Token):service.ExecuteProbeAsync(submission,permit,cancel.Token);
            if(cancelHttp)
            {
                await Task.WhenAny(sent.Task,pending);
                if(sent.Task.IsCompletedSuccessfully)
                {http=await sent.Task;c.PendingImmediatelyBeforeCancel=!http.IsCompleted&&!pending.IsCompleted;if(c.PendingImmediatelyBeforeCancel==true)cancel.Cancel();}
            }
            var r=await pending;c.CallerMs=watch.Elapsed.TotalMilliseconds;c.RequestId=r.RequestId;c.Error=r.Response.Error;
            c.ActualModel=r.Response.ActualModel;c.Usage=r.Response.Usage;c.FinishReason=r.Response.FinishReason;
            c.FinalText=r.Response.Text is { } text?text[..Math.Min(text.Length,8192)]:null;
        }
        finally
        {
            await service.CloseAsync();c.Drained=await service.DrainAsync(TimeSpan.FromSeconds(5));
            c.ActualWorkMs=service.GetCalls().SingleOrDefault(x=>x.RequestId==c.RequestId&&x.Phase==VlmCallPhase.WorkCompleted)?.Elapsed.TotalMilliseconds;
            c.HttpTaskCancelled=http?.IsCanceled;
            if(c.Drained){provider.Dispose();c.TransportDisposed=true;await service.DisposeAsync();}
            else {Undrained.Add(service);Undrained.Add(provider);}
            await Save(root,c.Id+".json",c);
        }
        Console.WriteLine($"{c.Id} {c.Kind}: error={c.Error}; callerMs={c.CallerMs:F1}; drained={c.Drained}");
    }
    private static void Decide(Case c,string model,bool semantics)
    {c.Passed=c.Error==VlmError.None&&c.ActualModel==model&&semantics&&c.Drained&&c.TransportDisposed;c.Verdict=c.Passed?"PASS: transport, identity and independent semantic check":"FAIL (or NOT RUN); no retry";}
    private static bool ImageCorrect(string? answer,Fixture f)=>answer?.Trim().TrimEnd('.').ToLowerInvariant()==f.Color+" "+f.Shape;
    private static void CheckJson(Case c,Fixture? image)
    {
        (bool valid,bool content)=FixtureJudge.JsonObject(c.FinalText,image?.Color,image?.Shape);
        c.JsonValid=valid;c.ContentCorrect=content;
    }
    internal static bool MatchesRouterConfiguration(VlmRuntimeResult baseline, VlmDiscoveredModel selected,
        VlmRuntimeResult sample, VlmDiscoveryResult discovery)
    {
        if (baseline.Error != VlmError.None || sample.Error != VlmError.None || discovery.Error != VlmError.None ||
            baseline.Info is not { } expected || string.IsNullOrWhiteSpace(expected.BuildInfo) ||
            expected.ModelId != selected.Id || !expected.HasSameConfiguration(sample.Info))
            return false;

        var current = discovery.Snapshot?.Models.SingleOrDefault(m => m.Id == selected.Id);
        return current is not null &&
            selected.ListedContextSize == current.ListedContextSize &&
            selected.ListedParallelism == current.ListedParallelism &&
            selected.ModelFileName == current.ModelFileName &&
            selected.ProjectorFileName == current.ProjectorFileName &&
            selected.ModelPathFingerprint == current.ModelPathFingerprint &&
            selected.ProjectorPathFingerprint == current.ProjectorPathFingerprint &&
            VlmRuntimeInfo.SameVisualFacts(selected.VisualProcessing, current.VisualProcessing);
    }
    internal static FileIdentity Identify(string path)
    {
        var info=new FileInfo(path); using var stream=File.OpenRead(path);byte[] prefix=new byte[Math.Min(info.Length,1024*1024)];stream.ReadExactly(prefix);
        return new(info.Name,info.Length,info.LastWriteTimeUtc,Convert.ToHexString(SHA256.HashData(prefix)));
    }
    private static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static Task Save(string root,string name,object data)=>File.WriteAllTextAsync(Path.Combine(root,name),JsonSerializer.Serialize(data,Json));
}
