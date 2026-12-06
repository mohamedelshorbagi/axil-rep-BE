using AxilRep.Application.Sms;
using AxilRep.Domain.Notifications;
using AxilRep.Domain.Sms;

namespace AxilRep.Application.Notifications;

public sealed record NotifyRequest(
    Guid UserId, string EventType, IReadOnlyDictionary<string, string> Args,
    string Locale = "en", string? RefType = null, Guid? RefId = null,
    string? SmsPhone = null, Guid? PharmacyId = null);

public sealed record NotifyResult(Notification Notification, int PushSent, int PushFailed, SmsMessage? Sms, IReadOnlyList<string> PushErrors);

/// <summary>Writes the in-app notification, pushes to the user's devices and, when asked, sends an SMS through the separate SMS service.</summary>
public sealed class NotificationService(
    INotificationStore store, IPushSender push, SmsService sms, TimeProvider clock, IPharmacySmsSwitchStore? switches = null)
{
    public async Task<NotifyResult> NotifyAsync(NotifyRequest r, CancellationToken ct = default)
    {
        if (!NotificationTemplates.All.TryGetValue(r.EventType, out var t))
            throw new ArgumentException($"Unknown notification event '{r.EventType}'.", nameof(r));
        var ar = r.Locale == "ar";

        var notification = new Notification
        {
            UserId = r.UserId,
            EventType = r.EventType,
            TitleEn = NotificationTemplates.Render(t.TitleEn, r.Args),
            TitleAr = NotificationTemplates.Render(t.TitleAr, r.Args),
            BodyEn = NotificationTemplates.Render(t.BodyEn, r.Args),
            BodyAr = NotificationTemplates.Render(t.BodyAr, r.Args),
            RefType = r.RefType,
            RefId = r.RefId,
            CreatedAt = clock.GetUtcNow()
        };
        await store.AddAsync(notification, ct);

        int sent = 0, failed = 0;
        var pushErrors = new List<string>();
        foreach (var d in await store.ListDeviceTokensAsync(r.UserId, ct))
        {
            PushResult result;
            try
            {
                result = await push.SendAsync(d.Platform, d.Token, ar ? notification.TitleAr : notification.TitleEn,
                    ar ? notification.BodyAr : notification.BodyEn, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new PushResult(false, ex.Message);
            }
            if (result.Success) sent++;
            else
            {
                failed++;
                pushErrors.Add($"{d.Id}: {result.Error}");
                if (result.TokenInvalid) await store.RemoveDeviceTokenAsync(r.UserId, d.Token, ct);
            }
        }

        SmsMessage? smsMessage = null;
        if (!string.IsNullOrWhiteSpace(r.SmsPhone) && await SmsAllowedAsync(r, ct))
        {
            smsMessage = await sms.SendAsync(new SmsMessage
            {
                RecipientPhone = r.SmsPhone,
                UserId = r.UserId,
                PharmacyId = r.PharmacyId,
                EventType = r.EventType,
                Language = ar ? "ar" : "en",
                Body = NotificationTemplates.Render(ar ? t.SmsAr : t.SmsEn, r.Args),
                CreatedAt = clock.GetUtcNow()
            }, ct);
        }

        return new NotifyResult(notification, sent, failed, smsMessage, pushErrors);
    }

    /// <summary>A pharmacy can turn off the SMS of some events; when its switches cannot be read the SMS is still sent, because a lost message is worse than an extra one.</summary>
    private async Task<bool> SmsAllowedAsync(NotifyRequest r, CancellationToken ct)
    {
        if (switches is null || r.PharmacyId is null) return true;
        try
        {
            var s = await switches.GetAsync(r.PharmacyId.Value, ct);
            return s is null || SmsSwitchRules.Allows(r.EventType, s);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
    }
}
