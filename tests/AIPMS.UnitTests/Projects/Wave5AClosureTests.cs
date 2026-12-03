using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Academic;
using AIPMS.Application.Features.Cold;
using AIPMS.Application.Features.Cold.Abstractions;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Disciplines.DTOs;
using AIPMS.Application.Features.Evaluations.Commands;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Milestones.Abstractions;
using AIPMS.Application.Features.Milestones.DTOs;
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Application.Features.ProjectHub;
using AIPMS.Application.Features.ProjectLabels;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Application.Features.ReviewGates.Abstractions;
using AIPMS.Application.Features.Semesters;
using AIPMS.Application.Features.Semesters.Abstractions;
using AIPMS.Application.Features.Semesters.DTOs;
using AIPMS.Application.Features.Tasks.Abstractions;
using AIPMS.Application.Features.Tasks.Commands;
using AIPMS.Application.Features.Tasks.DTOs;
using AIPMS.Domain.Exceptions;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.Academic;
using AIPMS.Infrastructure.Services.Projects;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Projects;

public sealed class Wave5AClosureTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    private static AipmsDbContext CreateDb(string prefix) =>
        new(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase($"{prefix}_{Guid.NewGuid():N}")
            .Options);

    // =========================================================================
    // CL-01: Review Checklist 2-Layer BE Fixes
    // =========================================================================

    [Theory]
    [InlineData(null, "", true)]
    [InlineData(null, "COMMON", true)]
    [InlineData(null, "common", true)]
    [InlineData(null, "HYBRID", true)]
    [InlineData(null, "hybrid", true)]
    [InlineData(null, "ALL", true)]
    [InlineData(null, "all", true)]
    [InlineData(null, "MAJOR_SPECIFIC", false)]
    [InlineData(100L, "COMMON", false)]
    [InlineData(100L, "HYBRID", false)]
    [InlineData(100L, "", false)]
    public void CL01_HasAllScope_IsConsistentAndCaseInsensitive(long? majorId, string scope, bool expected)
    {
        var assignments = new[]
        {
            new GateReviewerAssignment { MajorId = majorId, Scope = scope, Status = "PENDING_REVIEW" }
        };
        Assert.Equal(expected, ProjectChecklistService.HasAllScope(assignments));
    }

    [Theory]
    [InlineData("G3", "G3", true)]
    [InlineData("CHK-G3-V1", "G3", true)]
    [InlineData("chk_g1_2026", "G1", true)]
    [InlineData("G2-REVIEW", "G2", true)]
    [InlineData("REV-G2", "G2", true)]
    [InlineData("CHK-G3-V1", "G1", false)]
    [InlineData("CHK-G30-V1", "G3", false)]
    [InlineData("AG3-V1", "G3", false)]
    [InlineData("G3B", "G3", false)]
    public void CL01_MatchesGateChecklistTemplateCode_UsesTokenBoundaries(string templateCode, string gateCode, bool expected)
    {
        Assert.Equal(expected, AcademicBlueprintService.MatchesGateChecklistTemplateCode(templateCode, gateCode));
    }

    [Fact]
    public async Task CL01_MajorScopedReviewer_CanScoreNullMajorMatchingDiscipline_BlocksCrossDiscipline_AndSave2Succeeds()
    {
        await using var db = SeedChecklistScenarioDb(out var projectId, out var checklistId, out var itReviewerId, out _);
        var svc = new ProjectChecklistService(db, new TestUser(itReviewerId, [AppRoles.Lecturer]), new RecordingAudit(), new FixedClock());

        // 1. GET latest checklist: IT reviewer sees COMMON + IT (both explicit MajorId and MajorId==null), NOT MKT
        var fetched = await svc.GetLatestChecklistAsync(projectId, "G3", Ct);
        Assert.Equal(["CMN-01", "IT-EXPLICIT", "IT-NULL-MAJOR"], fetched.Items.Select(i => i.ItemCode).OrderBy(x => x).ToArray());

        // 2. Negative: IT reviewer trying to score MKT item with MajorId == null => 403 Forbidden
        await Assert.ThrowsAsync<ForbiddenException>(() => svc.SubmitReviewerEvaluationAsync(
            projectId, checklistId,
            new SubmitReviewerEvaluationRequest([new("MKT-NULL-MAJOR", 1.0m, "Cross-discipline attempt")]),
            Ct));

        // 3. Save #1: IT reviewer scores all visible items (including IT item with MajorId == null)
        var save1 = await svc.SubmitReviewerEvaluationAsync(
            projectId, checklistId,
            new SubmitReviewerEvaluationRequest(
                fetched.Items.Select(i => new ReviewerItemScoreInput(i.ItemCode, 1.0m, "Verified")).ToArray(),
                "RECOMMEND_DEFENSE"),
            Ct);

        // Save #1 response MUST be filtered so MKT items do not leak back to FE state!
        Assert.Equal(["CMN-01", "IT-EXPLICIT", "IT-NULL-MAJOR"], save1.Items.Select(i => i.ItemCode).OrderBy(x => x).ToArray());

        // 4. Save #2: Re-submitting the exact items returned by Save #1 succeeds cleanly (no 403!)
        var save2 = await svc.SubmitReviewerEvaluationAsync(
            projectId, checklistId,
            new SubmitReviewerEvaluationRequest(
                save1.Items.Select(i => new ReviewerItemScoreInput(i.ItemCode, 0.5m, "Updated")).ToArray(),
                "RECOMMEND_DEFENSE"),
            Ct);
        Assert.Equal(3, save2.Items.Count);
        Assert.All(save2.Items, i => Assert.Equal(0.50m, i.ReviewerScore));
    }

    [Fact]
    public async Task CL01_MentorAdvisory_IgnoresUnchangedPending_BlocksRealRecommendation_AndSave2Succeeds()
    {
        await using var db = SeedChecklistScenarioDb(out var projectId, out var checklistId, out _, out var mktMentorId);
        var mentorSvc = new ProjectChecklistService(db, new TestUser(mktMentorId, [AppRoles.Lecturer]), new RecordingAudit(), new FixedClock());

        // 1. Mentor GET sees COMMON + MKT (explicit and null-MajorId), NOT IT
        var fetched = await mentorSvc.GetLatestChecklistAsync(projectId, "G3", Ct);
        Assert.Equal(["CMN-01", "MKT-EXPLICIT", "MKT-NULL-MAJOR"], fetched.Items.Select(i => i.ItemCode).OrderBy(x => x).ToArray());

        // 2. Negative: Mentor advising IT item with MajorId == null => 403 Forbidden
        await Assert.ThrowsAsync<ForbiddenException>(() => mentorSvc.SubmitAdvisoryEvaluationAsync(
            projectId, checklistId,
            new SubmitAdvisoryEvaluationRequest([new("IT-NULL-MAJOR", "READY", "Out of scope")]),
            Ct));

        // 3. Negative: Mentor trying to set non-PENDING AdvisorRecommendation => 403 Forbidden
        await Assert.ThrowsAsync<ForbiddenException>(() => mentorSvc.SubmitAdvisoryEvaluationAsync(
            projectId, checklistId,
            new SubmitAdvisoryEvaluationRequest([new("MKT-NULL-MAJOR", "READY", "Good")], "RECOMMEND_DEFENSE"),
            Ct));

        // 4. Positive (Mentor Save #1 fix): Sending unchanged "PENDING" succeeds AND filters returned items
        var save1 = await mentorSvc.SubmitAdvisoryEvaluationAsync(
            projectId, checklistId,
            new SubmitAdvisoryEvaluationRequest(
                fetched.Items.Select(i => new AdvisoryItemScoreInput(i.ItemCode, "ON_TRACK", "Mentor note 1")).ToArray(),
                "PENDING"),
            Ct);
        Assert.Equal(["CMN-01", "MKT-EXPLICIT", "MKT-NULL-MAJOR"], save1.Items.Select(i => i.ItemCode).OrderBy(x => x).ToArray());

        // 5. Positive (Save #2 fix): Re-saving items returned from Save #1 succeeds without 403!
        var save2 = await mentorSvc.SubmitAdvisoryEvaluationAsync(
            projectId, checklistId,
            new SubmitAdvisoryEvaluationRequest(
                save1.Items.Select(i => new AdvisoryItemScoreInput(i.ItemCode, "READY", "Mentor note 2")).ToArray(),
                "PENDING"),
            Ct);
        Assert.Equal(3, save2.Items.Count);

        // 6. Negative: Once Primary sets RECOMMEND_DEFENSE, Mentor sending "PENDING" (would overwrite) => 403 Forbidden
        var chkEntity = await db.ProjectGateChecklists.SingleAsync(c => c.Id == checklistId, Ct);
        chkEntity.AdvisorRecommendation = "RECOMMEND_DEFENSE";
        await db.SaveChangesAsync(Ct);

        await Assert.ThrowsAsync<ForbiddenException>(() => mentorSvc.SubmitAdvisoryEvaluationAsync(
            projectId, checklistId,
            new SubmitAdvisoryEvaluationRequest([new("MKT-EXPLICIT", "READY", "Reset attempt")], "PENDING"),
            Ct));
    }

    // =========================================================================
    // CL-02: Hub Evidence-Rubric Security Fix
    // =========================================================================

    [Fact]
    public async Task CL02_LinkEvidenceToRubric_BlocksStudent403_ValidatesPublishedOrgRubric422_AllowsAuthorizedRoles()
    {
        await using var db = SeedHubScenarioDb(
            out var projectId,
            out var evidenceId,
            out var publishedCritId,
            out var draftCritId,
            out var otherOrgPublishedCritId,
            out var studentId,
            out var staffId,
            out var primarySupId,
            out var mentorId,
            out var gateReviewerId);

        ProjectHubService HubFor(long userId, string[] roles) =>
            new(db, new TestUser(userId, roles), new RecordingAudit(), new FixedClock(), new AllowAllProjectAccess());

        // 1. Negative: Active student leader => 403 Forbidden (SCOPE_ACCESS_DENIED)
        var stuEx = await Assert.ThrowsAsync<ForbiddenException>(() =>
            HubFor(studentId, [AppRoles.Student]).LinkEvidenceToRubricAsync(
                projectId, new LinkEvidenceToRubricRequest(evidenceId, publishedCritId), Ct));
        Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, stuEx.Code);

        // 2. Negative: Nonexistent criterion => 422 INVALID_RUBRIC_CRITERION
        var missingEx = await Assert.ThrowsAsync<DomainException>(() =>
            HubFor(staffId, [AppRoles.DepartmentStaff]).LinkEvidenceToRubricAsync(
                projectId, new LinkEvidenceToRubricRequest(evidenceId, 999999L), Ct));
        Assert.Equal("INVALID_RUBRIC_CRITERION", missingEx.Code);

        // 3. Negative: DRAFT rubric criterion => 422 INVALID_RUBRIC_CRITERION
        var draftEx = await Assert.ThrowsAsync<DomainException>(() =>
            HubFor(staffId, [AppRoles.DepartmentStaff]).LinkEvidenceToRubricAsync(
                projectId, new LinkEvidenceToRubricRequest(evidenceId, draftCritId), Ct));
        Assert.Equal("INVALID_RUBRIC_CRITERION", draftEx.Code);

        // 4. Negative: PUBLISHED rubric in a DIFFERENT organization => 422 INVALID_RUBRIC_CRITERION
        var crossOrgEx = await Assert.ThrowsAsync<DomainException>(() =>
            HubFor(staffId, [AppRoles.DepartmentStaff]).LinkEvidenceToRubricAsync(
                projectId, new LinkEvidenceToRubricRequest(evidenceId, otherOrgPublishedCritId), Ct));
        Assert.Equal("INVALID_RUBRIC_CRITERION", crossOrgEx.Code);

        // 5. Positive: Scoped Staff, Primary Supervisor, Mentor, and active Gate Reviewer all succeed!
        foreach (var (actorId, roles) in new (long, string[])[]
        {
            (staffId, [AppRoles.DepartmentStaff]),
            (primarySupId, [AppRoles.Lecturer]),
            (mentorId, [AppRoles.Lecturer]),
            (gateReviewerId, [AppRoles.Lecturer])
        })
        {
            var dto = await HubFor(actorId, roles).LinkEvidenceToRubricAsync(
                projectId, new LinkEvidenceToRubricRequest(evidenceId, publishedCritId), Ct);
            Assert.Equal(evidenceId, dto.EvidenceId);
            Assert.Equal(publishedCritId, dto.RubricCriterionId);
        }
    }

    // =========================================================================
    // CL-03: Atomic Task Creation 5-Axis Validation & Default Label Seeding
    // =========================================================================

    [Fact]
    public async Task CL03_ApplyOneStepCreateExtras_EnforcesLabelLimitSlugAndCategoryDisciplineValidation()
    {
        await using var db = CreateDb("CL03_Tasks");
        var org = new M.Organization { Id = 1, Code = "ORG1", Name = "Org 1", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var dept = new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itMajor = new M.Major { Id = 100, DepartmentId = 10, Code = "SE01", Name = "Kỹ thuật phần mềm", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktMajor = new M.Major { Id = 101, DepartmentId = 10, Code = "MKT01", Name = "Truyền thông đa phương tiện", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var actor = new M.User { Id = 1, Email = "leader@test.invalid", FullName = "Leader", PasswordHash = "x", Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };
        var project = new M.Project { Id = 500, Code = "PRJ-500", Title = "IT Only", Status = "ACTIVE", TrackCode = AcademicTrackCodes.ItOnly, CreatedBy = 1, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now };
        var milestone = new M.Milestone { Id = 600, ProjectId = 500, Title = "M1", Status = "IN_PROGRESS", CreatedBy = 1, CreatedAt = Now, UpdatedAt = Now };
        var task = new M.Task { Id = 700, MilestoneId = 600, Title = "Task 1", Status = "TODO", Priority = "MEDIUM", CreatedBy = 1, CreatedAt = Now, UpdatedAt = Now, ConcurrencyToken = Guid.NewGuid() };
        db.Organizations.Add(org);
        db.Departments.Add(dept);
        db.Majors.AddRange(itMajor, mktMajor);
        db.Users.Add(actor);
        db.Projects.Add(project);
        db.ProjectMajors.Add(new M.ProjectMajor { ProjectId = 500, MajorId = 100, CreatedAt = Now });
        db.Milestones.Add(milestone);
        db.Tasks.Add(task);
        await db.SaveChangesAsync(Ct);

        var repo = new TaskRepository(db, new FixedClock());

        // 1. Negative: > 10 labels => 422 MAX_TASK_LABELS_EXCEEDED (no silent .Take(10)!)
        var elevenLabels = Enumerable.Range(1, 11).Select(i => $"lbl-{i}").ToArray();
        var maxEx = await Assert.ThrowsAsync<DomainException>(() => repo.ApplyOneStepCreateExtrasAsync(
            700, null, null, null, elevenLabels, null, null, 1, Ct));
        Assert.Equal("MAX_TASK_LABELS_EXCEEDED", maxEx.Code);

        // 2. Negative: Invalid slug => 422 INVALID_LABEL_SLUG
        var slugEx = await Assert.ThrowsAsync<DomainException>(() => repo.ApplyOneStepCreateExtrasAsync(
            700, null, null, null, ["valid-slug", "bad slug!"], null, null, 1, Ct));
        Assert.Equal("INVALID_LABEL_SLUG", slugEx.Code);

        // 3. Negative: MKT category with explicit IT primaryMajorId => 422 INVALID_CATEGORY_FOR_MAJOR
        var catEx1 = await Assert.ThrowsAsync<DomainException>(() => repo.ApplyOneStepCreateExtrasAsync(
            700, null, null, null, null, null, null, 1, Ct, taskCategory: "Budget & Media", primaryMajorId: 100));
        Assert.Equal(WorkflowErrorCodes.InvalidCategoryForMajor, catEx1.Code);

        // 4. Negative: IT category with explicit MKT primaryMajorId => 422 INVALID_CATEGORY_FOR_MAJOR
        var catEx2 = await Assert.ThrowsAsync<DomainException>(() => repo.ApplyOneStepCreateExtrasAsync(
            700, null, null, null, null, null, null, 1, Ct, taskCategory: "Backend", primaryMajorId: 101));
        Assert.Equal(WorkflowErrorCodes.InvalidCategoryForMajor, catEx2.Code);

        // 5. Negative: MKT category with primaryMajorId == null falls back to single-major IT project => 422 INVALID_CATEGORY_FOR_MAJOR
        var catEx3 = await Assert.ThrowsAsync<DomainException>(() => repo.ApplyOneStepCreateExtrasAsync(
            700, null, null, null, null, null, null, 1, Ct, taskCategory: "Budget & Media", primaryMajorId: null));
        Assert.Equal(WorkflowErrorCodes.InvalidCategoryForMajor, catEx3.Code);

        // 6. Positive: Valid 10 labels + matching IT category + IT primaryMajorId succeeds!
        var tenLabels = Enumerable.Range(1, 10).Select(i => $"lbl-{i}").ToArray();
        var updated = await repo.ApplyOneStepCreateExtrasAsync(
            700, "IN_PROGRESS", null, 5, tenLabels, null, ["Check unit tests"], 1, Ct,
            taskCategory: "Backend", disciplineSubStatus: "CODING", handoffFlag: "NONE", primaryMajorId: 100);
        Assert.Equal("IN_PROGRESS", updated.Status);
        Assert.Equal("Backend", updated.TaskCategory);
        Assert.Equal(10, await db.Set<TaskBoardLabel>().CountAsync(b => b.TaskId == 700, Ct));
    }

    [Fact]
    public async Task CL03_EnsureDefaultLabelsSeeded_SeedsAllDefaultsForSingleAndInterdisciplinaryProjectsIdempotently()
    {
        await using var db = CreateDb("CL03_Labels");
        db.Projects.AddRange(
            new M.Project { Id = 1, Code = "IT1", Title = "IT Only", Status = "ACTIVE", TrackCode = AcademicTrackCodes.ItOnly, CreatedBy = 1, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.Project { Id = 2, Code = "HYB1", Title = "IT + MKT", Status = "ACTIVE", TrackCode = AcademicTrackCodes.ItMkt, CreatedBy = 1, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        await db.SaveChangesAsync(Ct);

        var svc = new ProjectLabelService(db, new TestUser(1, [AppRoles.DepartmentStaff]), new RecordingAudit(), new FixedClock(), new AllowAllProjectAccess());
        await svc.EnsureDefaultLabelsSeededAsync(1, 1, Ct);
        await svc.EnsureDefaultLabelsSeededAsync(1, 1, Ct); // idempotent
        await svc.EnsureDefaultLabelsSeededAsync(2, 1, Ct);

        var itLabels = await db.ProjectLabels.Where(l => l.ProjectId == 1).Select(l => l.Slug).ToListAsync(Ct);
        var hybLabels = await db.ProjectLabels.Where(l => l.ProjectId == 2).Select(l => l.Slug).ToListAsync(Ct);

        Assert.Equal(8, itLabels.Count);
        Assert.DoesNotContain("integration", itLabels);
        Assert.Equal(10, hybLabels.Count);
        Assert.Contains("integration", hybLabels);
        Assert.Contains("pilot-data", hybLabels);
    }

    [Fact]
    public async Task CL03_CreateTaskCommandHandler_ForwardsPrimaryMajorIdFromDisciplinesToApplyOneStepCreateExtras()
    {
        long? capturedPrimaryMajorId = null;
        var taskRepo = CapturingTaskRepositoryProxy.Create(majorId => capturedPrimaryMajorId = majorId);
        var msRepo = StubMilestoneRepositoryProxy.Create(projectId: 500, milestoneId: 600);
        var handler = new CreateTaskCommandHandler(
            taskRepo,
            msRepo,
            new PassThroughExecutionGuard(),
            new TestUser(1, [AppRoles.Student]),
            new RecordingAudit());

        var cmd = new CreateTaskCommand(
            MilestoneId: 600,
            ParentTaskId: null,
            Title: "API Task",
            Description: null,
            Priority: "MEDIUM",
            StartAt: null,
            DueAt: null,
            AssigneeUserIds: [],
            Disciplines: [new TaskDisciplineInput(101, "SUPPORTING"), new TaskDisciplineInput(100, "PRIMARY")],
            Labels: ["bug"],
            TaskCategory: "Backend");

        await handler.Handle(cmd, Ct);
        Assert.Equal(100L, capturedPrimaryMajorId);
    }

    // =========================================================================
    // CL-04: Legacy MENTOR Null-MajorId Warning Fallback & Health Pulse Vietnamese Majors
    // =========================================================================

    [Fact]
    public async Task CL04_LegacyMentorWithNullMajorId_LogsWarningAndFallsBackToUserMajor()
    {
        await using var db = SeedHubScenarioDb(
            out var projectId, out _, out _, out _, out _,
            out _, out _, out _, out var mentorId, out _);

        // Convert mentor assignment to legacy null MajorId while keeping User.Major = MKT
        var mentorAssign = await db.SupervisorAssignments.SingleAsync(a => a.ProjectId == projectId && !a.IsPrimary, Ct);
        mentorAssign.MajorId = null;
        await db.SaveChangesAsync(Ct);

        var logger = new RecordingLogger<ProjectHubService>();
        var hub = new ProjectHubService(db, new TestUser(mentorId, [AppRoles.Lecturer]), new RecordingAudit(), new FixedClock(), new AllowAllProjectAccess(), null, logger);

        // Positive: Mentor can read MKT channel via User.Major fallback
        var mktChannel = await hub.GetChannelAsync(projectId, "MKT", Ct);
        Assert.Equal("MKT", mktChannel.ChannelScope);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Legacy MENTOR"));

        // Negative: Mentor still blocked from IT channel => 403
        await Assert.ThrowsAsync<ForbiddenException>(() => hub.GetChannelAsync(projectId, "IT", Ct));
    }

    [Fact]
    public async Task CL04_HealthPulseCalculator_ClassifiesVietnameseMajorNamesAccuratelyViaDisciplineScopeResolver()
    {
        await using var db = CreateDb("CL04_Pulse");
        var dept = new M.Department { Id = 10, OrganizationId = 1, Code = "D1", Name = "Faculty", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itMajor = new M.Major { Id = 100, DepartmentId = 10, Code = "N1", Name = "Công nghệ thông tin", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktMajor = new M.Major { Id = 101, DepartmentId = 10, Code = "N2", Name = "Truyền thông đa phương tiện", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var landMajor = new M.Major { Id = 102, DepartmentId = 10, Code = "N3", Name = "Quản lý đất đai", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var proj = new M.Project { Id = 500, Code = "PRJ", Title = "Hybrid", Status = "ACTIVE", TrackCode = AcademicTrackCodes.ItMkt, CreatedBy = 1, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now };
        var ms = new M.Milestone { Id = 600, ProjectId = 500, Title = "M1", Status = "IN_PROGRESS", CreatedBy = 1, CreatedAt = Now, UpdatedAt = Now };
        db.Departments.Add(dept);
        db.Majors.AddRange(itMajor, mktMajor, landMajor);
        db.Projects.Add(proj);
        db.ProjectMajors.AddRange(
            new M.ProjectMajor { ProjectId = 500, MajorId = 100, CreatedAt = Now },
            new M.ProjectMajor { ProjectId = 500, MajorId = 101, CreatedAt = Now });
        db.Milestones.Add(ms);
        db.Tasks.AddRange(
            new M.Task { Id = 1, MilestoneId = 600, Title = "T-IT", Status = "TODO", Priority = "MEDIUM", CreatedBy = 1, CreatedAt = Now, UpdatedAt = Now },
            new M.Task { Id = 2, MilestoneId = 600, Title = "T-MKT", Status = "TODO", Priority = "MEDIUM", CreatedBy = 1, CreatedAt = Now, UpdatedAt = Now },
            new M.Task { Id = 3, MilestoneId = 600, Title = "T-LAND", Status = "TODO", Priority = "MEDIUM", CreatedBy = 1, CreatedAt = Now, UpdatedAt = Now });
        db.TaskDisciplines.AddRange(
            new M.TaskDiscipline { TaskId = 1, MajorId = 100, Role = "PRIMARY", CreatedBy = 1, CreatedAt = Now },
            new M.TaskDiscipline { TaskId = 2, MajorId = 101, Role = "PRIMARY", CreatedBy = 1, CreatedAt = Now },
            new M.TaskDiscipline { TaskId = 3, MajorId = 102, Role = "PRIMARY", CreatedBy = 1, CreatedAt = Now });
        await db.SaveChangesAsync(Ct);

        var calc = new ProjectHealthPulseCalculator(db);
        var pulse = await calc.CalculateAsync(500, Now, Ct);
        // 1 IT task ("Công nghệ thông tin") and 1 MKT task ("Truyền thông đa phương tiện"),
        // while "Quản lý đất đai" is NOT falsely counted as IT -> exact 1.00 ratio!
        Assert.Equal(1.00m, pulse.Signals.InterdisciplinaryBalanceRatio);
    }

    // =========================================================================
    // CL-05: Template Download 403 Fix + SaveTemplate Validation + Safe Rollover
    // =========================================================================

    [Fact]
    public async Task CL05_DepartmentDocumentDownload_AllowsProjectStudentAndSupervisorForLinkedPublishedDoc_BlocksDraftRetiredAndInactive()
    {
        await using var db = CreateDb("CL05_DocDownload");
        var org = new M.Organization { Id = 1, Code = "ORG1", Name = "Org 1", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itDept = new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "IT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktDept = new M.Department { Id = 11, OrganizationId = 1, Code = "MKT", Name = "MKT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itMajor = new M.Major { Id = 100, DepartmentId = 10, Code = "SE", Name = "SE", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktMajor = new M.Major { Id = 101, DepartmentId = 11, Code = "MKT", Name = "Marketing", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var sem = new M.AcademicSemester { Id = 200, OrganizationId = 1, Code = "FA26", Name = "FA26", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };
        var otherSem = new M.AcademicSemester { Id = 201, OrganizationId = 1, Code = "SP26", Name = "SP26", StartDate = new DateOnly(2026, 1, 1), EndDate = new DateOnly(2026, 5, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };
        var otherPeriod = new M.ProjectPeriod { Id = 301, AcademicSemesterId = 201, Code = "EX-SP26", Name = "Exec SP26", PeriodType = "EXECUTION", Status = "ACTIVE", StartAt = Now.AddMonths(-6), EndAt = Now.AddMonths(-2), CreatedAt = Now, UpdatedAt = Now };

        var activeStudent = new M.User { Id = 10, Email = "stu@test.invalid", FullName = "IT Student", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };
        var leftStudent = new M.User { Id = 11, Email = "left@test.invalid", FullName = "Left Student", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };
        var activeSup = new M.User { Id = 12, Email = "sup@test.invalid", FullName = "IT Supervisor", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };
        var endedSup = new M.User { Id = 13, Email = "ended@test.invalid", FullName = "Ended Supervisor", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };
        var unrelatedStudent = new M.User { Id = 14, Email = "unrel@test.invalid", FullName = "Unrelated", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };

        var team = new M.Team { Id = 400, Code = "T1", Name = "Team 1", AcademicSemesterId = 200, Status = "LOCKED", CreatedBy = 10, CreatedAt = Now, UpdatedAt = Now };
        var project = new M.Project { Id = 500, TeamId = 400, Code = "P1", Title = "Proj", Status = "ACTIVE", CreatedBy = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now };
        var activeSupProf = new M.SupervisorProfile { Id = 600, UserId = 12, IsAvailable = true, MaxActiveProjects = 5, CreatedAt = Now, UpdatedAt = Now };
        var endedSupProf = new M.SupervisorProfile { Id = 601, UserId = 13, IsAvailable = true, MaxActiveProjects = 5, CreatedAt = Now, UpdatedAt = Now };

        // Cross-major + cross-period templates (normal major/period checks would reject IT student/supervisor!)
        var pubDoc = new DepartmentDocumentTemplate { Id = 700, DepartmentId = 11, MajorId = 101, ProjectPeriodId = 301, Code = "MKT_TPL", Title = "MKT Template", Version = 2, Status = "PUBLISHED", FileName = "mkt.pdf", ContentType = "application/pdf", SizeBytes = 8, Sha256 = new string('a', 64), StorageKey = "k-pub", UploadedBy = 12, UploadedAt = Now };
        var draftDoc = new DepartmentDocumentTemplate { Id = 701, DepartmentId = 11, MajorId = 101, ProjectPeriodId = 301, Code = "MKT_DRAFT", Title = "MKT Draft", Version = 1, Status = "DRAFT", FileName = "draft.pdf", ContentType = "application/pdf", SizeBytes = 8, Sha256 = new string('b', 64), StorageKey = "k-draft", UploadedBy = 12, UploadedAt = Now };
        var retiredDoc = new DepartmentDocumentTemplate { Id = 702, DepartmentId = 11, MajorId = 101, ProjectPeriodId = 301, Code = "MKT_TPL", Title = "MKT Old", Version = 1, Status = "RETIRED", FileName = "old.pdf", ContentType = "application/pdf", SizeBytes = 8, Sha256 = new string('c', 64), StorageKey = "k-ret", UploadedBy = 12, UploadedAt = Now };

        var gate = new ProjectGateInstance { Id = 800, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1, Title = "G1", Objective = "Obj", Status = "PLANNED", ReviewEligibility = "READY", CreatedAt = Now };
        gate.Requirements.Add(new ProjectGateRequirement { Id = 801, GateInstanceId = 800, Code = "R-PUB", Title = "Pub Req", Type = "DOCUMENT", Scope = "COMMON", Required = true, TemplateDocumentId = 700 });
        gate.Requirements.Add(new ProjectGateRequirement { Id = 802, GateInstanceId = 800, Code = "R-DRF", Title = "Draft Req", Type = "DOCUMENT", Scope = "COMMON", Required = true, TemplateDocumentId = 701 });
        gate.Requirements.Add(new ProjectGateRequirement { Id = 803, GateInstanceId = 800, Code = "R-RET", Title = "Retired Req", Type = "DOCUMENT", Scope = "COMMON", Required = true, TemplateDocumentId = 702 });

        db.Organizations.Add(org);
        db.Departments.AddRange(itDept, mktDept);
        db.Majors.AddRange(itMajor, mktMajor);
        db.AcademicSemesters.AddRange(sem, otherSem);
        db.ProjectPeriods.Add(otherPeriod);
        db.Users.AddRange(activeStudent, leftStudent, activeSup, endedSup, unrelatedStudent);
        db.Teams.Add(team);
        db.Projects.Add(project);
        db.ProjectMajors.Add(new M.ProjectMajor { ProjectId = 500, MajorId = 100, CreatedAt = Now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 1, TeamId = 400, AcademicSemesterId = 200, UserId = 10, IsLeader = true, JoinedAt = Now.AddDays(-5) },
            new M.TeamMember { Id = 2, TeamId = 400, AcademicSemesterId = 200, UserId = 11, IsLeader = false, JoinedAt = Now.AddDays(-5), LeftAt = Now.AddDays(-1) });
        db.SupervisorProfiles.AddRange(activeSupProf, endedSupProf);
        db.SupervisorAssignments.AddRange(
            new M.SupervisorAssignment { Id = 1, ProjectId = 500, SupervisorProfileId = 600, IsPrimary = true, AssignmentType = "PRIMARY", AssignedAt = Now.AddDays(-5) },
            new M.SupervisorAssignment { Id = 2, ProjectId = 500, SupervisorProfileId = 601, IsPrimary = false, AssignmentType = "DISCIPLINE_MENTOR", AssignedAt = Now.AddDays(-5), EndedAt = Now.AddDays(-1) });
        db.Set<DepartmentDocumentTemplate>().AddRange(pubDoc, draftDoc, retiredDoc);
        db.ProjectGateInstances.Add(gate);
        await db.SaveChangesAsync(Ct);

        var storage = new MemoryStorage();
        DepartmentDocumentService DocSvc(long userId) => new(
            db, new TestUser(userId, [AppRoles.Student]), storage, new RecordingAudit(), new FixedClock(), null!, new RecordingLogger<DepartmentDocumentService>());

        // Positive: Active team student and active supervisor CAN download linked PUBLISHED cross-major/cross-period template!
        var stuFile = await DocSvc(10).Download(700, Ct);
        Assert.Equal("mkt.pdf", stuFile.FileName);
        var supFile = await DocSvc(12).Download(700, Ct);
        Assert.Equal("mkt.pdf", supFile.FileName);

        // Negative: DRAFT and RETIRED templates stay strictly 403 even when linked to project gate requirements!
        await Assert.ThrowsAsync<ForbiddenException>(() => DocSvc(10).Download(701, Ct));
        await Assert.ThrowsAsync<ForbiddenException>(() => DocSvc(10).Download(702, Ct));
        await Assert.ThrowsAsync<ForbiddenException>(() => DocSvc(12).Download(701, Ct));
        await Assert.ThrowsAsync<ForbiddenException>(() => DocSvc(12).Download(702, Ct));

        // Negative: Withdrawn student, ended supervisor, and unrelated student stay strictly 403!
        await Assert.ThrowsAsync<ForbiddenException>(() => DocSvc(11).Download(700, Ct));
        await Assert.ThrowsAsync<ForbiddenException>(() => DocSvc(13).Download(700, Ct));
        await Assert.ThrowsAsync<ForbiddenException>(() => DocSvc(14).Download(700, Ct));
    }

    [Fact]
    public async Task CL05_ReviewGateSaveTemplate_ValidatesPublishedTemplateDocumentInActorOrg()
    {
        await using var db = CreateDb("CL05_SaveTpl");
        var org1 = new M.Organization { Id = 1, Code = "O1", Name = "Org 1", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var org2 = new M.Organization { Id = 2, Code = "O2", Name = "Org 2", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var dept1 = new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "IT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var dept2 = new M.Department { Id = 20, OrganizationId = 2, Code = "IT2", Name = "IT2", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var major1 = new M.Major { Id = 100, DepartmentId = 10, Code = "SE", Name = "SE", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var major2 = new M.Major { Id = 200, DepartmentId = 20, Code = "SE2", Name = "SE2", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var staffRole = new M.Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = Now };
        var staffUser = new M.User { Id = 1, Email = "staff@org1.invalid", FullName = "Staff", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, CreatedAt = Now, UpdatedAt = Now };
        db.Organizations.AddRange(org1, org2);
        db.Departments.AddRange(dept1, dept2);
        db.Majors.AddRange(major1, major2);
        db.Roles.Add(staffRole);
        db.Users.Add(staffUser);
        db.UserRoles.Add(new M.UserRole { UserId = 1, RoleId = 1, AssignedAt = Now });
        db.Set<DepartmentDocumentTemplate>().AddRange(
            new DepartmentDocumentTemplate { Id = 700, DepartmentId = 10, MajorId = 100, Code = "SRS", Title = "SRS Pub", Version = 1, Status = "PUBLISHED", FileName = "srs.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('a', 64), StorageKey = "k1", UploadedBy = 1, UploadedAt = Now },
            new DepartmentDocumentTemplate { Id = 701, DepartmentId = 10, MajorId = 100, Code = "SRS_D", Title = "SRS Draft", Version = 1, Status = "DRAFT", FileName = "d.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('b', 64), StorageKey = "k2", UploadedBy = 1, UploadedAt = Now },
            new DepartmentDocumentTemplate { Id = 702, DepartmentId = 10, MajorId = 100, Code = "SRS_R", Title = "SRS Retired", Version = 1, Status = "RETIRED", FileName = "r.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('c', 64), StorageKey = "k3", UploadedBy = 1, UploadedAt = Now },
            new DepartmentDocumentTemplate { Id = 703, DepartmentId = 20, MajorId = 200, Code = "SRS_O2", Title = "Other Org Pub", Version = 1, Status = "PUBLISHED", FileName = "o2.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('d', 64), StorageKey = "k4", UploadedBy = 1, UploadedAt = Now });
        await db.SaveChangesAsync(Ct);

        var svc = new ReviewGateService(
            db, new TestUser(1, [AppRoles.DepartmentStaff]), DirectTransactionProxy.Create(),
            new RecordingAudit(), new FixedClock(), new MemoryStorage(), null!, null!, null!, null!);

        SaveReviewGateTemplateRequest BuildReq(string code, long? templateDocId) => new(
            null, code, "Template " + code, "SINGLE_MAJOR", "SE", "1.0", null,
            [
                new ReviewGateDefinitionInput("G1", 1, "Gate 1", "Obj", true, true, false, null, null, "ASSIGNED_REVIEWER", "COMMON",
                    [new ReviewGateRequirementInput("REQ-1", "SRS", null, "DOCUMENT", "COMMON", null, null, "HUMAN", true, "PROJECT", templateDocId)])
            ]);

        // Negative: DRAFT, RETIRED, cross-org PUBLISHED, nonexistent, and <= 0 all throw 422 INVALID_TEMPLATE_DOCUMENT
        foreach (var badId in new long[] { 701, 702, 703, 999999, 0, -5 })
        {
            var ex = await Assert.ThrowsAsync<DomainException>(() => svc.SaveTemplate(BuildReq($"BAD-{badId}", badId), null, Ct));
            Assert.Equal("INVALID_TEMPLATE_DOCUMENT", ex.Code);
        }

        // Positive: PUBLISHED doc in same org succeeds and persists TemplateDocumentId
        var saved = await svc.SaveTemplate(BuildReq("GOOD-1", 700), null, Ct);
        var req = Assert.Single(Assert.Single(saved.Gates).Requirements);
        Assert.Equal(700L, req.TemplateDocumentId);
        Assert.Equal("SRS Pub", req.TemplateDocumentTitle);
    }

    [Fact]
    public async Task CL05_PreSemesterRollover_CopiesTargetCardinality_AndSafelyResolvesRetiredTemplateDocumentIds()
    {
        await using var db = CreateDb("CL05_Rollover");
        var org = new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var dept = new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var major = new M.Major { Id = 100, DepartmentId = 10, Code = "SE", Name = "SE", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var staffRole = new M.Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = Now };
        var staff = new M.User { Id = 1, Email = "staff@fpt.invalid", FullName = "Staff", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, CreatedAt = Now, UpdatedAt = Now };
        var sp26 = new M.AcademicSemester { Id = 201, OrganizationId = 1, Code = "SP26", Name = "Spring 26", StartDate = new DateOnly(2026, 1, 1), EndDate = new DateOnly(2026, 5, 1), Status = "CLOSED", CreatedAt = Now, UpdatedAt = Now };
        var fa26 = new M.AcademicSemester { Id = 202, OrganizationId = 1, Code = "FA26", Name = "Fall 26", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "UPCOMING", CreatedAt = Now, UpdatedAt = Now };
        var pSrc = new M.ProjectPeriod { Id = 301, AcademicSemesterId = 201, Code = "EX-SP26", Name = "Exec SP26", PeriodType = "EXECUTION", Status = "CLOSED", StartAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), EndAt = new DateTime(2026, 4, 30, 0, 0, 0, DateTimeKind.Utc), CreatedAt = Now, UpdatedAt = Now };
        var pDst = new M.ProjectPeriod { Id = 302, AcademicSemesterId = 202, Code = "EX-FA26", Name = "Exec FA26", PeriodType = "EXECUTION", Status = "UPCOMING", StartAt = new DateTime(2026, 9, 15, 0, 0, 0, DateTimeKind.Utc), EndAt = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc), CreatedAt = Now, UpdatedAt = Now };

        // Doc A: v1 RETIRED, v2 PUBLISHED -> rollover must upgrade to v2 (712)
        // Doc B: v1 RETIRED, NO published replacement -> rollover must safely set null
        // Doc C: v1 PUBLISHED -> rollover must preserve 720
        db.Organizations.Add(org);
        db.Departments.Add(dept);
        db.Majors.Add(major);
        db.Roles.Add(staffRole);
        db.Users.Add(staff);
        db.UserRoles.Add(new M.UserRole { UserId = 1, RoleId = 1, AssignedAt = Now });
        db.AcademicSemesters.AddRange(sp26, fa26);
        db.ProjectPeriods.AddRange(pSrc, pDst);
        db.Set<DepartmentDocumentTemplate>().AddRange(
            new DepartmentDocumentTemplate { Id = 711, DepartmentId = 10, MajorId = 100, Code = "DOC_A", Title = "Doc A v1", Version = 1, Status = "RETIRED", FileName = "a1.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('a', 64), StorageKey = "ka1", UploadedBy = 1, UploadedAt = Now },
            new DepartmentDocumentTemplate { Id = 712, DepartmentId = 10, MajorId = 100, Code = "DOC_A", Title = "Doc A v2", Version = 2, Status = "PUBLISHED", FileName = "a2.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('b', 64), StorageKey = "ka2", UploadedBy = 1, UploadedAt = Now },
            new DepartmentDocumentTemplate { Id = 715, DepartmentId = 10, MajorId = 100, Code = "DOC_B", Title = "Doc B v1", Version = 1, Status = "RETIRED", FileName = "b1.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('c', 64), StorageKey = "kb1", UploadedBy = 1, UploadedAt = Now },
            new DepartmentDocumentTemplate { Id = 720, DepartmentId = 10, MajorId = 100, Code = "DOC_C", Title = "Doc C v1", Version = 1, Status = "PUBLISHED", FileName = "c1.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('d', 64), StorageKey = "kc1", UploadedBy = 1, UploadedAt = Now });

        db.ReviewGateTemplates.Add(new ReviewGateTemplate
        {
            Id = 900,
            ProjectPeriodId = 301,
            Code = "GATE_SE",
            Name = "SE Gates",
            Mode = "SINGLE_MAJOR",
            Major = "SE",
            Status = "PUBLISHED",
            Version = 1,
            CreatedBy = 1,
            CreatedAt = Now,
            UpdatedAt = Now,
            Gates =
            [
                new ReviewGateDefinition
                {
                    Id = 901, Code = "G1", Sequence = 1, Title = "G1", Objective = "Obj", Required = true,
                    ReviewerPolicy = "ASSIGNED_REVIEWER", ReviewScope = "COMMON",
                    Requirements =
                    [
                        new ReviewGateRequirement { Id = 911, Code = "REQ_A", Title = "Req A", Type = "DOCUMENT", Scope = "INDIVIDUAL", Required = true, TargetCardinality = "EACH_STUDENT", TemplateDocumentId = 711 },
                        new ReviewGateRequirement { Id = 912, Code = "REQ_B", Title = "Req B", Type = "DOCUMENT", Scope = "COMMON", Required = true, TargetCardinality = "PROJECT", TemplateDocumentId = 715 },
                        new ReviewGateRequirement { Id = 913, Code = "REQ_C", Title = "Req C", Type = "DOCUMENT", Scope = "COMMON", Required = true, TargetCardinality = "PROJECT", TemplateDocumentId = 720 }
                    ]
                }
            ]
        });
        await db.SaveChangesAsync(Ct);

        // Wire real ReviewGateService so SaveTemplate validation runs end-to-end during rollover!
        var realGateService = new ReviewGateService(
            db, new TestUser(1, [AppRoles.DepartmentStaff]), DirectTransactionProxy.Create(),
            new RecordingAudit(), new FixedClock(), new MemoryStorage(), null!, null!, null!, null!);

        var rollover = new PreSemesterRolloverService(
            db, new TestUser(1, [AppRoles.DepartmentStaff]),
            new NoopSender(), realGateService, new NoopColdService(), new NoopPolicyService(), new NoopCalendarService(),
            new NoopAiProvider(), new RecordingAudit(), new FixedClock(), new ConfigurationBuilder().Build());

        var result = await rollover.ApplyRolloverAsync(
            new RolloverApplyRequest(Guid.NewGuid(), 201, 202, 10, IncludeRubrics: false, IncludeReviewGates: true, IncludeColdTemplates: false, IncludePolicies: false, ShiftDates: true, LoadVietnamHolidays: false),
            Ct);

        Assert.Equal(1, result.CreatedCount);
        Assert.Empty(result.Skipped);

        var clonedTpl = await db.ReviewGateTemplates.AsNoTracking()
            .Include(t => t.Gates).ThenInclude(g => g.Requirements)
            .SingleAsync(t => t.Id != 900, Ct);
        var reqs = clonedTpl.Gates.Single().Requirements.ToDictionary(r => r.Code);
        Assert.Equal("EACH_STUDENT", reqs["REQ_A"].TargetCardinality);
        Assert.Equal(712L, reqs["REQ_A"].TemplateDocumentId); // upgraded from RETIRED 711 -> PUBLISHED 712!
        Assert.Null(reqs["REQ_B"].TemplateDocumentId);        // RETIRED 715 with no replacement -> null (no 422!)
        Assert.Equal(720L, reqs["REQ_C"].TemplateDocumentId); // active PUBLISHED 720 preserved!
    }

    // =========================================================================
    // Seed Helpers & Minimal Test Doubles
    // =========================================================================

    private static AipmsDbContext SeedChecklistScenarioDb(
        out long projectId,
        out long checklistId,
        out long itReviewerId,
        out long mktMentorId)
    {
        var db = CreateDb("CL01_Checklist");
        var org = new M.Organization { Id = 1, Code = "ORG1", Name = "Org 1", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itDept = new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "IT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktDept = new M.Department { Id = 11, OrganizationId = 1, Code = "MKT", Name = "MKT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itMajor = new M.Major { Id = 100, DepartmentId = 10, Code = "SE01", Name = "Software Engineering", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktMajor = new M.Major { Id = 101, DepartmentId = 11, Code = "MKT01", Name = "Digital Marketing", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var lecRole = new M.Role { Id = 2, Code = AppRoles.Lecturer, Name = "Lecturer", CreatedAt = Now };
        var itRevUser = new M.User { Id = 21, Email = "itrev@test.invalid", FullName = "IT Reviewer", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };
        var mktMentorUser = new M.User { Id = 22, Email = "mktmentor@test.invalid", FullName = "MKT Mentor", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 11, MajorId = 101, CreatedAt = Now, UpdatedAt = Now };
        var sem = new M.AcademicSemester { Id = 200, OrganizationId = 1, Code = "FA26", Name = "FA26", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };
        var team = new M.Team { Id = 400, Code = "T1", Name = "Team 1", AcademicSemesterId = 200, Status = "LOCKED", CreatedBy = 21, CreatedAt = Now, UpdatedAt = Now };
        var project = new M.Project { Id = 500, TeamId = 400, Code = "P500", Title = "Hybrid", Status = "ACTIVE", TrackCode = AcademicTrackCodes.ItMkt, CreatedBy = 21, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now };
        var gate = new ProjectGateInstance { Id = 600, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G3", Sequence = 3, Title = "G3", Objective = "Pre-defense", Status = "IN_REVIEW", ReviewEligibility = "READY", CreatedAt = Now };
        var mentorProfile = new M.SupervisorProfile { Id = 700, UserId = 22, IsAvailable = true, MaxActiveProjects = 5, CreatedAt = Now, UpdatedAt = Now };

        var checklist = new ProjectGateChecklist
        {
            Id = 800,
            ProjectId = 500,
            GateInstanceId = 600,
            TemplateId = 1,
            Version = 1,
            Status = "PUBLISHED",
            AdvisorRecommendation = "PENDING",
            ReviewerRecommendation = "PENDING",
            Review3ConsensusStatus = "PENDING_RECOMMENDATIONS",
            ConcurrencyToken = Guid.NewGuid(),
            CreatedAt = Now,
            UpdatedAt = Now,
            Items =
            [
                new ProjectGateChecklistItem { Id = 801, ItemCode = "CMN-01", Section = "Common", TrackScope = "COMMON", MajorId = null, CoreQuestion = "Common check?", Priority = "Mandatory", Weight = 1.0m, IsApplicable = true },
                new ProjectGateChecklistItem { Id = 802, ItemCode = "IT-EXPLICIT", Section = "IT", TrackScope = "IT", MajorId = 100, CoreQuestion = "IT explicit check?", Priority = "Mandatory", Weight = 1.0m, IsApplicable = true },
                new ProjectGateChecklistItem { Id = 803, ItemCode = "IT-NULL-MAJOR", Section = "IT", TrackScope = "IT", MajorId = null, CoreQuestion = "IT null-major check?", Priority = "Mandatory", Weight = 1.0m, IsApplicable = true },
                new ProjectGateChecklistItem { Id = 804, ItemCode = "MKT-EXPLICIT", Section = "MKT", TrackScope = "MKT", MajorId = 101, CoreQuestion = "MKT explicit check?", Priority = "Mandatory", Weight = 1.0m, IsApplicable = true },
                new ProjectGateChecklistItem { Id = 805, ItemCode = "MKT-NULL-MAJOR", Section = "MKT", TrackScope = "MKT", MajorId = null, CoreQuestion = "MKT null-major check?", Priority = "Mandatory", Weight = 1.0m, IsApplicable = true }
            ]
        };

        db.Organizations.Add(org);
        db.Departments.AddRange(itDept, mktDept);
        db.Majors.AddRange(itMajor, mktMajor);
        db.Roles.Add(lecRole);
        db.Users.AddRange(itRevUser, mktMentorUser);
        db.UserRoles.AddRange(
            new M.UserRole { UserId = 21, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 22, RoleId = 2, AssignedAt = Now });
        db.AcademicSemesters.Add(sem);
        db.Teams.Add(team);
        db.Projects.Add(project);
        db.ProjectMajors.AddRange(
            new M.ProjectMajor { ProjectId = 500, MajorId = 100, CreatedAt = Now },
            new M.ProjectMajor { ProjectId = 500, MajorId = 101, CreatedAt = Now });
        db.ProjectGateInstances.Add(gate);
        db.GateReviewerAssignments.Add(new GateReviewerAssignment
        {
            Id = 900,
            GateInstanceId = 600,
            ReviewerId = 21,
            Scope = "MAJOR_SPECIFIC",
            MajorId = 100,
            Status = "PENDING_REVIEW",
            ValidFrom = Now.AddDays(-1),
            ValidUntil = Now.AddDays(5),
            CreatedAt = Now
        });
        db.SupervisorProfiles.Add(mentorProfile);
        db.SupervisorAssignments.Add(new M.SupervisorAssignment
        {
            Id = 950,
            ProjectId = 500,
            SupervisorProfileId = 700,
            IsPrimary = false,
            AssignmentType = "DISCIPLINE_MENTOR",
            MajorId = 101,
            AssignedAt = Now.AddDays(-5)
        });
        db.ProjectGateChecklists.Add(checklist);
        db.SaveChanges();

        projectId = 500;
        checklistId = 800;
        itReviewerId = 21;
        mktMentorId = 22;
        return db;
    }

    private static AipmsDbContext SeedHubScenarioDb(
        out long projectId,
        out long evidenceId,
        out long publishedCritId,
        out long draftCritId,
        out long otherOrgPublishedCritId,
        out long studentId,
        out long staffId,
        out long primarySupId,
        out long mentorId,
        out long gateReviewerId)
    {
        var db = CreateDb("CL02_Hub");
        var org1 = new M.Organization { Id = 1, Code = "ORG1", Name = "Org 1", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var org2 = new M.Organization { Id = 2, Code = "ORG2", Name = "Org 2", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itDept = new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "IT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktDept = new M.Department { Id = 11, OrganizationId = 1, Code = "MKT", Name = "MKT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var otherDept = new M.Department { Id = 20, OrganizationId = 2, Code = "O2IT", Name = "Other Org IT", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var itMajor = new M.Major { Id = 100, DepartmentId = 10, Code = "SE01", Name = "Software Engineering", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var mktMajor = new M.Major { Id = 101, DepartmentId = 11, Code = "MKT01", Name = "Digital Marketing", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var sem1 = new M.AcademicSemester { Id = 200, OrganizationId = 1, Code = "FA26", Name = "FA26", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };
        var sem2 = new M.AcademicSemester { Id = 201, OrganizationId = 2, Code = "FA26O2", Name = "FA26 O2", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };

        var student = new M.User { Id = 10, Email = "stu@o1.invalid", FullName = "Student", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };
        var staff = new M.User { Id = 11, Email = "staff@o1.invalid", FullName = "Staff", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, CreatedAt = Now, UpdatedAt = Now };
        var sup = new M.User { Id = 12, Email = "sup@o1.invalid", FullName = "Primary Sup", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };
        var mentor = new M.User { Id = 13, Email = "mentor@o1.invalid", FullName = "MKT Mentor", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 11, MajorId = 101, CreatedAt = Now, UpdatedAt = Now };
        var reviewer = new M.User { Id = 14, Email = "rev@o1.invalid", FullName = "Gate Reviewer", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 100, CreatedAt = Now, UpdatedAt = Now };

        var team = new M.Team { Id = 400, Code = "T1", Name = "Team 1", AcademicSemesterId = 200, Status = "LOCKED", CreatedBy = 10, CreatedAt = Now, UpdatedAt = Now };
        var project = new M.Project { Id = 500, TeamId = 400, Code = "P500", Title = "Hub Proj", Status = "ACTIVE", TrackCode = AcademicTrackCodes.ItMkt, CreatedBy = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now };
        var gate = new ProjectGateInstance { Id = 600, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1, Title = "G1", Objective = "Obj", Status = "IN_PROGRESS", ReviewEligibility = "READY", CreatedAt = Now };
        var req = new ProjectGateRequirement { Id = 601, GateInstanceId = 600, Code = "DOC-1", Title = "SRS", Type = "DOCUMENT", Scope = "COMMON", Required = true };
        var evidence = new GateEvidence { Id = 602, ProjectId = 500, RequirementId = 601, Version = 1, ArtifactName = "srs.pdf", ContentType = "application/pdf", SizeBytes = 10, Sha256 = new string('a', 64), StorageKey = "k", SubmittedBy = 10, SubmittedAt = Now, Status = "SUBMITTED", ScanStatus = "READY" };

        var evalCrit = new M.EvaluationCriterion { Id = 1, Code = "C1", Name = "Design", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
        var pubRubric = new M.Rubric { Id = 700, DepartmentId = 10, AcademicSemesterId = 200, Code = "R-PUB", Name = "Published", IsActive = true, CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now };
        var draftRubric = new M.Rubric { Id = 701, DepartmentId = 10, AcademicSemesterId = 200, Code = "R-DRF", Name = "Draft", IsActive = true, CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now };
        var otherOrgRubric = new M.Rubric { Id = 702, DepartmentId = 20, AcademicSemesterId = 201, Code = "R-O2", Name = "Other Org", IsActive = true, CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now };

        db.Organizations.AddRange(org1, org2);
        db.Departments.AddRange(itDept, mktDept, otherDept);
        db.Majors.AddRange(itMajor, mktMajor);
        db.AcademicSemesters.AddRange(sem1, sem2);
        db.Users.AddRange(student, staff, sup, mentor, reviewer);
        db.Teams.Add(team);
        db.Projects.Add(project);
        db.ProjectMajors.AddRange(
            new M.ProjectMajor { ProjectId = 500, MajorId = 100, CreatedAt = Now },
            new M.ProjectMajor { ProjectId = 500, MajorId = 101, CreatedAt = Now });
        db.TeamMembers.Add(new M.TeamMember { Id = 1, TeamId = 400, AcademicSemesterId = 200, UserId = 10, IsLeader = true, JoinedAt = Now.AddDays(-5) });
        db.SupervisorProfiles.AddRange(
            new M.SupervisorProfile { Id = 800, UserId = 12, IsAvailable = true, MaxActiveProjects = 5, CreatedAt = Now, UpdatedAt = Now },
            new M.SupervisorProfile { Id = 801, UserId = 13, IsAvailable = true, MaxActiveProjects = 5, CreatedAt = Now, UpdatedAt = Now });
        db.SupervisorAssignments.AddRange(
            new M.SupervisorAssignment { Id = 810, ProjectId = 500, SupervisorProfileId = 800, IsPrimary = true, AssignmentType = "PRIMARY", AssignedAt = Now.AddDays(-5) },
            new M.SupervisorAssignment { Id = 811, ProjectId = 500, SupervisorProfileId = 801, IsPrimary = false, AssignmentType = "DISCIPLINE_MENTOR", MajorId = 101, AssignedAt = Now.AddDays(-5) });
        db.ProjectGateInstances.Add(gate);
        db.ProjectGateRequirements.Add(req);
        db.Set<GateEvidence>().Add(evidence);
        db.GateReviewerAssignments.Add(new GateReviewerAssignment { Id = 820, GateInstanceId = 600, ReviewerId = 14, Scope = "COMMON", Status = "PENDING_REVIEW", ValidFrom = Now.AddDays(-1), ValidUntil = Now.AddDays(5), CreatedAt = Now });
        db.EvaluationCriteria.Add(evalCrit);
        db.Rubrics.AddRange(pubRubric, draftRubric, otherOrgRubric);
        db.RubricCriteria.AddRange(
            new M.RubricCriterion { Id = 750, RubricId = 700, CriterionId = 1, WeightPercent = 100, MaxScore = 10, SortOrder = 1, IsRequired = true, CreatedAt = Now, UpdatedAt = Now },
            new M.RubricCriterion { Id = 751, RubricId = 701, CriterionId = 1, WeightPercent = 100, MaxScore = 10, SortOrder = 1, IsRequired = true, CreatedAt = Now, UpdatedAt = Now },
            new M.RubricCriterion { Id = 752, RubricId = 702, CriterionId = 1, WeightPercent = 100, MaxScore = 10, SortOrder = 1, IsRequired = true, CreatedAt = Now, UpdatedAt = Now });
        db.Set<RubricVersion>().AddRange(
            new RubricVersion { RubricId = 700, RootRubricId = 700, VersionNumber = 1, Status = "PUBLISHED", ConcurrencyToken = Guid.NewGuid() },
            new RubricVersion { RubricId = 701, RootRubricId = 701, VersionNumber = 1, Status = "DRAFT", ConcurrencyToken = Guid.NewGuid() },
            new RubricVersion { RubricId = 702, RootRubricId = 702, VersionNumber = 1, Status = "PUBLISHED", ConcurrencyToken = Guid.NewGuid() });
        db.SaveChanges();

        projectId = 500;
        evidenceId = 602;
        publishedCritId = 750;
        draftCritId = 751;
        otherOrgPublishedCritId = 752;
        studentId = 10;
        staffId = 11;
        primarySupId = 12;
        mentorId = 13;
        gateReviewerId = 14;
        return db;
    }

    private sealed class TestUser(long id, IReadOnlyCollection<string> roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => $"user{id}@test.invalid";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => roles;
    }

    private sealed class RecordingAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) { Entries.Add(entry); return Task.CompletedTask; }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class AllowAllProjectAccess : IProjectAccessService
    {
        public Task<bool> CanAccessAsync(long userId, long projectId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class MemoryStorage : IFileStorage
    {
        public Task WriteAsync(string key, Stream content, CancellationToken ct = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4\nTemplate")));
        public Task DeleteAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private class DirectTransactionProxy : DispatchProxy
    {
        public static IProjectRepository Create() => DispatchProxy.Create<IProjectRepository, DirectTransactionProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IProjectRepository.InTransactionAsync) && args is [Delegate action, CancellationToken ct])
                return action.DynamicInvoke(ct);
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private sealed class NoopSender : ISender
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class NoopColdService : IColdSubmissionService
    {
        public Task<ColdTemplateDto> CreateTemplate(CreateColdTemplateRequest input, CancellationToken ct) => throw new NotImplementedException();
        public Task<PagedResult<ColdTemplateDto>> Templates(long? majorId, long periodId, int page, int pageSize, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdChecklistDto> Apply(long projectId, ApplyColdChecklistRequest input, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdChecklistDto> Checklist(long projectId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdProgressDto> Progress(long projectId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdSubmissionDto> SaveDraft(long itemId, SaveColdDraftRequest input, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdSubmissionDto> Upload(long id, string token, UploadContent content, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdSubmissionDto> RemoveFile(long id, long fileId, string token, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdSubmissionDto> Submit(long id, string token, CancellationToken ct) => throw new NotImplementedException();
        public Task<ColdChecklistDto> Lock(long projectId, string token, CancellationToken ct) => throw new NotImplementedException();
        public Task<PagedResult<ColdSubmissionDto>> History(long itemId, int page, int pageSize, CancellationToken ct) => throw new NotImplementedException();
        public Task<FileDownload> Download(long id, long fileId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AIPMS.Application.Features.Files.OfficePreviewDto> SafePreview(long id, long fileId, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class NoopPolicyService : IPeriodPolicyService
    {
        public Task<IReadOnlyList<PeriodPolicyDto>> HistoryAsync(long periodId, CancellationToken ct) => throw new NotImplementedException();
        public Task<PeriodPolicyDto> GetAsync(long periodId, DateTimeOffset? asOf, CancellationToken ct) => throw new NotImplementedException();
        public Task<PeriodPolicyDto> PutAsync(long periodId, UpdatePeriodPolicyRequest input, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class NoopCalendarService : IPeriodCalendarService
    {
        public Task<PeriodCalendarDto> Get(long projectPeriodId, CancellationToken ct) => throw new NotImplementedException();
        public Task<PeriodCalendarDto> Save(long projectPeriodId, SavePeriodCalendarRequest input, CancellationToken ct) => throw new NotImplementedException();
        public Task<PeriodCalendarDto> LoadVietnamHolidays(long projectPeriodId, LoadVietnamHolidaysRequest input, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class NoopAiProvider : AIPMS.Application.Features.AiAssistant.Abstractions.IAiTextGenerationProvider
    {
        public string ModelVersion => "GROUNDED_LOCAL_V1";
        public string ConfigurationVersion => "LOCAL";
        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default) => Task.FromResult("{}");
    }

    private sealed class PassThroughExecutionGuard : IProjectExecutionGuard
    {
        public Task MustBeActiveAsync(long projectId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MustBeActiveForMilestoneAsync(long milestoneId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MustBeActiveForTaskAsync(long taskId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private class CapturingTaskRepositoryProxy : DispatchProxy
    {
        private Action<long?>? _onPrimaryMajor;

        public static ITaskRepository Create(Action<long?> onPrimaryMajor)
        {
            var proxy = DispatchProxy.Create<ITaskRepository, CapturingTaskRepositoryProxy>();
            ((CapturingTaskRepositoryProxy)(object)proxy)._onPrimaryMajor = onPrimaryMajor;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var sampleDto = new TaskDto(700, 600, null, "API Task", null, "TODO", "MEDIUM", null, null, null, 1, "Leader", Now, Now, [], []);
            return targetMethod?.Name switch
            {
                nameof(ITaskRepository.IsProjectLeaderOrSupervisorAsync) => Task.FromResult(true),
                nameof(ITaskRepository.CreateAsync) => Task.FromResult(sampleDto),
                nameof(ITaskRepository.ApplyOneStepCreateExtrasAsync) => CaptureAndReturn(args, sampleDto),
                _ => throw new NotSupportedException(targetMethod?.Name)
            };
        }

        private Task<TaskDto> CaptureAndReturn(object?[]? args, TaskDto dto)
        {
            _onPrimaryMajor?.Invoke(args is { Length: >= 13 } ? (long?)args[12] : null);
            return Task.FromResult(dto);
        }
    }

    private class StubMilestoneRepositoryProxy : DispatchProxy
    {
        private long _projectId;
        private long _milestoneId;

        public static IMilestoneRepository Create(long projectId, long milestoneId)
        {
            var proxy = DispatchProxy.Create<IMilestoneRepository, StubMilestoneRepositoryProxy>();
            var typed = (StubMilestoneRepositoryProxy)(object)proxy;
            typed._projectId = projectId;
            typed._milestoneId = milestoneId;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IMilestoneRepository.GetByIdAsync))
            {
                return Task.FromResult<MilestoneDto?>(new MilestoneDto(_milestoneId, _projectId, "M1", null, null, null, "IN_PROGRESS", 1, 1, "Leader", Now, Now));
            }
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
