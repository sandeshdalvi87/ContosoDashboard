using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed record TeamManagementResult(bool Succeeded, string? ErrorCode = null, int? TeamId = null);
public sealed record TeamMemberSummary(int UserId, string DisplayName, string Email);
public sealed record TeamSummary(int TeamId, string Name, IReadOnlyList<TeamMemberSummary> Members);

public sealed class TeamManagementService
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentAuthorizationService _authorization;

    public TeamManagementService(
        ApplicationDbContext context,
        IDocumentAuthorizationService authorization)
    {
        _context = context;
        _authorization = authorization;
    }

    public async Task<TeamManagementResult> CreateTeamAsync(
        ClaimsPrincipal principal,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.IsAdministratorAsync(principal, cancellationToken))
        {
            return Failure("administrator_required");
        }

        var normalizedName = name?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName) || normalizedName.Length > 100)
        {
            return Failure("invalid_team_name");
        }

        if (await _context.Teams.AnyAsync(
                team => team.Name.ToLower() == normalizedName.ToLower(), cancellationToken))
        {
            return Failure("team_name_exists");
        }

        var team = new Team { Name = normalizedName };
        _context.Teams.Add(team);
        await _context.SaveChangesAsync(cancellationToken);
        return new TeamManagementResult(true, TeamId: team.TeamId);
    }

    public async Task<IReadOnlyList<TeamSummary>> GetTeamsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.IsAdministratorAsync(principal, cancellationToken))
        {
            return [];
        }

        var teams = await _context.Teams.AsNoTracking()
            .Include(team => team.Members)
            .ThenInclude(member => member.User)
            .OrderBy(team => team.Name)
            .ToListAsync(cancellationToken);
        return teams.Select(team => new TeamSummary(
            team.TeamId,
            team.Name,
            team.Members.OrderBy(member => member.User.DisplayName)
                .Select(member => new TeamMemberSummary(
                    member.UserId, member.User.DisplayName, member.User.Email))
                .ToArray()))
            .ToArray();
    }

    public async Task<IReadOnlyList<TeamMemberSummary>> GetUserOptionsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.IsAdministratorAsync(principal, cancellationToken))
        {
            return [];
        }

        return await _context.Users.AsNoTracking()
            .OrderBy(user => user.DisplayName)
            .Select(user => new TeamMemberSummary(user.UserId, user.DisplayName, user.Email))
            .ToListAsync(cancellationToken);
    }

    public async Task<TeamManagementResult> UpdateTeamAsync(
        ClaimsPrincipal principal,
        int teamId,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.IsAdministratorAsync(principal, cancellationToken))
        {
            return Failure("administrator_required");
        }

        var normalizedName = name?.Trim();
        if (teamId <= 0 || string.IsNullOrWhiteSpace(normalizedName) || normalizedName.Length > 100)
        {
            return Failure("invalid_team_name");
        }

        var team = await _context.Teams.SingleOrDefaultAsync(item => item.TeamId == teamId, cancellationToken);
        if (team is null)
        {
            return Failure("team_not_found");
        }

        if (await _context.Teams.AnyAsync(
                item => item.TeamId != teamId && item.Name.ToLower() == normalizedName.ToLower(),
                cancellationToken))
        {
            return Failure("team_name_exists");
        }

        team.Name = normalizedName;
        await _context.SaveChangesAsync(cancellationToken);
        return new TeamManagementResult(true, TeamId: teamId);
    }

    public async Task<TeamManagementResult> AddMemberAsync(
        ClaimsPrincipal principal,
        int teamId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.IsAdministratorAsync(principal, cancellationToken))
        {
            return Failure("administrator_required");
        }

        if (teamId <= 0 || userId <= 0 ||
            !await _context.Teams.AnyAsync(team => team.TeamId == teamId, cancellationToken))
        {
            return Failure("team_or_user_not_found");
        }

        if (!await _context.Users.AnyAsync(user => user.UserId == userId, cancellationToken))
        {
            return Failure("team_or_user_not_found");
        }

        if (await _context.TeamMembers.AnyAsync(
                member => member.TeamId == teamId && member.UserId == userId,
                cancellationToken))
        {
            return Failure("member_already_exists");
        }

        _context.TeamMembers.Add(new TeamMember { TeamId = teamId, UserId = userId });
        await _context.SaveChangesAsync(cancellationToken);
        return new TeamManagementResult(true, TeamId: teamId);
    }

    public async Task<TeamManagementResult> RemoveMemberAsync(
        ClaimsPrincipal principal,
        int teamId,
        int userId,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.IsAdministratorAsync(principal, cancellationToken))
        {
            return Failure("administrator_required");
        }

        var member = await _context.TeamMembers.SingleOrDefaultAsync(
            item => item.TeamId == teamId && item.UserId == userId,
            cancellationToken);
        if (member is null)
        {
            return Failure("member_not_found");
        }

        _context.TeamMembers.Remove(member);
        await _context.SaveChangesAsync(cancellationToken);
        return new TeamManagementResult(true, TeamId: teamId);
    }

    private static TeamManagementResult Failure(string errorCode) => new(false, errorCode);
}
