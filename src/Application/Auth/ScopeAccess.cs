namespace AxilRep.Application.Auth;

/// <summary>Scope rules. A scope string is "global" or "type:ref" (for example "district:1b2c...").</summary>
public static class ScopeAccess
{
    public const string Global = "global";

    public static string Format(string scopeType, Guid? scopeRef) =>
        scopeType == Global || scopeRef is null ? Global : $"{scopeType}:{scopeRef}";

    /// <summary>True when the user holds a global scope or exactly the requested scope.</summary>
    public static bool CanAccess(IEnumerable<string> userScopes, string scopeType, Guid scopeRef)
    {
        var wanted = Format(scopeType, scopeRef);
        return userScopes.Any(s => s == Global || string.Equals(s, wanted, StringComparison.OrdinalIgnoreCase));
    }
}
