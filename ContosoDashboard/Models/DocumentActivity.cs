using System.ComponentModel.DataAnnotations;

namespace ContosoDashboard.Models;

public sealed class DocumentActivity
{
    [Key]
    public long DocumentActivityId { get; set; }

    public int? DocumentId { get; set; }

    [Required, StringLength(64)]
    public string DocumentIdentifier { get; set; } = string.Empty;

    [StringLength(255)]
    public string? Actor { get; set; }

    [Required, StringLength(50)]
    public string Action { get; set; } = string.Empty;

    public DateTime Time { get; set; } = DateTime.UtcNow;

    [Required, StringLength(50)]
    public string Outcome { get; set; } = string.Empty;
}
