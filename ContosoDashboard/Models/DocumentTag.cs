using System.ComponentModel.DataAnnotations;

namespace ContosoDashboard.Models;

public sealed class DocumentTag
{
    public int DocumentId { get; set; }

    [Required, StringLength(100, MinimumLength = 1)]
    public string Tag { get; set; } = string.Empty;

    public Document Document { get; set; } = null!;
}
