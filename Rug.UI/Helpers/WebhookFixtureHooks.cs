// Compiled only into the isolated acceptance build (WebhookFixtureTrust=true). The
// production application contains no code that reads a test certificate pin.
#if WEBHOOK_FIXTURE_TRUST
using System.Globalization;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using Microsoft.Extensions.Logging;
using Rug.UI.Core.Models;

namespace Rug.UI.Helpers;

/// <summary>Isolated acceptance fixture hooks for the real host composition. Both environment
/// variables are unset in production, so this returns null and the shared entry keeps default TLS
/// validation and immediate resource release.</summary>
internal static class WebhookFixtureHooks
{
    /// <summary>SHA-256 certificate hash (64 hex characters) of exactly one test certificate. The
    /// shared entry consults the pinned handler for loopback HTTPS destinations only.</summary>
    public const string CertificateVariable = "RUG_WEBHOOK_TEST_CERT_SHA256";

    /// <summary>Milliseconds a sink release is held before disposal, so an old generation stays in
    /// the draining state. Bounded to one minute; it never runs on a budgeted path.</summary>
    public const string ReleaseDelayVariable = "RUG_WEBHOOK_TEST_RELEASE_DELAY_MS";

    private const int MaximumDelayMilliseconds = 60_000;

    public static HostNotificationHooks? FromEnvironment(ILogger logger)
    {
        byte[]? pin = ReadPin(logger);
        int? delay = ReadDelay(logger);
        if (pin is null && delay is null) return null;
        return new HostNotificationHooks(
            HandlerFactory: pin is null ? null : _ => Pin(pin),
            BeforeSinkRelease: delay is null ? null : async token => await Task.Delay(delay.Value, token));
    }

    /// <summary>The handler accepts exactly the pinned certificate and nothing else.</summary>
    private static SocketsHttpHandler Pin(byte[] hash) => new()
    {
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, presented, _, _) => presented is not null &&
                presented.GetCertHash(HashAlgorithmName.SHA256).AsSpan().SequenceEqual(hash)
        }
    };

    private static byte[]? ReadPin(ILogger logger)
    {
        string? value = Environment.GetEnvironmentVariable(CertificateVariable);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length != 64 || value.AsSpan().IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0)
        {
            // The value itself is never logged.
            logger.LogWarning("Webhook fixture certificate pin is malformed and is ignored.");
            return null;
        }
        return Convert.FromHexString(value);
    }

    private static int? ReadDelay(ILogger logger)
    {
        string? value = Environment.GetEnvironmentVariable(ReleaseDelayVariable);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int delay) ||
            delay is < 0 or > MaximumDelayMilliseconds)
        {
            logger.LogWarning("Webhook fixture release delay is malformed and is ignored.");
            return null;
        }
        return delay;
    }
}
#endif
