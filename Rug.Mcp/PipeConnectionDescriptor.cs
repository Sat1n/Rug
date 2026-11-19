using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rug.Mcp;

// This endpoint and its bearer credential identify a grant. No scope data travels on the wire.
[SupportedOSPlatform("windows")]
internal sealed record PipeConnectionDescriptor(
    int Version, Guid HostInstanceId, Guid EndpointId, Guid ConnectionId, string Credential)
{
    internal const int CurrentVersion = 1;
    internal const int MaximumBytes = 16 * 1024;
    internal const int BufferSize = 4096;
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal string PipeName => PipeNameFor(EndpointId);
    internal static string PipeNameFor(Guid endpoint) => $"rug-mcp-{endpoint:N}";

    public override string ToString() => nameof(PipeConnectionDescriptor);

    internal static FileStream CreateProtectedFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Windows user identity unavailable.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(CheckLocalPath(path)).Create(FileMode.CreateNew,
            FileSystemRights.Write | FileSystemRights.Delete, FileShare.Read | FileShare.Delete, BufferSize,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose, security);
    }

    internal static async Task<PipeConnectionDescriptor> ReadFileAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(CheckLocalPath(path), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.Asynchronous);
        if (file.Length > MaximumBytes) throw new InvalidDataException("Descriptor exceeds limit.");
        var bytes = new byte[MaximumBytes + 1];
        var count = await file.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        if (count > MaximumBytes) throw new InvalidDataException("Descriptor exceeds limit.");
        return Parse(bytes.AsSpan(0, count));
    }

    private static string CheckLocalPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 4 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\' ||
            full.AsSpan(2).Contains(':') || new DriveInfo(full[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("Expected a local descriptor file.");
        var parents = new Stack<string>();
        for (var parent = Path.GetDirectoryName(full); parent is not null; parent = Path.GetDirectoryName(parent))
            parents.Push(parent);
        foreach (var parent in parents)
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Descriptor directory is a reparse point.");
        try
        {
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Descriptor is a reparse point.");
        }
        catch (FileNotFoundException) { } // CreateNew may be the caller.
        return full;
    }

    private static PipeConnectionDescriptor Parse(ReadOnlySpan<byte> bytes)
    {
        var descriptor = JsonSerializer.Deserialize<PipeConnectionDescriptor>(bytes, Json);
        if (descriptor is null || descriptor.Version != CurrentVersion || descriptor.HostInstanceId == Guid.Empty ||
            descriptor.EndpointId == Guid.Empty || descriptor.ConnectionId == Guid.Empty ||
            descriptor.Credential is not { Length: 64 } || !descriptor.Credential.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid connection descriptor.");
        return descriptor;
    }

    // Fixed v1 packet. Reading exactly this size leaves the subsequent MCP byte stream untouched.
    internal byte[] Handshake()
    {
        byte[] packet = new byte[81];
        packet[0] = CurrentVersion;
        HostInstanceId.TryWriteBytes(packet.AsSpan(1, 16));
        EndpointId.TryWriteBytes(packet.AsSpan(17, 16));
        ConnectionId.TryWriteBytes(packet.AsSpan(33, 16));
        Convert.FromHexString(Credential).CopyTo(packet, 49);
        return packet;
    }

    internal static NamedPipeServerStream CreatePipe(string name)
    {
        // CurrentUserOnly would replace a custom ACL. Apply its owner constraint at creation
        // alongside the exact user grant and the explicit network-logon denial.
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Windows user identity unavailable.");
        var owner = identity.Owner ?? throw new UnauthorizedAccessException("Windows owner identity unavailable.");
        var security = new PipeSecurity();
        security.SetOwner(owner);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, BufferSize, BufferSize, security);
    }

    internal static bool IsSameUserAndOwner(NamedPipeServerStream pipe)
    {
        using var host = WindowsIdentity.GetCurrent();
        bool matches = false;
        pipe.RunAsClient(() =>
        {
            using var client = WindowsIdentity.GetCurrent(ifImpersonating: true);
            matches = host.User is { } user && host.Owner is { } owner &&
                user == client?.User && owner == client?.Owner;
        });
        return matches;
    }
}
