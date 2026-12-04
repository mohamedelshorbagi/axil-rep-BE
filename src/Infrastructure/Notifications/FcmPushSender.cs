using AxilRep.Application.Notifications;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;

namespace AxilRep.Infrastructure.Notifications;

/// <summary>Per-company FCM settings, from the "Push:Fcm" configuration section. Secrets come from the deployment, never from source.</summary>
public sealed class FcmOptions
{
    public const string SectionName = "Push:Fcm";

    /// <summary>Path to the service-account JSON file. Use this or CredentialsJson.</summary>
    public string? CredentialsPath { get; set; }

    /// <summary>The service-account JSON itself (for platforms that inject secrets as values).</summary>
    public string? CredentialsJson { get; set; }
}

/// <summary>The one call we need from FCM, behind an interface so the adapter's error handling can be tested without Google.</summary>
public interface IFcmGateway
{
    Task SendAsync(string token, string title, string body, CancellationToken ct);
}

public sealed class FirebaseFcmGateway : IFcmGateway
{
    private readonly FirebaseMessaging _messaging;

    public FirebaseFcmGateway(FcmOptions options)
    {
        GoogleCredential credential;
        if (!string.IsNullOrWhiteSpace(options.CredentialsJson))
            credential = CredentialFactory.FromJson<ServiceAccountCredential>(options.CredentialsJson).ToGoogleCredential();
        else if (!string.IsNullOrWhiteSpace(options.CredentialsPath))
            credential = CredentialFactory.FromFile<ServiceAccountCredential>(options.CredentialsPath).ToGoogleCredential();
        else
            throw new InvalidOperationException("Push:Provider is fcm but neither Push:Fcm:CredentialsPath nor Push:Fcm:CredentialsJson is set.");

        var app = FirebaseApp.GetInstance("axilrep") ?? FirebaseApp.Create(new AppOptions { Credential = credential }, "axilrep");
        _messaging = FirebaseMessaging.GetMessaging(app);
    }

    // Clients (Flutter and web) hand us FCM registration tokens, so Message.Token is the right field.
    // The library marks it obsolete in favour of Fid (a different identifier: the Firebase installation id).
#pragma warning disable CS0618
    public async Task SendAsync(string token, string title, string body, CancellationToken ct) =>
        await _messaging.SendAsync(new Message { Token = token, Notification = new Notification { Title = title, Body = body } }, ct);
#pragma warning restore CS0618
}

/// <summary>Real push provider. Selected with Push:Provider = fcm.</summary>
public sealed class FcmPushSender(IFcmGateway gateway) : IPushSender
{
    public string ProviderName => "fcm";

    public async Task<PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default)
    {
        try
        {
            await gateway.SendAsync(token, title, body, ct);
            return new PushResult(true, null);
        }
        catch (FirebaseMessagingException ex)
        {
            var invalid = ex.MessagingErrorCode is MessagingErrorCode.Unregistered or MessagingErrorCode.InvalidArgument;
            return new PushResult(false, $"{ex.MessagingErrorCode}: {ex.Message}", invalid);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PushResult(false, ex.Message);
        }
    }
}
