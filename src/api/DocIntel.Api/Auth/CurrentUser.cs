using System.Security.Claims;

namespace DocIntel.Api.Auth;

// Group keys used in the database. The token carries Entra group object IDs;
// GroupMap (configuration section "Groups") translates them, so no tenant-specific
// ID is stored in the database or the repo.
public static class GroupKeys
{
    public const string Readers = "readers";
    public const string Contributors = "contributors";
    public const string Reviewers = "reviewers";
    public const string Administrators = "administrators";
    public const string Finance = "finance";
    public const string HR = "hr";

    // The groups a document can be shared with (UC-15). Administrators are left out:
    // they can always read every document.
    public static readonly IReadOnlyList<string> Assignable = [Readers, Contributors, Reviewers, Finance, HR];
}

// Configuration "Groups": key -> Entra group object ID, e.g. Groups__contributors.
public sealed class GroupMap : Dictionary<string, string>
{
    public GroupMap() : base(StringComparer.OrdinalIgnoreCase) { }
}

public sealed record CurrentUser(string Oid, string Name, IReadOnlySet<string> GroupKeys)
{
    public bool IsAdministrator => GroupKeys.Contains(Auth.GroupKeys.Administrators);
    public bool IsContributor => GroupKeys.Contains(Auth.GroupKeys.Contributors);

    // True when the token could not list the user's groups (group overage).
    public bool GroupsOverage { get; init; }

    // One of the document's groups, or an administrator.
    public bool CanRead(IEnumerable<string> documentGroups) =>
        IsAdministrator || documentGroups.Any(GroupKeys.Contains);

    public static CurrentUser From(ClaimsPrincipal principal, GroupMap map)
    {
        var oid = principal.FindFirstValue("oid") ?? throw new InvalidOperationException("Token has no oid claim.");
        var name = principal.FindFirstValue("name") ?? principal.FindFirstValue("preferred_username") ?? oid;

        // A user in too many groups gets a token without the group list: a pointer in
        // "_claim_names" (or "hasgroups") instead. Fail closed: treat them as in no
        // groups rather than guessing (decision log, M2).
        var overage = principal.HasClaim(c => c.Type == "hasgroups")
            || (principal.FindFirstValue("_claim_names")?.Contains("\"groups\"", StringComparison.Ordinal) ?? false);
        if (overage) return new CurrentUser(oid, name, new HashSet<string>()) { GroupsOverage = true };

        var tokenGroups = principal.FindAll("groups").Select(c => c.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keys = map.Where(kv => tokenGroups.Contains(kv.Value)).Select(kv => kv.Key.ToLowerInvariant()).ToHashSet();
        return new CurrentUser(oid, name, keys);
    }
}
