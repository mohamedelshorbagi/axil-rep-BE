using System.Security.Claims;
using System.Text.Json;
using AxilRep.Api.Admin;
using AxilRep.Api.FieldWork;
using AxilRep.Api.PharmacyStock;
using AxilRep.Api.Suggestions;
using AxilRep.Application.Admin;
using AxilRep.Application.FieldWork;
using AxilRep.Application.PharmacyStock;
using AxilRep.Application.Suggestions;
using AxilRep.Application.Sync;

namespace AxilRep.Api.Sync;

public sealed record PushOperation(Guid ClientId, string? Kind, JsonElement Payload);
public sealed record PushRequest(IReadOnlyList<PushOperation>? Operations);
public sealed record VisitRatingsPayload(Guid VisitId, IReadOnlyList<RatingInput>? Items);

/// <summary>Offline sync for the phone: <c>GET /sync/changes</c> (what changed after a number) and <c>POST /sync/push</c> (a batch of operations, each safe to send again).</summary>
public static class SyncEndpoints
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static OpOutcome Out<T>(AdminResult<T> r)
    {
        if (r.Succeeded) return new(200, JsonSerializer.SerializeToElement(r.Value, Web));
        var status = r.Error switch { AdminError.NotFound => 404, AdminError.Conflict => 409, AdminError.Forbidden => 403, _ => 400 };
        return new(status, JsonSerializer.SerializeToElement(new { error = r.Message }, Web));
    }

    private static T? Read<T>(JsonElement p) { try { return p.ValueKind == JsonValueKind.Object ? p.Deserialize<T>(Web) : default; } catch (JsonException) { return default; } }
    private static OpOutcome Bad(string m) => new(400, JsonSerializer.SerializeToElement(new { error = m }, Web));

    // kind -> (module that must be on, what to run)
    private static readonly Dictionary<string, (string Module, Func<JsonElement, ClaimsPrincipal, string?, IServiceProvider, CancellationToken, Task<OpOutcome>> Run)> Handlers = new()
    {
        ["doctor_request.raise"] = ("visits", async (p, u, ip, sp, ct) => Read<RaiseRequest>(p) is { } r ? Out(await sp.GetRequiredService<FieldWorkService>().RaiseAsync(r, FieldWorkEndpoints.Caller(u), ip, ct)) : Bad("Bad payload.")),
        ["reminder.add"] = ("visits", async (p, u, ip, sp, ct) => Read<ReminderInput>(p) is { } r ? Out(await sp.GetRequiredService<FieldWorkService>().AddReminderAsync(r, FieldWorkEndpoints.Caller(u), ct)) : Bad("Bad payload.")),
        ["joint_visit.request"] = ("visits", async (p, u, ip, sp, ct) => Read<JointVisitInput>(p) is { } r ? Out(await sp.GetRequiredService<FieldWorkService>().RequestJointAsync(r, FieldWorkEndpoints.Caller(u), ip, ct)) : Bad("Bad payload.")),
        ["visit.ratings"] = ("visits", async (p, u, ip, sp, ct) => Read<VisitRatingsPayload>(p) is { } r ? Out(await sp.GetRequiredService<FieldWorkService>().SetRatingsAsync(r.VisitId, new SetRatingsRequest(r.Items), FieldWorkEndpoints.Caller(u), ip, ct)) : Bad("Bad payload.")),
        ["master_data.suggest"] = ("doctors", async (p, u, ip, sp, ct) => Read<SuggestRequest>(p) is { } r ? Out(await sp.GetRequiredService<SuggestionService>().SuggestAsync(r, SuggestionEndpoints.Caller(u), ip, ct)) : Bad("Bad payload.")),
        ["pharmacy_stock.record"] = ("visits", async (p, u, ip, sp, ct) => Read<RecordStockRequest>(p) is { } r ? Out(await sp.GetRequiredService<PharmacyStockService>().RecordAsync(r, PharmacyStockEndpoints.Caller(u), ip, ct)) : Bad("Bad payload.")),
    };

    public static IReadOnlyCollection<string> Kinds => Handlers.Keys;

    public static void MapSyncEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/sync").WithTags("Sync").RequireAuthorization();
        g.MapGet("/head", async (SyncService s, CancellationToken ct) => Results.Ok(new { head = await s.HeadAsync(ct) }));
        g.MapGet("/kinds", () => Results.Ok(Kinds));
        g.MapGet("/changes", async (long? since, string? entities, int? take, SyncService s, CancellationToken ct) =>
        {
            var r = await s.PullAsync(since ?? 0, entities, take, ct);
            return r.Succeeded ? Results.Ok(r.Value) : Results.BadRequest(new { error = r.Message });
        });
        g.MapPost("/push", async (PushRequest req, SyncService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var ops = req.Operations ?? [];
            if (ops.Count == 0 || ops.Count > SyncService.MaxBatch) return Results.BadRequest(new { error = $"Send from 1 to {SyncService.MaxBatch} operations." });
            var uid = Guid.TryParse(me.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
            var ip = h.Connection.RemoteIpAddress?.ToString();
            var results = new List<OperationResult>();
            foreach (var op in ops)
            {
                var kind = op.Kind ?? "";
                if (!Handlers.TryGetValue(kind, out var handler))
                { results.Add(new(op.ClientId, kind, 400, JsonSerializer.SerializeToElement(new { error = "Unknown operation kind." }, Web), false)); continue; }
                if (!await RequireModuleFilter.IsEnabledAsync(h, handler.Module))
                { results.Add(new(op.ClientId, kind, 404, JsonSerializer.SerializeToElement(new { error = "That module is not enabled." }, Web), false)); continue; }
                results.Add(await s.RunOnceAsync(uid, op.ClientId, kind, () => handler.Run(op.Payload, me, ip, h.RequestServices, ct), ct));
            }
            return Results.Ok(new { results });
        });
    }
}
