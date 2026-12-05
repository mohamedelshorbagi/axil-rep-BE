using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace AxilRep.Tests;

public class PricingMasterDataApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _c = factory.CreateClient();

    private async Task<string> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", permissions, []);
        var r = await _c.PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return _c.SendAsync(r);
    }

    [Fact]
    public async Task Rules_need_sign_in_and_the_pricing_permission()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/admin/pricing-rules", null)).StatusCode);
        var plain = await SignInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/admin/pricing-rules", plain)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, "/admin/pricing-rules/cash_discount_pct", plain, new { value = 1 })).StatusCode);
        // master data permission does not open pricing
        var master = await SignInAsync("master_data.manage");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/admin/pricing-rules", master)).StatusCode);
    }

    [Fact]
    public async Task Rules_can_be_listed_edited_and_invalid_edits_are_400()
    {
        var t = await SignInAsync("pricing.manage");
        var list = await (await Send(HttpMethod.Get, "/admin/pricing-rules", t)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(5, list.GetArrayLength());

        var ok = await Send(HttpMethod.Put, "/admin/pricing-rules/cash_discount_pct", t, new { value = 3 });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(3m, (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("value").GetDecimal());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, "/admin/pricing-rules/cash_discount_pct", t, new { value = 150 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, "/admin/pricing-rules/nope", t, new { value = 1 })).StatusCode);
    }

    [Fact]
    public async Task Master_lists_are_readable_by_any_signed_in_user_but_not_anonymous()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/master/areas", null)).StatusCode);
        var t = await SignInAsync();
        foreach (var list in new[] { "areas", "specialties", "classes", "expense-types", "product-lines" })
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/master/{list}", t)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/master/unicorns", t)).StatusCode);
    }

    [Fact]
    public async Task Writing_needs_master_data_manage()
    {
        var plain = await SignInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/admin/master/areas", plain, new { code = "c", nameEn = "C", nameAr = "ج" })).StatusCode);
        var pricing = await SignInAsync("pricing.manage");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/admin/master/areas", pricing, new { code = "c", nameEn = "C", nameAr = "ج" })).StatusCode);
    }

    [Fact]
    public async Task Create_update_deactivate_delete_a_specialty_and_inactive_rows_show_only_to_managers()
    {
        var mgr = await SignInAsync("master_data.manage");
        var user = await SignInAsync();
        var code = "sp" + Guid.NewGuid().ToString("N")[..6];

        var created = await Send(HttpMethod.Post, "/admin/master/specialties", mgr, new { code, nameEn = "Chest", nameAr = "الصدر" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/admin/master/specialties", mgr, new { code, nameEn = "Dup", nameAr = "مكرر" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/admin/master/specialties", mgr, new { code = "", nameEn = "x", nameAr = "y" })).StatusCode);

        var off = await Send(HttpMethod.Put, $"/admin/master/specialties/{id}", mgr, new { code, nameEn = "Chest", nameAr = "الصدر", active = false });
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);

        async Task<int> Count(string token, string q) =>
            (await (await Send(HttpMethod.Get, "/master/specialties" + q, token)).Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Count(x => x.GetProperty("id").GetGuid() == id);
        Assert.Equal(0, await Count(mgr, ""));
        Assert.Equal(1, await Count(mgr, "?includeInactive=true"));
        Assert.Equal(0, await Count(user, "?includeInactive=true"));   // a user without the permission never sees inactive rows

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/admin/master/specialties/{id}", mgr)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"/admin/master/specialties/{id}", mgr)).StatusCode);
    }

    [Fact]
    public async Task Deleting_an_item_that_is_in_use_answers_409()
    {
        var mgr = await SignInAsync("master_data.manage");
        var created = await Send(HttpMethod.Post, "/admin/master/expense-types", mgr, new { code = "x" + Guid.NewGuid().ToString("N")[..6], nameEn = "Fuel", nameAr = "وقود" });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        factory.Master.InUse.Add(id);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, $"/admin/master/expense-types/{id}", mgr)).StatusCode);
    }

    [Fact]
    public async Task Classes_are_created_with_a_kind_and_filtered_by_it()
    {
        var mgr = await SignInAsync("master_data.manage");
        var code = "k" + Guid.NewGuid().ToString("N")[..5];
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/admin/master/classes", mgr, new { code, nameEn = "A", nameAr = "أ" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, "/admin/master/classes", mgr, new { code, nameEn = "A", nameAr = "أ", kind = "doctor" })).StatusCode);
        var docs = await (await Send(HttpMethod.Get, "/master/classes?kind=doctor", mgr)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(docs.EnumerateArray(), x => x.GetProperty("code").GetString() == code);
        var pharm = await (await Send(HttpMethod.Get, "/master/classes?kind=pharmacy", mgr)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(pharm.EnumerateArray(), x => x.GetProperty("code").GetString() == code);
    }
}
