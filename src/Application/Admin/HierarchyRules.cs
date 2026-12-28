namespace AxilRep.Application.Admin;

/// <summary>One employee on the hierarchy screen.</summary>
public sealed record HierarchyMember(Guid Id, string FullName, bool IsActive, IReadOnlyList<string> Roles, Guid? ManagerId);

/// <summary>
/// Who reports to whom. Each role reports to exactly the level above it:
/// Admin, BU Manager, Area Manager, District Manager, Medical Rep and
/// Admin, Sales Manager, Sales Supervisor, Tele Sales or Sales Rep.
/// </summary>
public static class HierarchyRules
{
    private static readonly Dictionary<string, string> ParentRole = new()
    {
        ["bu_manager"] = "admin",
        ["area_manager"] = "bu_manager",
        ["district_manager"] = "area_manager",
        ["medical_rep"] = "district_manager",
        ["sales_manager"] = "admin",
        ["sales_supervisor"] = "sales_manager",
        ["tele_sales"] = "sales_supervisor",
        ["sales_rep"] = "sales_supervisor"
    };

    /// <summary>Every role that appears in the tree, the top one included.</summary>
    public static IReadOnlyList<string> Roles { get; } = ["admin", .. ParentRole.Keys];

    public static bool HasManagerLevel(IEnumerable<string> roles) => roles.Any(ParentRole.ContainsKey);

    /// <summary>Null when the manager is allowed. Roles outside the tree (warehouse, pharmacy) have no rule.</summary>
    public static string? Check(IReadOnlyList<string> roles, IReadOnlyList<string> managerRoles)
    {
        var parents = roles.Where(ParentRole.ContainsKey).Select(r => ParentRole[r]).Distinct().ToList();
        if (parents.Count == 0 || parents.Any(managerRoles.Contains)) return null;
        return $"This employee must report to a user with the role: {string.Join(" or ", parents.Select(Label))}";
    }

    private static string Label(string code) => code switch
    {
        "admin" => "Admin",
        "bu_manager" => "BU Manager",
        "area_manager" => "Area Manager",
        "district_manager" => "District Manager",
        "sales_manager" => "Sales Manager",
        "sales_supervisor" => "Sales Supervisor",
        _ => code
    };
}
