using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.AI.Providers;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Security;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.AI;

public sealed class Phase4AiHardeningTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private static AipmsDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    [Fact]
    public async Task ProjectScopeResolver_ScopesCoDeptStaffAndRegularInterdisciplinaryStudent_E2E50()
    {
        await using var db = CreateDb();
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true });
        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE" });
        db.Departments.AddRange(
            new M.Department { Id = 1, OrganizationId = 1, Code = "SE", Name = "IT", IsActive = true },
            new M.Department { Id = 2, OrganizationId = 1, Code = "MKT", Name = "Marketing", IsActive = true });
        db.Majors.AddRange(
            new M.Major { Id = 10, DepartmentId = 1, Code = "SE", Name = "SE", IsActive = true },
            new M.Major { Id = 20, DepartmentId = 2, Code = "MKT", Name = "MKT", IsActive = true });
        db.Roles.AddRange(
            new M.Role { Id = 1, Code = AppRoles.Student, Name = "Student" },
            new M.Role { Id = 3, Code = AppRoles.DepartmentStaff, Name = "Staff" });
        db.Users.AddRange(
            new M.User { Id = 1, Email = "lead@fpt.edu.vn", FullName = "Lead Staff", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 1 },
            new M.User { Id = 2, Email = "codept@fpt.edu.vn", FullName = "CoDept Staff", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 2 },
            new M.User { Id = 3, Email = "leader@fpt.edu.vn", FullName = "Team Leader", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 1, MajorId = 10 },
            new M.User { Id = 4, Email = "mktmember@fpt.edu.vn", FullName = "MKT Member", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 2, MajorId = 20 });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = 1, RoleId = 3 },
            new M.UserRole { UserId = 2, RoleId = 3 },
            new M.UserRole { UserId = 3, RoleId = 1 },
            new M.UserRole { UserId = 4, RoleId = 1 });
        db.Teams.Add(new M.Team { Id = 100, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "ACTIVE", CreatedBy = 3 });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 1, TeamId = 100, UserId = 3, IsLeader = true, AcademicSemesterId = 1 },
            new M.TeamMember { Id = 2, TeamId = 100, UserId = 4, IsLeader = false, AcademicSemesterId = 1 });
        db.Projects.Add(new M.Project { Id = 200, TeamId = 100, Code = "PRJ-1", Title = "IT MKT", Status = "ACTIVE", TrackCode = "IT_MKT", RowVersion = [1] });
        db.ProjectMajors.AddRange(
            new M.ProjectMajor { ProjectId = 200, MajorId = 10 },
            new M.ProjectMajor { ProjectId = 200, MajorId = 20 });
        db.Set<TeamAcademicConfiguration>().Add(new TeamAcademicConfiguration
        {
            TeamId = 100,
            LeadDepartmentId = 1,
            ProjectMode = "INTERDISCIPLINARY"
        });
        await db.SaveChangesAsync();

        var resolver = new ProjectScopeResolver(db);
        var leadStaffScope = await resolver.ResolveAsync(1, 200);
        var coDeptScope = await resolver.ResolveAsync(2, 200);
        var leaderScope = await resolver.ResolveAsync(3, 200);
        var mktMemberScope = await resolver.ResolveAsync(4, 200);

        Assert.NotNull(leadStaffScope);
        Assert.True(leadStaffScope!.IsFullProjectAccess);

        Assert.NotNull(coDeptScope);
        Assert.False(coDeptScope!.IsFullProjectAccess);
        Assert.Equal([20L], coDeptScope.AllowedMajorIds);

        Assert.NotNull(leaderScope);
        Assert.True(leaderScope!.IsFullProjectAccess);

        Assert.NotNull(mktMemberScope);
        Assert.False(mktMemberScope!.IsFullProjectAccess);
        Assert.Equal([20L], mktMemberScope.AllowedMajorIds);
    }

    [Fact]
    public async Task GroundedFallback_MktOnlySkillGap_DoesNotRequireInt01OrBackend_E2E54()
    {
        var provider = new GroundedAiTextGenerationProvider();
        var mktJson = await provider.GenerateTextAsync(
            "AI_SUITE_TEAM_SKILL_GAP",
            "{\"teamName\":\"Nhóm MKT\",\"projectMode\":\"SINGLE_MAJOR\",\"members\":[{\"userId\":1,\"fullName\":\"An\",\"majorName\":\"Marketing\",\"role\":\"Leader\"},{\"userId\":2,\"fullName\":\"Bình\",\"majorName\":\"Truyền thông Marketing\",\"role\":\"Member\"}]}");

        Assert.DoesNotContain("INT-01", mktJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Backend", mktJson, StringComparison.OrdinalIgnoreCase);

        var interJson = await provider.GenerateTextAsync(
            "AI_SUITE_TEAM_SKILL_GAP",
            "{\"teamName\":\"Nhóm IT-MKT\",\"projectMode\":\"INTERDISCIPLINARY\",\"members\":[{\"userId\":1,\"fullName\":\"An\",\"majorName\":\"Software Engineering\",\"role\":\"Leader\"},{\"userId\":2,\"fullName\":\"Bình\",\"majorName\":\"Marketing\",\"role\":\"Member\"}]}");

        Assert.Contains("INT-01", interJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AiTelemetryService_GroupsByFeatureKey_ExcludesFakeZeroLatency_AndScopesDepartmentStaff_REM01_E2E58()
    {
        await using var db = CreateDb();
        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true });
        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE" });
        db.Departments.AddRange(
            new M.Department { Id = 1, OrganizationId = 1, Code = "SE", Name = "IT", IsActive = true },
            new M.Department { Id = 2, OrganizationId = 1, Code = "MKT", Name = "MKT", IsActive = true });
        db.Roles.Add(new M.Role { Id = 3, Code = AppRoles.DepartmentStaff, Name = "Staff" });
        db.Users.AddRange(
            new M.User { Id = 10, Email = "se-staff@fpt.edu.vn", FullName = "SE Staff", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 1 },
            new M.User { Id = 20, Email = "mkt-staff@fpt.edu.vn", FullName = "MKT Staff", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 2 });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = 10, RoleId = 3 },
            new M.UserRole { UserId = 20, RoleId = 3 });
        db.Set<AiCopilotSnapshot>().AddRange(
            new AiCopilotSnapshot { Id = 1, FeatureKey = "DEFENSE_PREP", ScopeType = "PROJECT", ScopeId = 1, ProjectId = 1, DepartmentId = 1, Status = "COMPLETED", ModelVersion = "gpt", PayloadJson = "{}", CreatedBy = 10, CreatedAt = Now.AddHours(-1) },
            new AiCopilotSnapshot { Id = 2, FeatureKey = "SCORE_CALIBRATION", ScopeType = "PROJECT", ScopeId = 2, ProjectId = 2, DepartmentId = 2, Status = "COMPLETED", ModelVersion = "gpt", PayloadJson = "{}", CreatedBy = 20, CreatedAt = Now.AddHours(-1) });
        await db.SaveChangesAsync();

        var service = new AiTelemetryService(
            db,
            new ScopedStaffUser(10, 1),
            new NoopAuditTrail(),
            new StubMlPredictor(),
            new StubEmbeddingProvider(),
            new StubHybridRetriever(),
            new ConfigurationBuilder().Build(),
            new FakeTimeProvider(Now));

        var summary = await service.GetSummaryAsync(30);

        Assert.Equal(1, summary.Kpi.TotalRuns);
        Assert.Null(summary.Kpi.LatencyP50Ms);
        Assert.Single(summary.ByFeatureKind);
        Assert.Equal("DEFENSE_PREP", summary.ByFeatureKind[0].FeatureKind);
        Assert.DoesNotContain(summary.ByFeatureKind, f => f.FeatureKind == "AI_COPILOT_SNAPSHOT");
    }

    private sealed class ScopedStaffUser(long userId, long deptId) : ICurrentUser
    {
        public long? UserId => userId;
        public string? Email => "staff@fpt.edu.vn";
        public string? FullName => "Staff";
        public string? Role => AppRoles.DepartmentStaff;
        public IReadOnlyCollection<string> Roles => [AppRoles.DepartmentStaff];
        public bool IsAuthenticated => true;
        public long? DepartmentId => deptId;
    }

    private sealed class NoopAuditTrail : IAuditTrail
    {
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubMlPredictor : IMlProgressRiskPredictor
    {
        public bool IsAvailable => false;
        public ProgressRiskModelInfo GetModelInfo() => new(false, "RULE", "v1", "NONE", "NONE", null, null, null, null, null, null, null, null, []);
        public ProgressRiskMlPrediction? Predict(ProgressRiskMlFeatures features) => null;
    }

    private sealed class StubEmbeddingProvider : IEmbeddingProvider
    {
        public string ModelId => "stub";
        public int Dimension => 4;
        public bool IsSemanticActive => false;
        public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) => Task.FromResult(new float[4]);
        public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default) => Task.FromResult(new float[4]);
    }

    private sealed class StubHybridRetriever : IHybridTextRetriever
    {
        public string NormalizeForSearch(string text) => text;
        public IReadOnlyList<HybridRankedHit> Rank(string query, float[]? queryEmbedding, IReadOnlyList<HybridDocumentItem> corpus, int topK = 8, double minBm25OrDenseFloor = 0) => [];
    }
}
