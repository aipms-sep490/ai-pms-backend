using AIPMS.Domain.Supervisors;

namespace AIPMS.UnitTests.Domain.Supervisors;

public sealed class PrimarySupervisorCoverageTests
{
    private static readonly RequiredMajorRef Se = new(20002, 20002, "SE", "Kỹ thuật phần mềm");
    private static readonly RequiredMajorRef Mkt = new(20003, 20003, "MKT", "Marketing");
    private static readonly RequiredMajorRef IsSameDept = new(20004, 20002, "IS", "Hệ thống thông tin");

    [Fact]
    public void Interdisciplinary_It_Primary_With_MajorId_Covers_It_So_Only_Mkt_Mentor_Is_Needed()
    {
        var covered = PrimarySupervisorCoverage.ResolveCoveredMajorIds(
            primaryUserMajorId: Se.MajorId,
            primaryUserDepartmentId: Se.DepartmentId,
            primaryExpertiseNames: null,
            requiredMajors: [Se, Mkt]);

        Assert.Single(covered);
        Assert.Contains(Se.MajorId, covered);
        Assert.DoesNotContain(Mkt.MajorId, covered);
    }

    [Fact]
    public void Interdisciplinary_It_Primary_With_Null_MajorId_Covers_Unique_Major_In_Department()
    {
        var covered = PrimarySupervisorCoverage.ResolveCoveredMajorIds(
            primaryUserMajorId: null,
            primaryUserDepartmentId: Se.DepartmentId,
            primaryExpertiseNames: null,
            requiredMajors: [Se, Mkt]);

        Assert.Single(covered);
        Assert.Contains(Se.MajorId, covered);
        Assert.DoesNotContain(Mkt.MajorId, covered);
    }

    [Fact]
    public void Interdisciplinary_Mkt_Primary_Covers_Mkt_So_Only_It_Mentor_Is_Needed()
    {
        var covered = PrimarySupervisorCoverage.ResolveCoveredMajorIds(
            primaryUserMajorId: Mkt.MajorId,
            primaryUserDepartmentId: Mkt.DepartmentId,
            primaryExpertiseNames: null,
            requiredMajors: [Se, Mkt]);

        Assert.Single(covered);
        Assert.Contains(Mkt.MajorId, covered);
        Assert.DoesNotContain(Se.MajorId, covered);
    }

    [Fact]
    public void Same_Department_Multi_Major_With_No_MajorId_And_No_Expertise_Does_Not_Ambiguously_Cover_Both()
    {
        var covered = PrimarySupervisorCoverage.ResolveCoveredMajorIds(
            primaryUserMajorId: null,
            primaryUserDepartmentId: Se.DepartmentId,
            primaryExpertiseNames: [],
            requiredMajors: [Se, IsSameDept]);

        Assert.Empty(covered);
    }

    [Fact]
    public void Same_Department_Multi_Major_With_Expertise_Covers_Only_Matching_Major()
    {
        var covered = PrimarySupervisorCoverage.ResolveCoveredMajorIds(
            primaryUserMajorId: null,
            primaryUserDepartmentId: Se.DepartmentId,
            primaryExpertiseNames: ["SE"],
            requiredMajors: [Se, IsSameDept]);

        Assert.Single(covered);
        Assert.Contains(Se.MajorId, covered);
        Assert.DoesNotContain(IsSameDept.MajorId, covered);
    }
}
