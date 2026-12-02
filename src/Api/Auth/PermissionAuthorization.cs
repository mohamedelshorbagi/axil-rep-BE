using Microsoft.AspNetCore.Authorization;

namespace AxilRep.Api.Auth;

/// <summary>Requires the "permission" claim to contain a given permission code (for example users.manage).</summary>
public sealed class PermissionRequirement(string permission) : IAuthorizationRequirement
{
    public string Permission { get; } = permission;
}

public sealed class PermissionHandler : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User.HasClaim(JwtTokenIssuer.PermissionClaim, requirement.Permission))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

public static class PermissionPolicies
{
    /// <summary>Policies are created on demand from names like "perm:users.manage".</summary>
    public const string Prefix = "perm:";

    public static AuthorizationPolicyBuilder RequirePermission(this AuthorizationPolicyBuilder b, string permission) =>
        b.AddRequirements(new PermissionRequirement(permission));
}

public sealed class PermissionPolicyProvider(Microsoft.Extensions.Options.IOptions<AuthorizationOptions> options)
    : DefaultAuthorizationPolicyProvider(options)
{
    public override async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (policyName.StartsWith(PermissionPolicies.Prefix, StringComparison.Ordinal))
            return new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
                .RequirePermission(policyName[PermissionPolicies.Prefix.Length..]).Build();
        return await base.GetPolicyAsync(policyName);
    }
}
