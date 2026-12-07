using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Notifications;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Offers;

public static class OfferChannel { public const string Push = "push", PushSms = "push_sms"; }
public sealed record OfferCaller(Guid UserId, bool CanManage, IReadOnlyList<string> Scopes);
public sealed record OfferInput(string? TitleEn, string? TitleAr, string? BodyEn, string? BodyAr, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string? Channel, Guid? AreaId);
public sealed record OfferView(Guid Id, string TitleEn, string TitleAr, string? BodyEn, string? BodyAr, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Channel, Guid? AreaId,
    int? SmsEstimatedCount, decimal? SmsEstimatedCost, string Status, DateTimeOffset? SentAt, DateTimeOffset CreatedAt);
public sealed record OfferRecipient(Guid PharmacyId, Guid UserId, string Locale, string? Phone);
public sealed record OfferPreview(int Recipients, int SmsCount, decimal SmsCostPerMessage, decimal SmsEstimatedCost);
public sealed record OfferSendResult(OfferView Offer, int Notified, int Failed, int SmsAttempted);
public sealed record OfferFilter(IReadOnlyList<Guid>? Areas, string? Status);

public interface IOfferStore
{
    Task<Guid> CreateAsync(OfferInput i, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<OfferView?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>False when the offer is no longer a draft.</summary>
    Task<bool> UpdateDraftAsync(Guid id, OfferInput i, AuditRecord audit, CancellationToken ct = default);
    Task<bool> DeleteDraftAsync(Guid id, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<OfferView>> ListAsync(OfferFilter f, CancellationToken ct = default);
    /// <summary>Sent offers running now for a pharmacy of this area (offers for every area, and for that one).</summary>
    Task<IReadOnlyList<OfferView>> ActiveForAsync(Guid? areaId, DateTimeOffset now, CancellationToken ct = default);
    Task<IReadOnlyList<OfferRecipient>> AudienceAsync(Guid? areaId, CancellationToken ct = default);
    /// <summary>Moves a draft to sent with its estimate; false when it was not a draft any more (a second click sends nothing twice).</summary>
    Task<bool> MarkSentAsync(Guid id, int? smsCount, decimal? smsCost, DateTimeOffset now, AuditRecord audit, CancellationToken ct = default);
    /// <summary>A draft or a sent offer can be cancelled; a cancelled one is final. False when already cancelled.</summary>
    Task<bool> CancelAsync(Guid id, AuditRecord audit, CancellationToken ct = default);
}

/// <summary>
/// Time-limited offers made by the sales manager and sent by push, or push and SMS. A draft can be edited and previewed (recipients and the SMS cost estimate) before it is sent once.
/// A pharmacy sees the offers that are running for its area. Managers work inside their own areas; an offer for every area needs the global scope.
/// </summary>
public sealed class OfferService(IOfferStore store, IOrderStore orders, NotificationService notify, ICompanyConfigStore config, TimeProvider clock)
{
    public const int MaxTitle = 200, MaxBody = 1000;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static bool CanTarget(Guid? areaId, OfferCaller who) => areaId is null ? who.Scopes.Contains("global") : OrderDeskService.InScope(areaId, who.Scopes);

    private static (OfferInput? Clean, string? Error) Check(OfferInput i)
    {
        var te = Blank(i.TitleEn); var ta = Blank(i.TitleAr); var be = Blank(i.BodyEn); var ba = Blank(i.BodyAr);
        if (te is null || ta is null || te.Length > MaxTitle || ta.Length > MaxTitle) return (null, $"Both titles are required (up to {MaxTitle} characters).");
        if ((be?.Length ?? 0) > MaxBody || (ba?.Length ?? 0) > MaxBody) return (null, $"A message is limited to {MaxBody} characters.");
        if (i.EndsAt <= i.StartsAt) return (null, "The offer must end after it starts.");
        var ch = Blank(i.Channel)?.ToLowerInvariant() ?? OfferChannel.Push;
        if (ch is not (OfferChannel.Push or OfferChannel.PushSms)) return (null, "Channel must be push or push_sms.");
        return (i with { TitleEn = te, TitleAr = ta, BodyEn = be, BodyAr = ba, Channel = ch }, null);
    }

    private async Task<AdminResult<OfferView>> OwnedAsync(Guid id, OfferCaller who, CancellationToken ct)
    {
        if (!who.CanManage) return Fail<OfferView>(AdminError.Forbidden, "Only a manager works with offers.");
        var o = await store.GetAsync(id, ct);
        return o is null || !CanTarget(o.AreaId, who) ? Fail<OfferView>(AdminError.NotFound, "Offer not found.") : AdminResult<OfferView>.Ok(o);
    }

    public async Task<AdminResult<OfferView>> CreateAsync(OfferInput i, OfferCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<OfferView>(AdminError.Forbidden, "Only a manager creates offers.");
        var (c, err) = Check(i);
        if (c is null) return Fail<OfferView>(AdminError.Invalid, err!);
        if (!CanTarget(c.AreaId, who)) return Fail<OfferView>(AdminError.Forbidden, c.AreaId is null ? "An offer for every area needs the global scope." : "That area is outside your scope.");
        var id = await store.CreateAsync(c, who.UserId, new AuditRecord(who.UserId, "offer.create", "offer", null, AfterJson: Json(c), Ip: ip), ct);
        return AdminResult<OfferView>.Ok((await store.GetAsync(id, ct))!);
    }

    public async Task<AdminResult<OfferView>> UpdateAsync(Guid id, OfferInput i, OfferCaller who, string? ip, CancellationToken ct = default)
    {
        var cur = await OwnedAsync(id, who, ct);
        if (!cur.Succeeded) return cur;
        var (c, err) = Check(i);
        if (c is null) return Fail<OfferView>(AdminError.Invalid, err!);
        if (!CanTarget(c.AreaId, who)) return Fail<OfferView>(AdminError.Forbidden, "That audience is outside your scope.");
        if (!await store.UpdateDraftAsync(id, c, new AuditRecord(who.UserId, "offer.update", "offer", id.ToString(), BeforeJson: Json(cur.Value!), AfterJson: Json(c), Ip: ip), ct))
            return Fail<OfferView>(AdminError.Conflict, "Only a draft can be edited.");
        return AdminResult<OfferView>.Ok((await store.GetAsync(id, ct))!);
    }

    public async Task<AdminResult<bool>> DeleteAsync(Guid id, OfferCaller who, string? ip, CancellationToken ct = default)
    {
        var cur = await OwnedAsync(id, who, ct);
        if (!cur.Succeeded) return Fail<bool>(cur.Error!.Value, cur.Message!);
        return await store.DeleteDraftAsync(id, new AuditRecord(who.UserId, "offer.delete", "offer", id.ToString(), BeforeJson: Json(cur.Value!), Ip: ip), ct)
            ? AdminResult<bool>.Ok(true) : Fail<bool>(AdminError.Conflict, "Only a draft can be deleted; cancel a sent offer instead.");
    }

    public Task<AdminResult<OfferView>> GetAsync(Guid id, OfferCaller who, CancellationToken ct = default) => OwnedAsync(id, who, ct);

    public async Task<AdminResult<IReadOnlyList<OfferView>>> ListAsync(string? status, OfferCaller who, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<IReadOnlyList<OfferView>>(AdminError.Forbidden, "Only a manager lists offers.");
        if (status is not null && status is not ("draft" or "sent" or "cancelled")) return Fail<IReadOnlyList<OfferView>>(AdminError.Invalid, "Unknown status.");
        var areas = who.Scopes.Contains("global") ? null : OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes));
        return AdminResult<IReadOnlyList<OfferView>>.Ok(await store.ListAsync(new OfferFilter(areas, status), ct));
    }

    /// <summary>The offers running now for the signed-in pharmacy.</summary>
    public async Task<AdminResult<IReadOnlyList<OfferView>>> ActiveAsync(OfferCaller who, CancellationToken ct = default)
    {
        var own = await orders.GetPharmacyForUserAsync(who.UserId, ct);
        if (own is null) return Fail<IReadOnlyList<OfferView>>(AdminError.Forbidden, "Sign in with a pharmacy account.");
        return AdminResult<IReadOnlyList<OfferView>>.Ok(await store.ActiveForAsync(own.AreaId, clock.GetUtcNow(), ct));
    }

    private async Task<decimal> SmsCostAsync(CancellationToken ct)
    {
        var s = await config.GetSettingsAsync(["sms.cost_per_message_egp"], ct);
        return s.TryGetValue("sms.cost_per_message_egp", out var v) && decimal.TryParse(v, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d) && d >= 0 ? d : 0m;
    }

    public async Task<AdminResult<OfferPreview>> PreviewAsync(Guid id, OfferCaller who, CancellationToken ct = default)
    {
        var o = await OwnedAsync(id, who, ct);
        if (!o.Succeeded) return Fail<OfferPreview>(o.Error!.Value, o.Message!);
        var audience = await store.AudienceAsync(o.Value!.AreaId, ct); var cost = await SmsCostAsync(ct);
        var sms = o.Value.Channel == OfferChannel.PushSms ? audience.Count(a => !string.IsNullOrWhiteSpace(a.Phone)) : 0;
        return AdminResult<OfferPreview>.Ok(new(audience.Count, sms, cost, sms * cost));
    }

    public async Task<AdminResult<OfferSendResult>> SendAsync(Guid id, OfferCaller who, string? ip, CancellationToken ct = default)
    {
        var o = await OwnedAsync(id, who, ct);
        if (!o.Succeeded) return Fail<OfferSendResult>(o.Error!.Value, o.Message!);
        var offer = o.Value!; var now = clock.GetUtcNow();
        if (offer.Status != "draft") return Fail<OfferSendResult>(AdminError.Conflict, "Only a draft can be sent.");
        if (offer.EndsAt <= now) return Fail<OfferSendResult>(AdminError.Invalid, "The offer has already ended.");
        var audience = await store.AudienceAsync(offer.AreaId, ct); var cost = await SmsCostAsync(ct);
        var viaSms = offer.Channel == OfferChannel.PushSms;
        var smsCount = viaSms ? audience.Count(a => !string.IsNullOrWhiteSpace(a.Phone)) : (int?)null;
        if (!await store.MarkSentAsync(id, smsCount, smsCount is null ? null : smsCount * cost, now,
                new AuditRecord(who.UserId, "offer.send", "offer", id.ToString(), AfterJson: Json(new { recipients = audience.Count, smsCount }), Ip: ip), ct))
            return Fail<OfferSendResult>(AdminError.Conflict, "Only a draft can be sent.");
        int ok = 0, failed = 0, sms = 0;
        foreach (var a in audience)
        {
            try
            {
                var args = new Dictionary<string, string> { ["title"] = a.Locale == "ar" ? offer.TitleAr : offer.TitleEn, ["body"] = (a.Locale == "ar" ? offer.BodyAr : offer.BodyEn) ?? "", ["ends"] = offer.EndsAt.ToString("yyyy-MM-dd") };
                var phone = viaSms && !string.IsNullOrWhiteSpace(a.Phone) ? a.Phone : null;
                var res = await notify.NotifyAsync(new NotifyRequest(a.UserId, "offer.new", args, a.Locale, "offer", id, phone, a.PharmacyId), ct);
                ok++; if (res.Sms is not null) sms++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { failed++; }
        }
        return AdminResult<OfferSendResult>.Ok(new((await store.GetAsync(id, ct))!, ok, failed, sms));
    }

    public async Task<AdminResult<OfferView>> CancelAsync(Guid id, OfferCaller who, string? ip, CancellationToken ct = default)
    {
        var o = await OwnedAsync(id, who, ct);
        if (!o.Succeeded) return o;
        return await store.CancelAsync(id, new AuditRecord(who.UserId, "offer.cancel", "offer", id.ToString(), BeforeJson: Json(new { o.Value!.Status }), Ip: ip), ct)
            ? AdminResult<OfferView>.Ok((await store.GetAsync(id, ct))!) : Fail<OfferView>(AdminError.Conflict, "That offer is already cancelled.");
    }
}
