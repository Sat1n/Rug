using Rug.Agent;
using Rug.UI.Core.Models;

internal static class RecoveryAdviceTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public TimeSpan UtcShift;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + UtcShift;
    }
    public static void Run()
    {
        int checks = 0;
        void Check(bool condition) { checks++; if (!condition) throw new Exception("Recovery advice contract assertion " + checks); }
        foreach (string decision in new[] { "verify", "needs_human" })
            Check(VlmRecoveryExecutor.Parse("{\"decision\":\"" + decision + "\",\"summary\":\"bounded\"}") is { Json: true, Valid: true });
        foreach (string text in new[] { "{}", "{\"decision\":\"verify\"}",
            "{\"decision\":\"verify\",\"summary\":\"a\",\"summary\":\"b\"}",
            "{\"decision\":\"verify\",\"summary\":false}", "{\"decision\":\"execute\",\"summary\":\"a\"}",
            "{\"decision\":\"verify\",\"summary\":\"\"}", "{\"decision\":\"verify\",\"summary\":\"a\\nb\"}",
            "{\"decision\":\"verify\",\"summary\":\"a\",\"url\":\"anything\"}" })
        {
            var parsed = VlmRecoveryExecutor.Parse(text); Check(parsed.Json && !parsed.Valid);
        }
        foreach (string text in new[] { "[]", "null", "```json\n{}\n```", "{", new string('a', 4097) })
            Check(!VlmRecoveryExecutor.Parse(text).Valid);
        var clock = new Clock(); var budget = new RecoveryAttemptBudget(TimeSpan.FromSeconds(20), clock);
        clock.Ticks += TimeSpan.FromSeconds(12).Ticks; Check(budget.Remaining == TimeSpan.FromSeconds(8));
        clock.UtcShift = TimeSpan.FromDays(100); Check(budget.Remaining == TimeSpan.FromSeconds(8));
        clock.UtcShift = TimeSpan.FromDays(-100); Check(budget.Remaining == TimeSpan.FromSeconds(8));
        clock.Ticks += TimeSpan.FromSeconds(9).Ticks; Check(budget.Remaining == TimeSpan.Zero);
        bool expired = false; try { budget.Check(default); } catch (OperationCanceledException) { expired = true; } Check(expired);
        Check(RecoveryOptions.Default == new RecoveryOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
        Console.WriteLine($"PASS 4A-03 Agent contract: {checks} assertions; strict JSON advice and monotonic budget; offline only");
    }
}
