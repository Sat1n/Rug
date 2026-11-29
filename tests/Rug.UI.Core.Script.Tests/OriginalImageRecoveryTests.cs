using System.Net;
using System.Text.Json;
using Rug.Agent;
using Rug.UI.Core.Models;

internal static partial class RecoveryTests
{
    public static async Task RunOriginalImagesAsync()
    {
        foreach(var (w,h,noise) in new[]{(1920,1080,false),(2560,1440,false),(1920,1080,true)}) await RecoveryOriginalAsync(w,h,noise);
        foreach(string kind in new[]{"raw","encoded","body","provider","width","pixels"}) await RecoveryImageLimitAsync(kind);
        await RecoveryImageSnapshotAsync(); await RecoveryImageStopAsync(); await RecoveryImageInvalidAsync();
        foreach (string boundary in new[] { "fault", "stop", "deadline" }) await RecoveryEncodingBoundaryAsync(boundary);
        var usage=Rug.UI.Core.Services.ObservationFramePool.Shared.Usage;
        Check(usage.ResidentBytes==0 && usage.ReservedBytes==0 && usage.Frames==0 && usage.Operations==0 && usage.Sessions==0,"original image recovery resources leaked");
        Console.WriteLine("4A-04 recovery PASS: real Lua + shared service + actual router adapter/Fake HTTP; original PNG/pixels, >4MiB, all budget layers, snapshots, Stop/native ownership and faults; network/desktop NOT RUN");
    }
    private sealed class ImageHttp(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> run) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken c)=>run(r,c); }
    private static HttpResponseMessage AdviceHttp()=>new(HttpStatusCode.OK){Content=new StringContent("""{"model":"model","choices":[{"message":{"content":"{\"decision\":\"verify\",\"summary\":\"Check fresh state\"}"},"finish_reason":"stop"}]}""")};
    private static VlmImagePolicyDefinition RecoveryImageDefinition(VlmHostImageBudget? host=null,IReadOnlyList<VlmImageFact>? hard=null,long revision=1)=>
        new("diagnostic","model","recovery-original",revision,host??new(),hard);
    private static LlamaCppRouterOptions ImageRouter(VlmImagePolicyCatalog catalog)=>new(new("http://localhost:9090/"),
        [new("model",new(VlmCapabilityState.Verified,VlmCapabilityState.Verified))],ProviderId:"diagnostic",ImagePolicies:catalog);
    private static async Task RecoveryOriginalAsync(int w,int h,bool noise)
    {
        var frame=OriginalImageFixtures.Frame(w,h,noise,padding:16);int sends=0,encoded=0;
        var catalog=new VlmImagePolicyCatalog([RecoveryImageDefinition()]);
        using var provider=new LlamaCppRouterProvider(ImageRouter(catalog),new ImageHttp(async(r,ct)=>
        {
            sends++;using var json=JsonDocument.Parse(await r.Content!.ReadAsByteArrayAsync(ct));
            string data=json.RootElement.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString()!;
            byte[] png=Convert.FromBase64String(data[(data.IndexOf(',')+1)..]);encoded=png.Length;
            Check(OriginalImageFixtures.SamePixels(png,frame),"recovery PNG changed pixels/size or stride handling");return AdviceHttp();
        }));
        await using var service=new VlmRequestService([provider],imagePolicies:catalog);var executor=Diagnostic(service);
        await using var f=await Fixture.CreateAsync(Script(true),executor:executor,options:new(TimeSpan.FromSeconds(20),TimeSpan.FromSeconds(5)),
            configureCapture:c=>c.FrameFactory=()=>frame);
        var validator=new Validator{Capture=true};using var registration=f.Registry.Register(f.Installation,"controlled-ready",validator);
        var run=await f.StartAsync();await Until(()=>f.Read(run,"after")==1);
        Check(sends==1&&validator.Calls==1&&f.Read(run,"before")==1&&f.Captures[0].Calls==3,"original recovery repeated model or mainline/validation capture");
        Check(service.GetCalls().All(c=>c.ImageTransfer is {} t&&t.OriginalWidth==w&&t.SentWidth==w&&t.OriginalHeight==h&&t.SentHeight==h&&t.PolicyId=="recovery-original"),"recovery source/strategy metadata mismatch");
        Check(service.GetCalls().All(c=>c.Source?.ObservationTime is {NativeTime:null}),"unknown native frame time was fabricated or source time lost");
        if(noise)Check(encoded>4*1024*1024,"recovery fixture did not exercise old4MiB boundary");
        await f.Scheduler.StopTaskAsync(run.InstanceId);
        Console.WriteLine($"Original recovery PASS: {w}x{h}, noise={noise}, PNG bytes={encoded}, HTTP sends={sends}");
    }
    private static async Task RecoveryImageLimitAsync(string kind)
    {
        var host=kind switch{"raw"=>new VlmHostImageBudget(MaxRawFrameBytes:100),"encoded"=>new(MaxEncodedBytes:32),
            "body"=>new(MaxRequestBodyBytes:32),"width"=>new(MaxWidth:31),"pixels"=>new(MaxPixels:100),_=>new VlmHostImageBudget()};
        VlmImageFact[]? hard=kind=="provider"?[new("encodedBytes",ImageFactState.Known,32,null,"bytes",ImageFactSource.OfficialManual,"fixture-v1","explicit test hard limit")]:null;
        var catalog=new VlmImagePolicyCatalog([RecoveryImageDefinition(host,hard)]);int sends=0;
        using var provider=new LlamaCppRouterProvider(ImageRouter(catalog),new ImageHttp((_,_)=>{sends++;return Task.FromResult(AdviceHttp());}));
        await using var service=new VlmRequestService([provider],imagePolicies:catalog);
        await using var f=await Fixture.CreateAsync(Script(true),executor:Diagnostic(service),configureCapture:c=>c.FrameFactory=()=>OriginalImageFixtures.Frame(64,48));
        var run=await f.StartAsync();await Until(()=>run.TaskStatus==AutomationTaskStatus.AwaitingHuman);
        var result=run.Snapshot.Recovery!.Result;
        string rule=kind switch{"raw"=>"rawFrameBytes","body"=>"requestBodyBytes","width"=>"width","pixels"=>"pixels",_=>"encodedBytes"};
        Check(result.Error==RecoveryError.ImageBudgetExceeded&&result.ImageRejection?.Rule==rule&&
            result.ImageRejection.Origin==(kind=="provider"?ImageBudgetOrigin.Provider:ImageBudgetOrigin.Host)&&sends==0&&f.Read(run,"after")==0&&run.LastError is null,
            "image budget did not conservatively hand off with precise rule: "+kind);
        await f.Scheduler.StopTaskAsync(run.InstanceId);
        Console.WriteLine("Original recovery rejection PASS: "+kind);
    }
    private static async Task RecoveryImageSnapshotAsync()
    {
        var entered=Signal();var release=Signal();var catalog=new VlmImagePolicyCatalog([RecoveryImageDefinition()]);int sends=0;
        using var provider=new LlamaCppRouterProvider(ImageRouter(catalog),new ImageHttp((_,_)=>{sends++;return Task.FromResult(AdviceHttp());}));
        await using var service=new VlmRequestService([provider],imagePolicies:catalog);
        await using var f=await Fixture.CreateAsync(Script(true),executor:Diagnostic(service),configureCapture:c=>c.AsyncFactory=async(call,_)=>
        {if(call==2){entered.TrySetResult();await release.Task;}return OriginalImageFixtures.Frame(1920,1080);});
        using var registration=f.Registry.Register(f.Installation,"controlled-ready",new Validator());
        var first=await f.StartAsync();await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        catalog.Replace([RecoveryImageDefinition(new(MaxWidth:100),revision:2)]);release.SetResult();
        await Until(()=>f.Read(first,"after")==1);Check(sends==1&&service.GetCalls().All(c=>c.ImageTransfer?.Revision==1),"capture switched policy while pending");
        await f.Scheduler.StopTaskAsync(first.InstanceId);
        var next=await f.StartAsync();await Until(()=>next.TaskStatus==AutomationTaskStatus.AwaitingHuman);
        Check(sends==1&&next.Snapshot.Recovery!.Result.ImageRejection is {Rule:"width",Revision:2},"next recovery did not use refreshed budget");
        await f.Scheduler.StopTaskAsync(next.InstanceId);Console.WriteLine("Original recovery immutable snapshot PASS");
    }
    private static async Task RecoveryImageStopAsync()
    {
        var entered=Signal();var release=Signal();var catalog=new VlmImagePolicyCatalog([RecoveryImageDefinition()]);int sends=0;
        using var provider=new LlamaCppRouterProvider(ImageRouter(catalog),new ImageHttp((_,_)=>{sends++;return Task.FromResult(AdviceHttp());}));
        await using var service=new VlmRequestService([provider],imagePolicies:catalog);
        await using var f=await Fixture.CreateAsync(Script(true),executor:Diagnostic(service),configureCapture:c=>c.AsyncFactory=async(call,_)=>
        {if(call==2){entered.TrySetResult();await release.Task;}return OriginalImageFixtures.Frame(1920,1080);});
        var run=await f.StartAsync();await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));var stop=f.Scheduler.StopTaskAsync(run.InstanceId);
        Check(!stop.IsCompleted&&!f.Captures[0].Disposed,"Stop released actual capture early");release.SetResult();await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Check(sends==0&&f.Read(run,"after")==0&&run.LastError is null,"late original evidence sent after Stop");
        Console.WriteLine("Original recovery Stop/actual-work PASS");
    }
    private static async Task RecoveryImageInvalidAsync()
    {
        var catalog=new VlmImagePolicyCatalog([RecoveryImageDefinition()]);int sends=0;
        using var provider=new LlamaCppRouterProvider(ImageRouter(catalog),new ImageHttp((_,_)=>{sends++;return Task.FromResult(AdviceHttp());}));
        await using var service=new VlmRequestService([provider],imagePolicies:catalog);
        await using var f=await Fixture.CreateAsync(Script(true),executor:Diagnostic(service),configureCapture:c=>c.FrameFactory=()=>new(new byte[4],1920,1080,4));
        var run=await f.StartAsync();await run.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Check(run.TaskStatus==AutomationTaskStatus.Faulted&&sends==0,"invalid pixels were transformed or swallowed as normal budget");
    }
    private static async Task RecoveryEncodingBoundaryAsync(string boundary)
    {
        var entered=Signal();var release=Signal();var clock=new PanelClock();
        var catalog=new VlmImagePolicyCatalog([RecoveryImageDefinition()]);int sends=0,checks=0;
        using var provider=new LlamaCppRouterProvider(ImageRouter(catalog),new ImageHttp((_,_)=>{sends++;return Task.FromResult(AdviceHttp());}));
        await using var service=new VlmRequestService([provider],imagePolicies:catalog);
        await using var f=await Fixture.CreateAsync(Script(true),executor:Diagnostic(service),clock:clock,
            options:new(TimeSpan.FromSeconds(20),TimeSpan.FromSeconds(5)),configureCapture:c=>c.AsyncFactory=async(call,_)=>
            {if(call==2){entered.TrySetResult();await release.Task;}return OriginalImageFixtures.Frame(32,24);});
        var run=await f.StartAsync();await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var original=run.ValidateRecovery;
        run.ValidateRecovery=()=>
        {
            original?.Invoke();
            // First call is post-grab; second is the PNG row boundary, after private publication.
            if(Interlocked.Increment(ref checks)!=2)return;
            if(boundary=="fault")throw new IOException("controlled encoder-phase check failure");
            if(boundary=="stop"){run.SetStatus(AutomationTaskStatus.Stopping);throw new OperationCanceledException();}
            clock.Advance(TimeSpan.FromSeconds(21));
        };
        release.SetResult();
        if(boundary=="deadline")
        {
            await Until(()=>run.TaskStatus==AutomationTaskStatus.AwaitingHuman);
            Check(run.Snapshot.Recovery!.Result.Error==RecoveryError.AttemptTimedOut&&run.LastError is null,"encoding renewed deadline or faulted normal timeout");
            await f.Scheduler.StopTaskAsync(run.InstanceId);
        }
        else
        {
            await run.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Check(boundary=="fault"?run.TaskStatus==AutomationTaskStatus.Faulted&&run.LastError is IOException:
                run.TaskStatus==AutomationTaskStatus.Stopped&&run.LastError is null,"encoding fault/cancel classification changed");
        }
        Check(sends==0&&f.Read(run,"after")==0&&checks>=2&&f.Logger.Stops==1,"encoding interruption sent/replayed or skipped cleanup");
        Console.WriteLine("Original encoding boundary PASS: "+boundary);
    }
}
