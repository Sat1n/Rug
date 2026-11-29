using System.Net;
using System.Text;
using System.Text.Json;
using Rug.Agent;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;

internal static class OriginalImageTests
{
    private static int _checks;
    private const string Model = "image-model";
    private static readonly VlmModel[] Verified = [new(Model, new(VlmCapabilityState.Verified, VlmCapabilityState.Verified))];
    private static void Check(bool ok, string message) { _checks++; if (!ok) throw new Exception(message); }
    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> run) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken c) => run(r,c); }
    private static HttpResponseMessage Good() => new(HttpStatusCode.OK) { Content = new StringContent("""{"model":"image-model","choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}""") };
    private static VlmImagePolicyDefinition Definition(VlmHostImageBudget? host = null, IReadOnlyList<VlmImageFact>? hard = null, long revision = 1) =>
        new("llama.cpp", Model, "original-fixtures", revision, host ?? new(), hard);
    private static VlmImageFact Hard(string name, long value, string unit = "bytes") => new(name, ImageFactState.Known, value, null, unit,
        ImageFactSource.OfficialManual, "fixture-provider-version1", "offline explicit hard limit fixture");
    public static async Task RunAsync()
    {
        Configurations(); Discovery();
        foreach (var (w,h,noise) in new[] { (1920,1080,false), (2560,1440,false), (1920,1080,true) }) await WireAsync(w,h,noise);
        await LimitsAsync(); await SnapshotAsync(); await OwnershipAsync();
        Console.WriteLine($"PASS 4A-04 original image policy: {_checks} assertions; synthetic PNG/Fake HTTP, no network/model/desktop");
    }
    private static void Configurations()
    {
        string json = JsonSerializer.Serialize(new { schemaVersion = 1, entries = new[] { Definition() } }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // Enum fields omitted from this minimal fixture; their array is empty.
        var entries = VlmImageConfiguration.Parse(Encoding.UTF8.GetBytes(json));
        var catalog = new VlmImagePolicyCatalog(entries); var p = catalog.Select("llama.cpp",Model);
        Check(p.Host.MaxWidth is null && p.Host.MaxHeight is null && p.Host.MaxEncodedBytes == 16*1024*1024, "default original budget has arbitrary dimensions");
        foreach (string bad in new[] { json.Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1"),
            json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2147483648"),
            json.Replace("\"revision\":1", "\"revision\":0"), json.Replace("\"mode\":\"original\"", "\"mode\":\"resize\""),
            json.Replace("\"maxEncodedBytes\":16777216", "\"maxEncodedBytes\":16777217"), json.Replace("\"maxWidth\":null", "\"maxWidth\":0"),
            json.Replace("\"maxPixels\":null", "\"maxPixels\":1.5"), json.Replace("\"schemaVersion\":1", "\"apiKey\":\"never-accepted\",\"schemaVersion\":1"),
            "{\"schemaVersion\":1,\"entries\":[null]}" })
        {
            bool rejected = false;
            try { catalog.Replace(VlmImageConfiguration.Parse(Encoding.UTF8.GetBytes(bad))); }
            catch (Exception e) when (e is ArgumentException or JsonException or InvalidDataException or NotSupportedException) { rejected = true; }
            Check(rejected && ReferenceEquals(catalog.Select("llama.cpp", Model), p), "invalid config partially replaced snapshot");
        }
        bool large=false; try { VlmImageConfiguration.Parse(new byte[65537]); } catch(InvalidDataException){large=true;} Check(large,"file byte cap");
        bool many=false;try{new VlmImagePolicyCatalog(Enumerable.Range(0,65).Select(i=>Definition() with{ModelId="m"+i}));}catch(ArgumentException){many=true;}Check(many,"entry cap");
        var unknown = new VlmImageFact("encodedBytes", ImageFactState.Unknown, null, null, "bytes", ImageFactSource.HostConfiguration, "scope", "not known");
        p = new VlmImagePolicyCatalog([Definition(hard:[unknown])]).Select("llama.cpp",Model);
        Check(p.ProviderLimits.Single(f=>f.Name=="encodedBytes").Number is null && p.EffectiveLimits.Single(l=>l.Name=="encodedBytes").Value==VlmImage.AbsoluteMaxBytes,"unknown limit became zero/infinite");
        bool credentials=false;try{VlmImageConfiguration.Parse(Encoding.UTF8.GetBytes(json.Replace("\"host\":{","\"host\":{\"apiKey\":\"no\",")));}catch(JsonException){credentials=true;}Check(credentials,"nested credential field accepted");
    }
    private static void Discovery()
    {
        const string list="""{"data":[{"id":"image-model","status":{"value":"loaded","args":["--image-max-tokens","8192","--mtmd-batch-max-tokens=1024"]},"architecture":{"input_modalities":["text","image"]}}]}""";
        var parsed=LlamaCppRouterProvider.ParseDiscovery(Encoding.UTF8.GetBytes(list));
        var model=JsonSerializer.Deserialize<VlmDiscoverySnapshot>(parsed.StructuredJson!)!.Models.Single();
        Check(model.VisualProcessing!.Single(f=>f.Name=="imageMaxTokens").Number==8192 && model.VisualProcessing!.Single(f=>f.Name=="mtmdBatchMaxTokens").Number==1024,"token meanings mixed");
        var d=VlmImageConfiguration.AssociateLlamaDiscovery(Definition(),"llama.cpp",model);
        var policy=new VlmImagePolicyCatalog([d]).Select("llama.cpp",Model);
        Check(policy.Host.MaxWidth is null && policy.ProviderLimits.All(f=>f.State==ImageFactState.Unknown) && policy.VisualProcessing.Single(f=>f.Name=="encoderWidth").State==ImageFactState.Unknown,"processing info became upload limit");
        policy.RequireDimensions(2560,1440);
        parsed=LlamaCppRouterProvider.ParseDiscovery(Encoding.UTF8.GetBytes(list.Replace("\"--image-max-tokens\",\"8192\",\"--mtmd-batch-max-tokens=1024\"","")));
        model=JsonSerializer.Deserialize<VlmDiscoverySnapshot>(parsed.StructuredJson!)!.Models.Single();
        Check(model.VisualProcessing!.Single(f=>f.Name=="imageMaxTokens").State==ImageFactState.Unknown,"missing token guessed");
        var recommendation=new VlmImageFact("recommendedWidth",ImageFactState.Known,512,null,"pixels",ImageFactSource.OfficialManual,"fixture-model","recommendation only");
        policy=new VlmImagePolicyCatalog([Definition() with{VisualProcessing=[recommendation]}]).Select("llama.cpp",Model);policy.RequireDimensions(2560,1440);
        Check(policy.Check("width",2560) is null,"recommendation used as hard maximum");
    }
    private static async Task WireAsync(int w,int h,bool noise)
    {
        var frame=OriginalImageFixtures.Frame(w,h,noise,padding:16); byte[] png=OriginalImageFixtures.Png(frame);
        if(noise)Check(png.Length>4*1024*1024,"fixture did not exceed old4MiB gate");
        int sends=0;var catalog=new VlmImagePolicyCatalog([Definition()]);
        using var provider=new LlamaCppRouterProvider(new(new("http://localhost:9090/"),Verified,ImagePolicies:catalog),new Handler(async(r,ct)=>
        {
            sends++; byte[] body=await r.Content!.ReadAsByteArrayAsync(ct);using var doc=JsonDocument.Parse(body);
            string data=doc.RootElement.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString()!;
            byte[] sent=Convert.FromBase64String(data[(data.IndexOf(',')+1)..]);
            Check(sent.AsSpan().SequenceEqual(png)&&OriginalImageFixtures.SamePixels(sent,frame),"original bytes/pixels changed or dimensions falsified");return Good();
        }));
        await using var service=new VlmRequestService([provider],imagePolicies:catalog);
        var result=await service.ExecuteAsync(new("llama.cpp",Model,"neutral",Image:new(png,"image/png",w,h)));
        Check(result.Response.Error==VlmError.None && sends==1 && result.ImageTransfer is {Mode:"original",ServerTransform:"unknown"} t &&
            t.OriginalWidth==w&&t.SentWidth==w&&t.OriginalHeight==h&&t.SentHeight==h&&t.PolicyFingerprint==catalog.Select("llama.cpp",Model).Fingerprint,"original request failed/provenance lost");
        Check(service.GetCalls().All(c=>c.ImageTransfer?.EncodedBytes==png.Length),"diagnostics lost image budget facts");
    }
    private static async Task LimitsAsync()
    {
        var frame=OriginalImageFixtures.Frame(32,24);var png=OriginalImageFixtures.Png(frame);var image=new VlmImage(png,"image/png",32,24);
        foreach(var (host,hard,rule,origin) in new (VlmHostImageBudget,VlmImageFact[]?,string,ImageBudgetOrigin)[] {
            (new(MaxEncodedBytes:png.Length-1),null,"encodedBytes",ImageBudgetOrigin.Host),
            (new(),[Hard("encodedBytes",png.Length-1)],"encodedBytes",ImageBudgetOrigin.Provider),
            (new(MaxWidth:31),null,"width",ImageBudgetOrigin.Host),
            (new(MaxPixels:767),null,"pixels",ImageBudgetOrigin.Host),
            (new(),[Hard("height",23,"pixels")],"height",ImageBudgetOrigin.Provider),
            (new(MaxRequestBodyBytes:4),null,"requestBodyBytes",ImageBudgetOrigin.Host),
            (new(),[Hard("requestBodyBytes",4)],"requestBodyBytes",ImageBudgetOrigin.Provider),
            (new(),[new("formats",ImageFactState.Known,null,"image/jpeg","media-types",ImageFactSource.OfficialManual,"v1","fixture")],"formats",ImageBudgetOrigin.Provider)
        })
        {
            int sends=0;var catalog=new VlmImagePolicyCatalog([Definition(host,hard)]);
            using var p=new LlamaCppRouterProvider(new(new("http://localhost:9090/"),Verified,ImagePolicies:catalog),new Handler((_,_)=>{sends++;return Task.FromResult(Good());}));
            await using var s=new VlmRequestService([p],imagePolicies:catalog);
            var r=await s.ExecuteAsync(new("llama.cpp",Model,"neutral",Image:image));
            Check(r.Response is {Error:VlmError.ImageBudgetExceeded,ImageRejection:{} rejected} && rejected.Rule==rule&&rejected.Origin==origin&&sends==0,"wrong image rejection origin/rule or HTTP sent");
        }
        // The raw-byte budget applies to an actual host frame, not invented bytes for encoded-only inputs.
        var raw=new VlmImagePolicyCatalog([Definition(new(MaxRawFrameBytes:100))]).Select("llama.cpp",Model);
        bool rawRejected=false;try{raw.RequireRaw(32,24,32*24*4);}catch(VlmImageBudgetException e){rawRejected=e.Rejection.Rule=="rawFrameBytes";}Check(rawRejected,"raw frame budget");
        int seenBody=0;var policies=new VlmImagePolicyCatalog([Definition()]);int calls=0;
        using var router=new LlamaCppRouterProvider(new(new("http://localhost:9090/"),Verified,ImagePolicies:policies),new Handler(async(r,c)=>{calls++;seenBody=(await r.Content!.ReadAsByteArrayAsync(c)).Length;return Good();}));
        await using var service=new VlmRequestService([router],imagePolicies:policies);
        await service.ExecuteAsync(new("llama.cpp",Model,new string('中',30),Image:image));int full=seenBody;
        policies.Replace([Definition(new(MaxRequestBodyBytes:full-1),revision:2)]);
        var result=await service.ExecuteAsync(new("llama.cpp",Model,new string('中',30),Image:image));
        Check(result.Response.ImageRejection is {Rule:"requestBodyBytes"}&&calls==1,"exact escaped JSON overhead cap not enforced before HTTP");
        using var unknown=new LlamaCppRouterProvider(new(new("http://localhost:9090/"),[new(Model,new())],ImagePolicies:policies),new Handler((_,_)=>throw new Exception("unknown capability sent")));
        await using var denied=new VlmRequestService([unknown],imagePolicies:policies);
        Check((await denied.ExecuteAsync(new("llama.cpp",Model,"neutral",Image:image))).Response.Error==VlmError.CapabilityUnknown,"budget promoted image capability");
        foreach (string stage in new[] { "service", "transport" })
        {
            var shared = new VlmImagePolicyCatalog([Definition()]); int sent = 0;
            using var constrained = new LlamaCppRouterProvider(new(new("http://localhost:9090/"), Verified,
                Limits: stage == "transport" ? new(MaxImageBytes: 64) : null, ImagePolicies: shared),
                new Handler((_,_) => { sent++; return Task.FromResult(Good()); }));
            await using var limited = new VlmRequestService([constrained], stage == "service" ? new(MaxImageBytes: 64) : null, imagePolicies: shared);
            Check(limited.GetImagePolicy("llama.cpp", Model).EffectiveLimits.Single(l=>l.Name=="encodedBytes") is {Value:64,Origin:ImageBudgetOrigin.Service},
                "effective snapshot ignored explicit service/transport ceiling");
            var refused = await limited.ExecuteAsync(new("llama.cpp", Model, "neutral", Image:image));
            Check(refused.Response.ImageRejection is {Rule:"encodedBytes",Origin:ImageBudgetOrigin.Service,Limit:64} && sent==0,
                "configured policy bypassed explicit legacy service/transport bound");
        }
        policies.Replace([Definition(new(MaxRequestBodyBytes:8),revision:3)]);
        Check((await service.ExecuteAsync(new("llama.cpp",Model,"longer-than-eight"))).Response.ImageRejection is {Rule:"requestBodyBytes"},"text-only request bypassed complete body budget");
        int legacyCalls=0;
        using var legacy=new LlamaCppRouterProvider(new(new("http://localhost:9090/"),Verified,Limits:new(MaxImageBytes:4096)),
            new Handler((_,_)=>{legacyCalls++;return Task.FromResult(Good());}));
        await using var legacyService=new VlmRequestService([legacy]);
        Check((await legacyService.ExecuteAsync(new("llama.cpp",Model,"neutral",Image:image))).Response.Error==VlmError.None&&legacyCalls==1,
            "stricter legacy provider rejected valid bytes due to unconstrained host metadata");
    }
    private sealed class Blocking(IVlmProvider inner) : IVlmProvider
    {
        public string Id=>inner.Id; public IReadOnlyList<VlmModel> Models=>inner.Models;
        public readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<VlmProviderResult> CompleteAsync(VlmRequest r,CancellationToken c){Entered.SetResult();await Release.Task;return await inner.CompleteAsync(r,c);}
    }
    private static async Task SnapshotAsync()
    {
        var frame=OriginalImageFixtures.Frame(1920,1080);var image=new VlmImage(OriginalImageFixtures.Png(frame),"image/png",1920,1080);
        var catalog=new VlmImagePolicyCatalog([Definition()]);var old=catalog.Select("llama.cpp",Model);int calls=0;
        using var router=new LlamaCppRouterProvider(new(new("http://localhost:9090/"),Verified,ImagePolicies:catalog),new Handler((_,_)=>{calls++;return Task.FromResult(Good());}));
        var blocking=new Blocking(router);await using var service=new VlmRequestService([blocking],imagePolicies:catalog);
        var first=service.ExecuteAsync(new("llama.cpp",Model,"neutral",Image:image));await blocking.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        catalog.Replace([Definition(new(MaxWidth:100),revision:2)]);blocking.Release.SetResult();var result=await first;
        Check(result.Response.Error==VlmError.None&&result.ImageTransfer?.PolicyFingerprint==old.Fingerprint&&calls==1,"in-flight request changed budget snapshot");
        var next=await service.ExecuteAsync(new("llama.cpp",Model,"neutral",Image:image));
        Check(next.Response.ImageRejection is {Rule:"width",Revision:2}&&calls==1,"new request did not use new config");
    }
    private static async Task OwnershipAsync()
    {
        var catalog=new VlmImagePolicyCatalog([Definition()]);var other=new VlmImagePolicyCatalog([Definition()]);int calls=0;
        using var p=new LlamaCppRouterProvider(new(new("http://localhost:9090/"),Verified,ImagePolicies:other),new Handler((_,_)=>{calls++;return Task.FromResult(Good());}));
        await using var s=new VlmRequestService([p],imagePolicies:catalog);
        var png=OriginalImageFixtures.Png(OriginalImageFixtures.Frame(2,2));var result=await s.ExecuteAsync(new("llama.cpp",Model,"neutral",Image:new(png,"image/png",2,2)));
        Check(result.Response.ImageRejection is {Rule:"policy-owner",Origin:ImageBudgetOrigin.Service}&&calls==0,"transport accepted incompatible policy owner");
    }
}
