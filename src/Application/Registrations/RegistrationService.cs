using System.Text.Json;
using System.Text.RegularExpressions;
using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Config;
using AxilRep.Application.Sms;
using AxilRep.Domain.Identity;
using AxilRep.Domain.Sms;

namespace AxilRep.Application.Registrations;

public sealed partial class RegistrationService(
    IRegistrationStore store, IDocumentStorage storage, AuthService auth, IAuthStore authStore, SmsService sms, ICompanyConfigStore config, RegistrationOptions options)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const int DefaultReasonMin = 10;

    [GeneratedRegex("^[A-Za-z0-9._-]{1,40}$")]
    private static partial Regex CodePattern();

    /// <summary>The kind of file by its first bytes (the client's file name and content type are not trusted). Null when not an accepted type.</summary>
    public static (string Extension, string ContentType)? Sniff(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ("jpg", "image/jpeg");
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A) return ("png", "image/png");
        if (b.Length >= 5 && b[0] == '%' && b[1] == 'P' && b[2] == 'D' && b[3] == 'F' && b[4] == '-') return ("pdf", "application/pdf");
        return null;
    }

    // ---- public side -------------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<RegistrationStatusView>> SubmitAsync(RegistrationInput input, IReadOnlyList<DocumentUpload> documents, string? ip, CancellationToken ct = default)
    {
        var phone = AdminService.NormalizePhone(input.Phone);
        if (phone is null || phone.Count(char.IsDigit) is < 8 or > 15) return Fail("A valid phone number is required");

        var code = string.IsNullOrWhiteSpace(input.RequestedCode) ? null : input.RequestedCode.Trim();
        PharmacyRef? existing = null;
        if (code is not null)
        {
            existing = await store.FindPharmacyByCodeAsync(code, ct);
            if (existing is null) return Fail("This pharmacy code was not found");
            if (existing.AppRegistered) return AdminResult<RegistrationStatusView>.Fail(AdminError.Conflict, "This pharmacy already has an account");
        }
        else
        {
            var invalid = await ValidateNewPharmacyAsync(input, documents, ct);
            if (invalid is not null) return Fail(invalid);
        }
        var fileError = ValidateFiles(documents);
        if (fileError is not null) return Fail(fileError);

        if (await store.HasPendingAsync(phone, existing?.Id, ct))
            return AdminResult<RegistrationStatusView>.Fail(AdminError.Conflict, "A request for this phone number or pharmacy is already waiting for review");
        if (await store.PhoneHasAccountAsync(phone, ct))
            return AdminResult<RegistrationStatusView>.Fail(AdminError.Conflict, "This phone number already has an account. Sign in or reset your password");

        var id = Guid.NewGuid();
        var saved = new List<StoredDocument>();
        try
        {
            foreach (var d in documents)
            {
                var type = Sniff(d.Content)!.Value;
                saved.Add(new StoredDocument(d.Kind, await storage.SaveAsync($"registrations/{id}", d.Content, type.Extension, ct), CleanFileName(d.FileName)));
            }
            var request = existing is null
                ? new NewRegistration(id, null, null, Clean(input.Name), Clean(input.OwnerName), phone, Clean(input.LicenseNo), Clean(input.CommercialRegister), Clean(input.TaxNo),
                    input.AreaId, Clean(input.Address), input.Latitude, input.Longitude)
                : new NewRegistration(id, existing.Id, code, null, null, phone, null, null, null, null, null, null, null);
            await store.CreateAsync(request, saved, new AuditRecord(null, "registration.submit", "registration_request", id.ToString(), AfterJson: Json(new { request.Name, request.Phone, request.RequestedCode, Documents = saved.Count }), Ip: ip), ct);
        }
        catch (Exception ex)
        {
            foreach (var s in saved) await storage.DeleteAsync(s.StorageRef, CancellationToken.None);
            if (ex is DuplicatePendingException)
                return AdminResult<RegistrationStatusView>.Fail(AdminError.Conflict, "A request for this phone number or pharmacy is already waiting for review");
            throw;
        }
        var created = (await store.GetAsync(id, ct))!;
        return AdminResult<RegistrationStatusView>.Ok(ToStatus(created));
    }

    /// <summary>The applicant checks their own request. The phone must match, so an id alone reveals nothing.</summary>
    public async Task<RegistrationStatusView?> GetStatusAsync(Guid id, string? phone, CancellationToken ct = default)
    {
        var r = await store.GetAsync(id, ct);
        var normalized = AdminService.NormalizePhone(phone);
        return r is not null && normalized is not null && r.Phone == normalized ? ToStatus(r) : null;
    }

    // ---- review side -------------------------------------------------------------------------------------------------------------------

    public Task<RegistrationPage> ListAsync(RegistrationQuery q, CancellationToken ct = default) =>
        store.ListAsync(q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100), Search = string.IsNullOrWhiteSpace(q.Search) ? null : q.Search.Trim() }, ct);

    public async Task<RegistrationDetail?> GetDetailAsync(Guid id, CancellationToken ct = default)
    {
        var r = await store.GetAsync(id, ct);
        if (r is null) return null;
        var matches = r.Status == RegistrationStatus.Pending && r.PharmacyId is null ? await store.FindMatchesAsync(r, ct) : [];
        PharmacyMatch? requested = null;
        if (r.PharmacyId is { } pid && await store.GetPharmacyAsync(pid, ct) is { } p) requested = new PharmacyMatch(p.Id, p.SystemCode, p.Name, p.Phone, null, ["code"]);
        return new RegistrationDetail(r, matches, requested);
    }

    public async Task<(Stream Content, string FileName, string ContentType)?> OpenDocumentAsync(Guid requestId, Guid documentId, CancellationToken ct = default)
    {
        var r = await store.GetAsync(requestId, ct);
        var doc = r?.Documents.FirstOrDefault(d => d.Id == documentId);
        var storageRef = doc is null ? null : await store.GetDocumentRefAsync(requestId, documentId, ct);
        if (doc is null || storageRef is null) return null;
        var stream = await storage.OpenAsync(storageRef, ct);
        if (stream is null) return null;
        var ext = Path.GetExtension(storageRef).TrimStart('.');
        var contentType = ext switch { "jpg" => "image/jpeg", "png" => "image/png", "pdf" => "application/pdf", _ => "application/octet-stream" };
        return (stream, doc.FileName ?? $"{doc.Kind}.{ext}", contentType);
    }

    public async Task<AdminResult<AcceptResult>> AcceptAsync(Guid id, AcceptInput input, Guid actor, string? ip, CancellationToken ct = default)
    {
        var r = await store.GetAsync(id, ct);
        if (r is null) return AdminResult<AcceptResult>.Fail(AdminError.NotFound, "Registration request not found");
        if (r.Status != RegistrationStatus.Pending) return AdminResult<AcceptResult>.Fail(AdminError.Conflict, "This request was already decided");

        var newCode = string.IsNullOrWhiteSpace(input.NewCode) ? null : input.NewCode.Trim();
        if (newCode is not null && !CodePattern().IsMatch(newCode))
            return AdminResult<AcceptResult>.Fail(AdminError.Invalid, "The pharmacy code may use letters, digits, dot, dash and underscore (40 characters at most)");

        Guid? existingId = r.PharmacyId;
        if (r.PharmacyId is not null)
        {
            if ((input.PharmacyId is not null && input.PharmacyId != r.PharmacyId) || newCode is not null)
                return AdminResult<AcceptResult>.Fail(AdminError.Invalid, "This request names an existing pharmacy code; it cannot be linked elsewhere or get a new code");
        }
        else if (input.PharmacyId is not null)
        {
            if (newCode is not null) return AdminResult<AcceptResult>.Fail(AdminError.Invalid, "Choose either an existing pharmacy or a new code");
            existingId = input.PharmacyId;
        }

        var result = await store.ApproveAsync(new ApproveCommand(id, existingId, newCode, actor), new AuditRecord(actor, "registration.accept", "registration_request", id.ToString(),
            Json(new { status = RegistrationStatus.Pending }), Json(new { status = RegistrationStatus.Approved, linkedExisting = existingId is not null, newCode }), ip), ct);
        switch (result.Outcome)
        {
            case ApproveOutcome.NotPending: return AdminResult<AcceptResult>.Fail(AdminError.Conflict, "This request was already decided");
            case ApproveOutcome.PharmacyNotFound: return AdminResult<AcceptResult>.Fail(AdminError.Invalid, "The chosen pharmacy does not exist");
            case ApproveOutcome.PharmacyTaken: return AdminResult<AcceptResult>.Fail(AdminError.Conflict, "That pharmacy already has an account");
            case ApproveOutcome.CodeTaken: return AdminResult<AcceptResult>.Fail(AdminError.Conflict, "This pharmacy code is already used");
            case ApproveOutcome.PhoneInUse: return AdminResult<AcceptResult>.Fail(AdminError.Conflict, "This phone number already has an account");
        }

        // The approval is saved. A failed SMS never undoes it: the link can be sent again from the user screen.
        var account = await authStore.GetUserAsync(result.UserId, ct);
        var sent = account is not null && await auth.SendPasswordLinkAsync(account, PasswordPurpose.SetPassword, ct);
        return AdminResult<AcceptResult>.Ok(new AcceptResult((await GetDetailAsync(id, ct))!, result.PharmacyId, result.SystemCode!, sent));
    }

    public async Task<AdminResult<RejectResult>> RejectAsync(Guid id, RejectInput input, Guid actor, string? ip, CancellationToken ct = default)
    {
        var minChars = await ReasonMinCharsAsync(ct);
        var reason = input.Reason?.Trim() ?? "";
        if (reason.Length < minChars || reason.Length > 500) return AdminResult<RejectResult>.Fail(AdminError.Invalid, $"A reason of {minChars} to 500 characters is required");
        var r = await store.GetAsync(id, ct);
        if (r is null) return AdminResult<RejectResult>.Fail(AdminError.NotFound, "Registration request not found");

        var done = await store.RejectAsync(id, reason, actor, new AuditRecord(actor, "registration.reject", "registration_request", id.ToString(),
            Json(new { status = RegistrationStatus.Pending }), Json(new { status = RegistrationStatus.Rejected, reason, sms = input.SendSms }), ip), ct);
        if (!done) return AdminResult<RejectResult>.Fail(AdminError.Conflict, "This request was already decided");

        var smsSent = false;
        if (input.SendSms)
        {
            await sms.SendAsync(new SmsMessage
            {
                RecipientPhone = r.Phone, PharmacyId = r.PharmacyId, EventType = "registration_rejected",
                Body = $"Your pharmacy registration was not approved. Reason: {reason}"
            }, ct);
            smsSent = true;
        }
        return AdminResult<RejectResult>.Ok(new RejectResult((await GetDetailAsync(id, ct))!, smsSent));
    }

    // ---- validation helpers ------------------------------------------------------------------------------------------------------------

    private async Task<string?> ValidateNewPharmacyAsync(RegistrationInput i, IReadOnlyList<DocumentUpload> documents, CancellationToken ct)
    {
        if (Over(i.Name, 1, 200) || Over(i.OwnerName, 1, 200)) return "Pharmacy name and owner name are required (200 characters at most)";
        if (Over(i.LicenseNo, 1, 50) || Over(i.CommercialRegister, 1, 50) || Over(i.TaxNo, 1, 50))
            return "License, commercial register and tax numbers are required (50 characters at most)";
        if (Over(i.Address, 1, 500)) return "The address is required (500 characters at most)";
        if (i.AreaId is null || !await store.AreaExistsAsync(i.AreaId.Value, ct)) return "Choose an area from the list";
        if ((i.Latitude is null) != (i.Longitude is null) || i.Latitude is < -90 or > 90 || i.Longitude is < -180 or > 180) return "The map pin needs a valid latitude and longitude";
        foreach (var kind in DocumentKind.Required)
            if (documents.Count(d => d.Kind == kind) != 1) return $"Exactly one {kind.Replace('_', ' ')} document is required";
        return null;
    }

    private string? ValidateFiles(IReadOnlyList<DocumentUpload> documents)
    {
        if (documents.Count > 6) return "At most 6 documents can be uploaded";
        if (documents.Count(d => d.Kind == DocumentKind.Other) > 3) return "At most 3 other documents can be uploaded";
        foreach (var d in documents)
        {
            if (!DocumentKind.All.Contains(d.Kind)) return "Unknown document kind";
            if (d.Content.Length == 0) return "A document is empty";
            if (d.Content.Length > options.MaxFileBytes) return $"A document is larger than {options.MaxFileBytes / (1024 * 1024)} MB";
            if (Sniff(d.Content) is null) return "Documents must be JPEG or PNG images or PDF files";
        }
        foreach (var kind in DocumentKind.Required)
            if (documents.Count(d => d.Kind == kind) > 1) return $"Only one {kind.Replace('_', ' ')} document is allowed";
        return null;
    }

    private async Task<int> ReasonMinCharsAsync(CancellationToken ct)
    {
        var s = await config.GetSettingsAsync(["validation.rejection_reason_min_chars"], ct);
        return s.TryGetValue("validation.rejection_reason_min_chars", out var raw) && int.TryParse(raw, out var n) && n is >= 1 and <= 200 ? n : DefaultReasonMin;
    }

    private static bool Over(string? s, int min, int max) => s is null || s.Trim().Length < min || s.Trim().Length > max;
    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static string? CleanFileName(string? s) => string.IsNullOrWhiteSpace(s) ? null : Path.GetFileName(s.Replace('\\', '/')) is { Length: > 0 } n ? (n.Length > 100 ? n[^100..] : n) : null;
    private static AdminResult<RegistrationStatusView> Fail(string m) => AdminResult<RegistrationStatusView>.Fail(AdminError.Invalid, m);
    private static RegistrationStatusView ToStatus(RegistrationRequest r) => new(r.Id, r.Status, r.Reason, r.CreatedAt, r.ReviewedAt);
    private static string Json(object o) => JsonSerializer.Serialize(o, Web);
}
