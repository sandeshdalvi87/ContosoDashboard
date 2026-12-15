using System.ComponentModel.DataAnnotations;

namespace ContosoDashboard.Models;

public sealed class Document
{
    [Key]
    public int DocumentId { get; set; }

    [Required]
    public int OwnerId { get; set; }

    public int? ProjectId { get; set; }

    [Required, StringLength(255, MinimumLength = 1)]
    public string Title { get; set; } = string.Empty;

    [StringLength(2000)]
    public string? Description { get; set; }

    [Required, StringLength(50)]
    public string Category { get; set; } = "Other";

    [Required, StringLength(255, MinimumLength = 1)]
    public string OriginalFileName { get; set; } = string.Empty;

    [Required, StringLength(255)]
    public string ContentType { get; set; } = "application/octet-stream";

    [Range(1, 26_214_400)]
    public long FileSize { get; set; }

    [Required, StringLength(128)]
    public string StorageKey { get; set; } = string.Empty;

    public Guid CurrentVersionId { get; set; } = Guid.NewGuid();

    public Guid? PendingVersionId { get; set; }

    [StringLength(128)]
    public string? PendingStorageKey { get; set; }

    [StringLength(255)]
    public string? PendingOriginalFileName { get; set; }

    [StringLength(255)]
    public string? PendingContentType { get; set; }

    public long? PendingFileSize { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public DocumentState State { get; set; } = DocumentState.PendingScan;

    public int ConcurrencyVersion { get; set; }

    public User Owner { get; set; } = null!;

    public Project? Project { get; set; }

    public ICollection<DocumentTag> Tags { get; set; } = new List<DocumentTag>();
    public ICollection<DocumentShare> Shares { get; set; } = new List<DocumentShare>();
    public ICollection<TaskDocument> TaskDocuments { get; set; } = new List<TaskDocument>();
}

public enum DocumentState
{
    PendingScan,
    Scanning,
    Available,
    Rejected,
    ScanFailed,
    Deleting
}
