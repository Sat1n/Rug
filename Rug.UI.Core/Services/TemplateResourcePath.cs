#nullable enable
namespace Rug.UI.Core.Services;

internal static class TemplateResourcePath
{
    internal static bool IsInside(string root, string full) =>
        full.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static string ResolveInside(string root, string resource)
    {
        if (Path.IsPathRooted(resource) || resource.Contains(':') ||
            resource.Split('/', '\\').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new ArgumentException("Expected an installation-relative template resource.", nameof(resource));
        string full = Path.GetFullPath(Path.Combine(root, resource));
        if (!IsInside(root, full)) throw new InvalidDataException("Template resource is outside its installation.");
        for (string? parent = root; parent is not null; parent = Path.GetDirectoryName(parent))
            RejectReparsePoint(parent);
        RequireFile(full, root);
        return full;
    }

    internal static void RequireFile(string full, string? root)
    {
        if (!File.Exists(full)) throw new FileNotFoundException("Template image was not found.", full);
        if (root is null) return;
        for (string? part = full; part is not null && !part.Equals(root, StringComparison.OrdinalIgnoreCase);
             part = Path.GetDirectoryName(part))
            RejectReparsePoint(part);
    }

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Template path crosses a symbolic link or junction.");
    }
}
