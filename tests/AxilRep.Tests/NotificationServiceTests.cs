using AxilRep.Application.Notifications;
using AxilRep.Application.Sms;
using AxilRep.Domain.Sms;
using AxilRep.Infrastructure.Sms;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class NotificationServiceTests
{
    private readonly FakeNotificationStore _store = new();
    private readonly InMemorySmsMessageStore _smsStore = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
    private readonly Guid _user = Guid.NewGuid();

    private sealed class SwitchableSender : ISmsSender
    {
        public bool Ok { get; set; } = true;
        public string ProviderName => "switch";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) =>
            Task.FromResult(Ok ? new SmsSendResult(true, "m-1", null) : new SmsSendResult(false, null, "gateway down"));
    }

    private (NotificationService Svc, SmsService Sms, SwitchableSender Sender) Build(FakePushSender? push = null, int maxAttempts = 3)
    {
        var sender = new SwitchableSender();
        var sms = new SmsService(sender, _smsStore, new SmsOptions { MaxAttempts = maxAttempts }, _clock);
        return (new NotificationService(_store, push ?? new FakePushSender(), sms, _clock), sms, sender);
    }

    private static Dictionary<string, string> Args(params (string, string)[] a) => a.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public async Task Renders_both_languages_and_stores_the_in_app_notification()
    {
        var (svc, _, _) = Build();
        var r = await svc.NotifyAsync(new NotifyRequest(_user, "order.status_changed", Args(("order", "A-17"), ("status", "accepted")),
            RefType: "order", RefId: Guid.Parse("11111111-1111-1111-1111-111111111111")));
        Assert.Equal("Order A-17 is now accepted.", r.Notification.BodyEn);
        Assert.Contains("A-17", r.Notification.BodyAr);
        Assert.Single(_store.Notifications);
        Assert.Null(r.Sms);
    }

    [Fact]
    public async Task Pushes_to_every_device_in_the_users_language()
    {
        var push = new FakePushSender();
        var (svc, _, _) = Build(push);
        await _store.UpsertDeviceTokenAsync(_user, "android", "t1", _clock.GetUtcNow());
        await _store.UpsertDeviceTokenAsync(_user, "web", "t2", _clock.GetUtcNow());
        var r = await svc.NotifyAsync(new NotifyRequest(_user, "registration.approved", Args(("pharmacy", "Nile")), Locale: "ar"));
        Assert.Equal(2, r.PushSent);
        Assert.All(push.Sent, p => Assert.Equal("تمت الموافقة على التسجيل", p.Title));
    }

    [Fact]
    public async Task A_failing_or_throwing_push_does_not_stop_the_notification_or_the_sms()
    {
        var (svc, _, _) = Build(new FakePushSender(throws: true));
        await _store.UpsertDeviceTokenAsync(_user, "android", "t1", _clock.GetUtcNow());
        var r = await svc.NotifyAsync(new NotifyRequest(_user, "registration.rejected", Args(("reason", "missing license")), SmsPhone: "+201000000001"));
        Assert.Equal(1, r.PushFailed);
        Assert.Single(r.PushErrors);
        Assert.Single(_store.Notifications);
        Assert.Equal(SmsStatus.Sent, r.Sms!.Status);
    }

    [Fact]
    public async Task Sms_goes_to_the_separate_table_in_the_users_language_and_not_to_notifications()
    {
        var (svc, _, _) = Build();
        var r = await svc.NotifyAsync(new NotifyRequest(_user, "order.status_changed", Args(("order", "A-1"), ("status", "delivered")),
            Locale: "ar", SmsPhone: "+201000000001", PharmacyId: Guid.NewGuid()));
        var page = await _smsStore.ListAsync(new SmsQuery());
        var m = Assert.Single(page.Items);
        Assert.Equal("ar", m.Language);
        Assert.Equal("order.status_changed", m.EventType);
        Assert.NotNull(r.Sms!.PharmacyId);
        Assert.Single(_store.Notifications);
    }

    [Fact]
    public async Task Unknown_event_and_missing_placeholder_values_are_rejected()
    {
        var (svc, _, _) = Build();
        await Assert.ThrowsAsync<ArgumentException>(() => svc.NotifyAsync(new NotifyRequest(_user, "nope", Args())));
        await Assert.ThrowsAsync<ArgumentException>(() => svc.NotifyAsync(new NotifyRequest(_user, "order.status_changed", Args(("order", "A-1")))));
        Assert.Empty(_store.Notifications);
    }

    [Fact]
    public async Task Every_template_has_both_languages_and_renders_with_its_placeholders()
    {
        foreach (var (key, t) in NotificationTemplates.All)
        {
            foreach (var text in new[] { t.TitleEn, t.TitleAr, t.BodyEn, t.BodyAr, t.SmsEn, t.SmsAr })
                Assert.False(string.IsNullOrWhiteSpace(text), key);
            // same placeholders in English and Arabic
            static IEnumerable<string> Names(string s) => System.Text.RegularExpressions.Regex.Matches(s, @"\{(\w+)\}").Select(m => m.Groups[1].Value).OrderBy(x => x);
            Assert.Equal(Names(t.BodyEn), Names(t.BodyAr));
            Assert.Equal(Names(t.SmsEn), Names(t.SmsAr));
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Failed_sms_is_retried_until_the_limit_and_each_attempt_is_counted()
    {
        var (_, sms, sender) = Build(maxAttempts: 3);
        sender.Ok = false;
        var m = await sms.SendAsync(new SmsMessage { RecipientPhone = "+2010", EventType = "e", Body = "b" });
        Assert.Equal(1, m.Attempts);
        Assert.Equal(1, await sms.RetryDueAsync());
        Assert.Equal(1, await sms.RetryDueAsync());
        Assert.Equal(3, m.Attempts);
        Assert.Equal(0, await sms.RetryDueAsync()); // limit reached
        sender.Ok = true;
        Assert.Equal(SmsStatus.Failed, m.Status);
    }

    [Fact]
    public async Task Retry_that_succeeds_marks_sent_and_clears_the_error()
    {
        var (_, sms, sender) = Build();
        sender.Ok = false;
        var m = await sms.SendAsync(new SmsMessage { RecipientPhone = "+2010", EventType = "e", Body = "b" });
        Assert.Equal("gateway down", m.Error);
        sender.Ok = true;
        await sms.RetryDueAsync();
        Assert.Equal(SmsStatus.Sent, m.Status);
        Assert.Null(m.Error);
        Assert.Equal(_clock.GetUtcNow(), m.SentAt);
    }

    [Fact]
    public async Task Manual_resend_works_past_the_automatic_limit_and_only_for_failed_messages()
    {
        var (_, sms, sender) = Build(maxAttempts: 1);
        sender.Ok = false;
        var failed = await sms.SendAsync(new SmsMessage { RecipientPhone = "+2010", EventType = "e", Body = "b" });
        Assert.Equal(0, await sms.RetryDueAsync());
        sender.Ok = true;
        var again = await sms.ResendAsync(failed.Id);
        Assert.Equal(SmsStatus.Sent, again!.Status);
        Assert.Null(await sms.ResendAsync(failed.Id)); // already sent
        Assert.Null(await sms.ResendAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task A_provider_that_throws_is_recorded_as_failed_not_lost()
    {
        var sms = new SmsService(new ThrowingSender(), _smsStore, new SmsOptions(), _clock);
        var m = await sms.SendAsync(new SmsMessage { RecipientPhone = "+2010", EventType = "e", Body = "b" });
        Assert.Equal(SmsStatus.Failed, m.Status);
        Assert.Equal("boom", m.Error);
        Assert.Single((await _smsStore.ListAsync(new SmsQuery())).Items);
    }

    private sealed class ThrowingSender : ISmsSender
    {
        public string ProviderName => "throw";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) => throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task Report_counts_by_event_type_and_status()
    {
        var (_, sms, sender) = Build();
        await sms.SendAsync(new SmsMessage { RecipientPhone = "+1", EventType = "a", Body = "b" });
        sender.Ok = false;
        await sms.SendAsync(new SmsMessage { RecipientPhone = "+2", EventType = "a", Body = "b" });
        await sms.SendAsync(new SmsMessage { RecipientPhone = "+3", EventType = "b", Body = "b" });
        var counts = await _smsStore.CountAsync(null, null);
        Assert.Equal(1, counts.Single(c => c.EventType == "a" && c.Status == SmsStatus.Sent).Count);
        Assert.Equal(1, counts.Single(c => c.EventType == "a" && c.Status == SmsStatus.Failed).Count);
        Assert.Equal(1, counts.Single(c => c.EventType == "b").Count);
    }
}
