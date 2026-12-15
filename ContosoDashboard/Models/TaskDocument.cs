namespace ContosoDashboard.Models;

public sealed class TaskDocument
{
    public int TaskId { get; set; }

    public int DocumentId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public TaskItem Task { get; set; } = null!;

    public Document Document { get; set; } = null!;
}
