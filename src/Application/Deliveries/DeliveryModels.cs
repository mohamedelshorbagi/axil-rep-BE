using AxilRep.Application.Admin;

namespace AxilRep.Application.Deliveries;

public static class DeliveryStatus { public const string Assigned = "assigned", CheckedIn = "checked_in", Delivered = "delivered", Cancelled = "cancelled"; }

/// <summary>A sales rep (deliveries.perform) works on the deliveries assigned to them; a supervisor (deliveries.view) reads those of pharmacies in their areas.</summary>
public sealed record DeliveryCaller(Guid UserId, bool CanPerform, bool CanView, IReadOnlyList<string> Scopes);

public sealed record DeliveryCheckInInput(Guid? ClientCheckinId, decimal Latitude, decimal Longitude, decimal? AccuracyM, DateTimeOffset? DeviceTime, bool MockLocation, string? Reason);
public sealed record PhotoInput(Guid FileId, DateTimeOffset? TakenAt, decimal? Latitude, decimal? Longitude);
public sealed record DeliverInput(Guid? ClientDeliveryId);
public sealed record DeliveryQuery(string? Status, Guid? RepId, long? OrderNo, DateOnly? From, DateOnly? To, bool FlaggedOnly, int Skip, int Take);

public sealed record DeliveryView(Guid Id, Guid OrderId, long OrderNo, Guid PharmacyId, string PharmacyName, Guid? AreaId, decimal? Latitude, decimal? Longitude, decimal Net,
    Guid AssignedTo, string RepName, string Status, DateTimeOffset AssignedAt, DateTimeOffset? DeliveredAt, int CheckInCount, int PhotoCount, bool Flagged);
public sealed record DeliveryPage(IReadOnlyList<DeliveryView> Items, int Total);
public sealed record CheckInView(Guid Id, decimal Latitude, decimal Longitude, decimal? AccuracyM, decimal DistanceM, bool WithinZone, string? Reason, bool MockLocation, DateTimeOffset? DeviceTime, DateTimeOffset CreatedAt);
public sealed record PhotoView(Guid Id, Guid FileId, DateTimeOffset? TakenAt, decimal? Latitude, decimal? Longitude, DateTimeOffset CreatedAt);
public sealed record DeliveryDetail(DeliveryView Delivery, IReadOnlyList<CheckInView> CheckIns, IReadOnlyList<PhotoView> Photos);
public sealed record CheckInResult(CheckInView CheckIn, bool Replayed);

public enum DeliverOutcome { Delivered, AlreadyDelivered, NotFound, WrongState, NoCheckIn, NoPhoto }
public enum DeliveryWrite { Ok, NotFound, WrongState, Duplicate }

public interface IDeliveryStore
{
    Task<decimal> RadiusAsync(CancellationToken ct = default);
    /// <summary>The worst GPS accuracy (metres) a check-in may report and still count as inside the zone: setting `gps.max_accuracy_m`, default 100.</summary>
    Task<decimal> MaxAccuracyAsync(CancellationToken ct = default);
    Task<DeliveryView?> GetAsync(Guid id, CancellationToken ct = default);
    Task<DeliveryPage> ListAsync(DeliveryQuery q, Guid? onlyRep, IReadOnlyList<Guid>? areas, CancellationToken ct = default);
    Task<IReadOnlyList<CheckInView>> CheckInsAsync(Guid assignmentId, CancellationToken ct = default);
    Task<CheckInView?> CheckInByClientIdAsync(Guid assignmentId, Guid clientCheckinId, CancellationToken ct = default);
    /// <summary>Stores the check-in and moves the assignment to checked_in. The assignment must still be assigned or checked_in.</summary>
    Task<(DeliveryWrite Outcome, CheckInView? CheckIn)> AddCheckInAsync(Guid assignmentId, Guid user, DeliveryCheckInInput i, decimal distance, bool within, string? reason, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<PhotoView>> PhotosAsync(Guid assignmentId, CancellationToken ct = default);
    Task<bool> FileUsableAsync(Guid fileId, Guid user, CancellationToken ct = default);
    Task<(DeliveryWrite Outcome, PhotoView? Photo)> AddPhotoAsync(Guid assignmentId, Guid user, PhotoInput i, AuditRecord audit, CancellationToken ct = default);
    /// <summary>One transaction: the assignment becomes delivered and its order goes from ontheway to delivered, with the history row.</summary>
    Task<DeliverOutcome> DeliverAsync(Guid assignmentId, Guid user, Guid? clientDeliveryId, AuditRecord audit, CancellationToken ct = default);
}
