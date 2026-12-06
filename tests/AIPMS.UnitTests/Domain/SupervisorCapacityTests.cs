using AIPMS.Domain.Supervisors;

namespace AIPMS.UnitTests.Domain;

public sealed class SupervisorCapacityTests
{
    [Theory]
    [InlineData(null, 5, 20, 1, 4)]
    [InlineData(3, 5, 2, 1, 2)]
    [InlineData(10, 2, 3, 1, 1)]
    [InlineData(3, 5, 3, 0, 3)]
    [InlineData(3, 5, 6, 3, 0)]
    [InlineData(10, 2, 3, 2, 0)]
    [InlineData(0, 5, 0, 0, 0)]
    [InlineData(null, 0, 0, 0, 0)]
    [InlineData(2, 3, 5, 4, 0)]
    public void Capacity_is_scoped_to_current_semester_active_projects(
        int? profileLimit, int semesterLimit, int active, int semesterActive, int remaining)
    {
        Assert.Equal(remaining,
            new SupervisorCapacity(profileLimit, semesterLimit, active, semesterActive).RemainingSlots);
    }
}
