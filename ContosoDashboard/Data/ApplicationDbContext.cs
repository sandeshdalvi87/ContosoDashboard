using Microsoft.EntityFrameworkCore;
using ContosoDashboard.Models;

namespace ContosoDashboard.Data;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users { get; set; } = null!;
    public DbSet<TaskItem> Tasks { get; set; } = null!;
    public DbSet<Project> Projects { get; set; } = null!;
    public DbSet<TaskComment> TaskComments { get; set; } = null!;
    public DbSet<Notification> Notifications { get; set; } = null!;
    public DbSet<ProjectMember> ProjectMembers { get; set; } = null!;
    public DbSet<Announcement> Announcements { get; set; } = null!;
    public DbSet<Document> Documents { get; set; } = null!;
    public DbSet<DocumentTag> DocumentTags { get; set; } = null!;
    public DbSet<Team> Teams { get; set; } = null!;
    public DbSet<TeamMember> TeamMembers { get; set; } = null!;
    public DbSet<DocumentShare> DocumentShares { get; set; } = null!;
    public DbSet<TaskDocument> TaskDocuments { get; set; } = null!;
    public DbSet<DocumentActivity> DocumentActivities { get; set; } = null!;
    public DbSet<ScanJob> ScanJobs { get; set; } = null!;
    public DbSet<OutboxMessage> OutboxMessages { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Configure User relationships
        modelBuilder.Entity<User>()
            .HasMany(u => u.AssignedTasks)
            .WithOne(t => t.AssignedUser)
            .HasForeignKey(t => t.AssignedUserId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<User>()
            .HasMany(u => u.CreatedTasks)
            .WithOne(t => t.CreatedByUser)
            .HasForeignKey(t => t.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<User>()
            .HasMany(u => u.ManagedProjects)
            .WithOne(p => p.ProjectManager)
            .HasForeignKey(p => p.ProjectManagerId)
            .OnDelete(DeleteBehavior.Restrict);

        // Configure indexes for performance
        modelBuilder.Entity<TaskItem>()
            .HasIndex(t => t.AssignedUserId);

        modelBuilder.Entity<TaskItem>()
            .HasIndex(t => t.Status);

        modelBuilder.Entity<TaskItem>()
            .HasIndex(t => t.DueDate);

        modelBuilder.Entity<Project>()
            .HasIndex(p => p.ProjectManagerId);

        modelBuilder.Entity<Project>()
            .HasIndex(p => p.Status);

        modelBuilder.Entity<Notification>()
            .HasIndex(n => new { n.UserId, n.IsRead });

        modelBuilder.Entity<User>()
            .HasIndex(u => u.Email)
            .IsUnique();

        modelBuilder.Entity<Document>(entity =>
        {
            entity.Property(d => d.Title).IsRequired().HasMaxLength(255);
            entity.Property(d => d.Description).HasMaxLength(2000);
            entity.Property(d => d.Category).IsRequired().HasMaxLength(50);
            entity.Property(d => d.OriginalFileName).IsRequired().HasMaxLength(255);
            entity.Property(d => d.ContentType).IsRequired().HasMaxLength(255);
            entity.Property(d => d.StorageKey).IsRequired().HasMaxLength(128);
            entity.Property(d => d.State).IsRequired();
            entity.Property(d => d.ConcurrencyVersion).IsConcurrencyToken();
            entity.HasIndex(d => d.StorageKey).IsUnique();
            entity.HasIndex(d => new { d.OwnerId, d.CreatedAt });
            entity.HasIndex(d => d.ProjectId);
            entity.HasIndex(d => new { d.Category, d.CreatedAt });
            entity.HasOne(d => d.Owner).WithMany().HasForeignKey(d => d.OwnerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(d => d.Project).WithMany().HasForeignKey(d => d.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DocumentTag>(entity =>
        {
            entity.HasKey(tag => new { tag.DocumentId, tag.Tag });
            entity.Property(tag => tag.Tag).IsRequired().HasMaxLength(100);
            entity.HasOne(tag => tag.Document).WithMany(d => d.Tags)
                .HasForeignKey(tag => tag.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Team>(entity =>
        {
            entity.Property(team => team.Name).IsRequired().HasMaxLength(100);
            entity.HasIndex(team => team.Name).IsUnique();
        });

        modelBuilder.Entity<TeamMember>(entity =>
        {
            entity.HasKey(member => new { member.TeamId, member.UserId });
            entity.HasOne(member => member.Team).WithMany(team => team.Members)
                .HasForeignKey(member => member.TeamId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(member => member.User).WithMany()
                .HasForeignKey(member => member.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(member => member.UserId);
        });

        modelBuilder.Entity<DocumentShare>(entity =>
        {
            entity.Property(share => share.CreatedAt).IsRequired();
            entity.ToTable(table => table.HasCheckConstraint(
                "CK_DocumentShare_ExactlyOneRecipient",
                "(\"UserId\" IS NOT NULL AND \"TeamId\" IS NULL) OR (\"UserId\" IS NULL AND \"TeamId\" IS NOT NULL)"));
            entity.HasIndex(share => new { share.DocumentId, share.UserId })
                .IsUnique().HasFilter("\"UserId\" IS NOT NULL");
            entity.HasIndex(share => new { share.DocumentId, share.TeamId })
                .IsUnique().HasFilter("\"TeamId\" IS NOT NULL");
            entity.HasOne(share => share.Document).WithMany(document => document.Shares)
                .HasForeignKey(share => share.DocumentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(share => share.User).WithMany().HasForeignKey(share => share.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(share => share.Team).WithMany(team => team.DocumentShares)
                .HasForeignKey(share => share.TeamId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(share => share.Sharer).WithMany().HasForeignKey(share => share.SharerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TaskDocument>(entity =>
        {
            entity.HasKey(link => new { link.TaskId, link.DocumentId });
            entity.HasOne(link => link.Task).WithMany()
                .HasForeignKey(link => link.TaskId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(link => link.Document).WithMany(document => document.TaskDocuments)
                .HasForeignKey(link => link.DocumentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(link => link.DocumentId);
        });

        modelBuilder.Entity<DocumentActivity>(entity =>
        {
            entity.Property(activity => activity.DocumentIdentifier).IsRequired().HasMaxLength(64);
            entity.Property(activity => activity.Actor).HasMaxLength(255);
            entity.Property(activity => activity.Action).IsRequired().HasMaxLength(50);
            entity.Property(activity => activity.Outcome).IsRequired().HasMaxLength(50);
            entity.HasIndex(activity => new { activity.Time, activity.Action });
            entity.HasIndex(activity => activity.DocumentIdentifier);
        });

        modelBuilder.Entity<ScanJob>(entity =>
        {
            entity.Property(job => job.QuarantineKey).IsRequired().HasMaxLength(128);
            entity.Property(job => job.ExternalJobToken).IsRequired().HasMaxLength(128);
            entity.Property(job => job.ConcurrencyVersion).IsConcurrencyToken();
            entity.HasIndex(job => new { job.DocumentId, job.CandidateVersionId }).IsUnique();
            entity.HasIndex(job => new { job.State, job.LeaseExpiry });
            entity.HasIndex(job => job.ExternalJobToken).IsUnique();
            entity.HasOne(job => job.Document).WithMany().HasForeignKey(job => job.DocumentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.HasIndex(message => message.ScanJobId).IsUnique();
            entity.HasIndex(message => new { message.DispatchState, message.CreatedAt });
            entity.HasOne(message => message.ScanJob).WithOne()
                .HasForeignKey<OutboxMessage>(message => message.ScanJobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Seed initial data
        SeedData(modelBuilder);
    }

    private void SeedData(ModelBuilder modelBuilder)
    {
        var seedTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Seed an admin user
        modelBuilder.Entity<User>().HasData(
            new User
            {
                UserId = 1,
                Email = "admin@contoso.com",
                DisplayName = "System Administrator",
                Department = "IT",
                JobTitle = "Administrator",
                Role = UserRole.Administrator,
                AvailabilityStatus = AvailabilityStatus.Available,
                CreatedDate = seedTime,
                EmailNotificationsEnabled = true,
                InAppNotificationsEnabled = true
            },
            new User
            {
                UserId = 2,
                Email = "camille.nicole@contoso.com",
                DisplayName = "Camille Nicole",
                Department = "Engineering",
                JobTitle = "Project Manager",
                Role = UserRole.ProjectManager,
                AvailabilityStatus = AvailabilityStatus.Available,
                CreatedDate = seedTime,
                EmailNotificationsEnabled = true,
                InAppNotificationsEnabled = true
            },
            new User
            {
                UserId = 3,
                Email = "floris.kregel@contoso.com",
                DisplayName = "Floris Kregel",
                Department = "Engineering",
                JobTitle = "Team Lead",
                Role = UserRole.TeamLead,
                AvailabilityStatus = AvailabilityStatus.Available,
                CreatedDate = seedTime,
                EmailNotificationsEnabled = true,
                InAppNotificationsEnabled = true
            },
            new User
            {
                UserId = 4,
                Email = "ni.kang@contoso.com",
                DisplayName = "Ni Kang",
                Department = "Engineering",
                JobTitle = "Software Engineer",
                Role = UserRole.Employee,
                AvailabilityStatus = AvailabilityStatus.Available,
                CreatedDate = seedTime,
                EmailNotificationsEnabled = true,
                InAppNotificationsEnabled = true
            }
        );

        // Seed a sample project
        modelBuilder.Entity<Project>().HasData(
            new Project
            {
                ProjectId = 1,
                Name = "ContosoDashboard Development",
                Description = "Internal employee productivity dashboard",
                ProjectManagerId = 2,
                StartDate = seedTime.AddDays(-30),
                TargetCompletionDate = seedTime.AddDays(60),
                Status = ProjectStatus.Active,
                CreatedDate = seedTime.AddDays(-30),
                UpdatedDate = seedTime
            }
        );

        // Seed sample tasks
        modelBuilder.Entity<TaskItem>().HasData(
            new TaskItem
            {
                TaskId = 1,
                Title = "Design database schema",
                Description = "Create entity relationship diagram and database design",
                Priority = TaskPriority.High,
                Status = Models.TaskStatus.Completed,
                DueDate = seedTime.AddDays(-20),
                AssignedUserId = 4,
                CreatedByUserId = 2,
                ProjectId = 1,
                CreatedDate = seedTime.AddDays(-30),
                UpdatedDate = seedTime.AddDays(-20)
            },
            new TaskItem
            {
                TaskId = 2,
                Title = "Implement authentication",
                Description = "Set up Microsoft Entra ID authentication",
                Priority = TaskPriority.Critical,
                Status = Models.TaskStatus.InProgress,
                DueDate = seedTime.AddDays(5),
                AssignedUserId = 4,
                CreatedByUserId = 2,
                ProjectId = 1,
                CreatedDate = seedTime.AddDays(-25),
                UpdatedDate = seedTime
            },
            new TaskItem
            {
                TaskId = 3,
                Title = "Create UI mockups",
                Description = "Design user interface mockups for all main pages",
                Priority = TaskPriority.Medium,
                Status = Models.TaskStatus.NotStarted,
                DueDate = seedTime.AddDays(10),
                AssignedUserId = 4,
                CreatedByUserId = 2,
                ProjectId = 1,
                CreatedDate = seedTime.AddDays(-20),
                UpdatedDate = seedTime.AddDays(-20)
            }
        );

        // Seed project members
        modelBuilder.Entity<ProjectMember>().HasData(
            new ProjectMember
            {
                ProjectMemberId = 1,
                ProjectId = 1,
                UserId = 3,
                Role = "TeamLead",
                AssignedDate = seedTime.AddDays(-30)
            },
            new ProjectMember
            {
                ProjectMemberId = 2,
                ProjectId = 1,
                UserId = 4,
                Role = "Developer",
                AssignedDate = seedTime.AddDays(-30)
            }
        );

        // Seed announcement
        modelBuilder.Entity<Announcement>().HasData(
            new Announcement
            {
                AnnouncementId = 1,
                Title = "Welcome to ContosoDashboard",
                Content = "Welcome to the new ContosoDashboard application. This platform will help you manage your tasks and projects more efficiently.",
                CreatedByUserId = 1,
                PublishDate = seedTime,
                ExpiryDate = seedTime.AddDays(30),
                IsActive = true
            }
        );
    }
}
