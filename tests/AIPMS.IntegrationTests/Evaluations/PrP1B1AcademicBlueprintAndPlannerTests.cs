using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AcademicBlueprints;
using AIPMS.Application.Features.Semesters;
using AIPMS.Application.Features.Semesters.DTOs;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.IntegrationTests.Evaluations;

public sealed class PrP1B1AcademicBlueprintAndPlannerTests(EvaluationDraftDatabaseFixture database)
    : IClassFixture<EvaluationDraftDatabaseFixture>
{
    private static DateTime Now => EvaluationDraftDatabaseFixture.Now;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<T>(text, JsonOpts)!;
    }

    private static async Task<string?> ReadProblemCode(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) return c.GetString();
        if (doc.RootElement.TryGetProperty("errorCode", out var ec) && ec.ValueKind == JsonValueKind.String) return ec.GetString();
        return null;
    }

    private static async Task<(string? Code, IReadOnlyList<AIPMS.Domain.Exceptions.BlockingRequirement> Blockers)> ReadProblemWithBlockers(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        string? code = null;
        if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
        else if (doc.RootElement.TryGetProperty("errorCode", out var ec) && ec.ValueKind == JsonValueKind.String) code = ec.GetString();

        var blockers = new List<AIPMS.Domain.Exceptions.BlockingRequirement>();
        if (doc.RootElement.TryGetProperty("blockingRequirements", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var bCode = item.TryGetProperty("code", out var bc) ? bc.GetString() ?? "" : "";
                var bMsg = item.TryGetProperty("message", out var bm) ? bm.GetString() ?? "" : "";
                var bTarget = item.TryGetProperty("target", out var bt) && bt.ValueKind == JsonValueKind.String ? bt.GetString() : null;
                blockers.Add(new(bCode, bMsg, bTarget));
            }
        }
        return (code, blockers);
    }

    [Fact]
    public async Task Blueprint_dual_approval_readiness_gate_dry_run_idempotent_apply_and_deadline_change_work()
    {
        var s = await database.Seed(false);
        long leadDeptId, partDeptId, partStaffId, regPeriodId, execPeriodId;

        await using (var db = database.CreateContext())
        {
            leadDeptId = s.Scope.Users.DepartmentId;
            partDeptId = (await db.Users.SingleAsync(u => u.Id == s.Scope.Users.OtherLecturer)).DepartmentId!.Value;
            var staffRoleId = await db.Roles.Where(r => r.Code == "DEPARTMENT_STAFF").Select(r => r.Id).SingleAsync();
            var partStaff = new M.User
            {
                Email = $"bp_part_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "MKT Dept Head",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = partDeptId,
                UserRoleUsers = [new() { RoleId = staffRoleId }]
            };
            db.Users.Add(partStaff);
            // Seed an active Marketing major under partDeptId so the organization has both IT (SE) and MKT majors.
            db.Majors.Add(new M.Major
            {
                DepartmentId = partDeptId,
                Code = "MKT_" + Guid.NewGuid().ToString("N")[..4],
                Name = "Digital Marketing",
                IsActive = true
            });

            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            project.TrackCode = AcademicTrackCodes.ItMkt;
            var member = await db.TeamMembers.SingleOrDefaultAsync(m => m.TeamId == project.TeamId && m.UserId == s.Scope.Users.Student);
            if (member is null)
                db.TeamMembers.Add(new M.TeamMember
                {
                    TeamId = project.TeamId,
                    AcademicSemesterId = s.Scope.SemesterId,
                    UserId = s.Scope.Users.Student,
                    IsLeader = true,
                    JoinedAt = Now.AddDays(-20)
                });
            else
                member.IsLeader = true;

            var regPeriod = new M.ProjectPeriod
            {
                AcademicSemesterId = s.Scope.SemesterId,
                Code = "REG_" + Guid.NewGuid().ToString("N")[..6],
                Name = "Registration Window",
                PeriodType = PeriodTypes.Registration,
                AllowedProjectModes = "INTERDISCIPLINARY",
                Status = "UPCOMING",
                StartAt = Now.AddDays(-10),
                EndAt = Now.AddDays(10)
            };
            var execPeriod = new M.ProjectPeriod
            {
                AcademicSemesterId = s.Scope.SemesterId,
                Code = "EXE_" + Guid.NewGuid().ToString("N")[..6],
                Name = "Execution Window",
                PeriodType = PeriodTypes.Execution,
                Status = "ACTIVE",
                StartAt = Now,
                EndAt = Now.AddDays(120)
            };
            db.ProjectPeriods.AddRange(regPeriod, execPeriod);
            await db.SaveChangesAsync();
            partStaffId = partStaff.Id;
            regPeriodId = regPeriod.Id;
            execPeriodId = execPeriod.Id;

            // Add customized milestone + task matching a template origin to verify Dry-Run Diff preserves user customizations
            var customMs = new M.Milestone
            {
                ProjectId = s.ProjectId,
                Title = "Custom Student Milestone",
                Status = "PLANNED",
                SortOrder = 1,
                TemplateOriginId = "MS-1",
                IsUserCustomized = true,
                CreatedBy = s.Scope.Users.Student,
                CreatedAt = Now,
                UpdatedAt = Now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.Milestones.Add(customMs);
            await db.SaveChangesAsync();
            db.Tasks.Add(new M.Task
            {
                MilestoneId = customMs.Id,
                Title = "Custom Student Task Kept",
                Status = "TODO",
                Priority = "MEDIUM",
                TemplateOriginId = "TASK-G1-CUSTOM",
                IsUserCustomized = true,
                IsCoreGateTask = false,
                CreatedBy = s.Scope.Users.Student,
                CreatedAt = Now,
                UpdatedAt = Now,
                ConcurrencyToken = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }

        long outsiderStudentId;
        await using (var db = database.CreateContext())
        {
            var studentRoleId = await db.Roles.Where(r => r.Code == "STUDENT").Select(r => r.Id).SingleAsync();
            var outsider = new M.User
            {
                Email = $"bp_outsider_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Outsider Student",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = partDeptId,
                UserRoleUsers = [new() { RoleId = studentRoleId }]
            };
            db.Users.Add(outsider);
            await db.SaveChangesAsync();
            outsiderStudentId = outsider.Id;
        }

        using var app = new EvaluationFactory(database);
        using var leadStaff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: ["DEPARTMENT_STAFF"]);
        using var partStaffClient = app.CreateAuthenticatedClient(partStaffId, roles: ["DEPARTMENT_STAFF"]);
        using var admin = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: ["ADMIN"]);
        using var student = app.CreateAuthenticatedClient(s.Scope.Users.Student, roles: ["STUDENT"]);
        using var outsiderStudent = app.CreateAuthenticatedClient(outsiderStudentId, roles: ["STUDENT"]);

        var baseConfigNoInt = new AcademicBlueprintConfig(
            GateRules:
            [
                new("G1", 1, "Review 1", "Scope & Architecture", 10, 3, 5, 20m, false),
                new("G2", 2, "Review 2", "MVP & Pilot", 25, 3, 5, 35m, false),
                new("G3", 3, "Review 3", "Pre-Defense", 45, 3, 5, 45m, true)
            ],
            SprintRules: [new("SP-1", "Sprint 1", 0, 10)],
            MilestoneRules:
            [
                new("MS-1", "Template MS 1", "Desc", 0, 15, 1,
                [
                    new("TASK-G1-CORE", "Core G1 Evidence Package", "Mandatory", "HIGH", true, "G1", 10),
                    new("TASK-G1-CUSTOM", "Overwritten If Not Customized", "Desc", "LOW", false, "G1", 12)
                ])
            ],
            IntegrationDeliverables: []);

        // 0. BUG-08 / CL-10 Negative: Activate REGISTRATION period with 0 blueprints & 0 calendars => 409 BLUEPRINT_NOT_PUBLISHED + structured blockingRequirements for BOTH blueprint and calendars!
        var openZeroBp = await admin.PatchAsJsonAsync($"/api/v1/academic/project-periods/{regPeriodId}/status", new { status = "ACTIVE" });
        Assert.Equal(HttpStatusCode.Conflict, openZeroBp.StatusCode);
        var (zeroCode, zeroBlockers) = await ReadProblemWithBlockers(openZeroBp);
        Assert.Equal(WorkflowErrorCodes.BlueprintNotPublished, zeroCode);
        Assert.Contains(zeroBlockers, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.ItMkt);
        Assert.Contains(zeroBlockers, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Registration);
        Assert.Contains(zeroBlockers, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Execution);

        var readinessBefore = await Body<SemesterReadinessDto>(await leadStaff.GetAsync($"/api/v1/semesters/{s.Scope.SemesterId}/blueprint-readiness"));
        Assert.False(readinessBefore.IsReadyForRegistration);
        Assert.NotNull(readinessBefore.BlockingRequirements);
        Assert.Contains(readinessBefore.BlockingRequirements!, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.ItMkt);
        Assert.Contains(readinessBefore.BlockingRequirements!, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Registration);

        // 1. Create DRAFT IT_MKT blueprint (without INT-* initially)
        var created = await Body<AcademicBlueprintDto>(await leadStaff.PostAsJsonAsync("/api/v1/academic-blueprints",
            new CreateAcademicBlueprintRequest(s.Scope.SemesterId, AcademicTrackCodes.ItMkt, "BP-ITMKT", "Blueprint ITxMKT", leadDeptId, partDeptId, baseConfigNoInt)));
        Assert.Equal("DRAFT", created.Status);

        // 2. Negative: Activate REGISTRATION period while blueprint is still DRAFT => 409 BLUEPRINT_NOT_PUBLISHED with BOTH blueprint & calendar blockers
        var openRegBlocked = await admin.PatchAsJsonAsync($"/api/v1/academic/project-periods/{regPeriodId}/status", new { status = "ACTIVE" });
        Assert.Equal(HttpStatusCode.Conflict, openRegBlocked.StatusCode);
        var (draftCode, draftBlockers) = await ReadProblemWithBlockers(openRegBlocked);
        Assert.Equal(WorkflowErrorCodes.BlueprintNotPublished, draftCode);
        Assert.Contains(draftBlockers, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.ItMkt);
        Assert.Contains(draftBlockers, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Registration);

        // 3. Negative: Publish IT_MKT without INT-* deliverable => 422 INTEGRATION_DELIVERABLE_REQUIRED
        var pubNoInt = await leadStaff.PostAsync($"/api/v1/academic-blueprints/{created.Id}/publish", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, pubNoInt.StatusCode);
        Assert.Equal(WorkflowErrorCodes.IntegrationDeliverableRequired, await ReadProblemCode(pubNoInt));

        // 4. Add INT-01 deliverable covering G1-G3 & FINAL, submit for review
        var validConfig = baseConfigNoInt with
        {
            IntegrationDeliverables = [new("INT-01", "Tracking & Analytics Event Bridge", ["G1", "G2", "G3", "FINAL"])]
        };
        var updated = await Body<AcademicBlueprintDto>(await leadStaff.PutAsJsonAsync($"/api/v1/academic-blueprints/{created.Id}",
            new UpdateAcademicBlueprintRequest("Blueprint ITxMKT Final", partDeptId, validConfig, created.ConcurrencyToken)));
        await Body<AcademicBlueprintDto>(await leadStaff.PostAsync($"/api/v1/academic-blueprints/{created.Id}/submit-review", null));

        // 5. Negative: Publish with only Lead approval (missing Participating dept approval) => 422
        await Body<AcademicBlueprintDto>(await leadStaff.PostAsJsonAsync($"/api/v1/academic-blueprints/{created.Id}/approvals",
            new RecordBlueprintApprovalRequest(leadDeptId, "APPROVED", "IT approved")));
        var pubMissingPart = await leadStaff.PostAsync($"/api/v1/academic-blueprints/{created.Id}/publish", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, pubMissingPart.StatusCode);

        // 6. Participating dept approves -> Publish succeeds & notifies students/partner staff!
        await Body<AcademicBlueprintDto>(await partStaffClient.PostAsJsonAsync($"/api/v1/academic-blueprints/{created.Id}/approvals",
            new RecordBlueprintApprovalRequest(partDeptId, "APPROVED", "MKT approved")));
        var published = await Body<AcademicBlueprintDto>(await leadStaff.PostAsync($"/api/v1/academic-blueprints/{created.Id}/publish", null));
        Assert.Equal("PUBLISHED", published.Status);

        await using (var db = database.CreateContext())
        {
            var submitNotif = await db.NotificationRecipients
                .AnyAsync(r => r.UserId == partStaffId && r.Notification.NotificationType == "ACADEMIC_BLUEPRINT_SUBMITTED" && r.Notification.RelatedEntityId == created.Id);
            Assert.True(submitNotif);

            var approvalNotif = await db.NotificationRecipients
                .AnyAsync(r => r.UserId == s.Scope.Users.Staff && r.Notification.NotificationType == "ACADEMIC_BLUEPRINT_APPROVAL_RECORDED" && r.Notification.RelatedEntityId == created.Id);
            Assert.True(approvalNotif);

            var studentPublishNotif = await db.Notifications
                .Where(n => n.NotificationType == "ACADEMIC_BLUEPRINT_PUBLISHED" && n.RelatedEntityId == created.Id
                    && n.NotificationRecipients.Any(r => r.UserId == s.Scope.Users.Student))
                .SingleOrDefaultAsync();
            Assert.NotNull(studentPublishNotif);
            Assert.Contains("INT-01", studentPublishNotif!.Content);

            var partDeptStudentNotified = await db.NotificationRecipients
                .AnyAsync(r => r.UserId == outsiderStudentId && r.Notification.NotificationType == "ACADEMIC_BLUEPRINT_PUBLISHED" && r.Notification.RelatedEntityId == created.Id);
            Assert.True(partDeptStudentNotified);
        }

        // 7. Negative: Editing PUBLISHED blueprint => 409 IMMUTABLE_VERSION
        var editPublished = await leadStaff.PutAsJsonAsync($"/api/v1/academic-blueprints/{created.Id}",
            new UpdateAcademicBlueprintRequest("Illegal edit", partDeptId, validConfig, published.ConcurrencyToken));
        Assert.Equal(HttpStatusCode.Conflict, editPublished.StatusCode);
        Assert.Equal(WorkflowErrorCodes.ImmutableVersion, await ReadProblemCode(editPublished));

        // 8a. BUG-08 / CL-10 Negative: Blueprint PUBLISHED but missing PeriodCalendar => 409 PERIOD_CALENDAR_NOT_CONFIGURED with calendar blockers
        var openRegNoCal = await leadStaff.PatchAsJsonAsync($"/api/v1/academic/project-periods/{regPeriodId}/status", new { status = "ACTIVE" });
        Assert.Equal(HttpStatusCode.Conflict, openRegNoCal.StatusCode);
        var (noCalCode, noCalBlockers) = await ReadProblemWithBlockers(openRegNoCal);
        Assert.Equal(WorkflowErrorCodes.PeriodCalendarNotConfigured, noCalCode);
        Assert.DoesNotContain(noCalBlockers, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished);
        Assert.Contains(noCalBlockers, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Registration);
        Assert.Contains(noCalBlockers, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Execution);

        await using (var db = database.CreateContext())
        {
            db.Set<AIPMS.Infrastructure.Persistence.Models.ProjectPeriodCalendar>().AddRange(
                new() { ProjectPeriodId = regPeriodId, WorkingDaysOfWeek = 62, HolidaysJson = "[]", ConcurrencyToken = Guid.NewGuid(), CreatedAt = Now, UpdatedAt = Now },
                new() { ProjectPeriodId = execPeriodId, WorkingDaysOfWeek = 62, HolidaysJson = "[]", ConcurrencyToken = Guid.NewGuid(), CreatedAt = Now, UpdatedAt = Now });
            await db.SaveChangesAsync();
        }

        // 8b. Positive (BUG-15 + BUG-08 + CL-10): Readiness reports ready + Organization-scoped Department Staff opens REGISTRATION cleanly once Blueprint & PeriodCalendar are ready!
        var readinessAfter = await Body<SemesterReadinessDto>(await leadStaff.GetAsync($"/api/v1/semesters/{s.Scope.SemesterId}/blueprint-readiness"));
        Assert.True(readinessAfter.IsReadyForRegistration);
        Assert.Empty(readinessAfter.BlockingRequirements!);
        var openRegOk = await leadStaff.PatchAsJsonAsync($"/api/v1/academic/project-periods/{regPeriodId}/status", new { status = "ACTIVE" });
        Assert.True(openRegOk.IsSuccessStatusCode, await openRegOk.Content.ReadAsStringAsync());

        // 9. Dry-Run Diff: non-mutating and explicitly preserves customized milestone & task
        var dryRun = await Body<BlueprintDryRunDiffDto>(await leadStaff.PostAsync($"/api/v1/projects/{s.ProjectId}/blueprint-plan/dry-run", null));
        Assert.Equal(3, dryRun.Gates.Count);
        Assert.Contains(dryRun.PreservedCustomizedItems, x => x.Contains("MS-1"));
        Assert.Contains(dryRun.PreservedCustomizedItems, x => x.Contains("TASK-G1-CUSTOM"));
        await using (var db = database.CreateContext())
            Assert.Equal(0, await db.ProjectGateInstances.CountAsync(g => g.ProjectId == s.ProjectId)); // Zero DB writes on Dry-Run!

        // 10. Idempotent Apply (twice): creates 3 gates, 1 sprint, 1 core task; preserves customized task; second call creates 0 duplicates
        var apply1 = await Body<ProjectBlueprintSnapshotDto>(await leadStaff.PostAsync($"/api/v1/projects/{s.ProjectId}/blueprint-plan/apply", null));
        Assert.False(apply1.WasAlreadyApplied);
        Assert.Equal(3, apply1.GatesCreated);
        Assert.Equal(1, apply1.SprintsCreated);
        Assert.Equal(1, apply1.TasksCreated);
        var apply2 = await Body<ProjectBlueprintSnapshotDto>(await leadStaff.PostAsync($"/api/v1/projects/{s.ProjectId}/blueprint-plan/apply", null));
        Assert.True(apply2.WasAlreadyApplied);
        Assert.Equal(0, apply2.GatesCreated);

        // 10b. Verify ACADEMIC_BLUEPRINT_APPLIED notification emitted once to team student + snapshot read positive & negative (403)
        await using (var db = database.CreateContext())
        {
            var appliedNotifs = await db.Notifications
                .Where(n => n.NotificationType == "ACADEMIC_BLUEPRINT_APPLIED" && n.RelatedEntityType == "PROJECT" && n.RelatedEntityId == s.ProjectId)
                .Include(n => n.NotificationRecipients)
                .ToListAsync();
            Assert.Single(appliedNotifs);
            Assert.Contains(appliedNotifs[0].NotificationRecipients, r => r.UserId == s.Scope.Users.Student);
            Assert.Contains("INT-01", appliedNotifs[0].Content);
        }

        var studentSnapshot = await Body<ProjectAppliedBlueprintDto>(await student.GetAsync($"/api/v1/projects/{s.ProjectId}/blueprint-snapshot"));
        Assert.True(studentSnapshot.IsApplied);
        Assert.Equal(created.Id, studentSnapshot.BlueprintId);
        Assert.Equal("BP-ITMKT", studentSnapshot.BlueprintCode);
        Assert.NotNull(studentSnapshot.Config);

        var outsiderSnapResp = await outsiderStudent.GetAsync($"/api/v1/projects/{s.ProjectId}/blueprint-snapshot");
        Assert.Equal(HttpStatusCode.Forbidden, outsiderSnapResp.StatusCode);

        // 11. Negative: Student cannot delete Core Gate Task => 409 RESTRICTED_DELETE
        long coreTaskId;
        await using (var db = database.CreateContext())
        {
            var customTask = await db.Tasks.SingleAsync(t => t.TemplateOriginId == "TASK-G1-CUSTOM");
            Assert.Equal("Custom Student Task Kept", customTask.Title);
            coreTaskId = (await db.Tasks.SingleAsync(t => t.TemplateOriginId == "TASK-G1-CORE")).Id;
        }
        var delCore = await student.DeleteAsync($"/api/v1/tasks/{coreTaskId}");
        Assert.Equal(HttpStatusCode.Conflict, delCore.StatusCode);
        Assert.Equal(WorkflowErrorCodes.RestrictedDelete, await ReadProblemCode(delCore));

        // 12. Gate DeadlineChangeRequest: reversed order => 422; valid request -> student cannot approve (403) -> Lead Staff approves -> Gate updated
        var badDcr = await student.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/deadline-change-requests",
            new CreateGateDeadlineChangeRequest(Now.AddDays(30), Now.AddDays(20), Now.AddDays(25), "Invalid reversed"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badDcr.StatusCode);

        var dcr = await Body<GateDeadlineChangeRequestDto>(await student.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/review-gates/G1/deadline-change-requests",
            new CreateGateDeadlineChangeRequest(Now.AddDays(18), Now.AddDays(21), Now.AddDays(25), "Extended field pilot data collection")));
        Assert.Equal("PENDING", dcr.Status);

        var studentApprove = await student.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/deadline-change-requests/{dcr.Id}/review",
            new ReviewGateDeadlineChangeRequest("APPROVED", "Self approve", dcr.ConcurrencyToken));
        Assert.Equal(HttpStatusCode.Forbidden, studentApprove.StatusCode);

        var approvedDcr = await Body<GateDeadlineChangeRequestDto>(await leadStaff.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/deadline-change-requests/{dcr.Id}/review",
            new ReviewGateDeadlineChangeRequest("APPROVED", "Approved by Lead Dept", dcr.ConcurrencyToken)));
        Assert.Equal("APPROVED", approvedDcr.Status);

        await using (var db = database.CreateContext())
        {
            var g1 = await db.ProjectGateInstances.SingleAsync(g => g.ProjectId == s.ProjectId && g.Code == "G1");
            Assert.Equal(dcr.RequestedRevisionDueAt, g1.RevisionDueAt);
        }
    }

    [Fact]
    public async Task Readiness_respects_AllowedProjectModes_and_returns_all_track_and_calendar_blockers()
    {
        var s = await database.Seed(false);
        long partDeptId, regPeriodId;

        await using (var db = database.CreateContext())
        {
            partDeptId = (await db.Users.SingleAsync(u => u.Id == s.Scope.Users.OtherLecturer)).DepartmentId!.Value;
            db.Majors.Add(new M.Major
            {
                DepartmentId = partDeptId,
                Code = "MKT_" + Guid.NewGuid().ToString("N")[..4],
                Name = "Marketing & Branding",
                IsActive = true
            });

            var regPeriod = new M.ProjectPeriod
            {
                AcademicSemesterId = s.Scope.SemesterId,
                Code = "REG_MODES_" + Guid.NewGuid().ToString("N")[..5],
                Name = "Registration Dual Modes",
                PeriodType = PeriodTypes.Registration,
                AllowedProjectModes = "SINGLE_MAJOR,INTERDISCIPLINARY",
                Status = "UPCOMING",
                StartAt = Now.AddDays(-5),
                EndAt = Now.AddDays(10)
            };
            var execPeriod = new M.ProjectPeriod
            {
                AcademicSemesterId = s.Scope.SemesterId,
                Code = "EXE_MODES_" + Guid.NewGuid().ToString("N")[..5],
                Name = "Execution Window",
                PeriodType = PeriodTypes.Execution,
                Status = "UPCOMING",
                StartAt = Now.AddDays(11),
                EndAt = Now.AddDays(120)
            };
            db.ProjectPeriods.AddRange(regPeriod, execPeriod);
            await db.SaveChangesAsync();
            regPeriodId = regPeriod.Id;
        }

        using var app = new EvaluationFactory(database);
        using var leadStaff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: ["DEPARTMENT_STAFF"]);

        // 1. Both modes enabled + IT & MKT majors => requires IT_ONLY, MKT_ONLY, IT_MKT + REGISTRATION & EXECUTION calendars
        var dualModesResp = await leadStaff.PatchAsJsonAsync($"/api/v1/academic/project-periods/{regPeriodId}/status", new { status = "ACTIVE" });
        Assert.Equal(HttpStatusCode.Conflict, dualModesResp.StatusCode);
        var (dualCode, dualBlockers) = await ReadProblemWithBlockers(dualModesResp);
        Assert.Equal(WorkflowErrorCodes.BlueprintNotPublished, dualCode);
        Assert.Contains(dualBlockers, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.ItOnly);
        Assert.Contains(dualBlockers, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.MktOnly);
        Assert.Contains(dualBlockers, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.ItMkt);
        Assert.Contains(dualBlockers, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Registration);
        Assert.Contains(dualBlockers, b => b.Code == WorkflowErrorCodes.PeriodCalendarNotConfigured && b.Target == PeriodTypes.Execution);

        // 2. Narrow AllowedProjectModes to SINGLE_MAJOR only => IT_MKT is no longer required!
        await using (var db = database.CreateContext())
        {
            var reg = await db.ProjectPeriods.SingleAsync(p => p.Id == regPeriodId);
            reg.AllowedProjectModes = "SINGLE_MAJOR";
            await db.SaveChangesAsync();
        }
        var singleModeReadiness = await Body<SemesterReadinessDto>(await leadStaff.GetAsync($"/api/v1/semesters/{s.Scope.SemesterId}/blueprint-readiness"));
        Assert.False(singleModeReadiness.IsReadyForRegistration);
        Assert.NotNull(singleModeReadiness.BlockingRequirements);
        Assert.Contains(singleModeReadiness.BlockingRequirements!, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.ItOnly);
        Assert.Contains(singleModeReadiness.BlockingRequirements!, b => b.Code == WorkflowErrorCodes.BlueprintNotPublished && b.Target == AcademicTrackCodes.MktOnly);
        Assert.DoesNotContain(singleModeReadiness.BlockingRequirements!, b => b.Target == AcademicTrackCodes.ItMkt);
    }
}
