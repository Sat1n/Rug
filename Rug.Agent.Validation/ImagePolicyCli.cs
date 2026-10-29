using System.Text.Json;
using System.Text.Json.Serialization;
using Rug.Agent;
using Rug.UI.Core.Models;
namespace Rug.Agent.Validation;
internal static class ImagePolicyCli
{
    internal static int Run(string[] args)
    {
        try
        {
            var values = new Dictionary<string,string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--show-image-policy") continue;
                if (args[i] is not ("--image-config" or "--provider" or "--model") || i+1 >= args.Length ||
                    !values.TryAdd(args[i], args[++i])) throw new ArgumentException();
            }
            var catalog = new VlmImagePolicyCatalog(VlmImageConfiguration.Load(values["--image-config"]));
            var p = catalog.Select(values["--provider"], values["--model"]);
            Console.WriteLine(JsonSerializer.Serialize(p, new JsonSerializerOptions { WriteIndented = true,
                Converters = { new JsonStringEnumConverter() } }));
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or KeyNotFoundException or IOException or JsonException or NotSupportedException or VlmImageBudgetException or UnauthorizedAccessException)
        { Console.Error.WriteLine("Image policy configuration rejected: " + e.GetType().Name); return 2; }
    }
}
