using AxilRep.Application.Auth;
using AxilRep.Application.Sms;
using AxilRep.Domain.Identity;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Sms;
using AxilRep.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace AxilRep.Tests;

public class AuthServiceTests
{
    private readonly FakeAuthStore _store = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
    private readonly IdentityPasswordHasher _hasher = new();
    private readonly CapturingSender _sender = new();
    private readonly AuthService _auth;
    private readonly UserAccount _sales;

    public AuthServiceTests()
    {
        var sms = new SmsService(_sender, new InMemorySmsMessageStore(), new SmsOptions(), _clock);
        _auth = new AuthService(_store, _hasher, new FakeTokenIssuer(), sms, new AuthOptions(), _clock);
        _sales = Add("Sara", "sara@example.com", "+201000000001", "Passw0rd!", active: true);
    }

    private UserAccount Add(string name, string? email, string? phone, string? password, bool active)
    {
        var u = new UserAccount(Guid.NewGuid(), name, email, phone, password is null ? null : _hasher.Hash(password),
            password is null, active, "en", ["sales_rep"], [], ["global"]);
        _store.Users.Add(u);
        return u;
    }

    [Fact]
    public async Task Login_with_email_and_correct_password_returns_tokens()
    {
        var r = await _auth.LoginAsync("SARA@example.com", "Passw0rd!", "test");
        Assert.True(r.Succeeded);
        Assert.StartsWith("access-", r.Value!.AccessToken);
        Assert.Single(_store.Sessions);
    }

    [Fact]
    public async Task Login_with_phone_works_for_pharmacy_style_sign_in()
    {
        var r = await _auth.LoginAsync("+201000000001", "Passw0rd!", null);
        Assert.True(r.Succeeded);
    }

    [Theory]
    [InlineData("sara@example.com", "wrong-password1")]
    [InlineData("nobody@example.com", "Passw0rd!")]
    [InlineData("", "Passw0rd!")]
    public async Task Login_with_bad_credentials_is_rejected_with_the_same_error(string who, string password)
    {
        var r = await _auth.LoginAsync(who, password, null);
        Assert.Equal(AuthError.InvalidCredentials, r.Error);
        Assert.Empty(_store.Sessions);
    }

    [Fact]
    public async Task Inactive_user_cannot_sign_in()
    {
        Add("Off", "off@example.com", null, "Passw0rd!", active: false);
        var r = await _auth.LoginAsync("off@example.com", "Passw0rd!", null);
        Assert.Equal(AuthError.InvalidCredentials, r.Error);
    }

    [Fact]
    public async Task User_without_a_password_yet_cannot_sign_in()
    {
        Add("New", "new@example.com", null, null, active: true);
        var r = await _auth.LoginAsync("new@example.com", "anything1", null);
        Assert.Equal(AuthError.InvalidCredentials, r.Error);
    }

    [Fact]
    public async Task Refresh_rotates_the_token_and_the_old_one_stops_working()
    {
        var first = (await _auth.LoginAsync("sara@example.com", "Passw0rd!", null)).Value!;
        var second = await _auth.RefreshAsync(first.RefreshToken);
        Assert.True(second.Succeeded);
        Assert.NotEqual(first.RefreshToken, second.Value!.RefreshToken);
        Assert.Equal(AuthError.InvalidToken, (await _auth.RefreshAsync(first.RefreshToken)).Error);
    }

    [Fact]
    public async Task Reusing_an_old_refresh_token_revokes_the_whole_family()
    {
        var first = (await _auth.LoginAsync("sara@example.com", "Passw0rd!", null)).Value!;
        var second = (await _auth.RefreshAsync(first.RefreshToken)).Value!;
        await _auth.RefreshAsync(first.RefreshToken); // theft signal
        Assert.Equal(AuthError.InvalidToken, (await _auth.RefreshAsync(second.RefreshToken)).Error);
    }

    [Fact]
    public async Task Expired_refresh_token_is_rejected()
    {
        var first = (await _auth.LoginAsync("sara@example.com", "Passw0rd!", null)).Value!;
        _clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(AuthError.InvalidToken, (await _auth.RefreshAsync(first.RefreshToken)).Error);
    }

    [Fact]
    public async Task Logout_revokes_the_refresh_token()
    {
        var first = (await _auth.LoginAsync("sara@example.com", "Passw0rd!", null)).Value!;
        await _auth.LogoutAsync(first.RefreshToken);
        Assert.Equal(AuthError.InvalidToken, (await _auth.RefreshAsync(first.RefreshToken)).Error);
    }

    [Fact]
    public async Task Refresh_fails_after_the_user_is_deactivated()
    {
        var first = (await _auth.LoginAsync("sara@example.com", "Passw0rd!", null)).Value!;
        var i = _store.Users.FindIndex(u => u.Id == _sales.Id);
        _store.Users[i] = _sales with { IsActive = false };
        Assert.Equal(AuthError.InvalidToken, (await _auth.RefreshAsync(first.RefreshToken)).Error);
    }

    [Fact]
    public async Task First_password_link_sets_the_password_once_and_the_user_can_sign_in()
    {
        var user = Add("Pharma", null, "+201000000002", null, active: true);
        var raw = await _auth.CreatePasswordLinkAsync(user.Id, PasswordPurpose.SetPassword);

        Assert.True((await _auth.SetPasswordAsync(raw, "NewPass123")).Succeeded);
        Assert.Equal(AuthError.InvalidToken, (await _auth.SetPasswordAsync(raw, "Another123")).Error); // single use
        Assert.True((await _auth.LoginAsync("+201000000002", "NewPass123", null)).Succeeded);
    }

    [Fact]
    public async Task Password_link_expires_after_24_hours()
    {
        var raw = await _auth.CreatePasswordLinkAsync(_sales.Id, PasswordPurpose.ResetPassword);
        _clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        Assert.Equal(AuthError.InvalidToken, (await _auth.SetPasswordAsync(raw, "NewPass123")).Error);
    }

    [Fact]
    public async Task Password_link_still_works_just_before_24_hours()
    {
        var raw = await _auth.CreatePasswordLinkAsync(_sales.Id, PasswordPurpose.ResetPassword);
        _clock.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));
        Assert.True((await _auth.SetPasswordAsync(raw, "NewPass123")).Succeeded);
    }

    [Theory]
    [InlineData("short1")]
    [InlineData("onlyletters")]
    [InlineData("12345678")]
    public async Task Weak_passwords_are_rejected_and_do_not_burn_the_link(string weak)
    {
        var raw = await _auth.CreatePasswordLinkAsync(_sales.Id, PasswordPurpose.ResetPassword);
        Assert.Equal(AuthError.WeakPassword, (await _auth.SetPasswordAsync(raw, weak)).Error);
        Assert.True((await _auth.SetPasswordAsync(raw, "StrongPass1")).Succeeded);
    }

    [Fact]
    public async Task Setting_a_password_signs_the_user_out_everywhere()
    {
        var first = (await _auth.LoginAsync("sara@example.com", "Passw0rd!", null)).Value!;
        var raw = await _auth.CreatePasswordLinkAsync(_sales.Id, PasswordPurpose.ResetPassword);
        await _auth.SetPasswordAsync(raw, "BrandNew123");
        Assert.Equal(AuthError.InvalidToken, (await _auth.RefreshAsync(first.RefreshToken)).Error);
        Assert.False((await _auth.LoginAsync("sara@example.com", "Passw0rd!", null)).Succeeded);
    }

    [Fact]
    public async Task Reset_request_sends_an_sms_link_to_a_known_phone()
    {
        await _auth.RequestPasswordResetAsync("sara@example.com");
        var sent = Assert.Single(_sender.Sent);
        Assert.Equal("+201000000001", sent.Phone);
        Assert.Contains("/set-password?token=", sent.Body);
        Assert.Single(_store.Tokens);
    }

    [Fact]
    public async Task Reset_request_for_an_unknown_account_does_nothing_and_does_not_fail()
    {
        await _auth.RequestPasswordResetAsync("nobody@example.com");
        Assert.Empty(_sender.Sent);
        Assert.Empty(_store.Tokens);
    }

    private sealed class CapturingSender : ISmsSender
    {
        public List<(string Phone, string Body)> Sent { get; } = [];
        public string ProviderName => "test";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default)
        {
            Sent.Add((phone, body));
            return Task.FromResult(new SmsSendResult(true, "id", null));
        }
    }
}
