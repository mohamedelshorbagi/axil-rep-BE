using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Domain.Notifications;
using AxilRep.Domain.Sms;

namespace AxilRep.Tests;

public class NotificationApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<(Guid Id, string Token)> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        var user = factory.AddUser(email, "Passw0rd!x", permissions, []);
        var r = await _client.PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        return (user.Id, body.GetProperty("accessToken").GetString()!);
    }

    private static HttpRequestMessage Req(HttpMethod m, string url, string token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        r.Headers.Authorization = new("Bearer", token);
        return r;
    }

    private static Notification Make(Guid user, string title = "t") => new()
    {
        UserId = user, EventType = "order.status_changed", TitleEn = title, TitleAr = title, BodyEn = "b", BodyAr = "b"
    };

    [Fact]
    public async Task Inbox_requires_sign_in()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/notifications")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/sms/messages")).StatusCode);
    }

    [Fact]
    public async Task A_user_sees_only_their_own_notifications_and_can_mark_them_read()
    {
        var (me, token) = await SignInAsync();
        var other = Guid.NewGuid();
        var mine = Make(me);
        await factory.Notifications.AddAsync(mine);
        await factory.Notifications.AddAsync(Make(me));
        await factory.Notifications.AddAsync(Make(other));

        var list = await (await _client.SendAsync(Req(HttpMethod.Get, "/notifications", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, list.GetArrayLength());

        var count = await (await _client.SendAsync(Req(HttpMethod.Get, "/notifications/unread-count", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, count.GetProperty("count").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(Req(HttpMethod.Post, $"/notifications/{mine.Id}/read", token))).StatusCode);
        var unread = await (await _client.SendAsync(Req(HttpMethod.Get, "/notifications?unreadOnly=true", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, unread.GetArrayLength());
    }

    [Fact]
    public async Task Marking_someone_elses_notification_is_not_found_and_changes_nothing()
    {
        var (_, token) = await SignInAsync();
        var other = Make(Guid.NewGuid());
        await factory.Notifications.AddAsync(other);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.SendAsync(Req(HttpMethod.Post, $"/notifications/{other.Id}/read", token))).StatusCode);
        Assert.Null(other.ReadAt);
    }

    [Fact]
    public async Task Read_all_marks_only_own_unread_notifications()
    {
        var (me, token) = await SignInAsync();
        await factory.Notifications.AddAsync(Make(me));
        await factory.Notifications.AddAsync(Make(me));
        var theirs = Make(Guid.NewGuid());
        await factory.Notifications.AddAsync(theirs);
        var r = await (await _client.SendAsync(Req(HttpMethod.Post, "/notifications/read-all", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, r.GetProperty("marked").GetInt32());
        Assert.Null(theirs.ReadAt);
    }

    [Fact]
    public async Task Device_token_can_be_registered_validated_and_removed()
    {
        var (me, token) = await SignInAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(Req(HttpMethod.Put, "/devices", token, new { platform = "android", token = "fcm-1" }))).StatusCode);
        Assert.Contains(factory.Notifications.Devices, d => d.UserId == me && d.Token == "fcm-1");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(Req(HttpMethod.Put, "/devices", token, new { platform = "palm", token = "x" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(Req(HttpMethod.Put, "/devices", token, new { platform = "web", token = " " }))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(Req(HttpMethod.Delete, "/devices?token=fcm-1", token))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.SendAsync(Req(HttpMethod.Delete, "/devices?token=fcm-1", token))).StatusCode);
    }

    [Fact]
    public async Task Sms_report_needs_its_permissions_and_resend_retries_a_failed_message()
    {
        var failed = new SmsMessage { RecipientPhone = "+2010", EventType = "order.status_changed", Body = "b", Status = SmsStatus.Failed, Error = "x", Attempts = 3 };
        await factory.Sms.AddAsync(failed);

        var (_, plain) = await SignInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(Req(HttpMethod.Get, "/sms/messages", plain))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(Req(HttpMethod.Post, $"/sms/messages/{failed.Id}/resend", plain))).StatusCode);

        var (_, viewer) = await SignInAsync("sms.view");
        var page = await (await _client.SendAsync(Req(HttpMethod.Get, "/sms/messages?status=failed", viewer))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(page.GetProperty("total").GetInt32() >= 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(Req(HttpMethod.Get, "/sms/messages?status=weird", viewer))).StatusCode);
        var report = await (await _client.SendAsync(Req(HttpMethod.Get, "/sms/report", viewer))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(report.GetArrayLength() >= 1);

        var (_, admin) = await SignInAsync("sms.resend");
        var resent = await _client.SendAsync(Req(HttpMethod.Post, $"/sms/messages/{failed.Id}/resend", admin));
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        Assert.Equal(SmsStatus.Sent, failed.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.SendAsync(Req(HttpMethod.Post, $"/sms/messages/{failed.Id}/resend", admin))).StatusCode);
    }
}
