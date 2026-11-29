#nullable enable
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;
namespace Rug.UI.Core.Abstractions;

/// <summary>Trusted host injection; never construct recovery identities from client data.</summary>
public interface IRecoveryCoordinator
{
    Task<RecoveryResult> RequestAsync(TaskExecutionContext context, string reason, string detail);
    Task<RecoveryResult> VerifyAndContinueAsync(TaskExecutionContext context, Guid recoveryId,
        CancellationToken cancellationToken = default, DateTimeOffset? requestDeadline = null);
}
/// <summary>Bounded local suggestion only: no input/capture/services exposed.</summary>
public interface IRecoveryExecutor
{
    Task<RecoveryResult> TryRecoverAsync(RecoveryRequest request, CancellationToken cancellationToken);
}
/// <summary>Opt-in detached diagnostic executor. Host supplies evidence, never runtime capabilities.</summary>
public interface IRecoveryEvidenceExecutor : IRecoveryExecutor
{
    VlmImagePolicy? GetImagePolicy(RecoveryRequest request) => null;
    Task<RecoveryResult> DiagnoseAsync(RecoveryRequest request, RecoveryDiagnosticEvidence evidence,
        RecoveryAttemptBudget budget, CancellationToken cancellationToken);
}
public interface IRecoveryValidator
{
    Task<bool> ValidateAsync(RecoveryValidationContext context, CancellationToken cancellationToken);
}
public interface IRecoveryValidatorRegistry
{
    IRecoveryValidator? Find(PluginInstallation installation, string scenario);
    /// <summary>Semantic execution requires an atomic registration/commit fence. The callback only mutates host memory.</summary>
    RecoveryValidatorBinding? FindBinding(PluginInstallation installation, string scenario) => null;
    bool TryCommitCurrent(PluginInstallation installation, string scenario, RecoveryValidatorBinding expected, Func<bool> commit)
        => false;
}
/// <summary>Reference identity changes on every registration, even when the validator object is reused.</summary>
public sealed class RecoveryValidatorBinding(IRecoveryValidator validator)
{
    public IRecoveryValidator Validator { get; } = validator;
}
