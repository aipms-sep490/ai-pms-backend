using AIPMS.Infrastructure.Persistence.Generated.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Persistence.Generated;

public partial class AipmsDbContext
{
    private static void ConfigureTasksSoftDeleteFilter(ModelBuilder modelBuilder)
    {
        // TK-W2-02: Global query filter ensures soft-deleted tasks (deleted_at IS NOT NULL)
        // are automatically excluded from progress percentages, board summaries, milestones, sprints, and calendars.
        // RestoreAsync uses .IgnoreQueryFilters() explicitly.
        modelBuilder.Entity<AIPMS.Infrastructure.Persistence.Generated.Models.Task>()
            .HasQueryFilter(t => t.DeletedAt == null);

        // REM-08: Matching query filters on required Task dependents eliminate EF Core startup
        // PossibleIncorrectRequiredNavigationWithQueryFilterInteraction warnings and keep
        // soft-deleted task children out of active queries.
        modelBuilder.Entity<TaskAssignee>()
            .HasQueryFilter(a => a.Task.DeletedAt == null);
        modelBuilder.Entity<TaskComment>()
            .HasQueryFilter(c => c.Task.DeletedAt == null);
        modelBuilder.Entity<TaskDependency>()
            .HasQueryFilter(d => d.Task.DeletedAt == null && d.DependsOnTask.DeletedAt == null);
        modelBuilder.Entity<TaskStatusHistory>()
            .HasQueryFilter(h => h.Task.DeletedAt == null);
    }
}
