using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using ContosoDashboard.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ContosoDashboard.Tests.Documents;

public sealed class DocumentSharingTests
{
    [Fact]
    public async Task Only_administrators_can_create_edit_teams_and_manage_members()
    {
        await using var fixture = await SharingFixture.CreateAsync();
        var service = fixture.TeamService;
        var created = await service.CreateTeamAsync(Principal(1), "Operations");
        Assert.True(created.Succeeded);
        var teamId = created.TeamId!.Value;

        var deniedEdit = await service.UpdateTeamAsync(Principal(2), teamId, "Renamed");
        var deniedAdd = await service.AddMemberAsync(Principal(2), teamId, 4);
        var updated = await service.UpdateTeamAsync(Principal(1), teamId, "Operations West");
        var added = await service.AddMemberAsync(Principal(1), teamId, 4);
        var duplicate = await service.AddMemberAsync(Principal(1), teamId, 4);
        var removed = await service.RemoveMemberAsync(Principal(1), teamId, 4);

        Assert.False(deniedEdit.Succeeded);
        Assert.False(deniedAdd.Succeeded);
        Assert.True(updated.Succeeded);
        Assert.True(added.Succeeded);
        Assert.False(duplicate.Succeeded);
        Assert.True(removed.Succeeded);
        Assert.Equal("Operations West", (await fixture.Context.Teams.SingleAsync()).Name);
        Assert.Empty(await fixture.Context.TeamMembers.ToListAsync());
    }

    [Fact]
    public async Task Direct_shares_are_unique_and_notify_only_the_selected_recipient()
    {
        await using var fixture = await SharingFixture.CreateAsync();

        var first = await fixture.SharingService.ShareWithUserAsync(
            Principal(1), fixture.Document.DocumentId, 4);
        var duplicate = await fixture.SharingService.ShareWithUserAsync(
            Principal(1), fixture.Document.DocumentId, 4);

        Assert.True(first.Succeeded);
        Assert.False(duplicate.Succeeded);
        Assert.Single(await fixture.Context.DocumentShares.ToListAsync());
        var notification = Assert.Single(await fixture.Context.Notifications.ToListAsync());
        Assert.Equal(4, notification.UserId);
        Assert.True(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(Principal(4), fixture.Document.DocumentId));
    }

    [Fact]
    public async Task Team_share_notifies_unique_current_members_and_revocation_removes_access()
    {
        await using var fixture = await SharingFixture.CreateAsync();
        var team = await fixture.TeamService.CreateTeamAsync(Principal(1), "Shared team");
        Assert.True(team.Succeeded);
        await fixture.TeamService.AddMemberAsync(Principal(1), team.TeamId!.Value, 3);
        await fixture.TeamService.AddMemberAsync(Principal(1), team.TeamId.Value, 4);

        var shared = await fixture.SharingService.ShareWithTeamAsync(
            Principal(1), fixture.Document.DocumentId, team.TeamId.Value);

        Assert.True(shared.Succeeded);
        Assert.True(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(Principal(3), fixture.Document.DocumentId));
        Assert.True(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(Principal(4), fixture.Document.DocumentId));
        Assert.Equal(2, await fixture.Context.Notifications.CountAsync());

        await fixture.TeamService.RemoveMemberAsync(Principal(1), team.TeamId.Value, 4);

        Assert.False(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(Principal(4), fixture.Document.DocumentId));
        Assert.True(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(Principal(3), fixture.Document.DocumentId));
    }

    [Fact]
    public async Task Revoking_a_share_is_owner_only_and_immediately_removes_recipient_access()
    {
        await using var fixture = await SharingFixture.CreateAsync();
        await fixture.SharingService.ShareWithUserAsync(
            Principal(1), fixture.Document.DocumentId, 4);
        var share = await fixture.Context.DocumentShares.SingleAsync();

        var denied = await fixture.SharingService.RevokeAsync(Principal(4), fixture.Document.DocumentId, share.DocumentShareId);
        var revoked = await fixture.SharingService.RevokeAsync(Principal(1), fixture.Document.DocumentId, share.DocumentShareId);

        Assert.False(denied.Succeeded);
        Assert.True(revoked.Succeeded);
        Assert.False(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(Principal(4), fixture.Document.DocumentId));
        Assert.Empty(await fixture.Context.DocumentShares.ToListAsync());
    }

    private static ClaimsPrincipal Principal(int userId, string? role = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        if (role is not null)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private sealed class SharingFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public ApplicationDbContext Context { get; }
        public Document Document { get; }
        public TeamManagementService TeamService { get; }
        public DocumentSharingService SharingService { get; }

        private SharingFixture(SqliteConnection connection, ApplicationDbContext context, Document document)
        {
            _connection = connection;
            Context = context;
            Document = document;
            var authorization = new DocumentAuthorizationService(context);
            TeamService = new TeamManagementService(context, authorization);
            SharingService = new DocumentSharingService(
                context, authorization, new NotificationService(context));
        }

        public static async Task<SharingFixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
            var context = new ApplicationDbContext(options);
            await context.Database.EnsureCreatedAsync();
            var document = new Document
            {
                OwnerId = 1,
                Title = "Shared record",
                Category = "Other",
                OriginalFileName = "record.pdf",
                ContentType = "application/pdf",
                FileSize = 10,
                StorageKey = Guid.NewGuid().ToString("N"),
                CurrentVersionId = Guid.NewGuid(),
                State = DocumentState.Available
            };
            context.Documents.Add(document);
            await context.SaveChangesAsync();
            return new SharingFixture(connection, context, document);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
