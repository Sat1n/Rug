using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rug.UI.Core.Models;

namespace Rug.UI.Helpers;

internal static class UiActionAudit
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("RUG_UI_ACTION_DIAGNOSTICS") == "1";

    public static string? Installation(PluginInstallation? installation) => Enabled && installation is not null
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(installation.Directory))) : null;

    public static void Write(Guid operationId, string action, string phase, InspectionIdentity? run = null,
        Guid? connectionId = null, string? installation = null, string? result = null)
    {
        if (!Enabled) return;
        try
        {
            Console.WriteLine("ui-action " + JsonSerializer.Serialize(new
            {
                operationId, action, phase, run, connectionId, installation, result
            }));
        }
        catch (IOException) { }
    }
}
