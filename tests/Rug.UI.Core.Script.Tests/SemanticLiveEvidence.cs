using System.Runtime.CompilerServices;
using System.Buffers.Binary;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Contracts.Services;
using Rug.UI.Core.Models;
using Rug.UI.Core.Native;
using Rug.UI.Core.Services;
using Scene = Rug.UI.Core.Native.CaptureGeometryDiagnosticWindow.SemanticScene;

internal static class SemanticLiveEvidence
{
    internal sealed record FrameSample(Guid AcquisitionId, int Width, int Height, int Stride, NativeFrameTime? RenderTime,
        ObservationGeometry? Geometry);

    internal sealed class Capture : ICaptureService, IBoundedFrameCapture
    {
        private readonly CaptureService _native = new(exactBoundWindow: true);
        private readonly ConditionalWeakTable<CapturedFrame, FrameSample> _samples = new();
        public bool IsCapturing => _native.IsCapturing;
        public Task StartAsync(nint hwnd, CancellationToken token = default) => _native.StartAsync(hwnd, token);
        public Task StopAsync() => _native.StopAsync();
        public ValueTask DisposeAsync() => _native.DisposeAsync();
        public Task<CapturedFrame?> GrabFrameAsync(CancellationToken token = default) =>
            RecordAsync(_native.GrabFrameAsync(token));
        public Task<CapturedFrame?> GrabFrameBoundedAsync(long maxBytes, CancellationToken token = default) =>
            RecordAsync(((IBoundedFrameCapture)_native).GrabFrameBoundedAsync(maxBytes, token));
        private async Task<CapturedFrame?> RecordAsync(Task<CapturedFrame?> work)
        {
            var frame = await work;
            if (frame is not null) _ = Sample(frame);
            return frame;
        }
        internal FrameSample Sample(CapturedFrame frame) => _samples.GetValue(frame, f =>
            new(Guid.NewGuid(), f.Width, f.Height, f.Stride, f.CaptureFacts?.NativeTime, f.CaptureFacts?.Geometry));
    }

    internal sealed class Validator(Capture capture) : IRecoveryValidator
    {
        internal int Calls;
        internal bool? Accepted;
        internal FrameSample? Frame;
        public async Task<bool> ValidateAsync(RecoveryValidationContext context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            while (true)
            {
                var frame = await context.CaptureFreshAsync();
                if (At(frame, 650, 475, Scene.ReceiptPixel))
                {
                    Frame = capture.Sample(frame);
                    Accepted = At(frame, 580, 475, Scene.RecoveredPixel);
                    if (Accepted == false && !At(frame, 580, 475, Scene.BlockedPixel))
                        throw new InvalidOperationException("Unexpected business status pixel.");
                    return Accepted.Value;
                }
                await Task.Delay(16, token);
            }
        }
    }

    internal sealed class ModelTap(IVlmRequestService service) : IVlmRequestService
    {
        internal VlmResult? Answer;
        public VlmImagePolicy? GetImagePolicy(string providerId, string modelId) => service.GetImagePolicy(providerId, modelId);
        public VlmServiceHealth Health => service.Health;
        public IReadOnlyList<VlmCallRecord> GetCalls() => service.GetCalls();
        public Task<VlmServiceHealth> CloseAsync() => service.CloseAsync();
        public Task<bool> DrainAsync(TimeSpan timeout, CancellationToken token = default) => service.DrainAsync(timeout, token);
        public ValueTask DisposeAsync() => service.DisposeAsync();
        public async Task<VlmResult> ExecuteAsync(VlmSubmission submission, CancellationToken token = default)
        {
            var result = await service.ExecuteAsync(submission, token);
            Volatile.Write(ref Answer, result);
            return result;
        }
    }

    internal sealed class PresentationFence(ISemanticTargetSelector selector, Capture capture, CaptureGeometryDiagnosticWindow target,
        string scene) : ISemanticTargetSelector
    {
        internal SemanticSelectionReply? Reply;
        internal SemanticSelectionInput? Selection;
        internal FrameSample? Presentation;
        public VlmImagePolicy? GetImagePolicy() => selector.GetImagePolicy();
        public async Task<SemanticSelectionReply> SelectAsync(SemanticSelectionInput input, RecoveryAttemptBudget budget, CancellationToken token)
        {
            Selection = input;
            var reply = await selector.SelectAsync(input, budget, token);
            Reply = reply;
            if (scene is not ("B" or "D1" or "D2") || reply.Status != SemanticPreviewStatus.Selected ||
                input.Candidates.SingleOrDefault(c => c.CandidateId == reply.CandidateId)?.TargetId != "retry_button")
                return reply;
            budget.Check(token);
            target.ApplySemanticLayout();
            while (true)
            {
                budget.Check(token);
                var frame = await capture.GrabFrameBoundedAsync(ObservationFramePool.Shared.Limits.MaxFrameBytes, token);
                budget.Check(token);
                if (frame is not null && AtTile(frame, (770, 200), Scene.ClosePixel) && (scene switch
                    {
                        "B" => !AtTile(frame, Scene.OldRetry, Scene.RetryPixel) && AtTile(frame, Scene.NewRetry, Scene.RetryPixel),
                        "D1" => !AtTile(frame, Scene.OldRetry, Scene.RetryPixel),
                        _ => AtTile(frame, Scene.OldRetry, Scene.RetryPixel) && AtTile(frame, Scene.Duplicate, Scene.RetryPixel)
                    }))
                {
                    Presentation = capture.Sample(frame);
                    return reply;
                }
                await Task.Delay(16, token);
            }
        }
    }

    private static bool AtTile(CapturedFrame frame, (int X, int Y) p, uint color) =>
        At(frame, p.X + Scene.Tile / 2, p.Y + Scene.Tile / 2, color);
    private static bool At(CapturedFrame frame, int x, int y, uint color)
    {
        if (frame.CaptureFacts?.Geometry is not { ClientGeometryVerified: true, ImageToClient: { } transform } ||
            !transform.Inverse().TryMapPixel(x, y, out int imageX, out int imageY) ||
            imageX < 0 || imageX >= frame.Width || imageY < 0 || imageY >= frame.Height)
            return false;
        int offset = checked(imageY * frame.Stride + imageX * 4);
        return frame.Pixels[offset] == (byte)(color >> 16) &&
            frame.Pixels[offset + 1] == (byte)(color >> 8) && frame.Pixels[offset + 2] == (byte)color;
    }

    internal static void WriteTiles(string directory)
    {
        string[] names = ["retry", "close", "before", "before_ack", "after", "after_ack"];
        uint[] colors = [Scene.RetryPixel, Scene.ClosePixel, 0x00F54298, 0x003CCCCC, 0x005748E4, 0x00CFB941];
        for (int tile = 0; tile < names.Length; tile++)
        {
            using var stream = File.Create(Path.Combine(directory, names[tile] + ".bmp"));
            using var bmp = new BinaryWriter(stream);
            const int bytes = Scene.Tile * Scene.Tile * 3;
            bmp.Write((ushort)0x4d42); bmp.Write(54 + bytes); bmp.Write(0); bmp.Write(54);
            bmp.Write(40); bmp.Write(Scene.Tile); bmp.Write(Scene.Tile); bmp.Write((ushort)1); bmp.Write((ushort)24);
            bmp.Write(0); bmp.Write(bytes); bmp.Write(0); bmp.Write(0); bmp.Write(0); bmp.Write(0);
            var random = new Random(1806 + tile);
            var pattern = Enumerable.Range(0, 64).Select(_ => random.Next(3)).ToArray();
            // LoadImageW creates device-dependent bitmaps from these files.
            // Write bottom-up rows while keeping the rendered pattern unchanged.
            for (int y = Scene.Tile - 1; y >= 0; y--)
            for (int x = 0; x < Scene.Tile; x++)
            {
                uint color = (x, y) == (Scene.Tile / 2, Scene.Tile / 2) ? colors[tile] :
                    pattern[(y / 6) * 8 + x / 6] switch { 0 => 0x00182028u, 1 => colors[tile], _ => 0x00EAF8FFu };
                bmp.Write((byte)(color >> 16)); bmp.Write((byte)(color >> 8)); bmp.Write((byte)color);
            }
        }
    }

    internal static void RunOfflineTests()
    {
        void Check(bool pass, string message) => ControlledRecoverySample.Check(pass, message);
        var path = Path.Combine(AppContext.BaseDirectory, "semantic-assets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            WriteTiles(path);
            var tiles = Directory.GetFiles(path, "*.bmp").ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);
            Check(tiles.Count == 6 && tiles.Values.Select(b => Convert.ToHexString(b)).Distinct().Count() == 6 &&
                tiles.Values.All(b => b.Length == 54 + 3 * Scene.Tile * Scene.Tile &&
                    BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(18)) == Scene.Tile &&
                    BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(22)) == Scene.Tile), "Fixture bitmap shape or identity changed.");
            WriteTiles(path);
            Check(tiles.All(item => item.Value.SequenceEqual(File.ReadAllBytes(Path.Combine(path, item.Key)))),
                "Regenerating the tiles changed evidence.");
            if (OperatingSystem.IsWindows())
            {
                // Use the target's real bitmap loader without creating any window.
                var resources = new Scene(path, "A");
                try { resources.Load(); }
                finally { resources.Release(); }
            }
            var repo = ControlledRecoverySample.Repo();
            using var lua = new NLua.Lua();
            using var chunk = lua.LoadString(File.ReadAllText(Path.Combine(repo, "samples", "controlled-visual", "semantic-plugin", "main.lua")),
                "@controlled-semantic-recovery");
            foreach (string scenario in new[] { "A", "B", "D1", "D2", "E" })
            {
                var receiver = new Scene(path, scenario);
                Pair(170, 135);
                if (scenario is "B" or "D1" or "D2") receiver.ChangeLayout();
                Pair(scenario == "D2" ? Scene.Duplicate.X + 23 : Scene.OldRetry.X + 23,
                    scenario == "D2" ? Scene.Duplicate.Y + 23 : Scene.OldRetry.Y + 23);
                if (scenario == "B") Pair(Scene.NewRetry.X + 23, Scene.NewRetry.Y + 23);
                Pair(170, 535);
                string[] actual = receiver.Events.Where(e => e.Down).Select(e => e.Target).ToArray();
                string[] expected = scenario switch
                {
                    "A" => ["before", "retry_old", "after"],
                    "B" => ["before", "other", "retry_new", "after"],
                    "D1" => ["before", "other", "other"],
                    "D2" => ["before", "retry_duplicate", "after"],
                    _ => ["before", "retry_old", "other"]
                };
                Check(actual.SequenceEqual(expected), "Receiver classified a wrong rectangle or business transition: " + scenario);
                void Pair(int x, int y) { receiver.Receive(true, x, y); receiver.Receive(false, x, y); }
            }
            foreach (var rejected in new[] { "https://example.com/", "http://127.0.0.1/x", "http://localhost/?x", "file://localhost/" })
                Check(!LiveSemanticRecoverySample.IsTrustedOrigin(new Uri(rejected)), "Unsafe origin accepted.");
            Check(LiveSemanticRecoverySample.IsTrustedOrigin(new Uri("http://127.0.0.1:9090/")), "Local origin rejected.");
            Console.WriteLine("4A-06C offline PASS: deterministic BMP bytes, Windows resource loader when available, Lua syntax, receiver transitions, local origin guard. No window or network.");
        }
        finally { Directory.Delete(path, recursive: true); }
    }
}
