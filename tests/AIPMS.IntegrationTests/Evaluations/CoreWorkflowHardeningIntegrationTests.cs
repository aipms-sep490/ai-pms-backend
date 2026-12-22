using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Cold;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.ExecutionCapabilities.DTOs;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.Files.Abstractions;
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Application.Features.Tasks.DTOs;
using AIPMS.Application.Features.Teams.DTOs;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.IntegrationTests.Evaluations;

public sealed class CoreWorkflowHardeningIntegrationTests(EvaluationDraftDatabaseFixture database)
    : IClassFixture<EvaluationDraftDatabaseFixture>
{
    private static DateTime Now => EvaluationDraftDatabaseFixture.Now;

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Expected 2xx but got {(int)response.StatusCode}: {raw}");
        return System.Text.Json.JsonSerializer.Deserialize<T>(raw, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
    }

    [Fact]
    public async Task Task_TwoTierApproval_CriteriaGate_And_ApproveTaskCapability_EndToEnd()
    {
        using var app = new HardeningFactory(database);
        var s = await database.Seed(lockedSubmission: false);
        long member2Id;
        long taskId;
        long criterionId;
        string initialToken;

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            var majorId = await db.ProjectMajors.Where(pm => pm.ProjectId == s.ProjectId).Select(pm => pm.MajorId).SingleAsync();
            var studentRoleId = await db.Roles.Where(r => r.Code == "STUDENT").Select(r => r.Id).SingleAsync();

            var member2 = new M.User
            {
                Email = $"member2-{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Thành Viên 2",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                MajorId = majorId,
                AcademicProfileStatus = "VERIFIED",
                UserRoleUsers = [new() { RoleId = studentRoleId }]
            };
            db.Users.Add(member2);
            await db.SaveChangesAsync();
            member2Id = member2.Id;

            db.TeamMembers.Add(new M.TeamMember
            {
                TeamId = project.TeamId,
                AcademicSemesterId = s.Scope.SemesterId,
                UserId = member2Id,
                IsLeader = false
            });

            var milestone = new M.Milestone
            {
                ProjectId = project.Id,
                Title = "Milestone 1",
                Status = "IN_PROGRESS",
                CreatedBy = s.Scope.Users.Student,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.Milestones.Add(milestone);
            await db.SaveChangesAsync();

            var taskGuid = Guid.NewGuid();
            initialToken = taskGuid.ToString("N");
            var task = new M.Task
            {
                MilestoneId = milestone.Id,
                Title = "Tích hợp thanh toán",
                Status = "IN_PROGRESS",
                Priority = "HIGH",
                CreatedBy = s.Scope.Users.Student,
                ConcurrencyToken = taskGuid,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;

            db.TaskAssignees.Add(new M.TaskAssignee
            {
                TaskId = taskId,
                UserId = member2Id,
                AssignedBy = s.Scope.Users.Student,
                AssignedAt = Now
            });

            var criterion = new TaskCriterion
            {
                TaskId = taskId,
                Title = "Viết unit test đầy đủ",
                IsCompleted = false,
                SortOrder = 1,
                CreatedBy = s.Scope.Users.Student,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.TaskCriteria.Add(criterion);
            db.Files.Add(new M.File
            {
                TaskId = taskId,
                OriginalFileName = "task-evidence.pdf",
                StoragePath = "task-evidence.pdf",
                MimeType = "application/pdf",
                FileSizeBytes = 1024,
                ScanStatus = "READY",
                UploadedBy = member2Id,
                CreatedAt = Now,
                UpdatedAt = Now
            });
            await db.SaveChangesAsync();
            criterionId = criterion.Id;
        }

        using var leader = app.CreateAuthenticatedClient(s.Scope.Users.Student);
        using var assignee = app.CreateAuthenticatedClient(member2Id);

        // Capability check: approve_task allowed for Leader, denied for Assignee
        var assigneeCaps = await ReadJsonAsync<ExecutionCapabilityDto>(await assignee.GetAsync($"/api/v1/tasks/{taskId}/execution-actions"));
        Assert.False(assigneeCaps.Actions.Single(a => a.Code == "approve_task").Allowed);
        var leaderCaps = await ReadJsonAsync<ExecutionCapabilityDto>(await leader.GetAsync($"/api/v1/tasks/{taskId}/execution-actions"));
        Assert.True(leaderCaps.Actions.Single(a => a.Code == "approve_task").Allowed);

        // Negative 1: Assignee tries IN_PROGRESS -> DONE directly -> 403 TASK_APPROVAL_MANAGER_REQUIRED
        var directDone = await assignee.PutAsJsonAsync($"/api/v1/tasks/{taskId}/status",
            new { newStatus = "DONE", reason = "Tự đóng", concurrencyToken = initialToken });
        Assert.Equal(HttpStatusCode.Forbidden, directDone.StatusCode);
        Assert.Contains(WorkflowErrorCodes.TaskApprovalManagerRequired, await directDone.Content.ReadAsStringAsync());

        // Positive 1: Assignee moves IN_PROGRESS -> IN_REVIEW -> 200 OK & Leader notified
        var submitted = await ReadJsonAsync<TaskDto>(await assignee.PutAsJsonAsync($"/api/v1/tasks/{taskId}/status",
            new { newStatus = "IN_REVIEW", reason = "Hoàn tất code", concurrencyToken = initialToken }));
        Assert.Equal("IN_REVIEW", submitted.Status);

        await using (var db = database.CreateContext())
        {
            Assert.True(await db.Notifications.AnyAsync(n =>
                n.NotificationType == "TASK_READY_FOR_REVIEW" && n.RelatedEntityId == taskId
                && n.NotificationRecipients.Any(r => r.UserId == s.Scope.Users.Student)));
        }

        // Negative 2: Leader tries IN_REVIEW -> DONE while criterion is incomplete -> 409 TASK_CRITERIA_INCOMPLETE
        var incompleteDone = await leader.PutAsJsonAsync($"/api/v1/tasks/{taskId}/status",
            new { newStatus = "DONE", reason = "Duyệt", concurrencyToken = submitted.ConcurrencyToken });
        Assert.Equal(HttpStatusCode.Conflict, incompleteDone.StatusCode);
        Assert.Contains(WorkflowErrorCodes.TaskCriteriaIncomplete, await incompleteDone.Content.ReadAsStringAsync());

        // Complete criterion in SQL Server, then Leader approves DONE -> 200 OK & Assignee notified
        await using (var db = database.CreateContext())
        {
            var c = await db.TaskCriteria.SingleAsync(x => x.Id == criterionId);
            c.IsCompleted = true;
            c.CompletedAt = Now;
            c.CompletedBy = s.Scope.Users.Student;
            c.UpdatedAt = Now;
            await db.SaveChangesAsync();
        }

        var approved = await ReadJsonAsync<TaskDto>(await leader.PutAsJsonAsync($"/api/v1/tasks/{taskId}/status",
            new { newStatus = "DONE", reason = "Nghiệm thu đạt", concurrencyToken = submitted.ConcurrencyToken }));
        Assert.Equal("DONE", approved.Status);

        await using (var db = database.CreateContext())
        {
            Assert.True(await db.Notifications.AnyAsync(n =>
                n.NotificationType == "TASK_APPROVED_DONE" && n.RelatedEntityId == taskId
                && n.NotificationRecipients.Any(r => r.UserId == member2Id)));
        }
    }

    [Fact]
    public async Task WithdrawLeader_EnforcesReplacementAndUniqueIndex_And_ForceTransferRescuesLeaderlessTeam_EndToEnd()
    {
        using var app = new HardeningFactory(database);
        var s = await database.Seed(lockedSubmission: false);
        long teamId;
        long member2Id;

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            teamId = project.TeamId;
            var majorId = await db.ProjectMajors.Where(pm => pm.ProjectId == s.ProjectId).Select(pm => pm.MajorId).SingleAsync();
            var studentRoleId = await db.Roles.Where(r => r.Code == "STUDENT").Select(r => r.Id).SingleAsync();

            var member2 = new M.User
            {
                Email = $"member2-{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Kế Nhiệm Trưởng Nhóm",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                MajorId = majorId,
                AcademicProfileStatus = "VERIFIED",
                UserRoleUsers = [new() { RoleId = studentRoleId }]
            };
            db.Users.Add(member2);
            await db.SaveChangesAsync();
            member2Id = member2.Id;

            db.TeamMembers.Add(new M.TeamMember
            {
                TeamId = teamId,
                AcademicSemesterId = s.Scope.SemesterId,
                UserId = member2Id,
                IsLeader = false
            });
            await db.SaveChangesAsync();
        }

        using var staff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: "DEPARTMENT_STAFF");

        // Negative: Withdrawing active leader without replacementLeaderUserId -> 409 LEADER_REPLACEMENT_REQUIRED
        var noReplace = await staff.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/roster/withdraw-member",
            new WithdrawRosterMemberRequest(s.Scope.Users.Student, "Bảo lưu học kỳ do lý do sức khỏe"));
        Assert.Equal(HttpStatusCode.Conflict, noReplace.StatusCode);
        Assert.Contains(WorkflowErrorCodes.LeaderReplacementRequired, await noReplace.Content.ReadAsStringAsync());

        // Positive: Withdrawing leader WITH replacement succeeds against REAL SQL Server unique active-leader index
        var withdrawn = await ReadJsonAsync<WithdrawRosterMemberResultDto>(
            await staff.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/roster/withdraw-member",
                new WithdrawRosterMemberRequest(s.Scope.Users.Student, "Bảo lưu học kỳ do lý do sức khỏe", member2Id)));
        Assert.Equal(member2Id, withdrawn.NewLeaderUserId);

        await using (var db = database.CreateContext())
        {
            var oldLeader = await db.TeamMembers.SingleAsync(m => m.TeamId == teamId && m.UserId == s.Scope.Users.Student);
            var newLeader = await db.TeamMembers.SingleAsync(m => m.TeamId == teamId && m.UserId == member2Id);
            Assert.NotNull(oldLeader.LeftAt);
            Assert.False(oldLeader.IsLeader);
            Assert.Null(newLeader.LeftAt);
            Assert.True(newLeader.IsLeader);

            // Simulate a legacy leaderless team to verify ForceTransferByDepartment rescue in real SQL Server transaction
            newLeader.IsLeader = false;
            await db.SaveChangesAsync();
        }

        var rescued = await ReadJsonAsync<TeamDto>(
            await staff.PostAsJsonAsync($"/api/v1/teams/{teamId}/force-leader",
                new { newLeaderUserId = member2Id, reason = "Khôi phục quyền Trưởng nhóm cho nhóm bị khuyết trưởng nhóm" }));
        Assert.Contains(rescued.Members, m => m.UserId == member2Id && m.IsLeader);
    }

    [Fact]
    public async Task GateReviewerReplacement_AfterG1Decided_And_PerGateCap_EndToEnd()
    {
        using var app = new HardeningFactory(database);
        var s = await database.Seed(lockedSubmission: false);
        long rev3Id;

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            var lecturerRoleId = await db.Roles.Where(r => r.Code == "LECTURER").Select(r => r.Id).SingleAsync();
            var rev3 = new M.User
            {
                Email = $"rev3-{Guid.NewGuid():N}@e2e.invalid",
                FullName = "GV Phản Biện Thay Thế",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                UserRoleUsers = [new() { RoleId = lecturerRoleId }]
            };
            db.Users.Add(rev3);
            await db.SaveChangesAsync();
            rev3Id = rev3.Id;

            var gateTpl = new ReviewGateTemplate
            {
                ProjectPeriodId = s.PeriodId, Code = "GT-" + Guid.NewGuid().ToString("N")[..8], Name = "Gate Tpl",
                Mode = "SINGLE_MAJOR", Major = "", Status = "PUBLISHED", Version = 1,
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now, UpdatedAt = Now
            };
            db.ReviewGateTemplates.Add(gateTpl);
            await db.SaveChangesAsync();

            var g1 = new ProjectGateInstance
            {
                ProjectId = project.Id, TemplateId = gateTpl.Id, TemplateVersion = 1, Code = "G1", Sequence = 1,
                Title = "Gate 1", Objective = "Proposal", Status = "PASSED", ReviewEligibility = "READY",
                Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            };
            var g2 = new ProjectGateInstance
            {
                ProjectId = project.Id, TemplateId = gateTpl.Id, TemplateVersion = 1, Code = "G2", Sequence = 2,
                Title = "Gate 2", Objective = "MVP", Status = "PLANNED", ReviewEligibility = "READY",
                Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            };
            db.ProjectGateInstances.AddRange(g1, g2);
            await db.SaveChangesAsync();

            db.GateReviewerAssignments.AddRange(
                new GateReviewerAssignment { GateInstanceId = g1.Id, ReviewerId = s.Scope.Users.Lecturer, Scope = "COMMON", Status = "DECIDED", LatestDecision = "PASSED", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
                new GateReviewerAssignment { GateInstanceId = g1.Id, ReviewerId = s.Scope.Users.NewLecturer, Scope = "COMMON", Status = "DECIDED", LatestDecision = "PASSED", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
                new GateReviewerAssignment { GateInstanceId = g2.Id, ReviewerId = s.Scope.Users.Lecturer, Scope = "COMMON", Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
                new GateReviewerAssignment { GateInstanceId = g2.Id, ReviewerId = s.Scope.Users.NewLecturer, Scope = "COMMON", Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() });
            await db.SaveChangesAsync();
        }

        using var staff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: "DEPARTMENT_STAFF");

        // Negative: Without replacingReviewerId -> 409 GATE_FIXED_PANEL_CONFLICT
        var conflict = await staff.PostAsJsonAsync("/api/v1/review-gates/assignments",
            new CreateReviewGateAssignmentRequest(s.ProjectId.ToString(), "G2", rev3Id, "COMMON", null, null, null));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        // Positive: With replacingReviewerId + valid reason -> 200 OK
        var swapped = await ReadJsonAsync<AssignedReviewItemDto>(
            await staff.PostAsJsonAsync("/api/v1/review-gates/assignments",
                new CreateReviewGateAssignmentRequest(
                    s.ProjectId.ToString(), "G2", rev3Id, "COMMON", null, null, null, "MEMBER",
                    s.Scope.Users.NewLecturer, "Giảng viên phản biện 2 nghỉ công tác đột xuất, Khoa chỉ định người thay thế")));
        Assert.Equal("G2", swapped.GateCode);

        // Negative: Trying to re-add replaced reviewer to G2 (would create 3 active reviewers on G2) -> 409 Conflict
        var capConflict = await staff.PostAsJsonAsync("/api/v1/review-gates/assignments",
            new CreateReviewGateAssignmentRequest(s.ProjectId.ToString(), "G2", s.Scope.Users.NewLecturer, "COMMON", null, null, null));
        Assert.Equal(HttpStatusCode.Conflict, capConflict.StatusCode);

        await using (var db = database.CreateContext())
        {
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "REVIEW_GATE_REVIEWER_REPLACED"));
        }
    }

    [Fact]
    public async Task GatePanelAssignment_AssignsTwoReviewersAcrossG1ToG3IncludingLockedGates_EndToEnd()
    {
        using var app = new HardeningFactory(database);
        var s = await database.Seed(lockedSubmission: false);

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            var gateTpl = new ReviewGateTemplate
            {
                ProjectPeriodId = s.PeriodId, Code = "GT3-" + Guid.NewGuid().ToString("N")[..8], Name = "3-Gate Tpl",
                Mode = "SINGLE_MAJOR", Major = "", Status = "PUBLISHED", Version = 1,
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now, UpdatedAt = Now
            };
            db.ReviewGateTemplates.Add(gateTpl);
            await db.SaveChangesAsync();

            db.ProjectGateInstances.AddRange(
                new ProjectGateInstance
                {
                    ProjectId = project.Id, TemplateId = gateTpl.Id, TemplateVersion = 1, Code = "G1", Sequence = 1,
                    Title = "Gate 1", Objective = "Proposal", Status = "PLANNED", ReviewEligibility = "READY",
                    Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
                },
                new ProjectGateInstance
                {
                    ProjectId = project.Id, TemplateId = gateTpl.Id, TemplateVersion = 1, Code = "G2", Sequence = 2,
                    Title = "Gate 2", Objective = "MVP", Status = "LOCKED", ReviewEligibility = "BLOCKED",
                    Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
                },
                new ProjectGateInstance
                {
                    ProjectId = project.Id, TemplateId = gateTpl.Id, TemplateVersion = 1, Code = "G3", Sequence = 3,
                    Title = "Gate 3", Objective = "Final", Status = "LOCKED", ReviewEligibility = "BLOCKED",
                    Required = true, BlocksDefense = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
                });
            await db.SaveChangesAsync();
        }

        using var staff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: "DEPARTMENT_STAFF");
        var res = await ReadJsonAsync<AssignGatePanelResultDto>(
            await staff.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/review-gates/panel-assignments",
                new AssignGatePanelRequest([
                    new GatePanelReviewerInput(s.Scope.Users.Lecturer, "COMMON", null, null, "CHAIR"),
                    new GatePanelReviewerInput(s.Scope.Users.NewLecturer, "COMMON", null, null, "MEMBER"),
                ], ApplyToAllOpenGates: true)));

        Assert.Equal(["G1", "G2", "G3"], res.AppliedGateCodes);
        Assert.Empty(res.SkippedClosedGateCodes);
        Assert.Equal(6, res.Assignments.Count);

        // Verify G3 (still LOCKED) already has both reviewers assigned via GET assignments endpoint
        var g3Assignments = await ReadJsonAsync<List<GateAssignmentSummaryDto>>(
            await staff.GetAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G3/assignments"));
        Assert.Equal(2, g3Assignments.Count);
        Assert.Contains(g3Assignments, a => a.ReviewerId == s.Scope.Users.Lecturer && a.SessionRole == "CHAIR");
        Assert.Contains(g3Assignments, a => a.ReviewerId == s.Scope.Users.NewLecturer && a.SessionRole == "MEMBER");

        await using (var db = database.CreateContext())
        {
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "REVIEW_GATE_PANEL_ASSIGNED" && a.EntityId == s.ProjectId.ToString()));
        }
    }

    [Fact(Skip = "Decommissioned in AI-PMS V5.2 (HTTP 410 FEATURE_DECOMMISSIONED_V5)")]
    public async Task ColdDeadlineExtend_And_ColdReuseFile_EndToEnd()
    {
        using var app = new HardeningFactory(database);
        var s = await database.Seed(lockedSubmission: false);
        long coldSubId;
        string pkgToken;
        string subToken;
        long delivFileId;
        long gateEvId;

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            var period = await db.ProjectPeriods.SingleAsync(p => p.Id == s.PeriodId);
            period.EndAt = Now.AddDays(30);

            var snapJson = await db.Set<ProjectRegistrationSnapshot>()
                .Where(x => x.ProjectId == s.ProjectId).OrderByDescending(x => x.Id).Select(x => x.SnapshotJson).FirstAsync();

            var pkgGuid = Guid.NewGuid();
            pkgToken = pkgGuid.ToString("N");
            var pkg = new ColdPackage
            {
                ProjectId = s.ProjectId, ProjectPeriodId = s.PeriodId, Status = "OPEN",
                Deadline = Now.AddDays(5), CreatedBy = s.Scope.Users.Staff, CreatedAt = Now,
                RegistrationSnapshotJson = snapJson, ConcurrencyToken = pkgGuid
            };
            db.Set<ColdPackage>().Add(pkg);
            await db.SaveChangesAsync();

            var coldTpl = new ColdReportTemplate
            {
                Scope = "COMMON", ProjectPeriodId = s.PeriodId, Version = 1, Name = "Cold Tpl",
                ReportsJson = "[]", CreatedBy = s.Scope.Users.Staff, CreatedAt = Now
            };
            var gateTpl = new ReviewGateTemplate
            {
                ProjectPeriodId = s.PeriodId, Code = "GT-" + Guid.NewGuid().ToString("N")[..8], Name = "Gate Tpl",
                Mode = "SINGLE_MAJOR", Major = "", Status = "PUBLISHED", Version = 1,
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now, UpdatedAt = Now
            };
            db.Set<ColdReportTemplate>().Add(coldTpl);
            db.ReviewGateTemplates.Add(gateTpl);
            await db.SaveChangesAsync();

            var item = new ColdChecklistItem
            {
                PackageId = pkg.Id, TemplateId = coldTpl.Id, TemplateVersion = 1,
                Scope = "COMMON", ReportType = "FINAL_REPORT", Name = "Báo cáo tổng kết", Required = true
            };
            db.Set<ColdChecklistItem>().Add(item);
            await db.SaveChangesAsync();

            var subGuid = Guid.NewGuid();
            subToken = subGuid.ToString("N");
            var sub = new ColdSubmission
            {
                ChecklistItemId = item.Id, Version = 1, Status = "DRAFT",
                CreatedBy = s.Scope.Users.Student, CreatedAt = Now, ConcurrencyToken = subGuid
            };
            db.Set<ColdSubmission>().Add(sub);
            await db.SaveChangesAsync();
            coldSubId = sub.Id;

            // Seed READY Deliverable File in storage + DB
            var delivBytes = "%PDF-1.7\nE2E Deliverable"u8.ToArray();
            var delivSha = Convert.ToHexString(SHA256.HashData(delivBytes)).ToLowerInvariant();
            app.Storage.Put("e2e-deliv-key", delivBytes);
            var deliv = new M.Deliverable { ProjectId = s.ProjectId, Title = "SRS", Status = "ACCEPTED", EvidenceScope = "COMMON", CreatedBy = s.Scope.Users.Student, CreatedAt = Now, UpdatedAt = Now };
            var delivVer = new M.DeliverableVersion { Deliverable = deliv, VersionNumber = 1, SubmittedBy = s.Scope.Users.Student, Status = "ACCEPTED", SubmittedAt = Now };
            var file = new M.File
            {
                UploadedBy = s.Scope.Users.Student, DeliverableVersion = delivVer,
                OriginalFileName = "srs.pdf", MimeType = "application/pdf", FileSizeBytes = delivBytes.Length,
                ChecksumSha256 = delivSha, StoragePath = "e2e-deliv-key", ScanStatus = "READY",
                CreatedAt = Now, UpdatedAt = Now
            };
            db.Files.Add(file);

            // Seed READY GateEvidence in storage + DB
            var gateBytes = "%PDF-1.7\nE2E Gate3"u8.ToArray();
            var gateSha = Convert.ToHexString(SHA256.HashData(gateBytes)).ToLowerInvariant();
            app.Storage.Put("e2e-gate-key", gateBytes);
            var g3 = new ProjectGateInstance
            {
                ProjectId = s.ProjectId, TemplateId = gateTpl.Id, TemplateVersion = 1, Code = "G3", Sequence = 3,
                Title = "Gate 3", Objective = "Pre-Defense", Status = "PASSED", ReviewEligibility = "READY",
                Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            };
            var req = new ProjectGateRequirement
            {
                GateInstance = g3, Code = "G3_DOC", Title = "Báo cáo G3", Type = "FILE", Scope = "COMMON", Required = true, VerificationStatus = "ACCEPTED"
            };
            var gateEv = new GateEvidence
            {
                ProjectId = s.ProjectId, Requirement = req, Version = 1,
                ArtifactName = "g3-final.pdf", ContentType = "application/pdf", SizeBytes = gateBytes.Length,
                Sha256 = gateSha, StorageKey = "e2e-gate-key", ScanStatus = "READY",
                SubmittedBy = s.Scope.Users.Student, SubmittedAt = Now
            };
            db.GateEvidence.Add(gateEv);
            await db.SaveChangesAsync();
            delivFileId = file.Id;
            gateEvId = gateEv.Id;
        }

        using var staff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: "DEPARTMENT_STAFF");
        using var student = app.CreateAuthenticatedClient(s.Scope.Users.Student);

        // Extend deadline: Student -> 403, Lead Staff -> 200 OK
        Assert.Equal(HttpStatusCode.Forbidden, (await student.PutAsJsonAsync($"/api/v1/projects/{s.ProjectId}/cold/deadline",
            new ExtendColdDeadlineRequest(new DateTimeOffset(Now.AddDays(10)), "Sinh viên thử gia hạn", pkgToken))).StatusCode);

        var extended = await ReadJsonAsync<ColdChecklistDto>(await staff.PutAsJsonAsync($"/api/v1/projects/{s.ProjectId}/cold/deadline",
            new ExtendColdDeadlineRequest(new DateTimeOffset(Now.AddDays(12)), "Khoa điều chỉnh hạn nộp hồ sơ chấm nguội", pkgToken)));
        Assert.Equal(Now.AddDays(12), extended.Deadline);

        // Reuse Deliverable file + Gate evidence file into Cold draft
        var reused1 = await ReadJsonAsync<ColdSubmissionDto>(await student.PostAsJsonAsync($"/api/v1/cold-submissions/{coldSubId}/files/reuse",
            new ReuseColdFileRequest("DELIVERABLE_FILE", delivFileId, subToken)));
        Assert.Single(reused1.Files);
        Assert.Equal("srs.pdf", reused1.Files[0].FileName);

        var reused2 = await ReadJsonAsync<ColdSubmissionDto>(await student.PostAsJsonAsync($"/api/v1/cold-submissions/{coldSubId}/files/reuse",
            new ReuseColdFileRequest("GATE_EVIDENCE", gateEvId, reused1.ConcurrencyToken)));
        Assert.Equal(2, reused2.Files.Count);
    }

    [Fact(Skip = "Decommissioned in AI-PMS V5.2 (HTTP 410 FEATURE_DECOMMISSIONED_V5)")]
    public async Task IndividualProcessScores_BatchSave_BatchFinalize_And_ReopenLock_EndToEnd()
    {
        using var app = new HardeningFactory(database);
        var s = await database.Seed(lockedSubmission: false);
        long primaryUserId;
        long member2Id;
        long gateId;

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            var majorId = await db.ProjectMajors.Where(pm => pm.ProjectId == s.ProjectId).Select(pm => pm.MajorId).SingleAsync();
            var studentRoleId = await db.Roles.Where(r => r.Code == "STUDENT").Select(r => r.Id).SingleAsync();

            var supAssign = await db.SupervisorAssignments.Include(a => a.SupervisorProfile)
                .SingleAsync(a => a.ProjectId == s.ProjectId && a.IsPrimary);
            supAssign.AssignmentType = "PRIMARY";
            primaryUserId = supAssign.SupervisorProfile.UserId;

            var member2 = new M.User
            {
                Email = $"sv2-{Guid.NewGuid():N}@e2e.invalid",
                FullName = "SV 2",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                MajorId = majorId,
                AcademicProfileStatus = "VERIFIED",
                UserRoleUsers = [new() { RoleId = studentRoleId }]
            };
            db.Users.Add(member2);
            await db.SaveChangesAsync();
            member2Id = member2.Id;

            db.TeamMembers.Add(new M.TeamMember
            {
                TeamId = project.TeamId,
                AcademicSemesterId = s.Scope.SemesterId,
                UserId = member2Id,
                IsLeader = false
            });

            var gateTpl = new ReviewGateTemplate
            {
                ProjectPeriodId = s.PeriodId, Code = "GT-" + Guid.NewGuid().ToString("N")[..8], Name = "Gate Tpl",
                Mode = "SINGLE_MAJOR", Major = "", Status = "PUBLISHED", Version = 1,
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now, UpdatedAt = Now
            };
            db.ReviewGateTemplates.Add(gateTpl);
            await db.SaveChangesAsync();

            var g1 = new ProjectGateInstance
            {
                ProjectId = project.Id, TemplateId = gateTpl.Id, TemplateVersion = 1, Code = "G1", Sequence = 1,
                Title = "Gate 1", Objective = "Proposal", Status = "PASSED", ReviewEligibility = "READY",
                Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            };
            db.ProjectGateInstances.Add(g1);
            await db.SaveChangesAsync();
            gateId = g1.Id;
        }

        using var primary = app.CreateAuthenticatedClient(primaryUserId);
        using var staff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: "DEPARTMENT_STAFF");
        using var admin = app.CreateAuthenticatedClient(s.Scope.Users.Admin);

        // Positive 1: BatchSaveDraft
        var batchUrl = $"/api/v1/projects/{s.ProjectId}/gates/{gateId}/individual-process-scores/batch";
        var saved = await ReadJsonAsync<GateIndividualProcessScoreItemDto[]>(await primary.PutAsJsonAsync(batchUrl,
            new BatchUpsertIndividualProcessScoresRequest(
            [
                new BatchUpsertIndividualProcessScoreItem(s.Scope.Users.Student, 8.5m, "Hoàn thành tốt"),
                new BatchUpsertIndividualProcessScoreItem(member2Id, 7.5m, "Đáp ứng yêu cầu")
            ])));
        Assert.Equal(2, saved.Length);

        // Positive 2: BatchFinalize
        var finalized = await ReadJsonAsync<GateIndividualProcessScoreItemDto[]>(await primary.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/gates/{gateId}/individual-process-scores/batch-finalize",
            new BatchFinalizeIndividualProcessScoresRequest([s.Scope.Users.Student, member2Id])));
        Assert.All(finalized, x => Assert.Equal("FINALIZED", x.Status));

        var s1Final = finalized.Single(x => x.StudentId == s.Scope.Users.Student);
        var s2Final = finalized.Single(x => x.StudentId == member2Id);
        var reopen1Url = $"/api/v1/projects/{s.ProjectId}/gates/{gateId}/individual-process-scores/{s.Scope.Users.Student}/reopen";

        // Negative: Primary Supervisor and Admin cannot reopen -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await primary.PostAsJsonAsync(reopen1Url,
            new ReopenIndividualProcessScoreRequest("GVHD tự mở khóa lại điểm", s1Final.ConcurrencyToken))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync(reopen1Url,
            new ReopenIndividualProcessScoreRequest("Admin mở khóa trái thẩm quyền", s1Final.ConcurrencyToken))).StatusCode);

        // Positive 3: Lead Staff reopens before ProjectResult exists -> 200 OK (DRAFT)
        var reopened = await ReadJsonAsync<GateIndividualProcessScoreItemDto>(await staff.PostAsJsonAsync(reopen1Url,
            new ReopenIndividualProcessScoreRequest("Khoa phê duyệt mở khóa để GVHD cập nhật lại điểm G1", s1Final.ConcurrencyToken)));
        Assert.Equal("DRAFT", reopened.Status);

        // Negative: After ProjectResult exists -> 409 RESULT_ALREADY_EXISTS
        await using (var db = database.CreateContext())
        {
            var finalSub = new FinalSubmission
            {
                ProjectId = s.ProjectId, ProjectPeriodId = s.PeriodId, SubmittedBy = s.Scope.Users.Student,
                SubmittedAt = Now, Deadline = Now.AddDays(1), DraftConcurrencyToken = Guid.NewGuid(), RequirementsConcurrencyToken = Guid.NewGuid()
            };
            db.Set<FinalSubmission>().Add(finalSub);
            await db.SaveChangesAsync();
            db.Set<ProjectResult>().Add(new ProjectResult
            {
                ProjectId = s.ProjectId, FinalSubmissionId = finalSub.Id, PublishedBy = s.Scope.Users.Staff,
                PublishedAt = Now, SnapshotJson = "{}"
            });
            await db.SaveChangesAsync();
        }

        var blockedReopen = await staff.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/gates/{gateId}/individual-process-scores/{member2Id}/reopen",
            new ReopenIndividualProcessScoreRequest("Thử mở khóa sau khi đã công bố kết quả", s2Final.ConcurrencyToken));
        Assert.Equal(HttpStatusCode.Conflict, blockedReopen.StatusCode);
        Assert.Contains(WorkflowErrorCodes.ResultAlreadyExists, await blockedReopen.Content.ReadAsStringAsync());
    }

    private sealed class HardeningFactory(EvaluationDraftDatabaseFixture database) : EvaluationFactory(database)
    {
        public InMemoryFileStorage Storage { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IFileStorage>();
                services.AddSingleton<IFileStorage>(Storage);
            });
        }
    }

    private sealed class InMemoryFileStorage : IFileStorage
    {
        private readonly ConcurrentDictionary<string, byte[]> _content = new();
        public void Put(string key, byte[] bytes) => _content[key] = bytes;
        public async Task WriteAsync(string key, Stream stream, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            if (!_content.TryAdd(key, buffer.ToArray())) throw new IOException("Duplicate test object.");
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct) =>
            _content.TryGetValue(key, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
                : throw new FileNotFoundException(key);
        public Task DeleteAsync(string key, CancellationToken ct) { _content.TryRemove(key, out _); return Task.CompletedTask; }
    }
}
