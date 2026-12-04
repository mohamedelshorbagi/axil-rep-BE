using System.Security.Claims;
using AxilRep.Application.Notifications;
using AxilRep.Application.Sms;
using AxilRep.Domain.Sms;

namespace AxilRep.Api.Notifications;

public sealed record RegisterDeviceRequest(string Platform, string Token);

public static class NotificationEndpoints
{
    private static readonly string[] Platforms = ["android", "ios", "web"];

    private static Guid? UserId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub"), out var id) ? id : null;

    public static void MapNotificationEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/notifications").WithTags("Notifications").RequireAuthorization();

        g.MapGet("/", async (ClaimsPrincipal user, INotificationStore store, bool? unreadOnly, int? take, CancellationToken ct) =>
            UserId(user) is { } id
                ? Results.Ok(await store.ListForUserAsync(id, unreadOnly ?? false, take ?? 50, ct))
                : Results.Unauthorized());

        g.MapGet("/unread-count", async (ClaimsPrincipal user, INotificationStore store, CancellationToken ct) =>
            UserId(user) is { } id ? Results.Ok(new { count = await store.CountUnreadAsync(id, ct) }) : Results.Unauthorized());

        g.MapPost("/{id:guid}/read", async (Guid id, ClaimsPrincipal user, INotificationStore store, TimeProvider clock, CancellationToken ct) =>
            UserId(user) is not { } uid ? Results.Unauthorized()
                : await store.MarkReadAsync(uid, id, clock.GetUtcNow(), ct) ? Results.NoContent() : Results.NotFound());

        g.MapPost("/read-all", async (ClaimsPrincipal user, INotificationStore store, TimeProvider clock, CancellationToken ct) =>
            UserId(user) is { } id ? Results.Ok(new { marked = await store.MarkAllReadAsync(id, clock.GetUtcNow(), ct) }) : Results.Unauthorized());

        var d = app.MapGroup("/devices").WithTags("Notifications").RequireAuthorization();

        d.MapPut("/", async (RegisterDeviceRequest r, ClaimsPrincipal user, INotificationStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (UserId(user) is not { } id) return Results.Unauthorized();
            if (!Platforms.Contains(r.Platform) || string.IsNullOrWhiteSpace(r.Token))
                return Results.Problem(statusCode: 400, title: "Platform must be android, ios or web and the token must not be empty");
            await store.UpsertDeviceTokenAsync(id, r.Platform, r.Token.Trim(), clock.GetUtcNow(), ct);
            return Results.NoContent();
        });

        d.MapDelete("/", async (string token, ClaimsPrincipal user, INotificationStore store, CancellationToken ct) =>
            UserId(user) is not { } id ? Results.Unauthorized()
                : await store.RemoveDeviceTokenAsync(id, token, ct) ? Results.NoContent() : Results.NotFound());

        var s = app.MapGroup("/sms").WithTags("SMS");

        s.MapGet("/messages", async (ISmsMessageStore store, string? status, string? eventType, string? phone,
            DateTimeOffset? from, DateTimeOffset? to, int? skip, int? take, CancellationToken ct) =>
        {
            SmsStatus? parsed = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<SmsStatus>(status, true, out var st))
                    return Results.Problem(statusCode: 400, title: "Unknown status");
                parsed = st;
            }
            var page = await store.ListAsync(new SmsQuery(parsed, eventType, phone, from, to, skip ?? 0, take ?? 50), ct);
            return Results.Ok(page);
        }).RequireAuthorization("perm:sms.view");

        s.MapGet("/report", async (ISmsMessageStore store, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
            Results.Ok(await store.CountAsync(from, to, ct))).RequireAuthorization("perm:sms.view");

        s.MapPost("/messages/{id:guid}/resend", async (Guid id, SmsService sms, CancellationToken ct) =>
        {
            var m = await sms.ResendAsync(id, ct);
            return m is null ? Results.Problem(statusCode: 404, title: "No failed message with this id") : Results.Ok(m);
        }).RequireAuthorization("perm:sms.resend");
    }
}
