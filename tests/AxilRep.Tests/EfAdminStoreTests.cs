using AxilRep.Application.Admin;
using AxilRep.Domain.Identity;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Config;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB) for the admin store: mapping, audit written with the change, session revocation.</summary>
public class EfAdminStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static readonly TestClock Clock = new(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static EfAdminStore NewStore(AxilDbContext db) => new(db, Clock);

    private static async Task<Guid> InsertActorAsync()
    {
        var id = Guid.NewGuid();
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand($"INSERT INTO app_user (id, full_name, email) VALUES ('{id}', 'Actor', '{id:N}@t.com')", c).ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<Guid> CreateAsync(Guid actor, string? phone = null, IReadOnlyList<string>? roles = null, IReadOnlyList<ScopeInput>? scopes = null)
    {
        await using var db = NewDb();
        var tag = Guid.NewGuid().ToString("N");
        var req = new CreateUserRequest("Rep " + tag[..6], $"{tag}@t.com", phone, null, null, roles ?? ["sales_rep"], scopes);
        return await NewStore(db).CreateUserAsync(req, phone ?? "", roles ?? ["sales_rep"], new AuditRecord(actor, "user.create", "user", null, AfterJson: "{\"x\":1}"));
    }

    private static async Task<List<(string Action, string? Before, string? After)>> AuditFor(string entityId)
    {
        await using var db = NewDb();
        return (await NewStore(db).QueryAuditAsync(new AuditQuery(EntityId: entityId))).Items
            .Select(a => (a.Action, a.BeforeJson, a.AfterJson)).ToList();
    }

    [PgFact]
    public async Task Create_user_saves_roles_scopes_and_the_audit_row_together()
    {
        var actor = await InsertActorAsync();
        var area = Guid.NewGuid();
        var id = await CreateAsync(actor, "+2010" + Random.Shared.Next(10000000, 99999999), ["sales_rep", "medical_rep"], [new("area", area)]);

        await using var db = NewDb();
        var u = await NewStore(db).GetUserAsync(id);
        Assert.True(u!.MustSetPassword);
        Assert.True(u.IsActive);
        Assert.Equal(["medical_rep", "sales_rep"], u.Roles);
        Assert.Equal(new ScopeInput("area", area), Assert.Single(u.Scopes));
        var audit = Assert.Single(await AuditFor(id.ToString()));
        Assert.Equal("user.create", audit.Action);
        Assert.Contains("\"x\"", audit.After);   // jsonb round-trips
    }

    [PgFact]
    public async Task A_failing_change_leaves_no_audit_row_behind()
    {
        var actor = await InsertActorAsync();
        var id = await CreateAsync(actor);
        await using var db = NewDb();
        var other = await CreateAsync(actor);
        var tag = Guid.NewGuid();
        // email already used by another user: the unique index rejects the update, and the audit row must not survive
        var existing = (await NewStore(db).GetUserAsync(other))!;
        await Assert.ThrowsAnyAsync<Exception>(() => NewStore(db).UpdateUserAsync(id,
            new UpdateUserRequest("X", existing.Email, null, null, null), null, new AuditRecord(actor, "user.update", "user", id.ToString(), AfterJson: $"{{\"t\":\"{tag}\"}}")));

        var audits = await AuditFor(id.ToString());
        Assert.DoesNotContain(audits, a => a.After?.Contains(tag.ToString()) == true);
    }

    [PgFact]
    public async Task Deactivating_revokes_every_open_refresh_session_and_activating_does_not_touch_them()
    {
        var actor = await InsertActorAsync();
        var id = await CreateAsync(actor);
        await using (var db = NewDb())
        {
            var auth = new EfAuthStore(db);
            for (var i = 0; i < 2; i++)
                await auth.AddRefreshSessionAsync(new RefreshSession { UserId = id, FamilyId = Guid.NewGuid(), TokenHash = Guid.NewGuid().ToString("N"), IssuedAt = Clock.GetUtcNow(), ExpiresAt = Clock.GetUtcNow().AddDays(1) });
        }

        await using (var db = NewDb())
            await NewStore(db).SetActiveAsync(id, false, new AuditRecord(actor, "user.deactivate", "user", id.ToString()));

        await using (var c = new NpgsqlConnection(Conn))
        {
            await c.OpenAsync();
            Assert.Equal(0L, await new NpgsqlCommand($"SELECT count(*) FROM refresh_session WHERE user_id = '{id}' AND revoked_at IS NULL", c).ExecuteScalarAsync());
        }
        await using (var db = NewDb())
        {
            Assert.False((await NewStore(db).GetUserAsync(id))!.IsActive);
            await NewStore(db).SetActiveAsync(id, true, new AuditRecord(actor, "user.activate", "user", id.ToString()));
            Assert.True((await NewStore(db).GetUserAsync(id))!.IsActive);
        }
    }

    [PgFact]
    public async Task Roles_and_scopes_are_replaced_including_the_single_global_scope_rule()
    {
        var actor = await InsertActorAsync();
        var id = await CreateAsync(actor, scopes: [new("global", null)]);

        await using (var db = NewDb())
        {
            var s = NewStore(db);
            await s.SetUserScopesAsync(id, [new("global", null)], new AuditRecord(actor, "user.scopes", "user", id.ToString()));   // same global again must not hit the unique index
            await s.SetUserScopesAsync(id, [new("area", Guid.NewGuid()), new("territory", Guid.NewGuid())], new AuditRecord(actor, "user.scopes", "user", id.ToString()));
            await s.SetUserRolesAsync(id, ["medical_rep"], new AuditRecord(actor, "user.roles", "user", id.ToString()));
        }
        await using var db2 = NewDb();
        var u = (await NewStore(db2).GetUserAsync(id))!;
        Assert.Equal(["medical_rep"], u.Roles);
        Assert.Equal(["area", "territory"], u.Scopes.Select(x => x.Type).OrderBy(x => x));
    }

    [PgFact]
    public async Task Role_permissions_are_replaced_and_restored()
    {
        var actor = await InsertActorAsync();
        await using var db = NewDb();
        var s = NewStore(db);
        var role = (await s.ListRolesAsync()).First(r => r.Code != "admin");
        var original = role.Permissions.ToList();
        var permissions = (await s.ListPermissionsAsync()).Select(p => p.Code).ToList();
        Assert.NotEmpty(permissions);

        await s.SetRolePermissionsAsync(role.Id, [permissions[0]], new AuditRecord(actor, "role.permissions", "role", role.Code));
        await using (var db2 = NewDb())
            Assert.Equal([permissions[0]], (await NewStore(db2).ListRolesAsync()).First(r => r.Id == role.Id).Permissions);

        await using var db3 = NewDb();
        await NewStore(db3).SetRolePermissionsAsync(role.Id, original, new AuditRecord(actor, "role.permissions", "role", role.Code));
    }

    [PgFact]
    public async Task Search_filters_and_paging_work_and_conflict_checks_are_case_insensitive()
    {
        var actor = await InsertActorAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        await using (var db = NewDb())
            await NewStore(db).CreateUserAsync(new CreateUserRequest("Findable " + tag, $"{tag}@Search.com", null, null, null, [], null), "", [],
                new AuditRecord(actor, "user.create", "user", null));

        await using var db2 = NewDb();
        var s = NewStore(db2);
        var page = await s.ListUsersAsync(tag, true, 0, 10);
        Assert.Equal(1, page.Total);
        Assert.True(await s.EmailTakenAsync($"{tag}@search.COM", null));
        Assert.False(await s.EmailTakenAsync($"{tag}@search.COM", page.Items[0].Id));
        Assert.Equal(0, (await s.ListUsersAsync("zzz-no-such-" + tag, null, 0, 10)).Total);
        Assert.Equal(0, (await s.ListUsersAsync(tag, false, 0, 10)).Total);
    }

    [PgFact]
    public async Task Audit_query_filters_by_actor_action_and_date_newest_first_with_actor_name()
    {
        var actor = await InsertActorAsync();
        await using var db = NewDb();
        var s = NewStore(db);
        var entity = "e-" + Guid.NewGuid().ToString("N");
        await s.WriteAsync(new AuditRecord(actor, "thing.one", "thing", entity));
        await s.WriteAsync(new AuditRecord(actor, "thing.two", "thing", entity));

        var all = await s.QueryAuditAsync(new AuditQuery(EntityId: entity));
        Assert.Equal(2, all.Total);
        Assert.Equal("thing.two", all.Items[0].Action);          // newest first
        Assert.Equal("Actor", all.Items[0].ActorName);
        Assert.Equal(1, (await s.QueryAuditAsync(new AuditQuery(EntityId: entity, Action: "thing.one"))).Total);
        Assert.Equal(2, (await s.QueryAuditAsync(new AuditQuery(EntityId: entity, ActorUserId: actor, From: DateTimeOffset.UtcNow.AddMinutes(-5)))).Total);
        Assert.Equal(0, (await s.QueryAuditAsync(new AuditQuery(EntityId: entity, To: DateTimeOffset.UtcNow.AddDays(-1)))).Total);
        Assert.Single((await s.QueryAuditAsync(new AuditQuery(EntityId: entity, Skip: 1, Take: 1))).Items);
    }

    [PgFact]
    public async Task Module_toggle_and_setting_change_write_audit_with_before_and_after()
    {
        var actor = await InsertActorAsync();
        await using (var db = NewDb())
        {
            var cfg = new EfCompanyConfigStore(db);
            Assert.True(await cfg.SetModuleEnabledAsync("marketing", false, actor, default, new AuditRecord(actor, "module.toggle", "module", "marketing")));
            await cfg.SetSettingAsync("branding.audit_probe", "\"v1\"", actor, default, new AuditRecord(actor, "setting.update", "setting", "branding.audit_probe"));
            await cfg.SetSettingAsync("branding.audit_probe", "\"v2\"", actor, default, new AuditRecord(actor, "setting.update", "setting", "branding.audit_probe"));
        }
        await using (var db = NewDb())
            await new EfCompanyConfigStore(db).SetModuleEnabledAsync("marketing", true, null);   // restore the seed

        var mod = await AuditFor("marketing");
        Assert.Contains(mod, a => a.Action == "module.toggle" && a.Before!.Contains("true") && a.After!.Contains("false"));
        var setting = (await AuditFor("branding.audit_probe")).Where(a => a.Action == "setting.update").ToList();
        Assert.Contains(setting, a => a.Before is null && a.After == "\"v1\"");
        Assert.Contains(setting, a => a.Before == "\"v1\"" && a.After == "\"v2\"");
    }
}
