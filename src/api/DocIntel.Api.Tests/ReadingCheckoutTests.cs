using System.Net;
using DocIntel.Api.Content;
using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Tests;

// UC-17 and UC-19: a reader checks out the published version for reading and returns
// it, early or not, with optional feedback the owner sees. It never expires and
// blocks nobody.
public class ReadingCheckoutTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private ContentClient Contributor => new(factory, TestUsers.Contributor);
    private ContentClient Contributor2 => new(factory, TestUsers.Contributor2);
    private ContentClient Admin => new(factory, TestUsers.Admin);
    private ContentClient Reader => new(factory, TestUsers.Reader);

    // A published General document (readers and contributors) owned by Contributor, at 1.0.
    private async Task<Guid> PublishedGeneralDocument()
    {
        var doc = (await Contributor.CheckInNewOk(title: "Travel policy", categoryId: 1)).Id;
        await Admin.PublishLatestOk(doc);
        return doc;
    }

    private Task<List<ReadingCheckout>> Stored(Guid doc) =>
        factory.WithDb(db => db.ReadingCheckouts.Where(r => r.DocumentId == doc).ToListAsync());

    [Fact]
    public async Task UC17_a_reader_checks_out_the_published_version_and_sees_it_on_the_document_and_in_the_library()
    {
        var doc = await PublishedGeneralDocument();
        Assert.True((await Reader.GetOk(doc)).CanCheckOutForReading);

        var detail = await Reader.CheckOutForReadingOk(doc);

        var mine = detail.MyReading!;
        Assert.Equal("1.0", mine.VersionNumber);
        Assert.Equal("Test Reader", mine.ReaderName);
        Assert.True(mine.IsMine);
        Assert.Null(mine.ReturnedAt);
        Assert.False(detail.CanCheckOutForReading);
        Assert.True(Assert.Single(await Reader.ListOk(), s => s.Id == doc).ReadingByMe);
        Assert.False(Assert.Single(await Contributor.ListOk(), s => s.Id == doc).ReadingByMe);

        var stored = Assert.Single(await Stored(doc));
        Assert.Equal(detail.PublishedVersion!.Id, stored.VersionId);
        var ev = await factory.WithDb(db => db.AuditEvents.SingleAsync(e => e.DocumentId == doc && e.Action == Audit.Actions.ReadingCheckedOut));
        Assert.Equal(TestUsers.Reader.Oid, ev.ActorOid);
        Assert.Equal(stored.VersionId, ev.VersionId);
    }

    [Fact]
    public async Task UC17_a_reading_checkout_blocks_no_one_and_stays_on_the_version_that_was_read()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);

        // Other readers can read it too, and a contributor can still edit and publish.
        await Contributor2.CheckOutForReadingOk(doc);
        await Contributor.CheckOutOk(doc);
        await Contributor.CheckInOk(doc, "# New rules");
        await Admin.PublishLatestOk(doc);

        Assert.Equal("2.0", (await Reader.GetOk(doc)).PublishedVersion!.Number);
        Assert.Equal("1.0", (await Reader.GetOk(doc)).MyReading!.VersionNumber);
        Assert.Equal(2, (await Stored(doc)).Count(r => r.ReturnedAt is null));
    }

    [Fact]
    public async Task UC17_a_reader_holds_one_open_reading_checkout_per_document()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);

        Assert.Equal(HttpStatusCode.Conflict, (await Reader.CheckOutForReading(doc)).StatusCode);
        Assert.Single(await Stored(doc));

        // After returning it, the reader can check it out again.
        await Reader.ReturnReadingOk(doc);
        await Reader.CheckOutForReadingOk(doc);
        Assert.Equal(2, (await Stored(doc)).Count);
    }

    [Fact]
    public async Task UC17_a_document_without_a_published_version_cannot_be_checked_out_for_reading()
    {
        var doc = (await Contributor.CheckInNewOk(categoryId: 1)).Id;

        var response = await Contributor2.CheckOutForReading(doc);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False((await Contributor2.GetOk(doc)).CanCheckOutForReading);
        Assert.Empty(await Stored(doc));
    }

    [Fact]
    public async Task UC17_a_retired_document_cannot_be_checked_out_for_reading()
    {
        var doc = await PublishedGeneralDocument();
        await Admin.RetireOk(doc);

        Assert.Equal(HttpStatusCode.Conflict, (await Admin.CheckOutForReading(doc)).StatusCode);
        Assert.False((await Admin.GetOk(doc)).CanCheckOutForReading);
        Assert.Empty(await Stored(doc));
    }

    [Fact]
    public async Task UC19_returning_with_feedback_closes_the_checkout_and_the_owner_sees_the_feedback()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);

        var detail = await Reader.ReturnReadingOk(doc, "  Section 3 contradicts the expense rules.  ");

        Assert.Null(detail.MyReading);
        Assert.True(detail.CanCheckOutForReading);
        Assert.False(Assert.Single(await Reader.ListOk(), s => s.Id == doc).ReadingByMe);
        var seenByOwner = Assert.Single(await Contributor.ReadingOk(doc));
        Assert.Equal("Section 3 contradicts the expense rules.", seenByOwner.Feedback);
        Assert.Equal("Test Reader", seenByOwner.ReaderName);
        Assert.NotNull(seenByOwner.ReturnedAt);
        Assert.False(seenByOwner.IsMine);

        var ev = await factory.WithDb(db => db.AuditEvents.SingleAsync(e => e.DocumentId == doc && e.Action == Audit.Actions.ReadingReturned));
        Assert.Contains("\"withFeedback\":true", ev.Details);
        Assert.DoesNotContain("Section 3", ev.Details);
    }

    [Fact]
    public async Task UC19_feedback_is_optional()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);

        await Reader.ReturnReadingOk(doc, "   ");

        var stored = Assert.Single(await Stored(doc));
        Assert.NotNull(stored.ReturnedAt);
        Assert.Null(stored.Feedback);
        Assert.Contains("\"withFeedback\":false", (await factory.WithDb(db => db.AuditEvents
            .SingleAsync(e => e.DocumentId == doc && e.Action == Audit.Actions.ReadingReturned))).Details);
    }

    [Fact]
    public async Task UC19_feedback_longer_than_2000_characters_is_refused_and_the_checkout_stays_open()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);

        Assert.Equal(HttpStatusCode.BadRequest, (await Reader.ReturnReading(doc, new string('x', 2001))).StatusCode);
        Assert.Null(Assert.Single(await Stored(doc)).ReturnedAt);

        await Reader.ReturnReadingOk(doc, new string('x', 2000));
        Assert.Equal(2000, Assert.Single(await Stored(doc)).Feedback!.Length);
    }

    [Fact]
    public async Task UC19_returning_without_an_open_reading_checkout_is_refused()
    {
        var doc = await PublishedGeneralDocument();

        Assert.Equal(HttpStatusCode.Conflict, (await Reader.ReturnReading(doc, "nothing to return")).StatusCode);
        Assert.DoesNotContain(Audit.Actions.ReadingReturned, await factory.AuditActions(doc));
    }

    [Fact]
    public async Task UC19_a_reading_checkout_can_be_returned_after_the_document_is_retired()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);
        await Admin.RetireOk(doc);

        await Reader.ReturnReadingOk(doc, "Read before it was retired.");

        Assert.NotNull(Assert.Single(await Stored(doc)).ReturnedAt);
    }

    [Fact]
    public async Task UC17_the_owner_and_administrators_see_every_reading_checkout_and_others_see_only_their_own()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);
        await Reader.ReturnReadingOk(doc, "Clear enough.");
        await Contributor2.CheckOutForReadingOk(doc);

        var asOwner = await Contributor.ReadingOk(doc);
        var asAdmin = await Admin.ReadingOk(doc);
        var asReader = await Reader.ReadingOk(doc);
        var asOtherReader = await Contributor2.ReadingOk(doc);

        // Open ones first.
        Assert.Equal(["Second Contributor", "Test Reader"], asOwner.Select(r => r.ReaderName));
        Assert.Equal(asOwner.Select(r => r.Id), asAdmin.Select(r => r.Id));
        var own = Assert.Single(asReader);
        Assert.True(own.IsMine);
        Assert.Equal("Clear enough.", own.Feedback);
        Assert.Equal("Second Contributor", Assert.Single(asOtherReader).ReaderName);
    }

    [Fact]
    public async Task UC17_a_reader_who_loses_access_gets_nothing_while_the_owner_still_sees_the_open_checkout()
    {
        var doc = await PublishedGeneralDocument();
        await Reader.CheckOutForReadingOk(doc);

        await Contributor.SetPermissionsOk(doc, "finance");

        Assert.Equal(HttpStatusCode.NotFound, (await Reader.Reading(doc)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Reader.ReturnReading(doc)).StatusCode);
        Assert.DoesNotContain(await Reader.ListOk(), s => s.Id == doc);
        var open = Assert.Single(await Contributor.ReadingOk(doc));
        Assert.Equal("Test Reader", open.ReaderName);
        Assert.Null(open.ReturnedAt);
    }
}
