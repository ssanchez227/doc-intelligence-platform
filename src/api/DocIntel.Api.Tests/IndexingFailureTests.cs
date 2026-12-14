using System.Net;
using DocIntel.Api.Content;
using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Tests;

// UC-28: a version the worker could not index shows as failed with its reason; its
// author sees it in their failed uploads and can retry it, or replace it with a new
// check-in. The worker side (marking it failed) is tested in DocIntel.Worker.Tests.
public class IndexingFailureTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Reason = "The file could not be read as a PDF. It may be damaged or protected.";

    private ContentClient Contributor => new(factory, TestUsers.Contributor);
    private ContentClient Contributor2 => new(factory, TestUsers.Contributor2);
    private ContentClient Reader => new(factory, TestUsers.Reader);
    private ContentClient Outsider => new(factory, TestUsers.Outsider);
    private ContentClient Admin => new(factory, TestUsers.Admin);

    // What the worker does when a file cannot be read.
    private Task<Guid> MarkLatestFailed(Guid documentId, string reason = Reason) =>
        factory.WithDb(async db =>
        {
            var version = await db.Versions.Where(v => v.DocumentId == documentId)
                .OrderByDescending(v => v.Major).ThenByDescending(v => v.Minor).FirstAsync();
            version.IndexStatus = IndexStatus.Failed;
            version.IndexError = reason;
            version.IndexedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return version.Id;
        });

    private Task<HttpResponseMessage> Retry(ContentClient client, Guid doc, Guid version) =>
        client.PostPath($"/api/documents/{doc}/versions/{version}/retry-indexing");

    private async Task<FailedUpload[]> FailedUploads(ContentClient client) =>
        await ContentClient.Read<FailedUpload[]>(await client.GetPath("/api/documents/failed-uploads"));

    [Fact]
    public async Task A_failed_version_shows_its_status_and_reason_in_the_history_and_the_library()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Failure shown")).Id;
        Assert.Equal("Pending", Assert.Single(await Contributor.HistoryOk(doc)).Index.Status);

        await MarkLatestFailed(doc);

        var version = Assert.Single(await Contributor.HistoryOk(doc));
        Assert.Equal(new IndexDto("Failed", Reason), version.Index);
        Assert.Equal("Failed", (await Contributor.ListOk()).Single(s => s.Id == doc).LatestIndexStatus);
    }

    [Fact]
    public async Task Retry_puts_the_version_back_in_the_queue_wakes_the_worker_and_is_audited()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Retry me")).Id;
        var versionId = await MarkLatestFailed(doc);
        var wakeUps = factory.WakeUps.Sent.Count(id => id == doc);

        var version = await ContentClient.Read<VersionDto>(await Retry(Contributor, doc, versionId));

        Assert.Equal(new IndexDto("Pending", null), version.Index);
        var stored = await factory.WithDb(db => db.Versions.SingleAsync(v => v.Id == versionId));
        Assert.Equal(IndexStatus.Pending, stored.IndexStatus);
        Assert.Null(stored.IndexError);
        Assert.Null(stored.IndexedAt);

        var rows = await factory.WithDb(db => db.IndexOutbox.Where(o => o.DocumentId == doc).OrderBy(o => o.Id).ToListAsync());
        Assert.Equal(IndexOutboxEntry.Reasons.Retry, rows[^1].Reason);
        Assert.Null(rows[^1].ProcessedAt);
        Assert.Equal(wakeUps + 1, factory.WakeUps.Sent.Count(id => id == doc));

        var audit = await factory.WithDb(db => db.AuditEvents.Where(a => a.DocumentId == doc).OrderBy(a => a.Id).ToListAsync());
        Assert.Equal(Audit.Actions.IndexRetried, audit[^1].Action);
        Assert.Equal(versionId, audit[^1].VersionId);
        Assert.Contains("could not be read as a PDF", audit[^1].Details);
        Assert.Equal(audit[^1].At, rows[^1].CreatedAt);
    }

    [Fact]
    public async Task Only_a_failed_version_can_be_retried()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Not failed")).Id;
        var version = Assert.Single(await Contributor.HistoryOk(doc));
        var rows = await factory.WithDb(db => db.IndexOutbox.CountAsync(o => o.DocumentId == doc));

        var response = await Retry(Contributor, doc, version.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("has not failed indexing", await response.Content.ReadAsStringAsync());
        Assert.Equal(rows, await factory.WithDb(db => db.IndexOutbox.CountAsync(o => o.DocumentId == doc)));
    }

    [Fact]
    public async Task A_reader_cannot_retry_and_an_outsider_cannot_tell_the_document_exists()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Retry rights")).Id;
        await factory.MarkPublished(doc, 0, 1);
        var versionId = await MarkLatestFailed(doc);

        Assert.Equal(HttpStatusCode.Forbidden, (await Retry(Reader, doc, versionId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Retry(Outsider, doc, versionId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Retry(Contributor, doc, Guid.NewGuid())).StatusCode);
        Assert.Equal(IndexStatus.Failed, await factory.WithDb(db => db.Versions.Where(v => v.Id == versionId).Select(v => v.IndexStatus).SingleAsync()));
    }

    [Fact]
    public async Task A_retired_document_cannot_be_retried()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Retired failure")).Id;
        var versionId = await MarkLatestFailed(doc);
        await Admin.RetireOk(doc);

        Assert.Equal(HttpStatusCode.Conflict, (await Retry(Contributor, doc, versionId)).StatusCode);
    }

    [Fact]
    public async Task Failed_uploads_list_the_callers_own_failures_until_retried_or_replaced()
    {
        var retried = (await Contributor.CheckInNewOk(title: "Failed then retried")).Id;
        var replaced = (await Contributor.CheckInNewOk(title: "Failed then replaced")).Id;
        var retriedVersion = await MarkLatestFailed(retried);
        var replacedVersion = await MarkLatestFailed(replaced);

        var mine = await FailedUploads(Contributor);
        var entry = Assert.Single(mine, f => f.DocumentId == retried);
        Assert.Equal(("Failed then retried", retriedVersion, "0.1", Reason), (entry.Title, entry.VersionId, entry.VersionNumber, entry.Reason));
        Assert.Contains(mine, f => f.VersionId == replacedVersion);

        // Someone else's failures are not in my list.
        Assert.DoesNotContain(await FailedUploads(Contributor2), f => f.DocumentId == retried || f.DocumentId == replaced);

        (await Retry(Contributor, retried, retriedVersion)).EnsureSuccessStatusCode();
        await Contributor.CheckOutOk(replaced);
        await Contributor.CheckInOk(replaced, "# A readable file");

        mine = await FailedUploads(Contributor);
        Assert.DoesNotContain(mine, f => f.DocumentId == retried || f.DocumentId == replaced);
    }

    [Fact]
    public async Task Failed_uploads_leave_out_retired_documents()
    {
        var doc = (await Contributor2.CheckInNewOk(title: "Failed and retired")).Id;
        await MarkLatestFailed(doc);
        Assert.Contains(await FailedUploads(Contributor2), f => f.DocumentId == doc);

        await Admin.RetireOk(doc);

        Assert.DoesNotContain(await FailedUploads(Contributor2), f => f.DocumentId == doc);
    }
}
