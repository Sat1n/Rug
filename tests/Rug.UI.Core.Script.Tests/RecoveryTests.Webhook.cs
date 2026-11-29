#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rug.UI.Core.Abstractions;
using Rug.UI.Core.Models;
using Rug.UI.Core.Services;

internal static partial class RecoveryTests
{
    /// <summary>Admission used when a test drives one sink directly, outside a dispatcher.
    /// The dispatcher-backed paths use its synchronous close boundary instead.</summary>
    private static readonly INotificationAdmission Admitted = new AlwaysAdmitted();

    private sealed class AlwaysAdmitted : INotificationAdmission
    {
        public bool TryAdmit() => true;
    }
    public static async Task RunWebhookAsync()
    {
        await WebhookConfigurationAsync();
        await WebhookTransportFailureAsync();
        await WebhookSuccessAsync();
        await WebhookDuplicateAsync();
        await WebhookRejectedAsync();
        await WebhookRedirectAsync();
        await WebhookTimeoutAsync();
        await WebhookFaultedNullAsync();
        await WebhookSummaryInjectionAsync();
        await WebhookHttpsValidAsync();
        await WebhookHttpsUntrustedAsync();
        await WebhookStopAndShutdownAsync();
        Console.WriteLine("4C-02A webhook PASS: HTTPS/loopback policy, transport failure, incident-bound POST, duplicate suppression, non-2xx, redirect non-follow, timeout, null Faulted identity, summary allowlist, TLS valid/untrusted, task Stop and host cancellation");
    }

    private static async Task WebhookConfigurationAsync()
    {
        Throws<ArgumentException>(() => new WebhookNotificationSink(new Uri("http://example.com/hook")),
            "non-loopback HTTP endpoint was accepted");
        Throws<ArgumentException>(() => new WebhookNotificationSink(new Uri("http://127.0.0.1:9/hook")),
            "loopback HTTP endpoint was accepted without the test switch");
        Throws<ArgumentException>(() => new WebhookNotificationSink(new Uri("http://192.168.1.1/hook"),
            new WebhookOptions(TimeSpan.FromSeconds(1)), allowInsecureLoopback: true),
            "non-loopback HTTP endpoint was accepted with the test switch");
        Throws<ArgumentException>(() => new WebhookNotificationSink(new Uri("https://user:pass@example.com/hook")),
            "embedded endpoint credentials were accepted");
        Throws<ArgumentException>(() => new WebhookNotificationSink(new Uri("ftp://example.com/hook")),
            "non-HTTP endpoint was accepted");
        Throws<ArgumentException>(() => new WebhookNotificationSink(new Uri("https://example.com/hook"),
            new WebhookOptions(TimeSpan.Zero)), "zero request timeout was accepted");
        await using (var sink = new WebhookNotificationSink(new Uri("http://127.0.0.1:9/hook"),
            new WebhookOptions(TimeSpan.FromSeconds(1)), allowInsecureLoopback: true)) { }
        await using (var sink = new WebhookNotificationSink(new Uri("https://example.com/hook"))) { }
        Check(true, "webhook configuration policy");
    }

    private static async Task WebhookTransportFailureAsync()
    {
        await using var receiver = new HttpReceiver { Abort = true };
        var logger = new CaptureLogger<WebhookNotificationSink>();
        await using var sink = new WebhookNotificationSink(receiver.Endpoint(),
            new WebhookOptions(TimeSpan.FromSeconds(2)), allowInsecureLoopback: true, logger);
        var notification = new NotificationEvent(NotificationEvent.CurrentVersion, NotificationKind.Faulted,
            NotificationChannels.Host, null, "recovery", Guid.NewGuid(), 1, null,
            NotificationReasonCodes.Faulted, NotificationSummaries.Faulted, DateTimeOffset.UtcNow);
        try { await sink.DeliverAsync(notification, Admitted, CancellationToken.None); }
        catch (HttpRequestException) { }
        Check(receiver.RequestCount == 1, "transport failure request count");
        Check(sink.Snapshot.TransportFailed == 1 &&
            sink.Snapshot.LastOutcome == WebhookDeliveryOutcome.TransportFailed &&
            sink.Snapshot.LastHttpStatus is null, "transport failure diagnostics");
        Check(sink.Snapshot.Attempted == 1, "transport failure was retried");
        Check(!string.Join("\n", logger.Messages).Contains("127.0.0.1", StringComparison.Ordinal),
            "transport failure log leaked the endpoint");
    }

    private static async Task WebhookSuccessAsync()
    {
        await using var receiver = new HttpReceiver();
        var (sink, dispatcher, logger) = CreateWebhook(receiver);
        await using var ownedSink = sink;
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1);
        Check(await receiver.WaitForRequestsAsync(1, TimeSpan.FromSeconds(2)), "webhook request was not received");

        Request request = receiver.Requests.Single();
        using var body = JsonDocument.Parse(request.Body);
        JsonElement root = body.RootElement;
        CheckPayloadFields(root);
        Guid incident = c.RecoveryIncidentId ?? throw new Exception("real archive did not issue an incident id");
        Check(request.Method == "POST" && request.Path == "/hook", "webhook method/path");
        Check(request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true,
            "webhook content type");
        Check(root.GetProperty("version").GetInt32() == NotificationEvent.CurrentVersion, "webhook version");
        Check(root.GetProperty("type").GetString() == "anomaly.awaiting_human", "webhook type");
        Check(root.GetProperty("incidentId").GetGuid() == incident, "webhook incident did not match the run");
        Check(root.GetProperty("reasonCode").GetString() == NotificationReasonCodes.AwaitingHuman, "webhook reason");
        Check(root.GetProperty("summary").GetString() == NotificationSummaries.AwaitingHuman, "webhook summary");
        string occurredAt = root.GetProperty("occurredAt").GetString() ?? "";
        Check(occurredAt.EndsWith("Z", StringComparison.Ordinal) &&
            DateTimeOffset.TryParse(occurredAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
            "webhook time is not UTC ISO-8601");

        string recordPath = Directory.GetFiles(Path.Combine(f.Root, "incidents"), "*.json").Single();
        using (JsonDocument record = JsonDocument.Parse(await File.ReadAllTextAsync(recordPath)))
            Check(record.RootElement.GetProperty("incidentId").GetGuid() == incident,
                "webhook incident does not match the archive record");
        await Until(() => dispatcher.Snapshot.Delivered == 1 && sink.Snapshot.Succeeded == 1);
        Check(sink.Snapshot.Attempted == 1 && sink.Snapshot.LastIncidentId == incident,
            "webhook success diagnostics");
        Check(receiver.RequestCount == 1, "webhook sent more than once");
        string logs = string.Join("\n", logger.Messages);
        Check(!logs.Contains("127.0.0.1", StringComparison.Ordinal) &&
            !logs.Contains("http://", StringComparison.Ordinal) &&
            !logs.Contains("Recovery is awaiting", StringComparison.Ordinal),
            "webhook log leaked the endpoint or payload");
        await f.Scheduler.DisposeAsync();
    }

    private static async Task WebhookDuplicateAsync()
    {
        await using var receiver = new HttpReceiver();
        var (sink, dispatcher, _) = CreateWebhook(receiver);
        await using var ownedSink = sink;
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1 &&
            dispatcher.Snapshot.Delivered == 1);
        using var registration = f.Registry.Register(f.Installation, "controlled-ready", new Validator { Valid = false });
        await f.Verify(c);
        await Until(() => dispatcher.Snapshot.Duplicate == 1);
        await Task.Delay(200);
        Check(receiver.RequestCount == 1 && sink.Snapshot.Attempted == 1, "duplicate webhook was sent twice");
        await f.Scheduler.DisposeAsync();
    }

    private static async Task WebhookRejectedAsync()
    {
        await using var receiver = new HttpReceiver { StatusCode = 500, ResponseBody = "secret-response-body" };
        var (sink, dispatcher, logger) = CreateWebhook(receiver);
        await using var ownedSink = sink;
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1 &&
            sink.Snapshot.HttpRejected == 1 && dispatcher.Snapshot.Failed == 1 &&
            dispatcher.Snapshot.LastFailureType == "WebhookRejectedException");
        Check(sink.Snapshot.LastOutcome == WebhookDeliveryOutcome.HttpRejected &&
            sink.Snapshot.LastHttpStatus == 500, "webhook rejection diagnostics");
        Check(dispatcher.Snapshot.Delivered == 0 && dispatcher.Snapshot.LastFailureType == "WebhookRejectedException",
            $"webhook rejection was treated as delivery: delivered={dispatcher.Snapshot.Delivered} " +
            $"failed={dispatcher.Snapshot.Failed} last={dispatcher.Snapshot.LastFailureType}");
        await Task.Delay(250);
        Check(receiver.RequestCount == 1 && sink.Snapshot.Attempted == 1, "webhook rejection was retried");
        Check(!string.Join("\n", logger.Messages).Contains("secret-response-body", StringComparison.Ordinal),
            "webhook log leaked the response body");
        await f.Scheduler.DisposeAsync();
    }

    private static async Task WebhookRedirectAsync()
    {
        await using var target = new HttpReceiver();
        await using var receiver = new HttpReceiver
        {
            StatusCode = 302,
            RedirectLocation = target.Endpoint("/target").ToString()
        };
        var (sink, dispatcher, _) = CreateWebhook(receiver);
        await using var ownedSink = sink;
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1 &&
            sink.Snapshot.HttpRejected == 1);
        await Task.Delay(250);
        Check(sink.Snapshot.LastHttpStatus == 302, "redirect was not classified as a rejection");
        Check(target.RequestCount == 0, "webhook followed a redirect");
        Check(dispatcher.Snapshot.Failed == 1, "redirect did not fail the delivery");
        await f.Scheduler.DisposeAsync();
    }

    private static async Task WebhookTimeoutAsync()
    {
        await using var receiver = new HttpReceiver { Hold = true };
        var (sink, dispatcher, _) = CreateWebhook(receiver, TimeSpan.FromMilliseconds(200));
        await using var ownedSink = sink;
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1 &&
            sink.Snapshot.TimedOut == 1 && dispatcher.Snapshot.Failed == 1 &&
            dispatcher.Snapshot.LastFailureType == "TimeoutException");
        Check(sink.Snapshot.LastOutcome == WebhookDeliveryOutcome.TimedOut &&
            sink.Snapshot.LastHttpStatus is null && sink.Snapshot.RequestTimeout == TimeSpan.FromMilliseconds(200),
            "webhook timeout diagnostics");
        Check(dispatcher.Snapshot.Delivered == 0 && dispatcher.Snapshot.LastFailureType == "TimeoutException",
            "webhook timeout was treated as delivery");
        await Task.Delay(200);
        Check(receiver.RequestCount == 1 && sink.Snapshot.Attempted == 1, "webhook timeout was retried");
        receiver.Release.TrySetResult();
        await f.Scheduler.DisposeAsync();
    }

    private static async Task WebhookFaultedNullAsync()
    {
        await using var receiver = new HttpReceiver();
        var (sink, dispatcher, _) = CreateWebhook(receiver);
        await using var ownedSink = sink;
        var faulted = new NotificationEvent(NotificationEvent.CurrentVersion, NotificationKind.Faulted,
            NotificationChannels.Host, null, "recovery", Guid.NewGuid(), 1, null,
            NotificationReasonCodes.Faulted, NotificationSummaries.Faulted, DateTimeOffset.UtcNow);
        Check(dispatcher.Publish(faulted) is { Outcome: NotificationPublishOutcome.Enqueued }, "faulted webhook enqueue");
        await Until(() => receiver.RequestCount == 1 && sink.Snapshot.Succeeded == 1);
        Request request = receiver.Requests.Single();
        using var body = JsonDocument.Parse(request.Body);
        JsonElement root = body.RootElement;
        CheckPayloadFields(root);
        Check(root.GetProperty("type").GetString() == "run.faulted", "faulted webhook type");
        Check(root.GetProperty("incidentId").ValueKind == JsonValueKind.Null, "faulted webhook incident was not null");
        Check(root.GetProperty("reasonCode").GetString() == NotificationReasonCodes.Faulted, "faulted webhook reason");
        Check(sink.Snapshot.LastIncidentId is null, "faulted webhook diagnostics");
        await dispatcher.CloseAsync();
    }

    private static async Task WebhookHttpsValidAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate };
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, presented, _, _) => presented is not null &&
                    presented.GetCertHash(HashAlgorithmName.SHA256)
                        .SequenceEqual(certificate.GetCertHash(HashAlgorithmName.SHA256))
            }
        };
        var logger = new CaptureLogger<WebhookNotificationSink>();
        await using var sink = new WebhookNotificationSink(receiver.Endpoint(),
            new WebhookOptions(TimeSpan.FromSeconds(5)), allowInsecureLoopback: false, logger, handler);
        var notification = new NotificationEvent(NotificationEvent.CurrentVersion, NotificationKind.AnomalyAwaitingHuman,
            NotificationChannels.Host, Guid.NewGuid(), "recovery", Guid.NewGuid(), 1, null,
            NotificationReasonCodes.AwaitingHuman, NotificationSummaries.AwaitingHuman, DateTimeOffset.UtcNow);
        try { await sink.DeliverAsync(notification, Admitted, CancellationToken.None); }
        catch (Exception error) { throw new Exception($"valid test certificate path failed: {receiver.LastError ?? error}"); }
        await Until(() => receiver.RequestCount == 1);
        Check(receiver.IsHttps && sink.Snapshot.Succeeded == 1 && sink.Snapshot.LastHttpStatus == 200,
            $"valid test certificate path failed: {receiver.LastError}");
        using var body = JsonDocument.Parse(receiver.Requests.Single().Body);
        Check(body.RootElement.GetProperty("incidentId").GetGuid() == notification.IncidentId,
            "HTTPS webhook body did not carry the incident");
    }

    private static async Task WebhookHttpsUntrustedAsync()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        await using var receiver = new HttpReceiver { Certificate = certificate };
        var logger = new CaptureLogger<WebhookNotificationSink>();
        await using var sink = new WebhookNotificationSink(receiver.Endpoint(),
            new WebhookOptions(TimeSpan.FromSeconds(2)), logger);
        var notification = new NotificationEvent(NotificationEvent.CurrentVersion, NotificationKind.Faulted,
            NotificationChannels.Host, null, "recovery", Guid.NewGuid(), 1, null,
            NotificationReasonCodes.Faulted, NotificationSummaries.Faulted, DateTimeOffset.UtcNow);
        try { await sink.DeliverAsync(notification, Admitted, CancellationToken.None); }
        catch (HttpRequestException) { }
        Check(sink.Snapshot.TransportFailed == 1 && sink.Snapshot.LastOutcome == WebhookDeliveryOutcome.TransportFailed,
            "untrusted certificate was accepted or misclassified");
        Check(receiver.RequestCount == 0, "untrusted certificate reached the HTTP request");
        Check(!string.Join("\n", logger.Messages).Contains("https://", StringComparison.Ordinal),
            "TLS failure log leaked the endpoint");
    }

    private static X509Certificate2 CreateTestCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Windows SslStream cannot use the ephemeral key returned by CreateSelfSigned, so round-trip
        // through PKCS#12. LoadPkcs12 replaces the obsolete X509Certificate2(byte[], ...) constructor.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), "",
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    private static async Task WebhookSummaryInjectionAsync()
    {
        await using var receiver = new HttpReceiver();
        var (sink, dispatcher, logger) = CreateWebhook(receiver);
        await using var ownedSink = sink;
        const string leaked = @"C:\secret\incident.png";
        var injected = new NotificationEvent(NotificationEvent.CurrentVersion, NotificationKind.AnomalyAwaitingHuman,
            NotificationChannels.Host, Guid.NewGuid(), "recovery", Guid.NewGuid(), 1, null,
            NotificationReasonCodes.AwaitingHuman, "Incident at " + leaked, DateTimeOffset.UtcNow);
        Check(dispatcher.Publish(injected) is { Outcome: NotificationPublishOutcome.Enqueued },
            "summary injection enqueue");
        await Until(() => sink.Snapshot.Invalid == 1 || receiver.RequestCount > 0);
        Check(sink.Snapshot.Invalid == 1 && receiver.RequestCount == 0,
            "webhook sent an arbitrary summary");
        await Until(() => dispatcher.Snapshot.Failed == 1 &&
            dispatcher.Snapshot.LastFailureType == "InvalidOperationException");
        Check(sink.Snapshot.Attempted == 1 && sink.Snapshot.LastIncidentId == injected.IncidentId,
            "summary injection diagnostics");
        string logs = string.Join("\n", logger.Messages);
        Check(!logs.Contains("secret", StringComparison.Ordinal) &&
            !logs.Contains("incident.png", StringComparison.Ordinal),
            "webhook log leaked the injected summary");
        await dispatcher.CloseAsync();
    }

    private static async Task WebhookStopAndShutdownAsync()
    {
        await using var receiver = new HttpReceiver { Hold = true };
        var (sink, dispatcher, _) = CreateWebhook(receiver, TimeSpan.FromSeconds(30));
        await using var ownedSink = sink;
        await using var f = await Fixture.CreateAsync(Script(true), realArchive: true, notifications: dispatcher);
        var c = await f.StartAsync();
        await Until(() => c.TaskStatus == AutomationTaskStatus.AwaitingHuman && receiver.RequestCount == 1);
        var queued = new NotificationEvent(NotificationEvent.CurrentVersion, NotificationKind.AnomalyAwaitingHuman,
            NotificationChannels.Host, Guid.NewGuid(), "recovery", Guid.NewGuid(), 1, null,
            NotificationReasonCodes.AwaitingHuman, NotificationSummaries.AwaitingHuman, DateTimeOffset.UtcNow);
        Check(dispatcher.Publish(queued) is { Outcome: NotificationPublishOutcome.Enqueued }, "queued webhook enqueue");

        var watch = Stopwatch.StartNew();
        await Bound(f.Scheduler.StopTaskAsync(c.InstanceId));
        watch.Stop();
        Check(watch.Elapsed < TimeSpan.FromSeconds(2) && c.TaskStatus == AutomationTaskStatus.Stopped,
            "task Stop waited for the webhook response");

        await Bound(f.Scheduler.DisposeAsync().AsTask());
        await Until(() => sink.Snapshot.HostCancelled == 1);
        await Until(() => dispatcher.Snapshot.ClosingCancelled >= 1);
        Check(dispatcher.Snapshot.ShutdownTimedOut == 0, "webhook host cancellation exceeded the shutdown budget");
        Check(receiver.RequestCount == 1, "queued webhook started after host close");
        receiver.Release.TrySetResult();
    }

    private static void CheckPayloadFields(JsonElement root)
    {
        string[] fields = root.EnumerateObject().Select(p => p.Name).ToArray();
        string[] expected = ["version", "type", "incidentId", "reasonCode", "summary", "occurredAt"];
        Check(fields.Length == expected.Length && fields.OrderBy(x => x).SequenceEqual(expected.OrderBy(x => x)),
            "webhook payload fields changed");
    }

    private static (WebhookNotificationSink Sink, NotificationDispatcher Dispatcher,
        CaptureLogger<WebhookNotificationSink> Logger) CreateWebhook(HttpReceiver receiver, TimeSpan? timeout = null)
    {
        var logger = new CaptureLogger<WebhookNotificationSink>();
        var sink = new WebhookNotificationSink(receiver.Endpoint(),
            new WebhookOptions(timeout ?? TimeSpan.FromSeconds(2)), allowInsecureLoopback: true, logger);
        var dispatcher = new NotificationDispatcher(sink,
            new NotificationOptions(8, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(2)));
        return (sink, dispatcher, logger);
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception(message);
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        private readonly List<string> _messages = [];
        public IReadOnlyList<string> Messages { get { lock (_messages) return _messages.ToArray(); } }
        public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_messages) _messages.Add(formatter(state, exception));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed record Request(string Method, string Path, string? ContentType, string Body,
        IReadOnlyDictionary<string, string> Headers);

    /// <summary>Isolated loopback HTTP receiver; test-only, never part of production composition.</summary>
    private sealed class HttpReceiver : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();
        private readonly List<Request> _requests = [];
        private readonly List<Task> _handlers = [];
        private readonly Task _accept;
        public readonly TaskCompletionSource Release = Signal();

        public int StatusCode { get; init; } = 200;
        public Func<int, (int Status, string? RetryAfter)>? Respond { get; init; }
        public string? RedirectLocation { get; init; }
        public string? ResponseBody { get; init; }
        public bool Hold { get; init; }
        public int? HoldAttempt { get; init; }
        public bool Abort { get; init; }
        public TimeSpan Delay { get; init; }
        public X509Certificate2? Certificate { get; init; }
        public bool IsHttps => Certificate is not null;
        public Exception? LastError { get; private set; }
        public int Port { get; }

        public HttpReceiver()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accept = AcceptAsync();
        }

        public Uri Endpoint(string path = "/hook") =>
            new($"{(Certificate is null ? "http" : "https")}://127.0.0.1:{Port}{path}");
        public int RequestCount { get { lock (_gate) return _requests.Count; } }
        public Request[] Requests { get { lock (_gate) return _requests.ToArray(); } }

        public async Task<bool> WaitForRequestsAsync(int count, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (RequestCount < count && watch.Elapsed < timeout) await Task.Delay(10);
            return RequestCount >= count;
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }
                Task handler = HandleAsync(client);
                lock (_gate) _handlers.Add(handler);
                _ = handler.ContinueWith(_ => { lock (_gate) _handlers.Remove(handler); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                    System.Threading.Tasks.TaskScheduler.Default);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    NetworkStream network = client.GetStream();
                    if (Certificate is not null)
                    {
                        var ssl = new SslStream(network, leaveInnerStreamOpen: false);
                        try
                        {
                            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                            { ServerCertificate = Certificate }, _stop.Token);
                        }
                        catch { ssl.Dispose(); throw; }
                        using (ssl) await HandleHttpAsync(ssl);
                        return;
                    }
                    using (network) await HandleHttpAsync(network);
                }
            }
            catch (OperationCanceledException) { }
            catch (AuthenticationException error) { LastError = error; }
            catch (IOException error) { LastError = error; }
            catch (SocketException error) { LastError = error; }
            catch (ObjectDisposedException error) { LastError = error; }
            catch (Exception error) { LastError = error; }
        }

        private async Task HandleHttpAsync(Stream stream)
        {
                byte[]? headerBytes = await ReadHeadersAsync(stream, _stop.Token);
                if (headerBytes is null) return;
                string headerText = Encoding.ASCII.GetString(headerBytes, 0, headerBytes.Length - 4);
                string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
                if (lines.Length == 0) return;
                string[] requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2) return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0) headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }
                int contentLength = headers.TryGetValue("Content-Length", out string? lengthText) &&
                    int.TryParse(lengthText, out int parsed) ? parsed : 0;
                if (contentLength is < 0 or > 1_048_576) return;
                byte[] bodyBytes = new byte[contentLength];
                int offset = 0;
                while (offset < bodyBytes.Length)
                {
                    int read = await stream.ReadAsync(bodyBytes.AsMemory(offset), _stop.Token);
                    if (read == 0) return;
                    offset += read;
                }
                int attempt;
                lock (_gate)
                {
                    _requests.Add(new Request(requestLine[0], requestLine[1],
                        headers.GetValueOrDefault("Content-Type"), Encoding.UTF8.GetString(bodyBytes), headers));
                    attempt = _requests.Count;
                }
                if (Abort) return;

                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, _stop.Token);
                if (Hold || HoldAttempt == attempt) await Release.Task.WaitAsync(_stop.Token);
                if (_stop.IsCancellationRequested) return;

                byte[] responseBody = Encoding.UTF8.GetBytes(ResponseBody ?? "");
                var (status, retryAfter) = Respond?.Invoke(attempt) ?? (StatusCode, null);
                string reason = status switch
                {
                    200 => "OK", 204 => "No Content", 302 => "Found", 400 => "Bad Request",
                    500 => "Internal Server Error", _ => "Status"
                };
                var response = new StringBuilder();
                response.Append($"HTTP/1.1 {status} {reason}\r\n");
                if (retryAfter is not null) response.Append($"Retry-After: {retryAfter}\r\n");
                response.Append($"Content-Length: {responseBody.Length}\r\n");
                response.Append("Connection: close\r\n");
                if (RedirectLocation is { } location) response.Append($"Location: {location}\r\n");
                if (responseBody.Length > 0) response.Append("Content-Type: text/plain; charset=utf-8\r\n");
                response.Append("\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response.ToString()).AsMemory(), _stop.Token);
                if (responseBody.Length > 0)
                    await stream.WriteAsync(responseBody.AsMemory(), _stop.Token);
                await stream.FlushAsync(_stop.Token);
        }

        private static async Task<byte[]?> ReadHeadersAsync(Stream stream, CancellationToken token)
        {
            var bytes = new List<byte>(512);
            int state = 0;
            var one = new byte[1];
            while (state < 4)
            {
                int read = await stream.ReadAsync(one.AsMemory(0, 1), token);
                if (read == 0) return null;
                byte value = one[0];
                bytes.Add(value);
                state = value switch
                {
                    (byte)'\r' when state is 0 or 2 => state + 1,
                    (byte)'\n' when state is 1 or 3 => state + 1,
                    (byte)'\r' => 1,
                    _ => 0
                };
            }
            return bytes.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            _stop.Cancel();
            _listener.Stop();
            try { await _accept; } catch (Exception) { }
            Task[] handlers;
            lock (_gate) handlers = _handlers.ToArray();
            bool completed = true;
            if (handlers.Length != 0)
            {
                try { await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception) { completed = false; }
            }
            if (completed) _stop.Dispose();
        }
    }
}
