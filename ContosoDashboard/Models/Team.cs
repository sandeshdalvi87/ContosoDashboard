using System.ComponentModel.DataAnnotations;

namespace ContosoDashboard.Models;

public sealed class Team
{
    [Key]
    public int TeamId { get; set; }

    [Required, StringLength(100, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    public ICollection<TeamMember> Members { get; set; } = new List<TeamMember>();
    public ICollection<DocumentShare> DocumentShares { get; set; } = new List<DocumentShare>();
}
