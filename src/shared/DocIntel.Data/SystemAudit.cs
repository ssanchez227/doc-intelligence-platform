using System.Text.Json;

namespace DocIntel.Data;

// Audit events written by the system rather than a signed-in user (the ingestion
// worker). Like every audit event, add it before the SaveChanges that saves the
// change it describes.
public static class SystemAudit
{
    public const string ActorOid = "system";
    public const string ActorName = "System";

    public static class Actions
    {
        public const string VersionIndexed = "version.indexed";
        public const string VersionIndexFailed = "version.index_failed";
        // The SQL metadata on indexed chunks rewritten (groups, status, retired).
        public const string IndexRefreshed = "document.index_refreshed";
    }

    public static AuditEvent RecordSystem(this DocIntelDb db, string action, DateTimeOffset at,
        Guid? documentId = null, Guid? versionId = null, object? details = null)
    {
        var ev = new AuditEvent
        {
            At = at,
            ActorOid = ActorOid,
            ActorName = ActorName,
            Action = action,
            DocumentId = documentId,
            VersionId = versionId,
            Details = details is null ? null : JsonSerializer.Serialize(details, JsonSerializerOptions.Web),
        };
        db.AuditEvents.Add(ev);
        return ev;
    }
}
