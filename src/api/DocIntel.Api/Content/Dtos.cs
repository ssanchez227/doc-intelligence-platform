namespace DocIntel.Api.Content;

public sealed record PdfDto(string Status, string? Error);

// M3: whether the version is in the search index (Pending, Indexed or Failed), and why not (UC-28).
public sealed record IndexDto(string Status, string? Error);

public sealed record VersionDto(
    Guid Id, string Number, string Status, string FileName, string ContentType, long SizeBytes,
    string AuthorName, DateTimeOffset CreatedAt, string? Comment, string? SourceNumber, PdfDto Pdf, IndexDto Index);

public sealed record CheckoutDto(string UserName, DateTimeOffset TakenAt, string BaseVersionNumber, bool IsMine);

public sealed record CategoryDto(int Id, string Name);

// Switches that change what the content endpoints offer (configuration "Features").
public sealed record ContentFeatures(bool DevPublish);

public sealed record DocumentDetail(
    Guid Id, string Title, string? Description, CategoryDto Category, string OwnerName, DateTimeOffset CreatedAt,
    bool IsRetired, DateTimeOffset? RetiredAt, string? RetiredByName,
    VersionDto? PublishedVersion, VersionDto? LatestVersion,
    IReadOnlyList<CheckoutDto> Checkouts, CheckoutDto? MyCheckout,
    bool CanEdit, bool CanAdminister, bool CanPublish, IReadOnlyList<string> Groups, bool CanChangePermissions,
    ReadingCheckoutDto? MyReading, bool CanCheckOutForReading);

// UC-17 and UC-19: a reading checkout. Feedback is shown to its reader, the owner and administrators.
public sealed record ReadingCheckoutDto(
    Guid Id, string ReaderName, string VersionNumber, DateTimeOffset TakenAt, DateTimeOffset? ReturnedAt, string? Feedback, bool IsMine);

public sealed record ReturnReadingBody(string? Feedback);

// UC-15: who can read a document, the groups it can be shared with, and whether the
// caller may change it.
public sealed record PermissionsDto(IReadOnlyList<string> Groups, IReadOnlyList<string> Assignable, bool CanChange);

public sealed record DocumentSummary(
    Guid Id, string Title, string Category, string OwnerName, bool IsRetired,
    string? PublishedNumber, string? LatestNumber, string? LatestStatus, DateTimeOffset UpdatedAt, int CheckoutCount,
    bool ReadingByMe, string? LatestIndexStatus);

// UC-28: a version the caller checked in that could not be indexed, and is still the
// latest of its document (a newer check-in replaces it). The library shows these.
public sealed record FailedUpload(
    Guid DocumentId, string Title, Guid VersionId, string VersionNumber, string FileName, string Reason, DateTimeOffset? FailedAt);

// Returned with 409 when a check-in starts from an out-of-date version.
public sealed record CheckInRefused(string Error, string LatestNumber, string LatestAuthorName, DateTimeOffset LatestCreatedAt);

// A refusal the endpoints turn into an HTTP response with this status and body.
public sealed class ContentException(int status, object body) : Exception(body.ToString())
{
    public int Status { get; } = status;
    public object Body { get; } = body;

    public static ContentException NotFound() => new(StatusCodes.Status404NotFound, new { error = "Document not found." });
    public static ContentException Forbidden(string error) => new(StatusCodes.Status403Forbidden, new { error });
    public static ContentException Invalid(string error) => new(StatusCodes.Status400BadRequest, new { error });
    public static ContentException Conflict(object body) => new(StatusCodes.Status409Conflict, body);
}
