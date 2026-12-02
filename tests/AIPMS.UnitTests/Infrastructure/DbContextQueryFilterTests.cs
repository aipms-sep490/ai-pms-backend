using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using TaskEntity = AIPMS.Infrastructure.Persistence.Generated.Models.Task;

namespace AIPMS.UnitTests.Infrastructure;

public sealed class DbContextQueryFilterTests
{
    [Fact]
    public void ModelCreation_HasNoRequiredNavigationQueryFilterWarnings_AndCoversTaskDependents()
    {
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase($"query-filter-check-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Throw(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning))
            .Options;

        using var db = new AipmsDbContext(options);
        var model = db.Model;

        Assert.NotNull(model.FindEntityType(typeof(TaskEntity))?.GetQueryFilter());
        Assert.NotNull(model.FindEntityType(typeof(TaskAssignee))?.GetQueryFilter());
        Assert.NotNull(model.FindEntityType(typeof(TaskComment))?.GetQueryFilter());
        Assert.NotNull(model.FindEntityType(typeof(TaskDependency))?.GetQueryFilter());
        Assert.NotNull(model.FindEntityType(typeof(TaskStatusHistory))?.GetQueryFilter());
    }
}
