using System.Net;
using DocIntel.Api.Content;
using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Tests;

// UC-15: the owner or an administrator sets which groups may read a document. The
// change is stored in Azure SQL with its audit event and an index outbox row for M3.
public class PermissionsTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private ContentClient Contributor => new(factory, TestUsers.Contributor);
    private ContentClient Contributor2 => new(factory, TestUsers.Contributor2);
    private ContentClient Admin => new(factory, TestUsers.Admin);
    private ContentClient Reader => new(factory, TestUsers.Reader);
    private ContentClient Finance => new(factory, TestUsers.FinanceMember);
    private ContentClient Hr => new(factory, TestUsers.HrMember);

    // A published General document (readers and contributors) owned by Contributor.
    private async Task<Guid> PublishedGeneralDocument(string title = "Expense rules")
    {
        var doc = (await Contributor.CheckInNewOk(title: title, categoryId: 1)).Id;
        await Admin.PublishLatestOk(doc);
        return doc;
    }

    private Task<List<string>> StoredGroups(Guid doc) =>
        factory.WithDb(db => db.DocumentGroups.Where(g => g.DocumentId == doc).OrderBy(g => g.GroupKey).Select(g => g.GroupKey).ToListAsync());

    // Only the rows permission changes write; check-in and publish write their own (M3).
    private Task<List<IndexOutboxEntry>> Outbox(Guid doc) =>
        factory.WithDb(db => db.IndexOutbox
            .Where(o => o.DocumentId == doc && o.Reason == IndexOutboxEntry.Reasons.PermissionsChanged)
            .OrderBy(o => o.Id).ToListAsync());

    [Fact]
    public async Task UC15_granting_one_group_lets_its_members_see_the_document_and_hides_it_from_the_other()
    {
        var doc = await PublishedGeneralDocument("Quarterly forecast");

        var result = await Contributor.SetPermissionsOk(doc, "finance");

        Assert.Equal(["finance"], result.Groups);
        // G1 (Finance) sees it in the library and can open it.
        Assert.Contains(await Finance.ListOk(), s => s.Id == doc);
        Assert.Equal("Quarterly forecast", (await Finance.GetOk(doc)).Title);
        // G2 (HR), and the readers who could see it before, get nothing.
        Assert.DoesNotContain(await Hr.ListOk(), s => s.Id == doc);
        Assert.Equal(HttpStatusCode.NotFound, (await Hr.Get(doc)).StatusCode);
        Assert.DoesNotContain(await Reader.ListOk(), s => s.Id == doc);
        Assert.Equal(HttpStatusCode.NotFound, (await Reader.Get(doc)).StatusCode);
    }

    [Fact]
    public async Task UC15_the_rule_is_stored_in_sql_with_its_audit_event_and_an_outbox_row()
    {
        var doc = await PublishedGeneralDocument();

        await Contributor.SetPermissionsOk(doc, "finance", "hr");

        Assert.Equal(["finance", "hr"], await StoredGroups(doc));
        var change = await factory.WithDb(db => db.AuditEvents
            .SingleAsync(e => e.DocumentId == doc && e.Action == Audit.Actions.PermissionsChanged));
        Assert.Equal(TestUsers.Contributor.Oid, change.ActorOid);
        Assert.Contains("\"before\":[\"contributors\",\"readers\"]", change.Details);
        Assert.Contains("\"after\":[\"finance\",\"hr\"]", change.Details);
        var entry = Assert.Single(await Outbox(doc));
        Assert.Equal(IndexOutboxEntry.Reasons.PermissionsChanged, entry.Reason);
        Assert.Null(entry.ProcessedAt);
        Assert.Equal(0, entry.Attempts);
        // Written in the same SaveChanges as the audit event.
        Assert.Equal(change.At, entry.CreatedAt);
    }

    [Fact]
    public async Task UC15_every_change_adds_its_own_outbox_row_and_saving_the_same_groups_adds_none()
    {
        var doc = await PublishedGeneralDocument();

        await Contributor.SetPermissionsOk(doc, "finance");
        await Contributor.SetPermissionsOk(doc, "FINANCE", " finance ");
        await Contributor.SetPermissionsOk(doc, "hr");

        Assert.Equal(2, (await Outbox(doc)).Count);
        Assert.Equal(2, (await factory.AuditActions(doc)).Count(a => a == Audit.Actions.PermissionsChanged));
        Assert.Equal(["hr"], await StoredGroups(doc));
    }

    [Fact]
    public async Task UC15_an_empty_list_leaves_only_the_owner_and_administrators()
    {
        var doc = await PublishedGeneralDocument();

        await Contributor.SetPermissionsOk(doc);

        Assert.Empty(await StoredGroups(doc));
        Assert.Equal(HttpStatusCode.OK, (await Contributor.Get(doc)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Admin.Get(doc)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Contributor2.Get(doc)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Reader.Get(doc)).StatusCode);
    }

    [Fact]
    public async Task UC15_an_administrator_can_change_the_groups_of_someone_elses_document()
    {
        var doc = await PublishedGeneralDocument();

        var result = await Admin.SetPermissionsOk(doc, "hr");

        Assert.Equal(["hr"], result.Groups);
        Assert.Equal(TestUsers.Admin.Oid, (await factory.WithDb(db => db.AuditEvents
            .SingleAsync(e => e.DocumentId == doc && e.Action == Audit.Actions.PermissionsChanged))).ActorOid);
    }

    [Fact]
    public async Task UC15_someone_who_can_read_but_is_not_the_owner_or_an_administrator_is_refused()
    {
        var doc = await PublishedGeneralDocument();

        Assert.Equal(HttpStatusCode.Forbidden, (await Contributor2.SetPermissions(doc, "readers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Reader.SetPermissions(doc, "readers")).StatusCode);
        Assert.Equal(["contributors", "readers"], await StoredGroups(doc));
        Assert.Empty(await Outbox(doc));
    }

    [Theory]
    [InlineData("administrators")]
    [InlineData("everyone")]
    public async Task UC15_unknown_groups_are_refused_and_nothing_changes(string group)
    {
        var doc = await PublishedGeneralDocument();

        var response = await Contributor.SetPermissions(doc, "finance", group);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(group, await response.Content.ReadAsStringAsync());
        Assert.Equal(["contributors", "readers"], await StoredGroups(doc));
        Assert.Empty(await Outbox(doc));
    }

    [Fact]
    public async Task UC15_a_retired_document_keeps_its_groups()
    {
        var doc = await PublishedGeneralDocument();
        await Admin.RetireOk(doc);

        Assert.Equal(HttpStatusCode.Conflict, (await Admin.SetPermissions(doc, "hr")).StatusCode);
        Assert.False((await Admin.PermissionsOk(doc)).CanChange);
        Assert.Empty(await Outbox(doc));
    }

    [Fact]
    public async Task UC15_readers_see_the_groups_and_whether_they_may_change_them()
    {
        var doc = await PublishedGeneralDocument();

        var asReader = await Reader.PermissionsOk(doc);
        var asOwner = await Contributor.PermissionsOk(doc);

        Assert.Equal(["contributors", "readers"], asReader.Groups);
        Assert.False(asReader.CanChange);
        Assert.False((await Reader.GetOk(doc)).CanChangePermissions);
        Assert.True(asOwner.CanChange);
        Assert.True((await Contributor.GetOk(doc)).CanChangePermissions);
        Assert.Equal(["readers", "contributors", "reviewers", "finance", "hr"], asOwner.Assignable);
    }
}
