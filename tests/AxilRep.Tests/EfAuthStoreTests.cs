using AxilRep.Domain.Identity;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Runs only when AXILR_TEST_DB points to a PostgreSQL with the axil-rep-DB identity schema applied (see tests/pg_scratch.sh).</summary>
public sealed class PgFactAttribute : FactAttribute
{
    public const string EnvVar = "AXILR_TEST_DB";

    public PgFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar)))
            Skip = $"{EnvVar} is not set; real-database test not run.";
    }
}

public class EfAuthStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;

    private static AxilDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);

    private static async Task<Guid> InsertUserAsync(string? email, string? phone, string? hash = "h")
    {
        var id = Guid.NewGuid();
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO app_user (id, full_name, email, phone, password_hash, must_set_password) VALUES (@id, 'Test', @e, @p, @h, @m)", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", (object?)email ?? DBNull.Value);
        cmd.Parameters.AddWithValue("p", (object?)phone ?? DBNull.Value);
        cmd.Parameters.AddWithValue("h", (object?)hash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("m", hash is null);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task ExecAsync(string sql, params (string, object)[] args)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        await cmd.ExecuteNonQueryAsync();
    }

    [PgFact]
    public async Task Finds_a_user_by_email_ignoring_case_and_by_phone_with_roles_permissions_and_scopes()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"Mixed.{tag}@Example.com";
        var phone = $"+2011{Random.Shared.Next(10000000, 99999999)}";
        var uid = await InsertUserAsync(email, phone);
        var district = Guid.NewGuid();
        await ExecAsync("INSERT INTO user_role (user_id, role_id) SELECT @u, id FROM role WHERE code = 'admin'", ("u", uid));
        await ExecAsync("INSERT INTO user_scope (user_id, scope_type, scope_ref) VALUES (@u, 'district', @r)", ("u", uid), ("r", district));

        await using var db = NewDb();
        var store = new EfAuthStore(db);
        var byEmail = await store.FindUserAsync(email.ToLowerInvariant());
        var byPhone = await store.FindUserAsync(phone);

        Assert.NotNull(byEmail);
        Assert.Equal(uid, byEmail!.Id);
        Assert.Equal(uid, byPhone!.Id);
        Assert.Contains("admin", byEmail.Roles);
        Assert.Contains("users.manage", byEmail.Permissions);
        Assert.Contains($"district:{district}", byEmail.Scopes);
        Assert.Null(await store.FindUserAsync($"nobody.{tag}@example.com"));
    }

    [PgFact]
    public async Task Refresh_rotation_works_once_and_the_second_use_of_the_same_token_fails()
    {
        var uid = await InsertUserAsync($"r{Guid.NewGuid():N}@t.com", null);
        var now = DateTimeOffset.UtcNow;
        var family = Guid.NewGuid();
        var first = new RefreshSession { UserId = uid, FamilyId = family, TokenHash = Guid.NewGuid().ToString("N"), IssuedAt = now, ExpiresAt = now.AddDays(30) };
        await using (var db = NewDb()) await new EfAuthStore(db).AddRefreshSessionAsync(first);

        RefreshSession Next() => new() { UserId = uid, FamilyId = family, TokenHash = Guid.NewGuid().ToString("N"), IssuedAt = now, ExpiresAt = now.AddDays(30) };
        await using (var db = NewDb())
        {
            var s = (await new EfAuthStore(db).FindRefreshSessionAsync(first.TokenHash))!;
            await new EfAuthStore(db).RotateRefreshSessionAsync(s, Next(), now);
        }

        await using (var db = NewDb())
        {
            var again = (await new EfAuthStore(db).FindRefreshSessionAsync(first.TokenHash))!;
            Assert.NotNull(again.RevokedAt);
            // Simulates a concurrent request that loaded the session before it was revoked.
            var stale = new RefreshSession { Id = again.Id, UserId = uid, FamilyId = family, TokenHash = again.TokenHash, IssuedAt = now, ExpiresAt = now.AddDays(30) };
            await Assert.ThrowsAsync<InvalidOperationException>(() => new EfAuthStore(db).RotateRefreshSessionAsync(stale, Next(), now));
        }
    }

    [PgFact]
    public async Task Revoking_a_family_revokes_all_its_tokens()
    {
        var uid = await InsertUserAsync($"f{Guid.NewGuid():N}@t.com", null);
        var now = DateTimeOffset.UtcNow;
        var family = Guid.NewGuid();
        var a = new RefreshSession { UserId = uid, FamilyId = family, TokenHash = Guid.NewGuid().ToString("N"), IssuedAt = now, ExpiresAt = now.AddDays(1) };
        await using var db = NewDb();
        var store = new EfAuthStore(db);
        await store.AddRefreshSessionAsync(a);
        await store.RevokeFamilyAsync(family, now);
        await using var db2 = NewDb();
        Assert.NotNull((await new EfAuthStore(db2).FindRefreshSessionAsync(a.TokenHash))!.RevokedAt);
    }

    [PgFact]
    public async Task Password_token_can_be_completed_once_and_signs_the_user_out()
    {
        var uid = await InsertUserAsync(null, $"+2012{Random.Shared.Next(10000000, 99999999)}", hash: null);
        var now = DateTimeOffset.UtcNow;
        var token = new PasswordToken { UserId = uid, Purpose = PasswordPurpose.SetPassword, TokenHash = Guid.NewGuid().ToString("N"), CreatedAt = now, ExpiresAt = now.AddHours(24) };
        await using (var db = NewDb()) await new EfAuthStore(db).AddPasswordTokenAsync(token);

        await using (var db = NewDb())
        {
            var store = new EfAuthStore(db);
            var stored = (await store.FindPasswordTokenAsync(token.TokenHash))!;
            await store.CompletePasswordSetAsync(uid, "new-hash", stored, now);
        }

        await using (var db = NewDb())
        {
            var store = new EfAuthStore(db);
            var user = (await store.GetUserAsync(uid))!;
            Assert.Equal("new-hash", user.PasswordHash);
            Assert.False(user.MustSetPassword);
            var stored = (await store.FindPasswordTokenAsync(token.TokenHash))!;
            Assert.NotNull(stored.UsedAt);
            var again = new PasswordToken { Id = stored.Id, UserId = uid, Purpose = stored.Purpose, TokenHash = stored.TokenHash, CreatedAt = now, ExpiresAt = now.AddHours(24) };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompletePasswordSetAsync(uid, "other", again, now));
        }
    }
}
