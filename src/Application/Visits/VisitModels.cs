using AxilRep.Application.Admin;
using AxilRep.Application.Plans;

namespace AxilRep.Application.Visits;

public static class VisitStatus { public const string CheckedIn = "checked_in", Completed = "completed"; }

/// <summary>A rep (field.rep) works on their own visits; a supervisor (field.manage) reads the visits of the reps in their areas.</summary>
public sealed record VisitCaller(Guid UserId, bool CanRecord, bool CanManage, IReadOnlyList<string> Scopes);

public sealed record CheckInInput(Guid ClientVisitId, Guid? DoctorId, Guid? PharmacyId, Guid? PlanItemId, decimal Latitude, decimal Longitude, decimal? AccuracyM, DateTimeOffset? DeviceTime, bool MockLocation, string? Reason);
public sealed record ReportInput(string? Notes, string? NextAction, DateOnly? NextVisitDate);
public sealed record SampleLineInput(Guid ProductId, int Units);
public sealed record SamplesInput(IReadOnlyList<SampleLineInput>? Items);
public sealed record VoiceNoteInput(Guid FileId, int? DurationS, Guid? ClientNoteId);
public sealed record CompleteInput(Guid? SignatureFileId);
public sealed record VisitQuery(string? Status, Guid? RepId, Guid? DoctorId, Guid? PharmacyId, DateOnly? From, DateOnly? To, bool FlaggedOnly, int Skip, int Take);

public sealed record VisitView(Guid Id, Guid RepId, string RepName, Guid? DoctorId, string? DoctorName, Guid? PharmacyId, string? PharmacyName, Guid? AreaId, Guid? PlanItemId, string Status,
    decimal? Latitude, decimal? Longitude, decimal? AccuracyM, decimal? DistanceM, bool? WithinZone, string? Reason, bool MockLocation, DateTimeOffset? DeviceTime, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, Guid? SignatureFileId,
    string CheckInMethod = "gps", IReadOnlyList<VisitParticipant>? Participants = null)
{
    public int VisitType => 1 + (Participants?.Count ?? 0);
}
public sealed record VisitPage(IReadOnlyList<VisitView> Items, int Total);
public sealed record ReportView(Guid VisitId, string? Notes, string? NextAction, DateOnly? NextVisitDate);
public sealed record SampleLineView(Guid Id, Guid ProductId, string Code, string NameEn, string NameAr, int Units);
public sealed record VoiceNoteView(Guid Id, Guid VisitId, Guid FileId, int? DurationS, string? Transcript, DateTimeOffset CreatedAt);
public sealed record VisitDetail(VisitView Visit, ReportView? Report, IReadOnlyList<SampleLineView> Samples, IReadOnlyList<VoiceNoteView> VoiceNotes);
public sealed record CheckInResult(VisitView Visit, bool Replayed);

/// <summary>Where a visit goes: the position of the doctor's clinic or the pharmacy (empty when none is saved) and the area they belong to.</summary>
public sealed record VisitPlace(Guid Id, Guid? AreaId, decimal? Latitude, decimal? Longitude, bool Active);
public enum PlanItemCheck { Ok, NotFound, WrongPlace, AlreadyVisited }
public enum VisitWrite { Ok, NotFound, Locked, Duplicate, UnknownProduct, WouldGoBelowZero }

public interface IVisitStore
{
    Task<decimal> RadiusAsync(CancellationToken ct = default);
    /// <summary>The worst GPS accuracy (metres) a check-in may report and still count as inside the zone: setting `gps.max_accuracy_m`, default 100.</summary>
    Task<decimal> MaxAccuracyAsync(CancellationToken ct = default);
    Task<VisitPlace?> DoctorAsync(Guid id, CancellationToken ct = default);
    Task<VisitPlace?> PharmacyAsync(Guid id, CancellationToken ct = default);
    Task<bool> RepHasDoctorAsync(Guid rep, Guid doctorId, CancellationToken ct = default);
    Task<bool> RepMayWorkWithPharmacyAsync(Guid rep, Guid pharmacyId, CancellationToken ct = default);
    Task<PlanItemCheck> PlanItemAsync(Guid planItemId, Guid rep, Guid? doctorId, Guid? pharmacyId, CancellationToken ct = default);
    Task<VisitView?> ByClientIdAsync(Guid clientVisitId, CancellationToken ct = default);
    Task<VisitView?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>Stores the visit; false when the planned visit was taken by another visit in the meantime.</summary>
    Task<bool> CreateAsync(Guid id, Guid rep, CheckInInput i, decimal? distance, bool withinZone, string? reason, AuditRecord audit, CancellationToken ct = default);
    Task<VisitPage> ListAsync(VisitQuery q, Guid? onlyRep, IReadOnlyList<Guid>? areas, CancellationToken ct = default);
    Task<ReportView?> ReportAsync(Guid visitId, CancellationToken ct = default);
    Task<VisitWrite> SaveReportAsync(Guid visitId, ReportInput r, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<SampleLineView>> SamplesAsync(Guid visitId, CancellationToken ct = default);
    Task<VisitWrite> AddSamplesAsync(Guid visitId, Guid rep, IReadOnlyList<SampleLineInput> items, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<VoiceNoteView>> VoiceNotesAsync(Guid visitId, CancellationToken ct = default);
    /// <summary>True when the file is the rep's own, unused, not purged and of that kind.</summary>
    Task<bool> FileUsableAsync(Guid fileId, string ownerType, Guid rep, CancellationToken ct = default);
    Task<VoiceNoteView?> VoiceNoteByClientIdAsync(Guid visitId, Guid clientNoteId, CancellationToken ct = default);
    Task<(VisitWrite Outcome, VoiceNoteView? Note)> AddVoiceNoteAsync(Guid visitId, VoiceNoteInput i, AuditRecord audit, CancellationToken ct = default);
    Task<VisitWrite> CompleteAsync(Guid visitId, Guid? signatureFileId, AuditRecord audit, CancellationToken ct = default);
    /// <summary>The decks shown in the visit, with the seconds spent on each slide (repeated showings of a slide add up).</summary>
    Task<IReadOnlyList<VisitPresentation>> PresentationsAsync(Guid visitId, CancellationToken ct = default);
}

public sealed record SlideTime(int SlideNo, int Seconds);
/// <summary>What was presented in one visit (shape of the web and field apps' VisitPresentation).</summary>
public sealed record VisitPresentation(Guid DeckId, string Title, int VersionNo, int? SlideCount, IReadOnlyList<SlideTime> Slides);
