using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Cold;
using AIPMS.Application.Features.Deliverables.Abstractions;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Evaluations.Models;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.Files.Abstractions;
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Application.Features.Tasks.Commands;
using AIPMS.Application.Features.WorkflowContext.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.ExecutionCapabilities;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class CoreWorkflowHardeningTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc);

    // =========================================================================
    // TICKET 1: Task 2-Tier Approval + TaskCriteria Gate + Notifications + Capability
    // =========================================================================

    [Fact]
    public async Task Ticket1_TaskAssignee_CannotMarkDoneDirectly_MustSubmitInReview_AndLeaderNotified()
    {
        await using var db = CreateInMemoryDb();
        SeedTaskScenario(db, out var taskId, out var leaderId, out var assigneeId, out var token);
        var taskRepo = new TaskRepository(db);
        var milestoneRepo = new MilestoneRepository(db);
        var guard = new ProjectExecutionGuard(db);
        var audit = new RecordingAudit();

        var assigneeHandler = new UpdateTaskStatusCommandHandler(
            taskRepo, milestoneRepo, guard, new FixedUser(assigneeId, [AppRoles.Student]), audit);

        // Negative: Assignee directly attempting IN_PROGRESS -> DONE gets 403 TASK_APPROVAL_MANAGER_REQUIRED
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            assigneeHandler.Handle(new UpdateTaskStatusCommand(taskId, "DONE", "Tự đánh dấu xong", token), Ct));
        Assert.Equal(WorkflowErrorCodes.TaskApprovalManagerRequired, ex.Code);

        // Positive: Assignee moves IN_PROGRESS -> IN_REVIEW -> succeeds and notifies Team Leader
        var inReview = await assigneeHandler.Handle(new UpdateTaskStatusCommand(taskId, "IN_REVIEW", "Đã hoàn thiện minh chứng", token), Ct);
        Assert.Equal("IN_REVIEW", inReview.Status);

        var notif = await db.Notifications.Include(n => n.NotificationRecipients)
            .SingleAsync(n => n.NotificationType == "TASK_READY_FOR_REVIEW", Ct);
        Assert.Contains(notif.NotificationRecipients, r => r.UserId == leaderId);

        // Negative: Assignee STILL cannot mark DONE from IN_REVIEW
        var ex2 = await Assert.ThrowsAsync<ForbiddenException>(() =>
            assigneeHandler.Handle(new UpdateTaskStatusCommand(taskId, "DONE", "Tự duyệt", inReview.ConcurrencyToken), Ct));
        Assert.Equal(WorkflowErrorCodes.TaskApprovalManagerRequired, ex2.Code);
    }

    [Fact]
    public async Task Ticket1_TaskCriteriaGate_BlocksIncompleteDone_AndNotifiesAssigneeOnApproveOrReturn()
    {
        await using var db = CreateInMemoryDb();
        SeedTaskScenario(db, out var taskId, out var leaderId, out var assigneeId, out _);

        var entity = await db.Tasks.SingleAsync(t => t.Id == taskId, Ct);
        entity.Status = "IN_REVIEW";
        entity.ConcurrencyToken = Guid.NewGuid();
        var incompleteCriterion = new TaskCriterion
        {
            Id = 9001, TaskId = taskId, Title = "Có test coverage >= 80%", IsCompleted = false, SortOrder = 1, CreatedBy = leaderId, CreatedAt = Now, UpdatedAt = Now
        };
        db.TaskCriteria.AddRange(
            incompleteCriterion,
            new TaskCriterion { Id = 9002, TaskId = taskId, Title = "Đẩy PR lên nhánh", IsCompleted = true, SortOrder = 2, CreatedBy = leaderId, CreatedAt = Now, UpdatedAt = Now });
        await db.SaveChangesAsync(Ct);

        var taskRepo = new TaskRepository(db);
        var milestoneRepo = new MilestoneRepository(db);
        var guard = new ProjectExecutionGuard(db);
        var audit = new RecordingAudit();
        var leaderHandler = new UpdateTaskStatusCommandHandler(
            taskRepo, milestoneRepo, guard, new FixedUser(leaderId, [AppRoles.Student]), audit);

        // Negative: Leader tries IN_REVIEW -> DONE while 1 criterion is incomplete -> 409 TASK_CRITERIA_INCOMPLETE
        var criteriaEx = await Assert.ThrowsAsync<ConflictException>(() =>
            leaderHandler.Handle(new UpdateTaskStatusCommand(taskId, "DONE", "Duyệt sớm", entity.ConcurrencyToken.ToString("N")), Ct));
        Assert.Equal(WorkflowErrorCodes.TaskCriteriaIncomplete, criteriaEx.Code);

        // Positive: Leader returns IN_REVIEW -> IN_PROGRESS -> Assignee receives TASK_RETURNED_FOR_REVISION
        var returned = await leaderHandler.Handle(
            new UpdateTaskStatusCommand(taskId, "IN_PROGRESS", "Thiếu unit test tiêu chí 1", entity.ConcurrencyToken.ToString("N")), Ct);
        Assert.Equal("IN_PROGRESS", returned.Status);
        var returnNotif = await db.Notifications.Include(n => n.NotificationRecipients)
            .SingleAsync(n => n.NotificationType == "TASK_RETURNED_FOR_REVISION", Ct);
        Assert.Contains(returnNotif.NotificationRecipients, r => r.UserId == assigneeId);

        // Complete the remaining criterion, resubmit to IN_REVIEW, and Leader approves DONE
        incompleteCriterion.IsCompleted = true;
        await db.SaveChangesAsync(Ct);

        var assigneeHandler = new UpdateTaskStatusCommandHandler(
            taskRepo, milestoneRepo, guard, new FixedUser(assigneeId, [AppRoles.Student]), audit);
        var resubmitted = await assigneeHandler.Handle(
            new UpdateTaskStatusCommand(taskId, "IN_REVIEW", "Đã bổ sung test", returned.ConcurrencyToken), Ct);

        var approved = await leaderHandler.Handle(
            new UpdateTaskStatusCommand(taskId, "DONE", "Nghiệm thu đạt", resubmitted.ConcurrencyToken), Ct);
        Assert.Equal("DONE", approved.Status);

        var doneNotif = await db.Notifications.Include(n => n.NotificationRecipients)
            .SingleAsync(n => n.NotificationType == "TASK_APPROVED_DONE", Ct);
        Assert.Contains(doneNotif.NotificationRecipients, r => r.UserId == assigneeId);
    }

    [Fact]
    public async Task Ticket1_ExecutionCapability_ApproveTask_AllowedForLeader_DeniedForRegularAssignee()
    {
        await using var db = CreateInMemoryDb();
        SeedTaskScenario(db, out var taskId, out var leaderId, out var assigneeId, out _);
        var taskRepo = new TaskRepository(db);
        var access = new AlwaysAllowProjectAccess();
        var workflow = DirectProxy<IWorkflowContextReader>.Create();

        var assigneeSvc = new ExecutionCapabilityService(db, new FixedUser(assigneeId, [AppRoles.Student]), access, workflow, taskRepo);
        var assigneeCaps = await assigneeSvc.GetTaskAsync(taskId, Ct);
        var assigneeApprove = assigneeCaps.Actions.Single(a => a.Code == "approve_task");
        Assert.False(assigneeApprove.Allowed);
        Assert.Contains("PROJECT_MANAGER_REQUIRED", assigneeApprove.Reasons);
        Assert.True(assigneeCaps.Actions.Single(a => a.Code == "change_task_status").Allowed);

        var leaderSvc = new ExecutionCapabilityService(db, new FixedUser(leaderId, [AppRoles.Student]), access, workflow, taskRepo);
        var leaderCaps = await leaderSvc.GetTaskAsync(taskId, Ct);
        Assert.True(leaderCaps.Actions.Single(a => a.Code == "approve_task").Allowed);
    }

    // =========================================================================
    // TICKET 2: Gate Reviewer Replacement Deadlock Fix + Unassigned Gate Alert
    // =========================================================================

    [Fact]
    public async Task Ticket2_GateReviewerReplacement_AllowsAuditedSwapAfterG1Decided_EnforcesGuardrailsAndCap()
    {
        await using var db = CreateInMemoryDb();
        SeedReviewGateScenario(db, out var staffLeadId, out var staffOtherId, out var rev1Id, out var rev2Id, out var rev3Id, out var primarySupId);
        var audit = new RecordingAudit();
        var storage = new MemoryStorage();

        var leadSvc = CreateReviewGateService(db, staffLeadId, [AppRoles.DepartmentStaff], audit, storage);
        var otherStaffSvc = CreateReviewGateService(db, staffOtherId, [AppRoles.DepartmentStaff], audit, storage);

        // Negative 1: Assigning 3rd reviewer to G2 WITHOUT ReplacingReviewerId still fails with 409 GATE_FIXED_PANEL_CONFLICT
        var fixedEx = await Assert.ThrowsAsync<ConflictException>(() =>
            leadSvc.Assign(new CreateReviewGateAssignmentRequest("500", "G2", rev3Id, "COMMON", null, null, null), Ct));
        Assert.Equal("GATE_FIXED_PANEL_CONFLICT", fixedEx.Code);

        // Negative 2: Non-lead staff attempting replacement fails with 403
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            otherStaffSvc.Assign(new CreateReviewGateAssignmentRequest(
                "500", "G2", rev3Id, "COMMON", null, null, null, "MEMBER", rev2Id, "Giảng viên nghỉ ốm dài ngày"), Ct));

        // Negative 3: Short replacement reason (< 10 chars) fails with ValidationException
        await Assert.ThrowsAsync<ValidationException>(() =>
            leadSvc.Assign(new CreateReviewGateAssignmentRequest(
                "500", "G2", rev3Id, "COMMON", null, null, null, "MEMBER", rev2Id, "ngắn"), Ct));

        // Negative 4: D17 COI — Primary Supervisor still blocked even with ReplacingReviewerId
        var coiEx = await Assert.ThrowsAsync<ConflictException>(() =>
            leadSvc.Assign(new CreateReviewGateAssignmentRequest(
                "500", "G2", primarySupId, "COMMON", null, null, null, "MEMBER", rev2Id, "Giảng viên phản biện 2 đi công tác đột xuất"), Ct));
        Assert.Equal(WorkflowErrorCodes.EvaluatorRoleConflict, coiEx.Code);

        // Positive: Lead Staff replaces G1-decided rev2 with rev3 on G2
        var assigned = await leadSvc.Assign(new CreateReviewGateAssignmentRequest(
            "500", "G2", rev3Id, "COMMON", null, null, null, "MEMBER", rev2Id, "Giảng viên phản biện 2 nghỉ chế độ dài ngày nên khoa thay người"), Ct);
        var assignedId = long.Parse(assigned.Id);
        Assert.True(await db.GateReviewerAssignments.AnyAsync(a => a.Id == assignedId && a.ReviewerId == rev3Id && a.Status == "PENDING_REVIEW", Ct));

        // G1 historical DECIDED row for rev2 MUST remain untouched (immutable history)
        var g1Rev2 = await db.GateReviewerAssignments.SingleAsync(a => a.GateInstanceId == 601 && a.ReviewerId == rev2Id, Ct);
        Assert.Equal("DECIDED", g1Rev2.Status);

        // G2 pending row for rev2 MUST be REVOKED with audit trail
        var g2Rev2 = await db.GateReviewerAssignments.SingleAsync(a => a.GateInstanceId == 602 && a.ReviewerId == rev2Id, Ct);
        Assert.Equal("REVOKED", g2Rev2.Status);
        Assert.Contains(audit.Entries, e => e.Action == "REVIEW_GATE_REVIEWER_REPLACED");

        // Negative 5: Per-gate cap <= 2 blocks re-adding rev2 onto G2 when G2 already has [rev1, rev3]
        var capEx = await Assert.ThrowsAsync<ConflictException>(() =>
            leadSvc.Assign(new CreateReviewGateAssignmentRequest("500", "G2", rev2Id, "COMMON", null, null, null), Ct));
        Assert.Equal("GATE_FIXED_PANEL_CONFLICT", capEx.Code);
        Assert.NotEqual(0, rev1Id);
    }

    [Fact]
    public async Task Ticket2_SubmitForReview_WhenUnderAssignedReviewers_AlertsDepartmentStaffWithEmail()
    {
        await using var db = CreateInMemoryDb();
        SeedReviewGateScenario(db, out var staffLeadId, out _, out _, out var rev2Id, out _, out _);

        // Revoke rev2's G2 assignment so G2 has only 1 active reviewer (< 2)
        var g2Rev2 = await db.GateReviewerAssignments.SingleAsync(a => a.GateInstanceId == 602 && a.ReviewerId == rev2Id, Ct);
        g2Rev2.Status = "REVOKED";
        var g2 = await db.ProjectGateInstances.Include(g => g.Requirements).SingleAsync(g => g.Id == 602, Ct);
        await db.SaveChangesAsync(Ct);

        var audit = new RecordingAudit();
        var storage = new MemoryStorage();
        var studentSvc = CreateReviewGateService(db, 31, [AppRoles.Student], audit, storage);

        var pdf = "%PDF-1.7\nG2 Evidence"u8.ToArray();
        var uploaded = await studentSvc.SubmitEvidenceFile(
            500, "G2",
            new SubmitReviewGateFileRequest("701", "Nộp G2", 0, g2.ConcurrencyToken.ToString("N")),
            new UploadContent("g2.pdf", "application/pdf", pdf.Length, new MemoryStream(pdf)),
            Ct);
        var token = uploaded.Gates.Single(x => x.Code == "G2").ConcurrencyToken;

        var submitted = await studentSvc.SubmitForReview(
            500, "G2", new SubmitReviewGateForReviewRequest("Nộp thẩm định G2", token, "idem-underassigned-g2"), Ct);
        Assert.Equal("IN_REVIEW", submitted.Gates.Single(x => x.Code == "G2").Status);

        var staffNotif = await db.Notifications.Include(n => n.NotificationRecipients)
            .FirstOrDefaultAsync(n => n.NotificationRecipients.Any(r => r.UserId == staffLeadId), Ct);
        Assert.NotNull(staffNotif);
        Assert.Contains("1/2 phản biện", staffNotif!.Content);

        var staffRecipId = staffNotif.NotificationRecipients.Single(r => r.UserId == staffLeadId).Id;
        Assert.True(await db.Set<NotificationEmailDelivery>().AnyAsync(e => e.NotificationRecipientId == staffRecipId, Ct));
    }

    [Fact]
    public async Task AssignPanel_AssignsTwoReviewersAcrossAllThreeGatesInOneShot_EnforcesCoiAndExcludesLockedFromTriage()
    {
        await using var db = CreateInMemoryDb();
        SeedReviewGateScenario(db, out var staffLeadId, out _, out var rev1Id, out var rev2Id, out var rev3Id, out var primarySupId);

        // Reset to fresh G1=PLANNED, G2=LOCKED, G3=LOCKED with zero existing assignments
        db.GateReviewerAssignments.RemoveRange(db.GateReviewerAssignments);
        var g1 = await db.ProjectGateInstances.SingleAsync(g => g.Id == 601, Ct);
        var g2 = await db.ProjectGateInstances.SingleAsync(g => g.Id == 602, Ct);
        g1.Status = "PLANNED";
        g1.ReviewEligibility = "READY";
        g2.Status = "LOCKED";
        g2.ReviewEligibility = "BLOCKED";
        db.ProjectGateInstances.Add(new ProjectGateInstance
        {
            Id = 603, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G3", Sequence = 3,
            Title = "Gate 3", Objective = "Final", Status = "LOCKED", ReviewEligibility = "BLOCKED",
            Required = true, BlocksDefense = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
        });
        await db.SaveChangesAsync(Ct);

        var audit = new RecordingAudit();
        var storage = new MemoryStorage();
        var leadSvc = CreateReviewGateService(db, staffLeadId, [AppRoles.DepartmentStaff], audit, storage);

        // Negative 1: D17 COI — Primary Supervisor inside batch panel is rejected atomically (0 rows written)
        var coiEx = await Assert.ThrowsAsync<ConflictException>(() =>
            leadSvc.AssignPanel(500, new AssignGatePanelRequest([
                new GatePanelReviewerInput(rev1Id, "COMMON", null, null, "CHAIR"),
                new GatePanelReviewerInput(primarySupId, "COMMON", null, null, "MEMBER"),
            ]), Ct));
        Assert.Equal(WorkflowErrorCodes.EvaluatorRoleConflict, coiEx.Code);
        Assert.Empty(await db.GateReviewerAssignments.ToListAsync(Ct));

        // Negative 2: Duplicate reviewer inside batch panel -> ValidationException
        await Assert.ThrowsAsync<ValidationException>(() =>
            leadSvc.AssignPanel(500, new AssignGatePanelRequest([
                new GatePanelReviewerInput(rev1Id, "COMMON"),
                new GatePanelReviewerInput(rev1Id, "COMMON"),
            ]), Ct));

        // Positive: Assign BOTH rev1 (CHAIR) & rev2 (MEMBER) across G1 (PLANNED), G2 (LOCKED), G3 (LOCKED) in ONE call!
        var panelResult = await leadSvc.AssignPanel(500, new AssignGatePanelRequest([
            new GatePanelReviewerInput(rev1Id, "COMMON", null, null, "CHAIR"),
            new GatePanelReviewerInput(rev2Id, "COMMON", null, null, "MEMBER"),
        ]), Ct);

        Assert.Equal(["G1", "G2", "G3"], panelResult.AppliedGateCodes);
        Assert.Empty(panelResult.SkippedClosedGateCodes);
        Assert.Equal(6, panelResult.Assignments.Count);

        var allRows = await db.GateReviewerAssignments.OrderBy(a => a.GateInstanceId).ThenBy(a => a.ReviewerId).ToListAsync(Ct);
        Assert.Equal(6, allRows.Count);
        Assert.Equal(3, allRows.Count(a => a.ReviewerId == rev1Id && a.SessionRole == "CHAIR"));
        Assert.Equal(3, allRows.Count(a => a.ReviewerId == rev2Id && a.SessionRole == "MEMBER"));

        // Consolidated notification: 1 notification per reviewer (NOT 3 per reviewer)
        var rev1Notifs = await db.Notifications.Include(n => n.NotificationRecipients)
            .Where(n => n.NotificationType == "REVIEW_GATE_ASSIGNED" && n.NotificationRecipients.Any(r => r.UserId == rev1Id))
            .ToListAsync(Ct);
        Assert.Single(rev1Notifs);
        Assert.Contains("G1, G2, G3", rev1Notifs[0].Title);
        Assert.Contains(audit.Entries, e => e.Action == "REVIEW_GATE_PANEL_ASSIGNED");

        // Negative 3: Adding a 3rd reviewer to G1-G3 panel still throws GATE_FIXED_PANEL_CONFLICT
        var conflictEx = await Assert.ThrowsAsync<ConflictException>(() =>
            leadSvc.AssignPanel(500, new AssignGatePanelRequest([new GatePanelReviewerInput(rev3Id, "COMMON")]), Ct));
        Assert.Equal("GATE_FIXED_PANEL_CONFLICT", conflictEx.Code);

        // Security: Pre-assigned reviewer CANNOT decide on LOCKED gate G2 -> 409 GATE_NOT_IN_REVIEW
        var rev1Svc = CreateReviewGateService(db, rev1Id, [AppRoles.Lecturer], audit, storage);
        var rev1G2Row = allRows.Single(a => a.GateInstanceId == 602 && a.ReviewerId == rev1Id);
        var decideEx = await Assert.ThrowsAsync<ConflictException>(() =>
            rev1Svc.Decide(rev1G2Row.Id, new SubmitReviewGateDecisionRequest("PASSED", "Chấm sớm cổng bị khóa", rev1G2Row.ConcurrencyToken.ToString("N")), Ct));
        Assert.Equal(WorkflowErrorCodes.GateNotInReview, decideEx.Code);

        // Triage: ActionAggregatorService excludes pre-assigned LOCKED gates (G2, G3) so lecturer only sees open G1
        var aggregator = new ActionAggregatorService(db, new FixedUser(rev1Id, [AppRoles.Lecturer]), new FixedClock());
        var triage = await aggregator.SupervisorTriage(Ct);
        var gateActions = triage.Items.Where(i => i.Kind == "GATE_REVIEW_ASSIGNMENT").ToArray();
        Assert.Single(gateActions);
        Assert.Contains("G1", gateActions[0].Title);

        // Revoke across unfinished gates: revokes rev2 on ALL 3 unfinished gates G1, G2, G3 in ONE call
        var rev2G1Row = allRows.Single(a => a.GateInstanceId == 601 && a.ReviewerId == rev2Id);
        await leadSvc.Revoke(rev2G1Row.Id, new RevokeReviewGateAssignmentRequest(
            rev2G1Row.ConcurrencyToken.ToString("N"),
            "Giảng viên bận lịch công tác cả học kỳ",
            RevokeAcrossUnfinishedGates: true), Ct);
        Assert.Equal(3, await db.GateReviewerAssignments.CountAsync(a => a.ReviewerId == rev2Id && a.Status == "REVOKED", Ct));
        Assert.Equal(3, await db.GateReviewerAssignments.CountAsync(a => a.ReviewerId == rev1Id && a.Status != "REVOKED", Ct));
    }

    [Fact]
    public async Task Assign_WithApplyToAllGates_PropagatesToLockedG2G3_AndSkipsPassedG1DuringReplacement()
    {
        await using var db = CreateInMemoryDb();
        SeedReviewGateScenario(db, out var staffLeadId, out _, out var rev1Id, out var rev2Id, out var rev3Id, out _);
        db.ProjectGateInstances.Add(new ProjectGateInstance
        {
            Id = 603, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G3", Sequence = 3,
            Title = "Gate 3", Objective = "Final", Status = "LOCKED", ReviewEligibility = "BLOCKED",
            Required = true, BlocksDefense = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
        });
        db.GateReviewerAssignments.AddRange(
            new GateReviewerAssignment { Id = 805, GateInstanceId = 603, ReviewerId = rev1Id, Scope = "COMMON", Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
            new GateReviewerAssignment { Id = 806, GateInstanceId = 603, ReviewerId = rev2Id, Scope = "COMMON", Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() });
        await db.SaveChangesAsync(Ct);

        var audit = new RecordingAudit();
        var storage = new MemoryStorage();
        var leadSvc = CreateReviewGateService(db, staffLeadId, [AppRoles.DepartmentStaff], audit, storage);

        // Replace rev2 with rev3 across ALL remaining unfinished gates (G2=PLANNED and G3=LOCKED) while keeping G1=PASSED untouched
        await leadSvc.Assign(new CreateReviewGateAssignmentRequest(
            "500", "G2", rev3Id, "COMMON", null, null, null, "MEMBER",
            rev2Id, "Giảng viên phản biện 2 đi công tác từ G2 đến hết kỳ",
            ApplyToAllGates: true), Ct);

        // G1 DECIDED history for rev2 stays intact
        Assert.Equal("DECIDED", (await db.GateReviewerAssignments.SingleAsync(a => a.GateInstanceId == 601 && a.ReviewerId == rev2Id, Ct)).Status);
        // G2 & G3 for rev2 are BOTH revoked; rev3 is assigned on BOTH G2 & G3
        Assert.Equal("REVOKED", (await db.GateReviewerAssignments.SingleAsync(a => a.GateInstanceId == 602 && a.ReviewerId == rev2Id, Ct)).Status);
        Assert.Equal("REVOKED", (await db.GateReviewerAssignments.SingleAsync(a => a.GateInstanceId == 603 && a.ReviewerId == rev2Id, Ct)).Status);
        Assert.True(await db.GateReviewerAssignments.AnyAsync(a => a.GateInstanceId == 602 && a.ReviewerId == rev3Id && a.Status == "PENDING_REVIEW", Ct));
        Assert.True(await db.GateReviewerAssignments.AnyAsync(a => a.GateInstanceId == 603 && a.ReviewerId == rev3Id && a.Status == "PENDING_REVIEW", Ct));
    }

    // =========================================================================
    // TICKET 3: Safe Leader Withdrawal + Leaderless Transfer Rescue
    // =========================================================================

    [Fact]
    public async Task Ticket3_WithdrawRosterMember_LeaderRequiresReplacement_AndAtomicallyTransfersWithNotification()
    {
        await using var db = CreateInMemoryDb();
        SeedChecklistWithdrawScenario(db, out var staffId, out var leaderId, out var member2Id);
        var audit = new RecordingAudit();
        var svc = new ProjectChecklistService(db, new FixedUser(staffId, [AppRoles.DepartmentStaff]), audit, new FixedClock());

        // Negative 1: Withdrawing active leader without replacementLeaderUserId -> 409 LEADER_REPLACEMENT_REQUIRED
        var reqEx = await Assert.ThrowsAsync<ConflictException>(() =>
            svc.WithdrawRosterMemberAsync(500, new WithdrawRosterMemberRequest(leaderId, "Sinh viên bảo lưu học kỳ"), Ct));
        Assert.Equal(WorkflowErrorCodes.LeaderReplacementRequired, reqEx.Code);

        // Negative 2: Specifying a non-member as replacement -> 409 Conflict
        await Assert.ThrowsAsync<ConflictException>(() =>
            svc.WithdrawRosterMemberAsync(500, new WithdrawRosterMemberRequest(leaderId, "Sinh viên bảo lưu học kỳ", 9999), Ct));

        // Positive: Withdrawing leader WITH active member2 as replacement succeeds atomically
        var result = await svc.WithdrawRosterMemberAsync(
            500, new WithdrawRosterMemberRequest(leaderId, "Sinh viên bảo lưu học kỳ", member2Id), Ct);
        Assert.Equal(leaderId, result.StudentUserId);
        Assert.Equal(member2Id, result.NewLeaderUserId);

        var oldLeaderRow = await db.TeamMembers.SingleAsync(m => m.UserId == leaderId, Ct);
        var newLeaderRow = await db.TeamMembers.SingleAsync(m => m.UserId == member2Id, Ct);
        Assert.NotNull(oldLeaderRow.LeftAt);
        Assert.False(oldLeaderRow.IsLeader);
        Assert.Null(newLeaderRow.LeftAt);
        Assert.True(newLeaderRow.IsLeader);

        Assert.Contains(audit.Entries, e => e.Action == "ROSTER_MEMBER_WITHDRAWN");
        Assert.True(await db.Notifications.AnyAsync(n => n.NotificationType == "TEAM_LEADER_TRANSFERRED_ON_WITHDRAWAL", Ct));
    }

    [Fact]
    public async Task Ticket3_ForceTransferByDepartment_RescuesLeaderlessTeamViaWorkflow()
    {
        var leaderlessTeam = new AIPMS.Application.Features.Teams.Models.TeamSnapshot(
            400, 1, "T-RESCUE", "Team Rescue", null, "LOCKED",
            [
                new AIPMS.Domain.Teams.TeamParticipant(32, "SV Thành Viên 1", 101, 1, true, false),
                new AIPMS.Domain.Teams.TeamParticipant(33, "SV Thành Viên 2", 101, 1, true, false)
            ],
            ["ACTIVE"]);
        var teamProxy = TeamRescueProxy.Create(leaderlessTeam, out var capture);
        var reqProxy = LeaderChangeReqRescueProxy.Create();
        var audit = new RecordingAudit();
        var staffUser = new FixedUser(11, [AppRoles.DepartmentStaff]);
        var supervisorAccess = new AIPMS.Application.Features.Supervisors.Services.SupervisorAccessService(
            staffUser, DirectProxy<AIPMS.Application.Features.Supervisors.Abstractions.ISupervisorProfileRepository>.Create());
        var publisher = DirectProxy<MediatR.IPublisher>.Create();
        var teamWorkflow = new AIPMS.Application.Features.Teams.Services.TeamWorkflow(
            teamProxy, DirectProxy<AIPMS.Application.Features.Teams.Abstractions.ITeamFormationPolicyProvider>.Create(),
            staffUser, audit, new FixedClock(), publisher);

        var workflow = new AIPMS.Application.Features.Teams.Services.TeamLeaderChangeWorkflow(
            teamProxy, reqProxy, staffUser, audit, new FixedClock(), supervisorAccess, publisher, teamWorkflow);

        var updated = await workflow.ForceTransferByDepartmentAsync(
            400, 32, "Khôi phục quyền Trưởng nhóm cho nhóm đang khuyết trưởng nhóm", Ct);

        Assert.Equal(0, capture.OldLeaderId);
        Assert.Equal(32, capture.NewLeaderId);
        Assert.Equal(32, updated.Members.Single(m => m.IsLeader).UserId);
        Assert.Contains(audit.Entries, e => e.Action == "TEAM_LEADER_FORCED");
    }

    // =========================================================================
    // TICKET 5: Cold ExtendDeadline, Cold ReuseFile, Individual Process Batch + Reopen
    // =========================================================================

    [Fact]
    public async Task Ticket5_Cold_ExtendDeadline_EnforcesLeadStaffReasonPeriodWindow_AndNotifies()
    {
        await using var db = CreateInMemoryDb();
        var storage = new MemoryStorage();
        SeedColdScenario(db, storage, out var staffId, out var studentId, out var pkgToken, out _, out _, out _, out _);
        var audit = new RecordingAudit();

        var studentSvc = CreateColdService(db, studentId, [AppRoles.Student], audit, storage);
        var leadSvc = CreateColdService(db, staffId, [AppRoles.DepartmentStaff], audit, storage);

        // Negative 1: Student cannot extend deadline -> 403
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            studentSvc.ExtendDeadline(500, new ExtendColdDeadlineRequest(new DateTimeOffset(Now.AddDays(10)), "Xin gia hạn nộp hồ sơ", pkgToken), Ct));

        // Negative 2: Reason < 10 chars -> ValidationException
        await Assert.ThrowsAsync<ValidationException>(() =>
            leadSvc.ExtendDeadline(500, new ExtendColdDeadlineRequest(new DateTimeOffset(Now.AddDays(10)), "ngắn", pkgToken), Ct));

        // Negative 3: New deadline beyond period.EndAt -> ValidationException
        await Assert.ThrowsAsync<ValidationException>(() =>
            leadSvc.ExtendDeadline(500, new ExtendColdDeadlineRequest(new DateTimeOffset(Now.AddDays(120)), "Gia hạn quá thời gian học kỳ", pkgToken), Ct));

        // Positive: Lead Staff extends OPEN Cold deadline within period window
        var updated = await leadSvc.ExtendDeadline(
            500, new ExtendColdDeadlineRequest(new DateTimeOffset(Now.AddDays(15)), "Gia hạn do điều chỉnh lịch bảo vệ cấp Khoa", pkgToken), Ct);
        Assert.Equal(Now.AddDays(15), updated.Deadline);
        Assert.Contains(audit.Entries, e => e.Action == "COLD_DEADLINE_EXTENDED");
        Assert.True(await db.Notifications.AnyAsync(n => n.NotificationType == "COLD_DEADLINE_EXTENDED", Ct));
    }

    [Fact]
    public async Task Ticket5_Cold_ReuseFile_CopiesReadyDeliverableAndGateEvidence_BlocksQuarantinedAndForeignScope()
    {
        await using var db = CreateInMemoryDb();
        var storage = new MemoryStorage();
        SeedColdScenario(db, storage, out _, out var leaderId, out _, out var coldSubId, out var subToken, out var readyDelivFileId, out var readyGateEvId);
        var audit = new RecordingAudit();
        var leaderSvc = CreateColdService(db, leaderId, [AppRoles.Student], audit, storage);

        // Positive 1: Reuse READY Deliverable PROJECT_FILE -> creates distinct private storage copy with verified SHA-256
        var afterDeliv = await leaderSvc.ReuseFile(
            coldSubId, new ReuseColdFileRequest("DELIVERABLE_FILE", readyDelivFileId, subToken), Ct);
        Assert.Single(afterDeliv.Files);
        Assert.Equal("srs-final.pdf", afterDeliv.Files[0].FileName);

        // Positive 2: Reuse READY GATE_EVIDENCE -> appends second file to draft
        var afterGate = await leaderSvc.ReuseFile(
            coldSubId, new ReuseColdFileRequest("GATE_EVIDENCE", readyGateEvId, afterDeliv.ConcurrencyToken), Ct);
        Assert.Equal(2, afterGate.Files.Count);
        Assert.Contains(afterGate.Files, f => f.FileName == "g3-report.pdf");
        Assert.Equal(2, audit.Entries.Count(e => e.Action == "COLD_FILE_REUSED"));

        // Negative 1: Quarantined source file -> 409 FILE_QUARANTINED
        var quarantinedFile = await db.Files.SingleAsync(f => f.Id == readyDelivFileId, Ct);
        quarantinedFile.ScanStatus = FileScanStatuses.Quarantined;
        await db.SaveChangesAsync(Ct);

        var qEx = await Assert.ThrowsAsync<ConflictException>(() =>
            leaderSvc.ReuseFile(coldSubId, new ReuseColdFileRequest("PROJECT_FILE", readyDelivFileId, afterGate.ConcurrencyToken), Ct));
        Assert.Equal(WorkflowErrorCodes.FileQuarantined, qEx.Code);

        // Negative 2: Non-leader trying to reuse into COMMON Cold checklist item -> 403 Forbidden
        var nonLeaderSvc = CreateColdService(db, 32, [AppRoles.Student], audit, storage);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            nonLeaderSvc.ReuseFile(coldSubId, new ReuseColdFileRequest("GATE_EVIDENCE", readyGateEvId, afterGate.ConcurrencyToken), Ct));
    }

    [Fact]
    public async Task Ticket5_IndividualProcessScoring_BatchSaveBatchFinalizeAndReopen_EnforcesLeadStaffAndResultLock()
    {
        await using var db = CreateInMemoryDb();
        SeedIndividualProcessScenario(db, out var staffId, out var adminId, out var primarySupId, out var gateId, out var student1Id, out var student2Id);
        var audit = new RecordingAudit();

        var supSvc = CreateProcessScoringService(db, primarySupId, [AppRoles.Lecturer], audit);
        var staffSvc = CreateProcessScoringService(db, staffId, [AppRoles.DepartmentStaff], audit);
        var adminSvc = CreateProcessScoringService(db, adminId, [AppRoles.Admin], audit);

        // Positive 1: BatchSaveDraftAsync saves both students in 1 call
        var saved = await supSvc.BatchSaveDraftAsync(500, gateId, new BatchUpsertIndividualProcessScoresRequest(
        [
            new BatchUpsertIndividualProcessScoreItem(student1Id, 8.5m, "Làm tốt module BE", null, null),
            new BatchUpsertIndividualProcessScoreItem(student2Id, 7.75m, "Làm tốt module FE", null, null)
        ]), Ct);
        Assert.Equal(2, saved.Count);
        Assert.All(saved, s => Assert.Equal("DRAFT", s.Status));

        // Positive 2: BatchFinalizeAsync finalizes both students in 1 call
        var finalized = await supSvc.BatchFinalizeAsync(500, gateId, new BatchFinalizeIndividualProcessScoresRequest([student1Id, student2Id]), Ct);
        Assert.Equal(2, finalized.Count);
        Assert.All(finalized, s => Assert.Equal("FINALIZED", s.Status));
        var s1Final = finalized.Single(s => s.StudentId == student1Id);

        // Negative 1: Supervisor cannot reopen finalized score -> 403
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            supSvc.ReopenAsync(500, gateId, student1Id, new ReopenIndividualProcessScoreRequest("GVHD tự mở lại điểm đã chốt", s1Final.ConcurrencyToken), Ct));

        // Negative 2: Admin without DEPARTMENT_STAFF cannot reopen -> 403 ADMIN_NOT_ACADEMIC_AUTHORITY
        var adminEx = await Assert.ThrowsAsync<ForbiddenException>(() =>
            adminSvc.ReopenAsync(500, gateId, student1Id, new ReopenIndividualProcessScoreRequest("Admin mở khóa học vụ trái thẩm quyền", s1Final.ConcurrencyToken), Ct));
        Assert.Equal(WorkflowErrorCodes.AdminNotAcademicAuthority, adminEx.Code);

        // Positive 3: Lead Staff reopens student1's finalized score before ProjectResult exists -> status DRAFT + notifies Primary Supervisor
        var reopened = await staffSvc.ReopenAsync(500, gateId, student1Id,
            new ReopenIndividualProcessScoreRequest("GVHD nhập nhầm điểm sinh viên 1, Khoa duyệt mở khóa chỉnh sửa", s1Final.ConcurrencyToken), Ct);
        Assert.Equal("DRAFT", reopened.Status);
        Assert.Null(reopened.FinalizedAt);
        Assert.Contains(audit.Entries, e => e.Action == "GATE_INDIVIDUAL_PROCESS_SCORE_REOPENED");
        Assert.True(await db.Notifications.AnyAsync(n => n.NotificationType == "GATE_INDIVIDUAL_PROCESS_SCORE_REOPENED", Ct));

        // Negative 3: Once ProjectResult exists, reopening student2's finalized score is blocked with 409 RESULT_ALREADY_EXISTS
        var s2Final = finalized.Single(s => s.StudentId == student2Id);
        db.Set<ProjectResult>().Add(new ProjectResult
        {
            Id = 9901,
            ProjectId = 500,
            FinalSubmissionId = 1,
            PublishedBy = staffId,
            PublishedAt = Now,
            SnapshotJson = "{}"
        });
        await db.SaveChangesAsync(Ct);

        var resultLockEx = await Assert.ThrowsAsync<ConflictException>(() =>
            staffSvc.ReopenAsync(500, gateId, student2Id,
                new ReopenIndividualProcessScoreRequest("Cố mở khóa điểm sau khi đã tổng hợp kết quả", s2Final.ConcurrencyToken), Ct));
        Assert.Equal(WorkflowErrorCodes.ResultAlreadyExists, resultLockEx.Code);
    }

    // =========================================================================
    // SEED HELPERS & TEST DOUBLES
    // =========================================================================

    private static AipmsDbContext CreateInMemoryDb() =>
        new(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("CoreWorkflowHardening_" + Guid.NewGuid().ToString("N"))
            .Options);

    private static void SeedTaskScenario(AipmsDbContext db, out long taskId, out long leaderId, out long assigneeId, out string token)
    {
        leaderId = 31;
        assigneeId = 32;
        taskId = 1001;
        var guid = Guid.NewGuid();
        token = guid.ToString("N");

        db.Roles.Add(new M.Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = Now });
        db.Users.AddRange(
            new M.User { Id = leaderId, Email = "leader@fpt.edu.vn", FullName = "Trưởng Nhóm", PasswordHash = "x", Status = "ACTIVE", RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = assigneeId, Email = "member@fpt.edu.vn", FullName = "Thành Viên", PasswordHash = "x", Status = "ACTIVE", RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = leaderId, RoleId = 3, AssignedAt = Now },
            new M.UserRole { UserId = assigneeId, RoleId = 3, AssignedAt = Now });

        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "ACTIVE", CreatedBy = leaderId, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 401, TeamId = 400, AcademicSemesterId = 1, UserId = leaderId, IsLeader = true, JoinedAt = Now },
            new M.TeamMember { Id = 402, TeamId = 400, AcademicSemesterId = 1, UserId = assigneeId, IsLeader = false, JoinedAt = Now });

        db.Projects.Add(new M.Project { Id = 500, TeamId = 400, Code = "PRJ-T1", Title = "Đồ án Task", Status = "ACTIVE", CreatedBy = leaderId, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.Milestones.Add(new M.Milestone { Id = 550, ProjectId = 500, Title = "Sprint 1", Status = "IN_PROGRESS", CreatedBy = leaderId, CreatedAt = Now, UpdatedAt = Now });
        db.Tasks.Add(new M.Task
        {
            Id = taskId, MilestoneId = 550, Title = "Xây dựng API kiểm duyệt", Status = "IN_PROGRESS", Priority = "HIGH",
            CreatedBy = leaderId, ConcurrencyToken = guid, CreatedAt = Now, UpdatedAt = Now
        });
        db.TaskAssignees.Add(new M.TaskAssignee { Id = 7001, TaskId = taskId, UserId = assigneeId, AssignedBy = leaderId, AssignedAt = Now });
        db.Files.Add(new M.File
        {
            Id = 8001, TaskId = taskId, OriginalFileName = "task-evidence.pdf", StoragePath = "task-evidence.pdf",
            MimeType = "application/pdf", FileSizeBytes = 1024, ScanStatus = "READY", UploadedBy = assigneeId, CreatedAt = Now, UpdatedAt = Now
        });
        db.SaveChanges();
    }

    private static void SeedReviewGateScenario(
        AipmsDbContext db,
        out long staffLeadId, out long staffOtherId,
        out long rev1Id, out long rev2Id, out long rev3Id, out long primarySupId)
    {
        staffLeadId = 11;
        staffOtherId = 12;
        rev1Id = 21;
        rev2Id = 22;
        rev3Id = 23;
        primarySupId = 24;

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.AddRange(
            new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now },
            new M.Department { Id = 20, OrganizationId = 1, Code = "MKT", Name = "Khoa MKT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "KTPM", IsActive = true, CreatedAt = Now, UpdatedAt = Now });

        db.Roles.AddRange(
            new M.Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = Now },
            new M.Role { Id = 2, Code = AppRoles.Lecturer, Name = "Lecturer", CreatedAt = Now },
            new M.Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = Now });

        db.Users.AddRange(
            new M.User { Id = staffLeadId, Email = "lead@fpt.edu.vn", FullName = "NV Khoa CNTT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = staffOtherId, Email = "other@fpt.edu.vn", FullName = "NV Khoa MKT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 20, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = rev1Id, Email = "rev1@fpt.edu.vn", FullName = "GV PB 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = rev2Id, Email = "rev2@fpt.edu.vn", FullName = "GV PB 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = rev3Id, Email = "rev3@fpt.edu.vn", FullName = "GV PB 3", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = primarySupId, Email = "sup@fpt.edu.vn", FullName = "GVHD Chính", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 31, Email = "leader@fpt.edu.vn", FullName = "Trưởng Nhóm", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });

        db.UserRoles.AddRange(
            new M.UserRole { UserId = staffLeadId, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = staffOtherId, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = rev1Id, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = rev2Id, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = rev3Id, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = primarySupId, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 31, RoleId = 3, AssignedAt = Now });

        db.SupervisorProfiles.Add(new M.SupervisorProfile { Id = 240, UserId = primarySupId, IsAvailable = true });
        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "EX26", Name = "Thực thi", PeriodType = "EXECUTION", Status = "ACTIVE", StartAt = Now.AddDays(-10), EndAt = Now.AddDays(60), CreatedAt = Now, UpdatedAt = Now });
        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = 31, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.Add(new M.TeamMember { Id = 401, TeamId = 400, AcademicSemesterId = 1, UserId = 31, IsLeader = true, JoinedAt = Now });
        db.Projects.Add(new M.Project { Id = 500, TeamId = 400, Code = "PRJ-G", Title = "Đồ án Gate", Status = "ACTIVE", CreatedBy = 31, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.ProjectMajors.Add(new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 });
        db.SupervisorAssignments.Add(new M.SupervisorAssignment { Id = 520, ProjectId = 500, SupervisorProfileId = 240, IsPrimary = true, AssignmentType = "PRIMARY", AssignedAt = Now });
        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 510, ProjectId = 500, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = 31, SubmittedAt = Now,
            SnapshotJson = """{"Scope":{"ProjectMode":"SINGLE_MAJOR","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":5,"Responsibility":"SE"}]},"DepartmentIds":[10],"MajorDepartmentIds":{"101":10}}"""
        });

        db.ProjectGateInstances.AddRange(
            new ProjectGateInstance
            {
                Id = 601, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1,
                Title = "Gate 1", Objective = "Proposal", Status = "PASSED", ReviewEligibility = "READY",
                Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
            },
            new ProjectGateInstance
            {
                Id = 602, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G2", Sequence = 2,
                Title = "Gate 2", Objective = "MVP", Status = "PLANNED", ReviewEligibility = "READY",
                Required = true, WindowStart = Now.AddDays(-2), WindowEnd = Now.AddDays(5),
                SubmissionDueAt = Now.AddDays(3), ReviewWindowEndAt = Now.AddDays(4), RevisionDueAt = Now.AddDays(5),
                CreatedAt = Now, ConcurrencyToken = Guid.NewGuid(),
                Requirements = [new ProjectGateRequirement { Id = 701, GateInstanceId = 602, Code = "DOC_SE", Title = "Báo cáo G2", Type = "FILE", Scope = "COMMON", Required = true, VerificationStatus = "PENDING" }]
            });

        db.GateReviewerAssignments.AddRange(
            new GateReviewerAssignment { Id = 801, GateInstanceId = 601, ReviewerId = rev1Id, Scope = "COMMON", Status = "DECIDED", LatestDecision = "PASSED", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
            new GateReviewerAssignment { Id = 802, GateInstanceId = 601, ReviewerId = rev2Id, Scope = "COMMON", Status = "DECIDED", LatestDecision = "PASSED", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
            new GateReviewerAssignment { Id = 803, GateInstanceId = 602, ReviewerId = rev1Id, Scope = "COMMON", Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
            new GateReviewerAssignment { Id = 804, GateInstanceId = 602, ReviewerId = rev2Id, Scope = "COMMON", Status = "PENDING_REVIEW", CreatedAt = Now, ConcurrencyToken = Guid.NewGuid() });
        db.SaveChanges();
    }

    private static void SeedChecklistWithdrawScenario(AipmsDbContext db, out long staffId, out long leaderId, out long member2Id)
    {
        staffId = 11;
        leaderId = 31;
        member2Id = 32;

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "KTPM", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Roles.AddRange(
            new M.Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = Now },
            new M.Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = Now });
        db.Users.AddRange(
            new M.User { Id = staffId, Email = "staff@fpt.edu.vn", FullName = "NV Khoa", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = leaderId, Email = "leader@fpt.edu.vn", FullName = "Trưởng Nhóm", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = member2Id, Email = "member2@fpt.edu.vn", FullName = "Thành Viên 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = staffId, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = leaderId, RoleId = 3, AssignedAt = Now },
            new M.UserRole { UserId = member2Id, RoleId = 3, AssignedAt = Now });
        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = leaderId, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 401, TeamId = 400, AcademicSemesterId = 1, UserId = leaderId, IsLeader = true, JoinedAt = Now },
            new M.TeamMember { Id = 402, TeamId = 400, AcademicSemesterId = 1, UserId = member2Id, IsLeader = false, JoinedAt = Now });
        db.Projects.Add(new M.Project { Id = 500, TeamId = 400, Code = "PRJ-W", Title = "Đồ án Rút học", Status = "ACTIVE", CreatedBy = leaderId, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.ProjectMajors.Add(new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 });
        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 510, ProjectId = 500, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = leaderId, SubmittedAt = Now,
            SnapshotJson = """{"Scope":{"ProjectMode":"SINGLE_MAJOR","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":5,"Responsibility":"SE"}]},"DepartmentIds":[10],"MajorDepartmentIds":{"101":10}}"""
        });
        db.SaveChanges();
    }

    private static void SeedColdScenario(
        AipmsDbContext db, MemoryStorage storage,
        out long staffId, out long leaderId, out string pkgToken,
        out long coldSubId, out string subToken, out long delivFileId, out long gateEvId)
    {
        staffId = 11;
        leaderId = 31;
        var member2Id = 32L;
        coldSubId = 9001;
        delivFileId = 8001;
        gateEvId = 8501;

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "KTPM", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Roles.AddRange(
            new M.Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = Now },
            new M.Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = Now });
        db.Users.AddRange(
            new M.User { Id = staffId, Email = "staff@fpt.edu.vn", FullName = "NV Khoa", PasswordHash = "x", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = leaderId, Email = "leader@fpt.edu.vn", FullName = "Trưởng Nhóm", PasswordHash = "x", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = member2Id, Email = "member2@fpt.edu.vn", FullName = "Thành Viên 2", PasswordHash = "x", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = staffId, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = leaderId, RoleId = 3, AssignedAt = Now },
            new M.UserRole { UserId = member2Id, RoleId = 3, AssignedAt = Now });

        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.ProjectPeriods.Add(new M.ProjectPeriod { Id = 50, AcademicSemesterId = 1, Code = "EV26", Name = "Đánh giá", PeriodType = "EVALUATION", Status = "ACTIVE", StartAt = Now.AddDays(-10), EndAt = Now.AddDays(40), CreatedAt = Now, UpdatedAt = Now });
        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = leaderId, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 401, TeamId = 400, AcademicSemesterId = 1, UserId = leaderId, IsLeader = true, JoinedAt = Now },
            new M.TeamMember { Id = 402, TeamId = 400, AcademicSemesterId = 1, UserId = member2Id, IsLeader = false, JoinedAt = Now });
        db.Projects.Add(new M.Project { Id = 500, TeamId = 400, Code = "PRJ-COLD", Title = "Đồ án Cold", Status = "ACTIVE", CreatedBy = leaderId, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.ProjectMajors.Add(new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 });

        var snapJson = """{"OrganizationId":1,"Scope":{"ProjectMode":"SINGLE_MAJOR","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":5,"Responsibility":"SE"}]},"DepartmentIds":[10],"MajorDepartmentIds":{"101":10},"Members":[{"UserId":31,"MajorId":101},{"UserId":32,"MajorId":101}]}""";
        var pkgGuid = Guid.NewGuid();
        pkgToken = pkgGuid.ToString("N");
        var subGuid = Guid.NewGuid();
        subToken = subGuid.ToString("N");

        var pkg = new ColdPackage
        {
            Id = 700, ProjectId = 500, ProjectPeriodId = 50, Status = "OPEN",
            Deadline = Now.AddDays(5), CreatedBy = staffId, CreatedAt = Now.AddDays(-1),
            RegistrationSnapshotJson = snapJson, ConcurrencyToken = pkgGuid
        };
        db.Set<ColdPackage>().Add(pkg);
        db.Set<ColdChecklistItem>().Add(new ColdChecklistItem
        {
            Id = 710, PackageId = 700, TemplateId = 1, TemplateVersion = 1, Scope = "COMMON",
            ReportType = "FINAL_DOC", Name = "Báo cáo tổng kết", Required = true
        });
        db.Set<ColdSubmission>().Add(new ColdSubmission
        {
            Id = coldSubId, ChecklistItemId = 710, Version = 1, Status = "DRAFT",
            CreatedBy = leaderId, CreatedAt = Now, ConcurrencyToken = subGuid
        });

        var delivBytes = "%PDF-1.7\nSRS Final"u8.ToArray();
        var delivSha = Convert.ToHexString(SHA256.HashData(delivBytes)).ToLowerInvariant();
        storage.Put("src-deliv-key", delivBytes);
        var deliv = new M.Deliverable { Id = 6001, ProjectId = 500, Title = "SRS", Status = "ACCEPTED", EvidenceScope = "COMMON", CreatedBy = leaderId, CreatedAt = Now, UpdatedAt = Now };
        var delivVer = new M.DeliverableVersion { Id = 6010, DeliverableId = 6001, Deliverable = deliv, VersionNumber = 1, SubmittedBy = leaderId, Status = "ACCEPTED", SubmittedAt = Now };
        db.Deliverables.Add(deliv);
        db.DeliverableVersions.Add(delivVer);
        db.Files.Add(new M.File
        {
            Id = delivFileId, UploadedBy = leaderId, DeliverableVersionId = 6010, DeliverableVersion = delivVer,
            OriginalFileName = "srs-final.pdf", MimeType = "application/pdf", FileSizeBytes = delivBytes.Length,
            ChecksumSha256 = delivSha, StoragePath = "src-deliv-key", ScanStatus = FileScanStatuses.Ready,
            CreatedAt = Now, UpdatedAt = Now
        });

        var gateBytes = "%PDF-1.7\nG3 Report"u8.ToArray();
        var gateSha = Convert.ToHexString(SHA256.HashData(gateBytes)).ToLowerInvariant();
        storage.Put("src-gate-key", gateBytes);
        var gate = new ProjectGateInstance
        {
            Id = 603, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G3", Sequence = 3,
            Title = "Gate 3", Objective = "Pre-Defense", Status = "PASSED", ReviewEligibility = "READY",
            Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
        };
        var gateReq = new ProjectGateRequirement
        {
            Id = 703, GateInstanceId = 603, GateInstance = gate, Code = "G3_DOC", Title = "Báo cáo G3",
            Type = "FILE", Scope = "COMMON", Required = true, VerificationStatus = "ACCEPTED"
        };
        db.ProjectGateInstances.Add(gate);
        db.ProjectGateRequirements.Add(gateReq);
        db.GateEvidence.Add(new GateEvidence
        {
            Id = gateEvId, ProjectId = 500, RequirementId = 703, Requirement = gateReq, Version = 1,
            ArtifactName = "g3-report.pdf", ContentType = "application/pdf", SizeBytes = gateBytes.Length,
            Sha256 = gateSha, StorageKey = "src-gate-key", ScanStatus = FileScanStatuses.Ready,
            SubmittedBy = leaderId, SubmittedAt = Now
        });

        db.SaveChanges();
    }

    private static void SeedIndividualProcessScenario(
        AipmsDbContext db,
        out long staffId, out long adminId, out long primarySupId, out long gateId, out long student1Id, out long student2Id)
    {
        staffId = 11;
        adminId = 1;
        primarySupId = 24;
        gateId = 601;
        student1Id = 31;
        student2Id = 32;

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "Khoa CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "KTPM", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Roles.AddRange(
            new M.Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = Now },
            new M.Role { Id = 2, Code = AppRoles.Lecturer, Name = "Lecturer", CreatedAt = Now },
            new M.Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = Now },
            new M.Role { Id = 4, Code = AppRoles.Admin, Name = "Admin", CreatedAt = Now });
        db.Users.AddRange(
            new M.User { Id = adminId, Email = "admin@fpt.edu.vn", FullName = "Admin", PasswordHash = "x", Status = "ACTIVE", RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = staffId, Email = "staff@fpt.edu.vn", FullName = "NV Khoa", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = primarySupId, Email = "sup@fpt.edu.vn", FullName = "GVHD Chính", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = student1Id, Email = "sv1@fpt.edu.vn", FullName = "SV 1", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = student2Id, Email = "sv2@fpt.edu.vn", FullName = "SV 2", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.UserRoles.AddRange(
            new M.UserRole { UserId = adminId, RoleId = 4, AssignedAt = Now },
            new M.UserRole { UserId = staffId, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = primarySupId, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = student1Id, RoleId = 3, AssignedAt = Now },
            new M.UserRole { UserId = student2Id, RoleId = 3, AssignedAt = Now });
        db.SupervisorProfiles.Add(new M.SupervisorProfile { Id = 240, UserId = primarySupId, IsAvailable = true });
        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = student1Id, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 401, TeamId = 400, AcademicSemesterId = 1, UserId = student1Id, IsLeader = true, JoinedAt = Now },
            new M.TeamMember { Id = 402, TeamId = 400, AcademicSemesterId = 1, UserId = student2Id, IsLeader = false, JoinedAt = Now });
        db.Projects.Add(new M.Project { Id = 500, TeamId = 400, Code = "PRJ-PROC", Title = "Đồ án 20%", Status = "ACTIVE", CreatedBy = student1Id, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });
        db.ProjectMajors.Add(new M.ProjectMajor { Id = 501, ProjectId = 500, MajorId = 101 });
        db.SupervisorAssignments.Add(new M.SupervisorAssignment { Id = 520, ProjectId = 500, SupervisorProfileId = 240, IsPrimary = true, AssignmentType = "PRIMARY", AssignedAt = Now });
        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 510, ProjectId = 500, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = student1Id, SubmittedAt = Now,
            SnapshotJson = """{"Scope":{"ProjectMode":"SINGLE_MAJOR","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":5,"Responsibility":"SE"}]},"DepartmentIds":[10],"MajorDepartmentIds":{"101":10}}"""
        });
        db.ProjectGateInstances.Add(new ProjectGateInstance
        {
            Id = gateId, ProjectId = 500, TemplateId = 1, TemplateVersion = 1, Code = "G1", Sequence = 1,
            Title = "Gate 1", Objective = "Proposal", Status = "PASSED", ReviewEligibility = "READY",
            Required = true, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid()
        });
        db.SaveChanges();
    }

    private static ReviewGateService CreateReviewGateService(
        AipmsDbContext db, long actorId, IReadOnlyCollection<string> roles, IAuditTrail audit, IFileStorage storage) =>
        new(db, new FixedUser(actorId, roles), DirectProxy<IProjectRepository>.Create(), audit, new FixedClock(), storage, null!, new SafeScanner(), null!, null!);

    private static ColdSubmissionService CreateColdService(
        AipmsDbContext db, long actorId, IReadOnlyCollection<string> roles, IAuditTrail audit, IFileStorage storage) =>
        new(db, EvalDraftProxy.Create(db), DirectProxy<IDeliverableRepository>.Create(), new FixedUser(actorId, roles),
            storage, audit, new FixedClock(), NullLogger<ColdSubmissionService>.Instance, new SafeScanner(), null!);

    private static IndividualProcessScoringService CreateProcessScoringService(
        AipmsDbContext db, long actorId, IReadOnlyCollection<string> roles, IAuditTrail audit) =>
        new(db, EvalDraftProxy.Create(db), new FixedUser(actorId, roles), audit, new FixedClock());

    private sealed class FixedUser(long id, IReadOnlyCollection<string> roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => $"u{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => roles;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private sealed class RecordingAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) { Entries.Add(entry); return Task.CompletedTask; }
    }

    private sealed class SafeScanner : IFileSecurityScanner
    {
        public string ProviderName => "TEST";
        public Task<FileScanResult> ScanAsync(Stream content, string fileName, string contentType, CancellationToken ct = default) =>
            Task.FromResult(FileScanResult.Safe("TEST"));
    }

    private sealed class MemoryStorage : IFileStorage
    {
        private readonly Dictionary<string, byte[]> _blobs = new();
        public void Put(string key, byte[] bytes) => _blobs[key] = bytes;
        public async Task WriteAsync(string key, Stream content, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            _blobs[key] = ms.ToArray();
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) =>
            _blobs.TryGetValue(key, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
                : throw new FileNotFoundException(key);
        public Task DeleteAsync(string key, CancellationToken ct = default) { _blobs.Remove(key); return Task.CompletedTask; }
    }

    private sealed class AlwaysAllowProjectAccess : IProjectAccessService
    {
        public Task<bool> CanAccessAsync(long userId, long projectId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private class DirectProxy<TInterface> : DispatchProxy where TInterface : class
    {
        public static TInterface Create() => DispatchProxy.Create<TInterface, DirectProxy<TInterface>>();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "InTransactionAsync" && args is [Delegate action, CancellationToken ct, ..])
                return action.DynamicInvoke(ct);
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private class EvalDraftProxy : DispatchProxy
    {
        private AipmsDbContext _db = null!;

        public static IEvaluationDraftRepository Create(AipmsDbContext db)
        {
            var proxy = DispatchProxy.Create<IEvaluationDraftRepository, EvalDraftProxy>();
            ((EvalDraftProxy)(object)proxy)._db = db;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IEvaluationDraftRepository.InTransactionAsync) when args is [Delegate action, ..] => action.DynamicInvoke(),
            nameof(IEvaluationDraftRepository.LockProjectAsync) => Task.CompletedTask,
            nameof(IEvaluationDraftRepository.GetActorAsync) when args is [long userId, CancellationToken ct] => GetActorAsync(userId, ct),
            nameof(IEvaluationDraftRepository.GetProjectAsync) when args is [long projectId, CancellationToken ct] => GetProjectAsync(projectId, ct),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };

        private async Task<EvaluationActor?> GetActorAsync(long userId, CancellationToken ct)
        {
            var u = await _db.Users.AsNoTracking().Where(x => x.Id == userId && x.Status == "ACTIVE")
                .Select(x => new
                {
                    x.Id,
                    x.DepartmentId,
                    IsAdmin = x.UserRoleUsers.Any(r => r.Role.Code == AppRoles.Admin),
                    IsStaff = x.UserRoleUsers.Any(r => r.Role.Code == AppRoles.DepartmentStaff),
                    IsLecturer = x.UserRoleUsers.Any(r => r.Role.Code == AppRoles.Lecturer)
                }).SingleOrDefaultAsync(ct);
            return u is null ? null : new EvaluationActor(u.Id, u.DepartmentId, u.IsAdmin, u.IsStaff, u.IsLecturer);
        }

        private async Task<EvaluationProject?> GetProjectAsync(long projectId, CancellationToken ct)
        {
            var p = await _db.Projects.AsNoTracking().Where(x => x.Id == projectId)
                .Select(x => new { x.Id, x.Status })
                .SingleOrDefaultAsync(ct);
            return p is null ? null : new EvaluationProject(p.Id, 1, 1, p.Status, true, [10], 10, "FROZEN_SNAPSHOT");
        }
    }

    private sealed class TransferCapture
    {
        public long OldLeaderId { get; set; } = -1;
        public long NewLeaderId { get; set; } = -1;
    }

    private class TeamRescueProxy : DispatchProxy
    {
        private AIPMS.Application.Features.Teams.Models.TeamSnapshot _team = null!;
        private TransferCapture _capture = null!;

        public static AIPMS.Application.Features.Teams.Abstractions.ITeamRepository Create(
            AIPMS.Application.Features.Teams.Models.TeamSnapshot initial, out TransferCapture capture)
        {
            var proxy = DispatchProxy.Create<AIPMS.Application.Features.Teams.Abstractions.ITeamRepository, TeamRescueProxy>();
            var impl = (TeamRescueProxy)(object)proxy;
            impl._team = initial;
            impl._capture = capture = new TransferCapture();
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "InTransactionAsync" when args is [Delegate action, CancellationToken ct, ..] => action.DynamicInvoke(ct),
            "LockTeamAsync" => Task.CompletedTask,
            "GetAsync" => Task.FromResult<AIPMS.Application.Features.Teams.Models.TeamSnapshot?>(_team),
            "GetStaffActorScopeAsync" => Task.FromResult((true, false, (long?)10)),
            "GetTeamLeadDepartmentIdAsync" => Task.FromResult<long?>(10),
            "CanUserViewTeamAsync" => Task.FromResult(true),
            "GetOpenWindowAsync" => Task.FromResult<AIPMS.Application.Features.Teams.Models.TeamRegistrationWindow?>(null),
            "GetQualificationEligibilityAsync" => Task.FromResult(new AIPMS.Application.Features.Teams.Models.StudentQualificationEligibility(false, true, "NOT_REQUIRED", null, null)),
            "TransferLeaderAsync" when args is [long, long oldLeaderId, long newLeaderId, DateTime, CancellationToken] => Transfer(oldLeaderId, newLeaderId),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };

        private Task Transfer(long oldLeaderId, long newLeaderId)
        {
            _capture.OldLeaderId = oldLeaderId;
            _capture.NewLeaderId = newLeaderId;
            _team = _team with { Members = _team.Members.Select(m => m with { IsLeader = m.UserId == newLeaderId }).ToArray() };
            return Task.CompletedTask;
        }
    }

    private class LeaderChangeReqRescueProxy : DispatchProxy
    {
        public static AIPMS.Application.Features.Teams.Abstractions.ITeamLeaderChangeRequestRepository Create() =>
            DispatchProxy.Create<AIPMS.Application.Features.Teams.Abstractions.ITeamLeaderChangeRequestRepository, LeaderChangeReqRescueProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "InTransactionAsync" when args is [Delegate action, CancellationToken ct, ..] => action.DynamicInvoke(ct),
            "LockTeamAsync" => Task.CompletedTask,
            "CancelPendingByTeamAsync" => Task.FromResult(0),
            "GetContextAsync" => Task.FromResult<AIPMS.Application.Features.Teams.Models.TeamLeaderChangeContext?>(
                new AIPMS.Application.Features.Teams.Models.TeamLeaderChangeContext(400, 500, 0, 32, null, null, null, "ACTIVE")),
            "NotifyForceLeaderChangedAsync" => Task.CompletedTask,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }
}
