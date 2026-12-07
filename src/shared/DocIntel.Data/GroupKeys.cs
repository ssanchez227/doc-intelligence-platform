namespace DocIntel.Data;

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
