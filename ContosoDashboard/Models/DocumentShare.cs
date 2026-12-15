using System.ComponentModel.DataAnnotations;

namespace ContosoDashboard.Models;

public sealed class DocumentShare
{
    [Key]
    public int DocumentShareId { get; set; }

    public int DocumentId { get; set; }

    public int? UserId { get; set; }

    public int? TeamId { get; set; }

    public int SharerId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Document Document { get; set; } = null!;

    public User? User { get; set; }

    public Team? Team { get; set; }

    public User Sharer { get; set; } = null!;
}
