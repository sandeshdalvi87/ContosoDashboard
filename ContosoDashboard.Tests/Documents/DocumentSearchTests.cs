using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using ContosoDashboard.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ContosoDashboard.Tests.Documents;

public sealed class DocumentSearchTests
{
    [Fact]
    public async Task Search_matches_title_description_tags_uploader_and_project_case_insensitively()
    {
        await using var fixture = await SearchFixture.CreateAsync();
        var service = fixture.Service;

        Assert.Equal(fixture.ProjectDocumentId, Assert.Single((await service.SearchAsync(
            Principal(2), new DocumentQueryOptions(SearchText: "aLpHa SpEc"))).Items).DocumentId);
        Assert.Equal(fixture.ProjectDocumentId, Assert.Single((await service.SearchAsync(
            Principal(2), new DocumentQueryOptions(SearchText: "DESIGN NOTES"))).Items).DocumentId);
        Assert.Equal(fixture.ProjectDocumentId, Assert.Single((await service.SearchAsync(
            Principal(2), new DocumentQueryOptions(SearchText: "pLAnNiNg"))).Items).DocumentId);
        var uploaderMatches = await service.SearchAsync(
            Principal(2), new DocumentQueryOptions(SearchText: "cAmIlLe NiCoLe"));
        Assert.Contains(uploaderMatches.Items, item => item.DocumentId == fixture.ProjectDocumentId);
        Assert.All(uploaderMatches.Items, item => Assert.Equal(2, item.OwnerId));
        var projectMatches = await service.SearchAsync(
            Principal(2), new DocumentQueryOptions(SearchText: "eNgInEeRiNg RoAdMaP"));
        Assert.Equal(
            [fixture.ProjectDocumentId, fixture.SecondProjectDocumentId],
            projectMatches.Items.Select(item => item.DocumentId).OrderBy(id => id));
    }

    [Fact]
    public async Task My_documents_filters_by_category_project_and_date_and_keeps_owner_pending_metadata()
    {
        await using var fixture = await SearchFixture.CreateAsync();
        var options = new DocumentQueryOptions(
            Category: "Reports",
            ProjectId: fixture.ProjectId,
            CreatedFrom: new DateTime(2024, 1, 1),
            CreatedThrough: new DateTime(2024, 1, 31),
            SortBy: DocumentSortField.Title,
            Descending: false);

        var result = await fixture.Service.GetMyDocumentsAsync(Principal(2), options);

        Assert.Equal([fixture.ProjectDocumentId], result.Items.Select(item => item.DocumentId));
        Assert.Equal(DocumentState.Available, result.Items[0].State);
        var pending = await fixture.Service.GetMyDocumentsAsync(
            Principal(2), new DocumentQueryOptions(SearchText: "pending"));
        Assert.Equal(fixture.PendingDocumentId, Assert.Single(pending.Items).DocumentId);
        Assert.Equal(DocumentState.PendingScan, pending.Items[0].State);
    }

    [Fact]
    public async Task Sort_options_cover_title_date_category_and_file_size()
    {
        await using var fixture = await SearchFixture.CreateAsync();
        var service = fixture.Service;

        var title = await service.GetProjectDocumentsAsync(
            Principal(2), fixture.ProjectId,
            new DocumentQueryOptions(SortBy: DocumentSortField.Title, Descending: false));
        var date = await service.GetProjectDocumentsAsync(
            Principal(2), fixture.ProjectId,
            new DocumentQueryOptions(SortBy: DocumentSortField.UploadedAt, Descending: true));
        var category = await service.GetProjectDocumentsAsync(
            Principal(2), fixture.ProjectId,
            new DocumentQueryOptions(SortBy: DocumentSortField.Category, Descending: false));
        var size = await service.GetProjectDocumentsAsync(
            Principal(2), fixture.ProjectId,
            new DocumentQueryOptions(SortBy: DocumentSortField.FileSize, Descending: false));

        Assert.Equal(
            [fixture.ProjectDocumentId, fixture.SecondProjectDocumentId],
            title.Items.Select(item => item.DocumentId));
        Assert.Equal(
            [fixture.SecondProjectDocumentId, fixture.ProjectDocumentId],
            date.Items.Select(item => item.DocumentId));
        Assert.Equal(
            [fixture.SecondProjectDocumentId, fixture.ProjectDocumentId],
            category.Items.Select(item => item.DocumentId));
        Assert.Equal(
            [fixture.SecondProjectDocumentId, fixture.ProjectDocumentId],
            size.Items.Select(item => item.DocumentId));
    }

    [Fact]
    public async Task Membership_revocation_takes_effect_and_administrator_does_not_bypass_personal_privacy()
    {
        await using var fixture = await SearchFixture.CreateAsync();

        var memberResults = await fixture.Service.SearchAsync(Principal(4), new DocumentQueryOptions());
        var administratorResults = await fixture.Service.SearchAsync(Principal(1), new DocumentQueryOptions());
        Assert.Contains(memberResults.Items, item => item.DocumentId == fixture.ProjectDocumentId);
        Assert.DoesNotContain(administratorResults.Items, item => item.DocumentId == fixture.ProjectDocumentId);
        Assert.DoesNotContain(administratorResults.Items, item => item.DocumentId == fixture.OtherUserPersonalDocumentId);

        fixture.Context.ProjectMembers.RemoveRange(fixture.Context.ProjectMembers);
        await fixture.Context.SaveChangesAsync();

        var afterRevocation = await fixture.Service.SearchAsync(Principal(4), new DocumentQueryOptions());
        Assert.DoesNotContain(afterRevocation.Items, item => item.DocumentId == fixture.ProjectDocumentId);
        Assert.DoesNotContain(afterRevocation.Items, item => item.DocumentId == fixture.OtherUserPersonalDocumentId);
    }

    [Fact]
    public async Task Shared_with_me_uses_explicit_direct_and_current_team_shares()
    {
        await using var fixture = await SearchFixture.CreateAsync(addShares: true);

        var shared = await fixture.Service.GetSharedWithMeAsync(Principal(4), new DocumentQueryOptions());

        Assert.Equal(
            [fixture.DirectSharedDocumentId, fixture.TeamSharedDocumentId],
            shared.Items.Select(item => item.DocumentId).OrderBy(id => id));
    }

    private static ClaimsPrincipal Principal(int userId) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            "test"));

    private sealed class SearchFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public ApplicationDbContext Context { get; }
        public DocumentQueryService Service { get; }
        public int ProjectId { get; private set; }
        public int ProjectDocumentId { get; private set; }
        public int SecondProjectDocumentId { get; private set; }
        public int PendingDocumentId { get; private set; }
        public int OtherUserPersonalDocumentId { get; private set; }
        public int DirectSharedDocumentId { get; private set; }
        public int TeamSharedDocumentId { get; private set; }

        private SearchFixture(SqliteConnection connection, ApplicationDbContext context)
        {
            _connection = connection;
            Context = context;
            Service = new DocumentQueryService(context, new DocumentAuthorizationService(context));
        }

        public static async Task<SearchFixture> CreateAsync(bool addShares = false)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
            var context = new ApplicationDbContext(options);
            await context.Database.EnsureCreatedAsync();
            var fixture = new SearchFixture(connection, context);

            var project = new Project { Name = "Engineering Roadmap", ProjectManagerId = 2 };
            context.Projects.Add(project);
            context.ProjectMembers.AddRange(
                new ProjectMember { Project = project, UserId = 2 },
                new ProjectMember { Project = project, UserId = 4 });
            var first = NewDocument(2, "Alpha spec", "Design notes", "Reports", 30, new DateTime(2024, 1, 10), project);
            first.Tags.Add(new DocumentTag { Tag = "roadmap" });
            first.Tags.Add(new DocumentTag { Tag = "planning" });
            var second = NewDocument(3, "Zulu image", "UI mockup", "Other", 20, new DateTime(2024, 2, 10), project);
            var pending = NewDocument(2, "Pending draft", null, "Reports", 5, new DateTime(2024, 1, 15), null);
            pending.State = DocumentState.PendingScan;
            pending.CurrentVersionId = Guid.Empty;
            var privateDocument = NewDocument(3, "Private record", "Confidential", "Personal Files", 100, new DateTime(2024, 3, 10), null);

            context.Documents.AddRange(first, second, pending, privateDocument);
            await context.SaveChangesAsync();
            fixture.ProjectId = project.ProjectId;
            fixture.ProjectDocumentId = first.DocumentId;
            fixture.SecondProjectDocumentId = second.DocumentId;
            fixture.PendingDocumentId = pending.DocumentId;
            fixture.OtherUserPersonalDocumentId = privateDocument.DocumentId;

            if (addShares)
            {
                var team = new Team { Name = $"Search Team {Guid.NewGuid():N}" };
                context.Teams.Add(team);
                context.TeamMembers.Add(new TeamMember { Team = team, UserId = 4 });
                var direct = NewDocument(2, "Direct share", null, "Other", 1, new DateTime(2024, 4, 1), null);
                var teamDocument = NewDocument(2, "Team share", null, "Other", 2, new DateTime(2024, 4, 2), null);
                context.Documents.AddRange(direct, teamDocument);
                await context.SaveChangesAsync();
                context.DocumentShares.AddRange(
                    new DocumentShare { DocumentId = direct.DocumentId, UserId = 4, SharerId = 2 },
                    new DocumentShare { DocumentId = teamDocument.DocumentId, TeamId = team.TeamId, SharerId = 2 });
                await context.SaveChangesAsync();
                fixture.DirectSharedDocumentId = direct.DocumentId;
                fixture.TeamSharedDocumentId = teamDocument.DocumentId;
            }

            return fixture;
        }

        private static Document NewDocument(
            int ownerId,
            string title,
            string? description,
            string category,
            long fileSize,
            DateTime createdAt,
            Project? project)
        {
            var key = Guid.NewGuid().ToString("N");
            return new Document
            {
                OwnerId = ownerId,
                Project = project,
                Title = title,
                Description = description,
                Category = category,
                OriginalFileName = $"{title.Replace(' ', '-')}.pdf",
                ContentType = "application/pdf",
                FileSize = fileSize,
                StorageKey = key,
                CurrentVersionId = Guid.NewGuid(),
                State = DocumentState.Available,
                CreatedAt = createdAt,
                UpdatedAt = createdAt
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
