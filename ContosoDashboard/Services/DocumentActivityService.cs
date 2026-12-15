using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;

namespace ContosoDashboard.Services;

public interface IDocumentActivityService
{
    Task RecordAsync(
        ClaimsPrincipal? actor,
        int? documentId,
        string action,
        string outcome,
        CancellationToken cancellationToken = default);
}

public sealed class DocumentActivityService : IDocumentActivityService
{
    private readonly ApplicationDbContext _context;

    public DocumentActivityService(ApplicationDbContext context) => _context = context;

    public async Task RecordAsync(
        ClaimsPrincipal? actor,
        int? documentId,
        string action,
        string outcome,
        CancellationToken cancellationToken = default)
    {
        var actorId = actor?.Identity?.IsAuthenticated == true &&
                      int.TryParse(actor.FindFirstValue(ClaimTypes.NameIdentifier), out var parsedActorId)
            ? parsedActorId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;

        _context.DocumentActivities.Add(new DocumentActivity
        {
            DocumentId = documentId,
            DocumentIdentifier = documentId.HasValue
                ? $"document:{documentId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : "document:missing",
            Actor = actorId,
            Action = NormalizeCode(action, "unknown"),
            Time = DateTime.UtcNow,
            Outcome = NormalizeCode(outcome, "unknown")
        });

        await _context.SaveChangesAsync(cancellationToken);
    }

    private static string NormalizeCode(string value, string fallback)
    {
        var normalized = new string(value
            .Where(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
            .Take(50)
            .ToArray());
        return string.IsNullOrEmpty(normalized) ? fallback : normalized;
    }
}
