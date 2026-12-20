using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;
using AxilRep.Application.Visits;

namespace AxilRep.Application.Deliveries;

/// <summary>
/// The delivery rep's work on an order the warehouse dispatched: check in at the pharmacy (the server measures the distance, zone `gps.sales_checkin_radius_m`, 50 m by default),
/// attach proof-of-delivery photos and mark it delivered, which also moves the order to delivered. A farther check-in needs a reason and is flagged for the supervisor, as is a mock location;
/// a pharmacy with no saved position or a weak GPS fix counts as outside the zone (see <see cref="CheckInZone"/>).
/// Every check-in is kept. Sending the same check-in or the same delivery again changes nothing.
/// </summary>
public sealed class DeliveryService(IDeliveryStore store, IOrderEvents events)
{
    public const int MaxReason = 500, MaxPhotos = 10;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static bool Sees(DeliveryView d, DeliveryCaller who) => d.AssignedTo == who.UserId || (who.CanView && OrderDeskService.InScope(d.AreaId, who.Scopes));

    private async Task<(DeliveryView? D, AdminResult<T>? Err)> OwnAsync<T>(Guid id, DeliveryCaller who, CancellationToken ct)
    {
        var d = await store.GetAsync(id, ct);
        return d is null || d.AssignedTo != who.UserId || !who.CanPerform ? (null, Fail<T>(AdminError.NotFound, "Delivery not found.")) : (d, null);
    }

    public async Task<AdminResult<DeliveryPage>> ListAsync(DeliveryQuery q, DeliveryCaller who, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not (DeliveryStatus.Assigned or DeliveryStatus.CheckedIn or DeliveryStatus.Delivered or DeliveryStatus.Cancelled)) return Fail<DeliveryPage>(AdminError.Invalid, "Unknown status.");
        if (q.From is { } f && q.To is { } t && t < f) return Fail<DeliveryPage>(AdminError.Invalid, "The end date is before the start date.");
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100) };
        // a supervisor sees the deliveries of pharmacies in their areas; a delivery rep only their own
        Guid? onlyRep = who.CanView ? null : who.UserId;
        var areas = who.CanView ? OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)) : null;
        return AdminResult<DeliveryPage>.Ok(await store.ListAsync(who.CanView ? query : query with { RepId = null }, onlyRep, areas, ct));
    }

    public async Task<AdminResult<DeliveryDetail>> GetAsync(Guid id, DeliveryCaller who, CancellationToken ct = default)
    {
        var d = await store.GetAsync(id, ct);
        if (d is null || !Sees(d, who)) return Fail<DeliveryDetail>(AdminError.NotFound, "Delivery not found.");
        return AdminResult<DeliveryDetail>.Ok(new(d, await store.CheckInsAsync(id, ct), await store.PhotosAsync(id, ct)));
    }

    public async Task<AdminResult<CheckInResult>> CheckInAsync(Guid id, DeliveryCheckInInput i, DeliveryCaller who, string? ip, CancellationToken ct = default)
    {
        var (d, err) = await OwnAsync<CheckInResult>(id, who, ct);
        if (err is not null) return err;
        if (i.Latitude is < -90 or > 90 || i.Longitude is < -180 or > 180) return Fail<CheckInResult>(AdminError.Invalid, "The position is not valid.");
        if (i.AccuracyM is < 0 or > 99_999) return Fail<CheckInResult>(AdminError.Invalid, "The accuracy is not valid.");
        var reason = string.IsNullOrWhiteSpace(i.Reason) ? null : i.Reason.Trim();
        if ((reason?.Length ?? 0) > MaxReason) return Fail<CheckInResult>(AdminError.Invalid, $"The reason is limited to {MaxReason} characters.");
        if (i.ClientCheckinId is { } c && await store.CheckInByClientIdAsync(id, c, ct) is { } same) return AdminResult<CheckInResult>.Ok(new(same, true));
        if (d!.Status is not (DeliveryStatus.Assigned or DeliveryStatus.CheckedIn)) return Fail<CheckInResult>(AdminError.Conflict, $"A {d.Status.Replace('_', ' ')} delivery takes no check-in.");

        // a pharmacy with no saved position cannot be measured, and a weak GPS fix proves nothing: both are kept as outside the zone, so they need a reason and the supervisor sees them
        decimal? measured = d.Latitude is { } la && d.Longitude is { } lo ? Math.Round((decimal)VisitService.DistanceM((double)i.Latitude, (double)i.Longitude, (double)la, (double)lo), 2) : null;
        var known = measured is not null;
        var distance = measured ?? 0m;
        var radius = await store.RadiusAsync(ct);
        var maxAccuracy = await store.MaxAccuracyAsync(ct);
        var zone = CheckInZone.Judge(measured, radius, i.AccuracyM, maxAccuracy);
        var within = zone == ZoneOutcome.Within;
        if (!within && reason is null)
            return Fail<CheckInResult>(AdminError.Invalid, CheckInZone.NeedsReason(zone, "the pharmacy", measured, radius, i.AccuracyM, maxAccuracy));

        var (o, ci) = await store.AddCheckInAsync(id, who.UserId, i, distance, within, reason,
            new AuditRecord(who.UserId, "delivery.check_in", "delivery", id.ToString(), AfterJson: Json(new { distance, within, zone = zone.ToString(), i.AccuracyM, i.MockLocation, known }), Ip: ip), ct);
        return o switch
        {
            DeliveryWrite.Ok => AdminResult<CheckInResult>.Ok(new(ci!, false)),
            DeliveryWrite.Duplicate => AdminResult<CheckInResult>.Ok(new((await store.CheckInByClientIdAsync(id, i.ClientCheckinId!.Value, ct))!, true)),
            DeliveryWrite.WrongState => Fail<CheckInResult>(AdminError.Conflict, "This delivery takes no check-in."),
            _ => Fail<CheckInResult>(AdminError.NotFound, "Delivery not found.")
        };
    }

    public async Task<AdminResult<PhotoView>> AddPhotoAsync(Guid id, PhotoInput p, DeliveryCaller who, string? ip, CancellationToken ct = default)
    {
        var (d, err) = await OwnAsync<PhotoView>(id, who, ct);
        if (err is not null) return err;
        if (d!.Status == DeliveryStatus.Cancelled) return Fail<PhotoView>(AdminError.Conflict, "A cancelled delivery takes no photos.");
        if ((p.Latitude is null) != (p.Longitude is null) || p.Latitude is < -90 or > 90 || p.Longitude is < -180 or > 180) return Fail<PhotoView>(AdminError.Invalid, "The photo position is not valid.");
        if (d.PhotoCount >= MaxPhotos) return Fail<PhotoView>(AdminError.Invalid, $"At most {MaxPhotos} photos per delivery.");
        if (!await store.FileUsableAsync(p.FileId, who.UserId, ct)) return Fail<PhotoView>(AdminError.Invalid, "The photo file was not found or is already used.");
        var (o, photo) = await store.AddPhotoAsync(id, who.UserId, p, new AuditRecord(who.UserId, "delivery.photo", "delivery", id.ToString(), AfterJson: Json(new { p.FileId }), Ip: ip), ct);
        return o == DeliveryWrite.Ok ? AdminResult<PhotoView>.Ok(photo!) : Fail<PhotoView>(o == DeliveryWrite.Duplicate ? AdminError.Conflict : AdminError.NotFound, o == DeliveryWrite.Duplicate ? "The photo file is already used." : "Delivery not found.");
    }

    /// <summary>Needs a check-in and at least one photo. Marking it again returns the delivery as it is.</summary>
    public async Task<AdminResult<DeliveryDetail>> DeliverAsync(Guid id, DeliverInput i, DeliveryCaller who, string? ip, CancellationToken ct = default)
    {
        var (d, err) = await OwnAsync<DeliveryDetail>(id, who, ct);
        if (err is not null) return err;
        var o = await store.DeliverAsync(id, who.UserId, i.ClientDeliveryId, new AuditRecord(who.UserId, "delivery.delivered", "delivery", id.ToString(), AfterJson: Json(new { d!.OrderNo, d.CheckInCount, d.PhotoCount }), Ip: ip), ct);
        switch (o)
        {
            case DeliverOutcome.NotFound: return Fail<DeliveryDetail>(AdminError.NotFound, "Delivery not found.");
            case DeliverOutcome.WrongState: return Fail<DeliveryDetail>(AdminError.Conflict, "This delivery cannot be marked delivered.");
            case DeliverOutcome.NoCheckIn: return Fail<DeliveryDetail>(AdminError.Invalid, "Check in at the pharmacy first.");
            case DeliverOutcome.NoPhoto: return Fail<DeliveryDetail>(AdminError.Invalid, "Add at least one proof-of-delivery photo first.");
        }
        if (o == DeliverOutcome.Delivered)
        {
            // the order has already moved; telling the pharmacy and giving the points is best effort
            try { await events.PublishAsync(new OrderStatusChanged(d!.OrderId, d.OrderNo, d.PharmacyId, OrderStatus.OnTheWay, OrderStatus.Delivered, who.UserId, null), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        var fresh = (await store.GetAsync(id, ct))!;
        return AdminResult<DeliveryDetail>.Ok(new(fresh, await store.CheckInsAsync(id, ct), await store.PhotosAsync(id, ct)));
    }
}
