#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using Rug.UI.Core.Models;

namespace Rug.UI.Core.Services;

/// <summary>Trusted registration. Replacements retain no registry history and never read plugin-supplied configuration.</summary>
public sealed class SemanticTargetRegistry
{
    public const int MaxTargets = 16;
    public const int MaxScenes = 128;
    private readonly object _gate = new();
    private readonly Dictionary<(PluginInstallation, string), Registration> _entries = new();
    private long _version;

    public sealed record Registration(PluginInstallation Installation, string Scenario, long Version, string Fingerprint,
        string Instructions, IReadOnlyList<SemanticTargetDefinition> Targets);

    public Registration Register(PluginInstallation installation, string scenario, string instructions,
        IEnumerable<SemanticTargetDefinition> targets)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (!Bounded(scenario, 256) || !Bounded(instructions, 1024))
            throw new ArgumentException("Invalid semantic target scenario or trusted instructions.");
        var copy = targets.Take(MaxTargets + 1).ToArray();
        if (copy.Length is < 1 or > MaxTargets) throw new ArgumentException("Invalid semantic target count.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in copy)
        {
            if (item is null || !Bounded(item.TargetId, 64) ||
                !item.TargetId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') || !ids.Add(item.TargetId) ||
                !Bounded(item.Name, 96) || !Bounded(item.Description, 256) || !Bounded(item.TemplateResource, 256) ||
                !float.IsFinite(item.Threshold) || item.Threshold is <= 0 or > 1 || item.Action != SemanticTargetAction.Click)
                throw new ArgumentException("Invalid or duplicate semantic target.");
            TemplateResourcePath.ResolveInside(installation.Directory, item.TemplateResource);
        }
        string fingerprint = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { installation, scenario, instructions, targets = copy })));
        lock (_gate)
        {
            var key = (installation, scenario);
            if (!_entries.ContainsKey(key) && _entries.Count >= MaxScenes)
                throw new InvalidOperationException("Semantic target registry capacity reached.");
            var registration = new Registration(installation, scenario, checked(++_version), fingerprint, instructions,
                Array.AsReadOnly(copy));
            _entries[key] = registration;
            return registration;
        }
    }

    internal Registration? Find(PluginInstallation installation, string scenario)
    { lock (_gate) return _entries.GetValueOrDefault((installation, scenario)); }

    // The callback only commits in-memory state. It must not run IO, authorization services or notifications.
    internal void Commit(Registration registration, Action<bool> commit)
    {
        lock (_gate)
            commit(ReferenceEquals(_entries.GetValueOrDefault((registration.Installation, registration.Scenario)), registration));
    }

    private static bool Bounded(string value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);
}
