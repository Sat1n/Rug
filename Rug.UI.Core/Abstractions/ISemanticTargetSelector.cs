#nullable enable
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Abstractions;

/// <summary>Trusted, read-only selection adapter. The host validates all returned choices.</summary>
public interface ISemanticTargetSelector
{
    VlmImagePolicy? GetImagePolicy();
    Task<SemanticSelectionReply> SelectAsync(SemanticSelectionInput input, RecoveryAttemptBudget budget,
        CancellationToken cancellationToken);
}
