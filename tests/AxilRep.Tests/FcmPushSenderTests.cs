using AxilRep.Application.Notifications;
using AxilRep.Infrastructure;
using AxilRep.Infrastructure.Notifications;
using AxilRep.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AxilRep.Tests;

public class FcmPushSenderTests
{
    private sealed class FakeGateway(Exception? throws = null) : IFcmGateway
    {
        public List<string> Tokens { get; } = [];
        public Task SendAsync(string token, string title, string body, CancellationToken ct)
        {
            if (throws is not null) throw throws;
            Tokens.Add(token);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Successful_send_reports_success()
    {
        var gw = new FakeGateway();
        var r = await new FcmPushSender(gw).SendAsync("android", "tok", "t", "b");
        Assert.True(r.Success);
        Assert.Equal(["tok"], gw.Tokens);
    }

    [Fact]
    public async Task Unexpected_errors_become_a_failed_result_not_an_exception()
    {
        var r = await new FcmPushSender(new FakeGateway(new HttpRequestException("net down"))).SendAsync("web", "tok", "t", "b");
        Assert.False(r.Success);
        Assert.False(r.TokenInvalid);
        Assert.Equal("net down", r.Error);
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new FcmPushSender(new FakeGateway(new OperationCanceledException())).SendAsync("web", "tok", "t", "b"));
    }

    [Fact]
    public async Task A_token_the_provider_rejects_as_invalid_is_removed_from_the_user()
    {
        var store = new FakeNotificationStore();
        var user = Guid.NewGuid();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        await store.UpsertDeviceTokenAsync(user, "android", "stale", clock.GetUtcNow());
        await store.UpsertDeviceTokenAsync(user, "android", "fresh", clock.GetUtcNow());
        var push = new InvalidTokenPush("stale");
        var sms = new AxilRep.Application.Sms.SmsService(new InvalidSms(), new AxilRep.Infrastructure.Sms.InMemorySmsMessageStore(), new AxilRep.Application.Sms.SmsOptions(), clock);
        var svc = new NotificationService(store, push, sms, clock);
        var r = await svc.NotifyAsync(new NotifyRequest(user, "order.status_changed",
            new Dictionary<string, string> { ["order"] = "1", ["status"] = "x" }));
        Assert.Equal(1, r.PushSent);
        Assert.Equal(1, r.PushFailed);
        Assert.Equal(["fresh"], store.Devices.Select(d => d.Token));
    }

    private sealed class InvalidTokenPush(string badToken) : IPushSender
    {
        public string ProviderName => "t";
        public Task<PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default) =>
            Task.FromResult(token == badToken ? new PushResult(false, "Unregistered", TokenInvalid: true) : new PushResult(true, null));
    }

    private sealed class InvalidSms : AxilRep.Application.Sms.ISmsSender
    {
        public string ProviderName => "t";
        public Task<AxilRep.Application.Sms.SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) =>
            Task.FromResult(new AxilRep.Application.Sms.SmsSendResult(true, "1", null));
    }

    private static IServiceCollection Register(Dictionary<string, string?> settings)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddLogging().AddInfrastructure(cfg);
    }

    private static readonly Dictionary<string, string?> Base = new()
    {
        ["Auth:JwtKey"] = "test-key-test-key-test-key-test-key-1234",
        ["ConnectionStrings:Default"] = "Host=unused;Database=unused"
    };

    [Fact]
    public void Provider_defaults_to_log_and_unknown_providers_are_refused_at_startup()
    {
        using var ok = Register(Base).BuildServiceProvider();
        Assert.Equal("log", ok.GetRequiredService<IPushSender>().ProviderName);
        var bad = new Dictionary<string, string?>(Base) { ["Push:Provider"] = "carrier-pigeon" };
        Assert.Throws<InvalidOperationException>(() => Register(bad));
    }

    [Fact]
    public void Fcm_provider_without_credentials_fails_when_first_used_with_a_clear_message()
    {
        var fcm = new Dictionary<string, string?>(Base) { ["Push:Provider"] = "fcm" };
        using var sp = Register(fcm).BuildServiceProvider();
        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IPushSender>());
        Assert.Contains("Push:Fcm:Credentials", ex.Message);
    }
}
