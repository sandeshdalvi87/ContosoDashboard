using System.ComponentModel.DataAnnotations;

namespace ContosoDashboard.Models;

public sealed class OutboxMessage
{
    [Key]
    public int Id { get; set; }

    public int ScanJobId { get; set; }

    public OutboxDispatchState DispatchState { get; set; } = OutboxDispatchState.Pending;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? DispatchedAt { get; set; }

    public ScanJob ScanJob { get; set; } = null!;
}

public enum OutboxDispatchState
{
    Pending,
    Dispatched,
    Failed
}
