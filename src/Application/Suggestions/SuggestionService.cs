using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Suggestions;

/// <summary>
/// Reps suggest changes to a doctor or pharmacy they work with; a reviewer in that area sees the before/after and approves (the change is applied) or rejects with a reason.
/// Only listed fields can change. New doctor or pharmacy codes come from one sequence each.
/// </summary>
public sealed class SuggestionService(IDataSuggestionStore store, NotificationService notify)
{
    private enum K { Text, Int, Bool, Dec, Specialty, DoctorClass }
    private sealed record Spec(K Kind, bool Required = false, int Max = 0);

    private static readonly Dictionary<string, Dictionary<string, Spec>> Fields = new()
    {
        ["doctor"] = new()
        {
            ["full_name"] = new(K.Text, true, 200), ["title"] = new(K.Text, false, 100), ["phone"] = new(K.Text, false, 30), ["clinic_address"] = new(K.Text, false, 300),
            ["specialty_id"] = new(K.Specialty), ["class_id"] = new(K.DoctorClass), ["patients_per_week"] = new(K.Int), ["is_prescriber"] = new(K.Bool, true),
            ["latitude"] = new(K.Dec), ["longitude"] = new(K.Dec)
        },
        ["pharmacy"] = new()
        {
            ["name"] = new(K.Text, true, 200), ["owner_name"] = new(K.Text, false, 200), ["phone"] = new(K.Text, false, 30), ["address"] = new(K.Text, false, 300),
            ["latitude"] = new(K.Dec), ["longitude"] = new(K.Dec)
        }
    };

    public static IReadOnlyCollection<string> AllowedFields(string type) => Fields.TryGetValue(type, out var f) ? f.Keys : [];
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static SuggestionView View(SuggestionRow r) => new(r.Id, r.EntityType, r.EntityId, r.EntityName, JsonDocument.Parse(r.ChangesJson).RootElement.Clone(), r.Note, r.ProposedBy, r.ProposedByName,
        r.Status, r.ReviewedBy, r.ReviewedAt, r.RejectReason, r.CreatedAt);

    private async Task<(object? Value, string? Error)> ParseAsync(string field, Spec s, JsonElement v, CancellationToken ct)
    {
        if (v.ValueKind == JsonValueKind.Null) return s.Required ? (null, $"{field} cannot be empty.") : (null, null);
        switch (s.Kind)
        {
            case K.Text:
                if (v.ValueKind != JsonValueKind.String) return (null, $"{field} must be text.");
                var t = v.GetString()!.Trim();
                if (t.Length == 0) return s.Required ? (null, $"{field} cannot be empty.") : (null, null);
                return t.Length > s.Max ? (null, $"{field} is limited to {s.Max} characters.") : (t, null);
            case K.Int:
                return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i is >= 0 and <= 1_000_000 ? (i, null) : (null, $"{field} must be a whole number of 0 or more.");
            case K.Bool:
                return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? (v.GetBoolean(), null) : (null, $"{field} must be true or false.");
            case K.Dec:
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetDecimal(out var d)) return (null, $"{field} must be a number.");
                var lim = field == "latitude" ? 90m : 180m;
                return Math.Abs(d) <= lim ? (Math.Round(d, 6), null) : (null, $"{field} is out of range.");
            default:
                if (v.ValueKind != JsonValueKind.String || !Guid.TryParse(v.GetString(), out var g)) return (null, $"{field} must be an id.");
                return await store.RefExistsAsync(s.Kind == K.Specialty ? "specialty" : "doctor_class", g, ct) ? (g, null) : (null, $"{field} does not exist.");
        }
    }

    private static object? FromJson(Spec s, JsonElement v) => v.ValueKind == JsonValueKind.Null ? null : s.Kind switch
    {
        K.Text => v.GetString(), K.Int => v.GetInt32(), K.Bool => v.GetBoolean(), K.Dec => v.GetDecimal(), _ => Guid.Parse(v.GetString()!)
    };

    private static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (decimal.TryParse(a.ToJsonString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var x) && decimal.TryParse(b.ToJsonString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var y)) return x == y;
        return JsonNode.DeepEquals(a, b);
    }

    public async Task<AdminResult<SuggestionView>> SuggestAsync(SuggestRequest r, SugCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanPropose) return Fail<SuggestionView>(AdminError.Forbidden, "Only a rep suggests changes.");
        if (r.ClientSuggestionId is { } c && await store.ByClientIdAsync(c, who.UserId, ct) is { } prior) return AdminResult<SuggestionView>.Ok(View((await store.GetAsync(prior, ct))!));
        if (r.EntityType is not ("doctor" or "pharmacy")) return Fail<SuggestionView>(AdminError.Invalid, "The type is doctor or pharmacy.");
        var note = Blank(r.Note);
        if ((note?.Length ?? 0) > 500) return Fail<SuggestionView>(AdminError.Invalid, "The note is limited to 500 characters.");
        if (r.Changes is null || r.Changes.Count == 0) return Fail<SuggestionView>(AdminError.Invalid, "Name at least one field to change.");
        var spec = Fields[r.EntityType];
        var unknown = r.Changes.Keys.FirstOrDefault(k => !spec.ContainsKey(k));
        if (unknown is not null) return Fail<SuggestionView>(AdminError.Invalid, $"{unknown} cannot be changed by a suggestion.");
        if (r.Changes.ContainsKey("latitude") != r.Changes.ContainsKey("longitude")) return Fail<SuggestionView>(AdminError.Invalid, "Send latitude and longitude together.");
        var e = await store.EntityAsync(r.EntityType, r.EntityId, ct);
        if (e is null || !e.Active || !await store.RepMayWorkWithAsync(who.UserId, r.EntityType, r.EntityId, ct)) return Fail<SuggestionView>(AdminError.NotFound, $"{r.EntityType} not found.");

        var current = JsonNode.Parse(e.CurrentJson)!.AsObject();
        var diff = new JsonObject();
        foreach (var (field, raw) in r.Changes)
        {
            var (val, err) = await ParseAsync(field, spec[field], raw, ct);
            if (err is not null) return Fail<SuggestionView>(AdminError.Invalid, err);
            var from = current[field]?.DeepClone();
            var to = val is null ? null : JsonSerializer.SerializeToNode(val);
            if (Same(from, to)) continue;
            diff[field] = new JsonObject { ["from"] = from, ["to"] = to };
        }
        if (diff.Count == 0) return Fail<SuggestionView>(AdminError.Invalid, "Nothing differs from the current data.");
        var json = diff.ToJsonString();
        var id = await store.CreateAsync(r.EntityType, r.EntityId, json, note, who.UserId, r.ClientSuggestionId,
            new AuditRecord(who.UserId, "master_data.suggest", r.EntityType, r.EntityId.ToString(), AfterJson: json, Ip: ip), ct);
        return AdminResult<SuggestionView>.Ok(View((await store.GetAsync(id, ct))!));
    }

    private async Task<bool> SeesAsync(SuggestionRow s, SugCaller who, CancellationToken ct)
    {
        if (s.ProposedBy == who.UserId) return true;
        if (!who.CanReview) return false;
        var e = await store.EntityAsync(s.EntityType, s.EntityId, ct);
        return e is not null && OrderDeskService.InScope(e.AreaId, who.Scopes);
    }

    public async Task<AdminResult<SuggestionView>> GetAsync(Guid id, SugCaller who, CancellationToken ct = default)
    {
        var s = await store.GetAsync(id, ct);
        return s is null || !await SeesAsync(s, who, ct) ? Fail<SuggestionView>(AdminError.NotFound, "Suggestion not found.") : AdminResult<SuggestionView>.Ok(View(s));
    }

    public async Task<AdminResult<SuggestionPage>> ListAsync(SuggestionQuery q, SugCaller who, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not ("pending" or "approved" or "rejected")) return Fail<SuggestionPage>(AdminError.Invalid, "Unknown status.");
        if (q.EntityType is not null && q.EntityType is not ("doctor" or "pharmacy")) return Fail<SuggestionPage>(AdminError.Invalid, "The type is doctor or pharmacy.");
        var filter = who.CanReview ? new SuggestionFilter(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), null) : new SuggestionFilter(null, who.UserId);
        var (items, total) = await store.ListAsync(q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100) }, filter, ct);
        return AdminResult<SuggestionPage>.Ok(new SuggestionPage(items.Select(View).ToList(), total));
    }

    public async Task<AdminResult<SuggestionView>> ReviewAsync(Guid id, ReviewRequest r, SugCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanReview) return Fail<SuggestionView>(AdminError.Forbidden, "Only a reviewer answers suggestions.");
        var reason = Blank(r.Reason);
        if (!r.Approve && reason is null) return Fail<SuggestionView>(AdminError.Invalid, "A reason is required to reject.");
        if ((reason?.Length ?? 0) > 500) return Fail<SuggestionView>(AdminError.Invalid, "The reason is limited to 500 characters.");
        var s = await store.GetAsync(id, ct);
        if (s is null) return Fail<SuggestionView>(AdminError.NotFound, "Suggestion not found.");
        var e = await store.EntityAsync(s.EntityType, s.EntityId, ct);
        if (e is null || !OrderDeskService.InScope(e.AreaId, who.Scopes)) return Fail<SuggestionView>(AdminError.NotFound, "Suggestion not found.");
        var apply = new Dictionary<string, object?>();
        if (r.Approve)
        {
            var spec = Fields[s.EntityType];
            foreach (var p in JsonDocument.Parse(s.ChangesJson).RootElement.EnumerateObject())
                apply[p.Name] = FromJson(spec[p.Name], p.Value.GetProperty("to"));
        }
        var audit = new AuditRecord(who.UserId, r.Approve ? "master_data.approve" : "master_data.reject", s.EntityType, s.EntityId.ToString(), s.ChangesJson, JsonSerializer.Serialize(new { reason }), ip);
        switch (await store.ReviewAsync(id, r.Approve, who.UserId, reason, apply, audit, ct))
        {
            case ReviewOutcome.NotFound: return Fail<SuggestionView>(AdminError.NotFound, "Suggestion not found.");
            case ReviewOutcome.NotPending: return Fail<SuggestionView>(AdminError.Conflict, "That suggestion was already answered.");
            case ReviewOutcome.ApplyFailed: return Fail<SuggestionView>(AdminError.Conflict, "The change could not be applied (a value clashes with existing data); it stays pending.");
        }
        try
        {
            var loc = await store.LocaleAsync(s.ProposedBy, ct);
            if (loc is not null)
                await notify.NotifyAsync(new NotifyRequest(s.ProposedBy, "master_data.reviewed", new Dictionary<string, string> { ["name"] = s.EntityName, ["status"] = r.Approve ? "approved" : "rejected", ["reason"] = reason ?? "-" }, loc, "master_data_suggestion", id), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* a failed notice never undoes the review */ }
        return AdminResult<SuggestionView>.Ok(View((await store.GetAsync(id, ct))!));
    }

    public async Task<AdminResult<CodeResult>> NextCodeAsync(string type, SugCaller who, CancellationToken ct = default)
    {
        if (!who.CanReview) return Fail<CodeResult>(AdminError.Forbidden, "Only a reviewer asks for a new code.");
        if (type is not ("doctor" or "pharmacy")) return Fail<CodeResult>(AdminError.Invalid, "The type is doctor or pharmacy.");
        return AdminResult<CodeResult>.Ok(new(type, await store.NextCodeAsync(type, ct)));
    }
}
