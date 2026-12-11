using System.Net;
using DocIntel.Api.Content;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Tests;

// M3 step 1: every change that affects the search index writes an index outbox row in
// the same transaction, and the API then wakes the worker. The row is the record of
// the work; the wake-up is only a nudge, so a failed send never fails the change.
public class IndexOutboxTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private ContentClient Contributor => new(factory, TestUsers.Contributor);
    private ContentClient Contributor2 => new(factory, TestUsers.Contributor2);
    private ContentClient Admin => new(factory, TestUsers.Admin);

    private Task<List<string>> Reasons(Guid doc) =>
        factory.WithDb(db => db.IndexOutbox.Where(o => o.DocumentId == doc).OrderBy(o => o.Id).Select(o => o.Reason).ToListAsync());

    private Task<List<IndexStatus>> IndexStatuses(Guid doc) =>
        factory.WithDb(db => db.Versions.Where(v => v.DocumentId == doc).OrderBy(v => v.Major).ThenBy(v => v.Minor)
            .Select(v => v.IndexStatus).ToListAsync());

    [Fact]
    public async Task A_new_document_queues_its_first_version_and_wakes_the_worker()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Outbox new document")).Id;

        Assert.Equal([IndexOutboxEntry.Reasons.VersionAdded], await Reasons(doc));
        Assert.Equal([IndexStatus.Pending], await IndexStatuses(doc));
        Assert.Contains(doc, factory.WakeUps.Sent);

        var entry = await factory.WithDb(db => db.IndexOutbox.SingleAsync(o => o.DocumentId == doc));
        var audit = await factory.WithDb(db => db.AuditEvents.SingleAsync(a => a.DocumentId == doc));
        Assert.Null(entry.ProcessedAt);
        Assert.Equal(audit.At, entry.CreatedAt);
    }

    [Fact]
    public async Task Each_change_to_the_index_adds_its_own_row()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Outbox lifecycle")).Id;
        await Contributor.CheckOutOk(doc);
        await Contributor.CheckInOk(doc, "# Second draft");
        await Admin.PublishLatestOk(doc);
        var first = (await Contributor.HistoryOk(doc)).Single(v => v.Number == "0.1");
        await Contributor.RestoreOk(doc, first.Id);
        await Contributor.SetPermissionsOk(doc, "finance");
        await Admin.RetireOk(doc);
        await Admin.UnretireOk(doc);

        Assert.Equal(
            [
                IndexOutboxEntry.Reasons.VersionAdded, // 0.1
                IndexOutboxEntry.Reasons.VersionAdded, // 0.2
                IndexOutboxEntry.Reasons.Published, // 1.0
                IndexOutboxEntry.Reasons.VersionAdded, // 1.1, restored from 0.1
                IndexOutboxEntry.Reasons.PermissionsChanged,
                IndexOutboxEntry.Reasons.Retired,
                IndexOutboxEntry.Reasons.Unretired,
            ],
            await Reasons(doc));
        Assert.All(await IndexStatuses(doc), s => Assert.Equal(IndexStatus.Pending, s));
        Assert.Equal(7, factory.WakeUps.Sent.Count(id => id == doc));
    }

    [Fact]
    public async Task Changes_that_do_not_affect_the_index_add_no_row()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Outbox quiet")).Id;
        await Admin.PublishLatestOk(doc);
        var before = await Reasons(doc);

        await Contributor.CheckOutOk(doc);
        await Contributor.CancelOk(doc);
        var version = (await Contributor.HistoryOk(doc)).First();
        (await Contributor.Open(doc, version.Id)).EnsureSuccessStatusCode();
        await Contributor.SetPermissionsOk(doc, "readers", "contributors"); // the category's groups: no change

        Assert.Equal(before, await Reasons(doc));
    }

    [Fact]
    public async Task A_refused_check_in_queues_nothing_and_wakes_nobody()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Outbox refused")).Id;
        await Contributor.CheckOutOk(doc);
        await Contributor2.CheckOutOk(doc);
        await Contributor.CheckInOk(doc, "# First in");
        var sentBefore = factory.WakeUps.Sent.Count(id => id == doc);

        var refused = await Contributor2.CheckIn(doc, "# Too late");

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(2, (await Reasons(doc)).Count);
        Assert.Equal(sentBefore, factory.WakeUps.Sent.Count(id => id == doc));
    }
}

// A separate factory, so turning the wake-up off cannot affect the other tests.
public class IndexWakeUpFailureTests : IClassFixture<ApiFactory>, IDisposable
{
    private readonly ApiFactory _factory;

    public IndexWakeUpFailureTests(ApiFactory factory)
    {
        _factory = factory;
        _factory.WakeUps.Fail = true;
    }

    public void Dispose() => _factory.WakeUps.Fail = false;

    [Fact]
    public async Task When_the_queue_cannot_be_reached_the_change_is_still_saved_and_its_row_stays_pending()
    {
        var doc = (await new ContentClient(_factory, TestUsers.Contributor).CheckInNewOk(title: "Outbox offline")).Id;

        var entry = await _factory.WithDb(db => db.IndexOutbox.SingleAsync(o => o.DocumentId == doc));
        Assert.Null(entry.ProcessedAt);
        Assert.DoesNotContain(doc, _factory.WakeUps.Sent);
    }
}
