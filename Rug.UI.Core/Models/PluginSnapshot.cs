#nullable enable
using System.Collections.ObjectModel;
using Rug.UI.Core.Services;

namespace Rug.UI.Core.Models;

public sealed record PluginFileSnapshot(string Path, bool Exists, string? Text, string? ContentHash, int Bytes, ReadOnlyMemory<byte>? BinaryContent = null);
/// <summary>Immutable declarative recovery validator specification captured from a validated plugin snapshot.</summary>
public sealed record PluginRecoveryValidatorSpec(
    string Reason,
    string Type,
    string TemplatePath,
    float Threshold,
    ReadOnlyMemory<byte> TemplatePngBytes,
    int TemplateWidth,
    int TemplateHeight);
/// <summary>Immutable per-plugin declarative recovery contract bound to a validated snapshot.</summary>
public sealed class PluginRecoverySpec
{
    private readonly ReadOnlyDictionary<string, PluginRecoveryValidatorSpec> _byReason;
    internal PluginRecoverySpec(IEnumerable<PluginRecoveryValidatorSpec> validators)
    {
        var list = validators.ToArray();
        Validators = Array.AsReadOnly(list);
        _byReason = new ReadOnlyDictionary<string, PluginRecoveryValidatorSpec>(
            list.ToDictionary(v => v.Reason, StringComparer.Ordinal));
        TemplatePaths = Array.AsReadOnly(list.Select(v => v.TemplatePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }
    public IReadOnlyList<PluginRecoveryValidatorSpec> Validators { get; }
    public IReadOnlyList<string> TemplatePaths { get; }
    public PluginRecoveryValidatorSpec? Find(string scenario) =>
        string.IsNullOrWhiteSpace(scenario) ? null : (_byReason.TryGetValue(scenario, out var spec) ? spec : null);
}
/// <summary>Immutable bounded disk candidate; absent optional files have explicit entries.</summary>
public sealed class PluginCandidate
{
    internal PluginCandidate(string directory, long revision, IDictionary<string, PluginFileSnapshot> files)
    { Directory = directory; Revision = revision; Files = new ReadOnlyDictionary<string, PluginFileSnapshot>(new Dictionary<string, PluginFileSnapshot>(files, StringComparer.OrdinalIgnoreCase)); }
    public string Directory { get; }
    public long Revision { get; }
    public IReadOnlyDictionary<string, PluginFileSnapshot> Files { get; }
}
/// <summary>Only the trusted pipeline can produce a validated snapshot; mutable manifest values are copied.</summary>
public sealed class PluginSnapshot
{
    private readonly PluginManifest _manifest;
    internal PluginSnapshot(PluginCandidate candidate, PluginManifest manifest, string contentVersion, string runtimeVersion, PluginRecoverySpec? recovery = null)
    { Candidate = candidate; _manifest = manifest; ContentVersion = contentVersion; RuntimeVersion = runtimeVersion; Recovery = recovery; }
    public PluginCandidate Candidate { get; }
    public string PluginId => _manifest.Id;
    public string Directory => Candidate.Directory;
    public long Revision => Candidate.Revision;
    public string ContentVersion { get; }
    public string RuntimeVersion { get; }
    public PluginRecoverySpec? Recovery { get; }
    public string? UiJson => Candidate.Files["ui.json"].Text;
    public LoadedScriptContent EntryCode => CheckpointJson.Loaded(_manifest.Entry, Candidate.Files[_manifest.Entry.Replace('\\', '/')].Text!);
    public PluginManifest Manifest => _manifest with { Permissions = _manifest.Permissions.ToList(),
        Configuration = _manifest.Configuration?.ToDictionary(p => p.Key, p => StateStore.CloneValue(p.Value)) };
}
public enum PluginUpdateStatus { Unchanged, UiApplied, RuntimeApplied, RuntimePending, Superseded, ValidationFailed }
