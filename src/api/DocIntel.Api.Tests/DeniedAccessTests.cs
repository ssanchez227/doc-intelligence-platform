using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using DocIntel.Api.Auth;
using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Tests;

// UC-16: a caller who cannot read a document gets exactly what they would get for a
// document that does not exist, on every document endpoint, and the attempt is audited.
public class DeniedAccessTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string SecretTitle = "Budget cuts 2027";

    private ContentClient Contributor => new(factory, TestUsers.Contributor);
    private ContentClient Admin => new(factory, TestUsers.Admin);

    // A published Finance document: the Finance group only. Readers and outsiders
    // are not in it.
    private async Task<(Guid Doc, Guid Version)> PublishedFinanceDocument()
    {
        var doc = (await Contributor.CheckInNewOk(title: SecretTitle, categoryId: 3, content: "the secret figures")).Id;
        var detail = await Admin.PublishLatestOk(doc);
        return (doc, detail.PublishedVersion!.Id);
    }

    // Every document endpoint, called with a document ID and a version ID.
    public static TheoryData<string> Endpoints =>
    [
        "get detail", "get history", "open version", "open pdf", "check out", "cancel checkout",
        "check in", "restore", "retire", "unretire", "publish", "get permissions", "set permissions",
        "get reading", "check out for reading", "return reading",
    ];

    private static Task<HttpResponseMessage> Call(HttpClient http, string endpoint, Guid doc, Guid version) => endpoint switch
    {
        "get detail" => http.GetAsync($"/api/documents/{doc}"),
        "get history" => http.GetAsync($"/api/documents/{doc}/versions"),
        "open version" => http.GetAsync($"/api/documents/{doc}/versions/{version}/content"),
        "open pdf" => http.GetAsync($"/api/documents/{doc}/versions/{version}/content?pdf=true"),
        "check out" => http.PostAsync($"/api/documents/{doc}/checkout", null),
        "cancel checkout" => http.DeleteAsync($"/api/documents/{doc}/checkout"),
        "check in" => http.PostAsync($"/api/documents/{doc}/versions", new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes("# Changed")), "file", "policy.md" },
        }),
        "restore" => http.PostAsync($"/api/documents/{doc}/versions/{version}/restore", null),
        "retire" => http.PostAsJsonAsync($"/api/documents/{doc}/retire", new { reason = "test" }),
        "unretire" => http.PostAsJsonAsync($"/api/documents/{doc}/unretire", new { }),
        "publish" => http.PostAsync($"/api/documents/{doc}/versions/{version}/publish", null),
        "get permissions" => http.GetAsync($"/api/documents/{doc}/permissions"),
        "set permissions" => http.PutAsJsonAsync($"/api/documents/{doc}/permissions", new { groups = new[] { "readers" } }),
        "get reading" => http.GetAsync($"/api/documents/{doc}/reading"),
        "check out for reading" => http.PostAsync($"/api/documents/{doc}/reading", null),
        "return reading" => http.PostAsJsonAsync($"/api/documents/{doc}/reading/return", new { feedback = "test" }),
        _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
    };

    private static async Task<(HttpStatusCode Status, string? ContentType, byte[] Body)> Snapshot(HttpResponseMessage response) =>
        (response.StatusCode, response.Content.Headers.ContentType?.ToString(), await response.Content.ReadAsByteArrayAsync());

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task UC16_an_outsider_gets_the_same_answer_as_for_a_document_that_does_not_exist(string endpoint) =>
        await AssertSameAsMissing(TestUsers.Outsider, endpoint);

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task UC16_a_reader_outside_the_documents_groups_gets_the_same_answer_as_for_a_missing_document(string endpoint) =>
        await AssertSameAsMissing(TestUsers.Reader, endpoint);

    private async Task AssertSameAsMissing(TestUser user, string endpoint)
    {
        var (doc, version) = await PublishedFinanceDocument();
        var outboxBefore = await factory.WithDb(db => db.IndexOutbox.CountAsync(o => o.DocumentId == doc));
        var http = factory.ClientFor(user);

        var real = await Snapshot(await Call(http, endpoint, doc, version));
        var missing = await Snapshot(await Call(http, endpoint, Guid.NewGuid(), Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.NotFound, real.Status);
        Assert.Equal(missing.Status, real.Status);
        Assert.Equal(missing.ContentType, real.ContentType);
        Assert.Equal(Encoding.UTF8.GetString(missing.Body), Encoding.UTF8.GetString(real.Body));
        Assert.DoesNotContain(SecretTitle, Encoding.UTF8.GetString(real.Body));

        // Nothing changed because of the attempt.
        Assert.Equal(["0.1", "1.0"], await factory.VersionNumbers(doc));
        Assert.False(await factory.WithDb(db => db.Documents.Where(d => d.Id == doc).Select(d => d.IsRetired).SingleAsync()));
        Assert.Equal(["finance"], await factory.WithDb(db => db.DocumentGroups.Where(g => g.DocumentId == doc).Select(g => g.GroupKey).ToListAsync()));
        Assert.Equal(outboxBefore, await factory.WithDb(db => db.IndexOutbox.CountAsync(o => o.DocumentId == doc)));
        Assert.False(await factory.WithDb(db => db.ReadingCheckouts.AnyAsync(r => r.DocumentId == doc)));
    }

    [Fact]
    public async Task UC16_the_library_never_lists_a_document_the_caller_cannot_read()
    {
        var (doc, _) = await PublishedFinanceDocument();

        foreach (var user in new[] { TestUsers.Outsider, TestUsers.Reader })
        {
            var library = await new ContentClient(factory, user).ListOk();
            Assert.DoesNotContain(library, s => s.Id == doc || s.Title == SecretTitle);
        }
    }

    [Fact]
    public async Task UC16_denied_and_missing_requests_are_both_audited()
    {
        var (doc, _) = await PublishedFinanceDocument();
        var random = Guid.NewGuid();
        var outsider = factory.ClientFor(TestUsers.Outsider);

        await outsider.GetAsync($"/api/documents/{doc}");
        await outsider.GetAsync($"/api/documents/{random}");

        var events = await factory.WithDb(db => db.AuditEvents
            .Where(e => e.Action == Audit.Actions.AccessDenied && e.ActorOid == TestUsers.Outsider.Oid)
            .ToListAsync());
        var denied = Assert.Single(events, e => e.DocumentId == doc);
        Assert.Contains("\"reason\":\"no_access\"", denied.Details);
        var probe = Assert.Single(events, e => e.Details!.Contains(random.ToString()));
        Assert.Null(probe.DocumentId);
        Assert.Contains("\"reason\":\"not_found\"", probe.Details);
        // The published version itself was never opened.
        Assert.DoesNotContain(Audit.Actions.VersionOpened, await factory.AuditActions(doc));
    }

    [Fact]
    public async Task UC16_a_reader_in_the_groups_cannot_see_a_document_that_was_never_published()
    {
        // General: readers and contributors. Only a draft exists, which readers never see.
        var doc = (await Contributor.CheckInNewOk(title: "Draft reorganisation", categoryId: 1)).Id;
        var reader = factory.ClientFor(TestUsers.Reader);

        var real = await Snapshot(await reader.GetAsync($"/api/documents/{doc}"));
        var missing = await Snapshot(await reader.GetAsync($"/api/documents/{Guid.NewGuid()}"));
        Assert.Equal(HttpStatusCode.NotFound, real.Status);
        Assert.Equal(missing.Body, real.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/api/documents/{doc}/versions")).StatusCode);
        Assert.DoesNotContain(await new ContentClient(factory, TestUsers.Reader).ListOk(), s => s.Id == doc);

        // Once published, the same reader can open it.
        await Admin.PublishLatestOk(doc);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/documents/{doc}")).StatusCode);
    }

    [Fact]
    public async Task UC16_a_draft_version_answers_a_reader_like_a_version_that_does_not_exist()
    {
        var doc = (await Contributor.CheckInNewOk(categoryId: 1, content: "published text")).Id;
        await Admin.PublishLatestOk(doc);
        await Contributor.CheckOutOk(doc);
        var draft = (await Contributor.CheckInOk(doc, "draft text")).LatestVersion!.Id;
        var reader = factory.ClientFor(TestUsers.Reader);

        var real = await Snapshot(await reader.GetAsync($"/api/documents/{doc}/versions/{draft}/content"));
        var missing = await Snapshot(await reader.GetAsync($"/api/documents/{doc}/versions/{Guid.NewGuid()}/content"));

        Assert.Equal(HttpStatusCode.NotFound, real.Status);
        Assert.Equal(missing.Body, real.Body);
        var events = await factory.WithDb(db => db.AuditEvents
            .Where(e => e.DocumentId == doc && e.Action == Audit.Actions.AccessDenied).ToListAsync());
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Contains("\"reason\":\"version_not_found\"", e.Details));
        Assert.Contains(events, e => e.Details!.Contains(draft.ToString()));
    }

    [Fact]
    public async Task UC16_only_a_caller_who_can_read_the_document_learns_that_retiring_needs_an_administrator()
    {
        var doc = (await Contributor.CheckInNewOk(categoryId: 1)).Id;
        await Admin.PublishLatestOk(doc);

        Assert.Equal(HttpStatusCode.Forbidden, (await new ContentClient(factory, TestUsers.Reader).Retire(doc)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await new ContentClient(factory, TestUsers.Outsider).Retire(doc)).StatusCode);
    }
}

// Group overage: a token that cannot list the user's groups gives no groups at all.
public class CurrentUserTests
{
    private static readonly GroupMap Map = new() { ["readers"] = "gid-readers", ["administrators"] = "gid-administrators" };

    private static ClaimsPrincipal Principal(params Claim[] extra) =>
        new(new ClaimsIdentity([new Claim("oid", "oid-1"), new Claim("name", "Someone"), .. extra], "test"));

    [Fact]
    public void Groups_in_the_token_become_group_keys()
    {
        var user = CurrentUser.From(Principal(new Claim("groups", "gid-readers"), new Claim("groups", "gid-unknown")), Map);

        Assert.Equal(["readers"], user.GroupKeys);
        Assert.False(user.GroupsOverage);
    }

    [Fact]
    public void A_token_with_a_groups_overage_pointer_gives_no_groups()
    {
        var user = CurrentUser.From(Principal(
            new Claim("_claim_names", "{\"groups\":\"src1\"}"),
            new Claim("groups", "gid-administrators")), Map);

        Assert.Empty(user.GroupKeys);
        Assert.False(user.IsAdministrator);
        Assert.True(user.GroupsOverage);
    }

    [Fact]
    public void A_token_with_hasgroups_gives_no_groups()
    {
        var user = CurrentUser.From(Principal(new Claim("hasgroups", "true")), Map);

        Assert.Empty(user.GroupKeys);
        Assert.True(user.GroupsOverage);
    }
}
