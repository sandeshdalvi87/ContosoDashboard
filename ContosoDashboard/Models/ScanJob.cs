using System.ComponentModel.DataAnnotations;

namespace ContosoDashboard.Models;

public sealed class ScanJob
{
    [Key]
    public int Id { get; set; }

    public int DocumentId { get; set; }

    public Guid CandidateVersionId { get; set; }

    [Required, StringLength(128)]
    public string QuarantineKey { get; set; } = string.Empty;

    [Required, StringLength(128)]
    public string ExternalJobToken { get; set; } = Guid.NewGuid().ToString("N");

    public ScanJobState State { get; set; } = ScanJobState.Pending;

    public int AttemptCount { get; set; }

    public int ConcurrencyVersion { get; set; }

    public DateTime? LeaseExpiry { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? CompletedAt { get; set; }

    public bool CleanupPending { get; set; }

    public string? LastErrorCode { get; set; }

    public Document Document { get; set; } = null!;
}

public enum ScanJobState
{
    Pending,
    Scanning,
    Clean,
    Rejected,
    Failed
}
