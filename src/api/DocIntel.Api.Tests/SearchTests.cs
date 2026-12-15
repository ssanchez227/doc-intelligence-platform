using System.Net;
using DocIntel.Api.Content;
using DocIntel.Api.Data;
using DocIntel.Api.Search;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Tests;

// UC-20 and the M3 leak tests: search returns only what the caller may see, with the
// index filter first and the SQL re-check second, and each filter narrows the results.
// Documents are owned by Contributor, so the viewers below are everyone else.
public class SearchTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private ContentClient Owner => new(factory, TestUsers.Contributor);
    private ContentClient Admin => new(factory, TestUsers.Admin);

    private ContentClient As(TestUser user) => new(factory, user);

    private async Task<SearchResponse> Search(TestUser user, string query) =>
        await ContentClient.Read<SearchResponse>(await As(user).GetPath($"/api/search?{query}"));

    private async Task<HashSet<Guid>> Found(TestUser user, string query) =>
        (await Search(user, query)).Results.Select(r => r.DocumentId).ToHashSet();

    // A unique word per test, so documents from other tests in this class never match.
    private static string Word() => $"kw{Guid.NewGuid():N}"[..14];

    private sealed record Library(Guid Finance, Guid Hr, Guid General, Guid Draft, Guid Retired, Guid PublishedWithDraft);

    // Finance (finance group), HR (hr group) and General (readers and contributors, the
    // category defaults), published unless named otherwise; one retired; one published
    // with a newer draft. Then the index is filled as the worker would fill it.
    private async Task<Library> SeedLibrary(string word)
    {
        async Task<Guid> Doc(string title, int category, bool publish, string? extra = null)
        {
            var id = (await Owner.CheckInNewOk(title: $"{title} {word}", categoryId: category, content: $"# {title}\n\nAbout {word}. {extra}")).Id;
            if (publish) await Admin.PublishLatestOk(id);
            return id;
        }

        var lib = new Library(
            await Doc("Budget", 3, publish: true),
            await Doc("Leave", 4, publish: true),
            await Doc("Handbook", 1, publish: true),
            await Doc("Plan", 1, publish: false),
            await Doc("Old budget", 3, publish: true),
            await Doc("Guide", 1, publish: true));
        await Admin.RetireOk(lib.Retired);
        await Owner.CheckOutOk(lib.PublishedWithDraft);
        await Owner.CheckInOk(lib.PublishedWithDraft, $"# Guide draft\n\nNew text about {word}.");
        await factory.Search.IndexFromSqlAsync(factory);
        return lib;
    }

    [Fact]
    public async Task Each_caller_finds_exactly_the_documents_they_may_see()
    {
        var w = Word();
        var lib = await SeedLibrary(w);

        AssertSameDocuments([lib.Finance], await Found(TestUsers.FinanceMember, $"q={w}"));
        AssertSameDocuments([lib.Hr], await Found(TestUsers.HrMember, $"q={w}"));
        AssertSameDocuments([lib.General, lib.PublishedWithDraft], await Found(TestUsers.Reader, $"q={w}"));
        AssertSameDocuments([lib.General, lib.Draft, lib.PublishedWithDraft], await Found(TestUsers.Contributor2, $"q={w}"));
        AssertSameDocuments([lib.Finance, lib.Hr, lib.General, lib.Draft, lib.PublishedWithDraft], await Found(TestUsers.Admin, $"q={w}"));
        AssertSameDocuments([lib.Finance, lib.Hr, lib.General, lib.Draft, lib.PublishedWithDraft], await Found(TestUsers.Contributor, $"q={w}"));

        var outsider = await Search(TestUsers.Outsider, $"q={w}");
        Assert.Equal(0, outsider.Count);
        Assert.Empty(outsider.Results);
    }

    [Fact]
    public async Task The_count_matches_the_results_and_never_includes_hidden_documents()
    {
        var w = Word();
        await SeedLibrary(w);

        foreach (var user in new[] { TestUsers.FinanceMember, TestUsers.HrMember, TestUsers.Reader, TestUsers.Contributor2, TestUsers.Outsider })
        {
            var response = await Search(user, $"q={w}");
            Assert.Equal(response.Results.Count, response.Count);
        }
        Assert.Equal(1, (await Search(TestUsers.FinanceMember, $"q={w}")).Count);
    }

    [Fact]
    public async Task Readers_see_the_published_version_and_never_a_draft()
    {
        var w = Word();
        var lib = await SeedLibrary(w);

        var reader = await Search(TestUsers.Reader, $"q={w}");
        var guide = Assert.Single(reader.Results, r => r.DocumentId == lib.PublishedWithDraft);
        Assert.Equal(("1.0", "Published"), (guide.VersionNumber, guide.Status));
        Assert.All(reader.Results, r => Assert.NotEqual("Draft", r.Status));

        // Asking for drafts gives nothing, and the index is not even asked.
        var asked = factory.Search.Queries.Count;
        var drafts = await Search(TestUsers.Reader, $"q={w}&status=Draft");
        Assert.Equal(0, drafts.Count);
        Assert.Equal(asked, factory.Search.Queries.Count);

        // The index filter itself excludes drafts for a reader.
        await Search(TestUsers.Reader, $"q={w}");
        Assert.Equal(["Published"], factory.Search.Queries[^1].Statuses);
    }

    [Fact]
    public async Task One_result_per_document_even_when_several_versions_match()
    {
        var w = Word();
        var lib = await SeedLibrary(w);

        var results = (await Search(TestUsers.Contributor2, $"q={w}")).Results;
        Assert.Single(results, r => r.DocumentId == lib.PublishedWithDraft);
        Assert.Equal(results.Count, results.Select(r => r.DocumentId).Distinct().Count());
    }

    [Fact]
    public async Task The_index_filter_carries_the_callers_groups_and_ownership_and_leaves_out_retired()
    {
        var w = Word();
        await SeedLibrary(w);

        await Search(TestUsers.FinanceMember, $"q={w}");
        var query = factory.Search.Queries[^1];
        Assert.Equal(["finance", $"user:{TestUsers.FinanceMember.Oid}"], query.AllowedGroups);
        var filter = ChunkFilter.Build(query);
        Assert.Contains("isRetired eq false", filter);
        Assert.Contains($"allowedGroups/any(g: search.in(g, 'finance,user:{TestUsers.FinanceMember.Oid}', ','))", filter);
        Assert.Contains("search.in(status, 'Published', ',')", filter);

        await Search(TestUsers.Admin, $"q={w}");
        Assert.Null(factory.Search.Queries[^1].AllowedGroups);
    }

    // The index lags SQL: a permission change the worker has not applied yet.
    [Fact]
    public async Task A_permission_removed_in_sql_hides_the_document_before_the_index_catches_up()
    {
        var w = Word();
        var lib = await SeedLibrary(w);
        await Owner.SetPermissionsOk(lib.Finance, "hr"); // index still says finance

        Assert.Empty(await Found(TestUsers.FinanceMember, $"q={w}"));
        Assert.Equal(1, await LastDropped(TestUsers.FinanceMember));
        AssertSameDocuments([lib.Hr], await Found(TestUsers.HrMember, $"q={w}")); // not yet in the index for hr

        await factory.Search.IndexFromSqlAsync(factory);
        AssertSameDocuments([lib.Finance, lib.Hr], await Found(TestUsers.HrMember, $"q={w}"));
        Assert.Empty(await Found(TestUsers.FinanceMember, $"q={w}"));
    }

    [Fact]
    public async Task A_document_retired_in_sql_is_hidden_before_the_index_catches_up()
    {
        var w = Word();
        var lib = await SeedLibrary(w);
        await Admin.RetireOk(lib.General); // index still says not retired

        Assert.DoesNotContain(lib.General, await Found(TestUsers.Reader, $"q={w}"));
        Assert.DoesNotContain(lib.General, await Found(TestUsers.Admin, $"q={w}"));
    }

    [Fact]
    public async Task A_version_unpublished_in_sql_but_published_in_the_index_is_hidden_from_readers()
    {
        var w = Word();
        var lib = await SeedLibrary(w);
        await factory.WithDb(async db =>
        {
            // The index copy says Published; SQL says Draft (as if the worker had not caught up).
            var published = await db.Versions.SingleAsync(v => v.DocumentId == lib.General && v.Status == VersionStatus.Published);
            published.Status = VersionStatus.Draft;
            return await db.SaveChangesAsync();
        });

        Assert.DoesNotContain(lib.General, await Found(TestUsers.Reader, $"q={w}"));
    }

    // Defence in depth: even an index that ignored the filter would not leak.
    [Fact]
    public async Task With_an_index_that_ignores_the_filter_the_sql_recheck_alone_still_holds()
    {
        var w = Word();
        var lib = await SeedLibrary(w);
        factory.Search.IgnoreFilter = true;
        try
        {
            AssertSameDocuments([lib.Finance], await Found(TestUsers.FinanceMember, $"q={w}"));
            AssertSameDocuments([lib.Hr], await Found(TestUsers.HrMember, $"q={w}"));
            AssertSameDocuments([lib.General, lib.PublishedWithDraft], await Found(TestUsers.Reader, $"q={w}"));
            Assert.Equal(0, (await Search(TestUsers.Outsider, $"q={w}")).Count);
            Assert.True(await LastDropped(TestUsers.Outsider) > 0);
            Assert.All((await Search(TestUsers.Reader, $"q={w}")).Results, r => Assert.Equal("Published", r.Status));
        }
        finally
        {
            factory.Search.IgnoreFilter = false;
        }
    }

    [Fact]
    public async Task The_category_filter_narrows_the_results()
    {
        var w = Word();
        var lib = await SeedLibrary(w);

        AssertSameDocuments([lib.Hr], await Found(TestUsers.Admin, $"q={w}&category=4"));
        AssertSameDocuments([lib.Finance], await Found(TestUsers.Admin, $"q={w}&category=3"));
        Assert.Empty(await Found(TestUsers.FinanceMember, $"q={w}&category=4"));
    }

    [Fact]
    public async Task The_status_and_version_filters_narrow_to_archived_and_numbered_versions()
    {
        var w = Word();
        var doc = (await Owner.CheckInNewOk(title: $"Rules {w}", categoryId: 1, content: $"Rules about {w}")).Id;
        await Admin.PublishLatestOk(doc); // 1.0
        await Owner.CheckOutOk(doc);
        await Owner.CheckInOk(doc, $"Rules about {w}, revised"); // 1.1
        await Admin.PublishLatestOk(doc); // 2.0; 1.0 becomes Archived
        await factory.Search.IndexFromSqlAsync(factory);

        var current = Assert.Single((await Search(TestUsers.Reader, $"q={w}")).Results);
        Assert.Equal(("2.0", "Published"), (current.VersionNumber, current.Status));

        var archived = Assert.Single((await Search(TestUsers.Reader, $"q={w}&status=Archived")).Results);
        Assert.Equal(("1.0", "Archived"), (archived.VersionNumber, archived.Status));

        var byNumber = Assert.Single((await Search(TestUsers.Reader, $"q={w}&status=archived&version=1.0")).Results);
        Assert.Equal("1.0", byNumber.VersionNumber);
        Assert.Empty((await Search(TestUsers.Reader, $"q={w}&version=1.0")).Results); // 1.0 is not Published

        var draft = Assert.Single((await Search(TestUsers.Contributor2, $"q={w}&status=Draft&version=1.1")).Results);
        Assert.Equal(("1.1", "Draft"), (draft.VersionNumber, draft.Status));
    }

    [Theory]
    [InlineData("status=Deleted")]
    [InlineData("version=latest")]
    [InlineData("version=1")]
    public async Task Bad_filters_are_refused(string query)
    {
        var response = await As(TestUsers.Reader).GetPath($"/api/search?q=x&{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_text_is_limited_in_length()
    {
        var response = await As(TestUsers.Reader).GetPath($"/api/search?q={new string('a', SearchService.MaxQueryLength + 1)}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Results_carry_sql_values_and_a_snippet_marking_the_match()
    {
        var w = Word();
        var lib = await SeedLibrary(w);

        var hit = Assert.Single((await Search(TestUsers.FinanceMember, $"q={w}")).Results);
        Assert.Equal((lib.Finance, $"Budget {w}", "Finance", "1.0"), (hit.DocumentId, hit.Title, hit.Category, hit.VersionNumber));
        var match = Assert.Single(hit.Snippet, p => p.Match);
        Assert.Equal(w, match.Text);
    }

    [Fact]
    public async Task Every_search_is_audited_with_its_result_count_and_any_hits_the_recheck_dropped()
    {
        var w = Word();
        await SeedLibrary(w);

        await Search(TestUsers.HrMember, $"q={w}&category=4");

        var audit = await factory.WithDb(db => db.AuditEvents.Where(a => a.Action == Audit.Actions.SearchPerformed && a.ActorOid == TestUsers.HrMember.Oid)
            .OrderBy(a => a.Id).LastAsync());
        Assert.Contains(w, audit.Details);
        Assert.Contains("\"results\":1", audit.Details);
        Assert.Contains("\"category\":4", audit.Details);
        Assert.Contains("\"droppedByRecheck\":0", audit.Details);
    }

    [Fact]
    public async Task Search_needs_a_signed_in_user()
    {
        var response = await factory.CreateClient().GetAsync("/api/search?q=x");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static void AssertSameDocuments(Guid[] expected, HashSet<Guid> actual) =>
        Assert.True(actual.SetEquals(expected), $"Expected {expected.Length} documents, found {actual.Count}.");

    private Task<int> LastDropped(TestUser user) =>
        factory.WithDb(async db =>
        {
            var details = await db.AuditEvents.Where(a => a.Action == Audit.Actions.SearchPerformed && a.ActorOid == user.Oid)
                .OrderBy(a => a.Id).Select(a => a.Details).LastAsync();
            var marker = "\"droppedByRecheck\":";
            var at = details!.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
            return int.Parse(new string(details[at..].TakeWhile(char.IsDigit).ToArray()));
        });
}

// Without Search:Endpoint the API answers 503, as in a local run without Azure.
public class SearchUnavailableTests(SearchUnavailableTests.NoSearchFactory factory) : IClassFixture<SearchUnavailableTests.NoSearchFactory>
{
    public sealed class NoSearchFactory : ApiFactory
    {
        protected override bool UseFakeSearch => false;
    }

    [Fact]
    public async Task Search_without_an_index_answers_503()
    {
        var response = await new ContentClient(factory, TestUsers.Reader).GetPath("/api/search?q=anything");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
