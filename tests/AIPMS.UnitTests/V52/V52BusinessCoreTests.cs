using System.Reflection;
using Task = System.Threading.Tasks.Task;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.Models;
using AIPMS.Application.Features.PeerEvaluations;
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.V52;
using AIPMS.Application.Features.V52.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using AIPMS.Infrastructure.Services.V52;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace AIPMS.UnitTests.V52;

public sealed class V52BusinessCoreTests
{
    private static readonly DateTime NowUtc = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    // ─── Baseline V5.2 Contracts ──────────────────────────────────────────────

    [Fact]
    public async Task FapResultSyncAdapter_ReturnsNotConnectedWithConfiguredUrl()
    {
        var adapter = new FapResultSyncAdapter();
        var dto = await adapter.GetProjectExternalResultAsync(42, "https://fap.fpt.edu.vn");
        Assert.Equal(42, dto.ProjectId);
        Assert.Equal("FAP", dto.Provider);
        Assert.Equal("NOT_CONNECTED", dto.ConnectionStatus);
        Assert.Equal("https://fap.fpt.edu.vn", dto.FapPortalUrl);
        Assert.Null(dto.LastSyncedAt);
    }

    [Fact]
    public void DeliverableReviewAnalyzer_UsesNeutralV52Labels_NeverPassOrReady()
    {
        var criteria = new[]
        {
            new ReviewCriterionSource(1, null, "Kiến trúc", "Sơ đồ hệ thống"),
            new ReviewCriterionSource(2, null, "Kiểm thử", "Kịch bản kiểm thử")
        };

        var fallback = DeliverableReviewAnalyzer.Fallback(criteria, "Báo cáo mô tả phần kiến trúc.");
        Assert.DoesNotContain(fallback.Criteria, c => c.Status is "PASS" or "READY" or "PARTIAL" or "MISSING");
        Assert.Equal("NEEDS_REVIEW", fallback.Criteria[0].Status);
        Assert.Equal("NOT_FOUND", fallback.Criteria[1].Status);
    }

    [Fact]
    public void WorkflowErrorCodes_ContainsAllV52ErrorCodes()
    {
        Assert.Equal("FEATURE_DECOMMISSIONED_V5", WorkflowErrorCodes.FeatureDecommissionedV5);
        Assert.Equal("MAJOR_QUOTA_FULL", WorkflowErrorCodes.MajorQuotaFull);
        Assert.Equal("PEER_VOTING_REQUIRED", WorkflowErrorCodes.PeerVotingRequired);
        Assert.Equal("MENTOR_MKT_REVIEW_REQUIRED", WorkflowErrorCodes.MentorMktReviewRequired);
        Assert.Equal("DEFENSE_NOT_ELIGIBLE", WorkflowErrorCodes.DefenseNotEligible);
        Assert.Equal("BOX_VOTING_SUM_INVALID", WorkflowErrorCodes.BoxVotingSumInvalid);
        Assert.Equal("LOW_RATING_COMMENT_REQUIRED", WorkflowErrorCodes.LowRatingCommentRequired);
    }

    // ─── 1. PeerEvaluationService (Champion Box Voting & 3 Anti-Deadlock Valves) ─

    [Fact]
    public async Task PeerEvaluation_OpenMilestone4_ValidBoxVoting_SucceedsAndBuildsSummary()
    {
        await using var db = CreateSeededDb();
        var staffSvc = CreatePeerService(db, actorId: 11, roles: [AppRoles.DepartmentStaff], isStaff: true);
        var round = await staffSvc.OpenMilestone4Round(500, default);

        Assert.Equal("OPEN", round.Status);
        Assert.Equal("BOX_CONSTANT_SUM_100", round.VotingMode);

        // Student 31 saves & submits valid 100-point Box Voting with 1 Champion
        var s31Svc = CreatePeerService(db, actorId: 31, roles: [AppRoles.Student]);
        var saved = await s31Svc.Save(500, round.Id, new SavePeerEvaluationRequest(null,
            [
                new PeerRatingInput(32, 5, "Đóng góp rất tốt kiến trúc hệ thống.", AllocationPoints: 60, IsChampionVote: true),
                new PeerRatingInput(33, 4, "Hoàn thành đúng hạn phần marketing.", AllocationPoints: 40, IsChampionVote: false)
            ]), default);

        var submitted = await s31Svc.Submit(500, round.Id, new PeerTokenRequest(saved.ConcurrencyToken), default);
        Assert.Equal("SUBMITTED", submitted.Status);
        Assert.Equal(100, submitted.Items.Sum(i => i.AllocationPoints ?? 0));
        Assert.Single(submitted.Items, i => i.IsChampionVote);

        // Summary returns 2-column system metrics + box voting points
        var summary = await staffSvc.Summary(500, round.Id, default);
        Assert.Equal(3, summary.Members.Count);
        Assert.Equal(60m, summary.Members.Single(m => m.UserId == 32).BoxVoting.AvgAllocationPoints);
        Assert.Equal(1, summary.Members.Single(m => m.UserId == 32).BoxVoting.ChampionVotesReceived);
    }

    [Fact]
    public async Task PeerEvaluation_BoxVoting_InvalidSumOrChampions_ThrowsBoxVotingSumInvalid()
    {
        await using var db = CreateSeededDb();
        var staffSvc = CreatePeerService(db, actorId: 11, roles: [AppRoles.DepartmentStaff], isStaff: true);
        var round = await staffSvc.OpenMilestone4Round(500, default);

        var s31Svc = CreatePeerService(db, actorId: 31, roles: [AppRoles.Student]);

        // Sum = 80 != 100
        var ex1 = await Assert.ThrowsAsync<AIPMS.Domain.Exceptions.DomainException>(() => s31Svc.Save(500, round.Id, new SavePeerEvaluationRequest(null,
            [
                new PeerRatingInput(32, 4, "Good work", AllocationPoints: 50, IsChampionVote: true),
                new PeerRatingInput(33, 4, "Good work", AllocationPoints: 30, IsChampionVote: false)
            ]), default));
        Assert.Equal(WorkflowErrorCodes.BoxVotingSumInvalid, ex1.Code);

        // Sum = 100 but 0 Champions
        var ex2 = await Assert.ThrowsAsync<AIPMS.Domain.Exceptions.DomainException>(() => s31Svc.Save(500, round.Id, new SavePeerEvaluationRequest(null,
            [
                new PeerRatingInput(32, 4, "Good work", AllocationPoints: 50, IsChampionVote: false),
                new PeerRatingInput(33, 4, "Good work", AllocationPoints: 50, IsChampionVote: false)
            ]), default));
        Assert.Equal(WorkflowErrorCodes.BoxVotingSumInvalid, ex2.Code);
    }

    [Fact]
    public async Task PeerEvaluation_BoxVoting_LowPointsWithout30CharComment_ThrowsLowRatingCommentRequired()
    {
        await using var db = CreateSeededDb();
        var staffSvc = CreatePeerService(db, actorId: 11, roles: [AppRoles.DepartmentStaff], isStaff: true);
        var round = await staffSvc.OpenMilestone4Round(500, default);

        // N = 3 => floor(70 / 2) = 35. Giving 20 pts with a short comment (< 30 chars) must fail.
        var s31Svc = CreatePeerService(db, actorId: 31, roles: [AppRoles.Student]);
        var ex = await Assert.ThrowsAsync<AIPMS.Domain.Exceptions.DomainException>(() => s31Svc.Save(500, round.Id, new SavePeerEvaluationRequest(null,
            [
                new PeerRatingInput(32, 5, "Champion contribution", AllocationPoints: 80, IsChampionVote: true),
                new PeerRatingInput(33, 2, "Quá ngắn", AllocationPoints: 20, IsChampionVote: false)
            ]), default));
        Assert.Equal(WorkflowErrorCodes.LowRatingCommentRequired, ex.Code);
    }

    [Fact]
    public async Task PeerEvaluation_AntiDeadlock_AutoExemptForSingleStudent_AndOverrideClose()
    {
        // Valve 1: < 2 active students => auto EXEMPT
        await using var dbSolo = CreateSeededDb(soloStudent: true);
        var staffSolo = CreatePeerService(dbSolo, actorId: 11, roles: [AppRoles.DepartmentStaff], isStaff: true);
        var exemptRound = await staffSolo.OpenMilestone4Round(500, default);
        Assert.Equal("EXEMPT", exemptRound.Status);

        // Valve 3: OverrideClose transitions OPEN -> CLOSED_BY_OVERRIDE
        await using var dbTeam = CreateSeededDb();
        var staffTeam = CreatePeerService(dbTeam, actorId: 11, roles: [AppRoles.DepartmentStaff], isStaff: true);
        var openRound = await staffTeam.OpenMilestone4Round(500, default);
        var overridden = await staffTeam.OverrideClose(500, openRound.Id,
            new OverrideClosePeerRoundRequest(openRound.ConcurrencyToken, "Quá hạn nộp phiếu đánh giá chéo Mốc 4, GVHD/Khoa xác nhận thay."), default);
        Assert.Equal("CLOSED_BY_OVERRIDE", overridden.Status);
    }

    // ─── 2. ProjectChecklistService.PreDefenseLock (Box Voting Gate + Mentor MKT Loop + EduNext) ─

    [Fact]
    public async Task PreDefenseLock_BlocksWhenBoxVotingOpen_ThenRunsMentorMktLoopAndEduNextReceipt()
    {
        await using var db = CreateSeededDb();
        // Seed an OPEN Milestone 4 peer round
        var peerRound = new PeerRound
        {
            Id = 700, ProjectId = 500, Title = "M4 Box Voting", Status = "OPEN",
            TriggerStage = "MILESTONE_4", VotingMode = "BOX_CONSTANT_SUM_100",
            CreatedBy = 11, PrimaryAssignmentId = 251, OpensAt = NowUtc.AddDays(-1), ClosesAt = NowUtc.AddDays(5), CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid()
        };
        db.Set<PeerRound>().Add(peerRound);

        // Seed an OPEN final submission draft with 1 item
        var draft = new FinalSubmissionDraft
        {
            Id = 800, ProjectId = 500, ProjectPeriodId = 1, LockWorkflowStatus = "OPEN", SubmissionCycle = 0,
            CreatedBy = 31, CreatedAt = NowUtc, UpdatedBy = 31, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid()
        };
        db.Set<FinalSubmissionDraft>().Add(draft);
        db.Set<FinalSubmissionDraftItem>().Add(new FinalSubmissionDraftItem
        {
            DraftId = 800, DeliverableVersionId = 1
        });
        await db.SaveChangesAsync();

        var leaderSvc = CreateChecklistService(db, actorId: 31, roles: [AppRoles.Student]);

        // 1. Blocked with 409 PEER_VOTING_REQUIRED while Box Voting is OPEN
        var exPeer = await Assert.ThrowsAsync<ConflictException>(() =>
            leaderSvc.RequestFinalLockAsync(500, null, default));
        Assert.Equal(WorkflowErrorCodes.PeerVotingRequired, exPeer.Code);

        // 2. Close Box Voting => RequestFinalLockAsync routes to PENDING_MENTOR_CHECK because Discipline Mentor 26 is active
        peerRound.Status = "CLOSED";
        peerRound.ClosedAt = NowUtc;
        await db.SaveChangesAsync();

        var afterReq = await leaderSvc.RequestFinalLockAsync(500, null, default);
        Assert.Equal("PENDING_MENTOR_CHECK", afterReq.LockWorkflowStatus);
        Assert.Equal(1, afterReq.SubmissionCycle);

        // 3. Primary Supervisor (25) blocked from LOCK while PENDING_MENTOR_CHECK (409 MENTOR_MKT_REVIEW_REQUIRED)
        var primarySvc = CreateChecklistService(db, actorId: 25, roles: [AppRoles.Lecturer]);
        var exMentor = await Assert.ThrowsAsync<ConflictException>(() =>
            primarySvc.SupervisorDecideFinalLockAsync(500, new SupervisorFinalLockDecisionRequest("LOCK", "OK"), default));
        Assert.Equal(WorkflowErrorCodes.MentorMktReviewRequired, exMentor.Code);

        // 4. Mentor MKT (26) approves => transitions to PENDING_SUPERVISOR_LOCK (ready for Primary Supervisor)
        var mentorSvc = CreateChecklistService(db, actorId: 26, roles: [AppRoles.Lecturer]);
        var afterMentor = await mentorSvc.MentorReviewFinalSubmissionAsync(500, new MentorFinalReviewRequest("APPROVE_MENTOR_CHECK", "Phần MKT đạt chuẩn"), default);
        Assert.Equal("PENDING_SUPERVISOR_LOCK", afterMentor.LockWorkflowStatus);
        Assert.Equal(1, afterMentor.SubmissionCycle);
        Assert.Equal("CLOSED", afterMentor.BoxVotingStatus);
        Assert.NotNull(afterMentor.MentorReviews);
        Assert.Single(afterMentor.MentorReviews!);
        Assert.NotNull(afterMentor.ExternalPortals);

        // 5. Seed locked FinalSubmission (SQL lock commit is covered by IntegrationTests) and verify Student Leader saves EduNext receipt
        db.Set<FinalSubmission>().Add(new FinalSubmission
        {
            Id = 880, ProjectId = 500, ProjectPeriodId = 1, SubmittedBy = 31, SubmittedAt = NowUtc,
            Deadline = NowUtc.AddDays(5), LockedBySupervisorId = 25
        });
        await db.SaveChangesAsync();

        // Empty receipt (both URL and code null) must fail validation (400)
        await Assert.ThrowsAsync<ValidationException>(() =>
            leaderSvc.SaveEdunextReceiptAsync(500, new SaveEdunextReceiptRequest(null, null), default));

        var receipt = await leaderSvc.SaveEdunextReceiptAsync(500, new SaveEdunextReceiptRequest("https://fu-edunext.fpt.edu.vn/submission/999", "EDUNEXT-999"), default);
        Assert.Equal("https://fu-edunext.fpt.edu.vn/submission/999", receipt.SubmissionUrl);
        Assert.NotNull(receipt.SubmittedAt);

        var finalStatus = await leaderSvc.GetPreDefenseLockStatusAsync(500, default);
        Assert.NotNull(finalStatus.EdunextReceipt);
        Assert.Equal("EDUNEXT-999", finalStatus.EdunextReceipt!.ReceiptCode);
    }

    // ─── 3. V52StageReviewScheduleService (Online/Offline, 403, D17 COI, 3-Way Conflict) ─

    [Fact]
    public async Task StageReviewSchedule_OnlineScheduleAndPublish_Succeeds_AndBlocksStudent403()
    {
        await using var db = CreateSeededDb();
        var studentSvc = new V52StageReviewScheduleService(db, new FixedUser(31, [AppRoles.Student]), DirectProjectProxy.Create(), new NoopAudit(), new FixedClock());
        await Assert.ThrowsAsync<ForbiddenException>(() => studentSvc.ScheduleAsync(500, new SaveStageReviewSessionRequest(
            601, "ONLINE", NowUtc.AddDays(2), NowUtc.AddDays(2).AddHours(1), MeetingUrl: "https://meet.google.com/abc"), default));

        var staffSvc = new V52StageReviewScheduleService(db, new FixedUser(11, [AppRoles.DepartmentStaff]), DirectProjectProxy.Create(), new NoopAudit(), new FixedClock());
        var created = await staffSvc.ScheduleAsync(500, new SaveStageReviewSessionRequest(
            601, "ONLINE", NowUtc.AddDays(2), NowUtc.AddDays(2).AddHours(1), MeetingUrl: "https://meet.google.com/abc-defg-hij"), default);

        Assert.Equal("DRAFT", created.Status);
        Assert.Equal("ONLINE", created.Mode);

        var published = await staffSvc.PublishAsync(created.Id, null, default);
        Assert.Equal("PUBLISHED", published.Status);
        Assert.NotNull(published.PublishedAt);
        // Publish must emit STAGE_REVIEW_SESSION_PUBLISHED notification
        Assert.True(await db.Notifications.AnyAsync(n => n.NotificationType == "STAGE_REVIEW_SESSION_PUBLISHED" && n.RelatedEntityId == 500));
    }

    [Fact]
    public async Task StageReviewSchedule_HardenedSecurity_BlocksIdor_CrossDept_PassedGate_AndStudentMeetingConflict()
    {
        await using var db = CreateSeededDb();
        // 1. Unauthorized student (ID 999 not on project) cannot ListByProjectAsync (IDOR fix)
        db.Users.Add(new User { Id = 999, Email = "outsider@fpt.edu.vn", PasswordHash = "x", FullName = "Outsider", DepartmentId = 20, MajorId = 200, Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
        await db.SaveChangesAsync();
        var outsiderSvc = new V52StageReviewScheduleService(db, new FixedUser(999, [AppRoles.Student]), DirectProjectProxy.Create(canView: false), new NoopAudit(), new FixedClock());
        await Assert.ThrowsAsync<ForbiddenException>(() => outsiderSvc.ListByProjectAsync(500, default));

        // 2. Staff from Dept 20 (not Lead Dept 10) cannot ScheduleAsync
        var otherDeptSvc = new V52StageReviewScheduleService(db, new FixedUser(12, [AppRoles.DepartmentStaff]), DirectProjectProxy.Create(), new NoopAudit(), new FixedClock());
        await Assert.ThrowsAsync<ForbiddenException>(() => otherDeptSvc.ScheduleAsync(500, new SaveStageReviewSessionRequest(
            601, "ONLINE", NowUtc.AddDays(2), NowUtc.AddDays(2).AddHours(1), MeetingUrl: "https://meet.google.com/xyz"), default));

        // 3. Passed gate (G3 = 603) returns 409 STAGE_ALREADY_PASSED
        var staffSvc = new V52StageReviewScheduleService(db, new FixedUser(11, [AppRoles.DepartmentStaff]), DirectProjectProxy.Create(), new NoopAudit(), new FixedClock());
        var passedEx = await Assert.ThrowsAsync<ConflictException>(() => staffSvc.ScheduleAsync(500, new SaveStageReviewSessionRequest(
            603, "ONLINE", NowUtc.AddDays(2), NowUtc.AddDays(2).AddHours(1), MeetingUrl: "https://meet.google.com/xyz"), default));
        Assert.Equal(WorkflowErrorCodes.StageAlreadyPassed, passedEx.Code);

        // 4. Student overlapping meeting causes 409 SCHEDULE_CONFLICT (3-way check)
        var meeting = new Meeting
        {
            Id = 777, ProjectId = 500, Title = "Sprint Sync", StartAt = NowUtc.AddDays(4), EndAt = NowUtc.AddDays(4).AddHours(1),
            Status = "SCHEDULED", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc
        };
        db.Meetings.Add(meeting);
        db.MeetingParticipants.Add(new MeetingParticipant { Id = 778, MeetingId = 777, UserId = 31, AttendanceStatus = "INVITED", CreatedAt = NowUtc, UpdatedAt = NowUtc });
        await db.SaveChangesAsync();

        var studentConflictEx = await Assert.ThrowsAsync<ConflictException>(() => staffSvc.ScheduleAsync(500, new SaveStageReviewSessionRequest(
            601, "ONLINE", NowUtc.AddDays(4).AddMinutes(15), NowUtc.AddDays(4).AddMinutes(45), MeetingUrl: "https://meet.google.com/xyz"), default));
        Assert.Equal(WorkflowErrorCodes.ScheduleConflict, studentConflictEx.Code);
    }

    [Fact]
    public async Task StageReviewSchedule_BlocksCoiD17_AndBlocksRoomConflict()
    {
        await using var db = CreateSeededDb();
        // Assign Primary Supervisor (25) as reviewer on Gate 601 => D17 COI violation
        db.GateReviewerAssignments.Add(new GateReviewerAssignment
        {
            Id = 901, GateInstanceId = 601, ReviewerId = 25, Scope = "COMMON", Status = "PENDING_REVIEW", CreatedAt = NowUtc
        });
        await db.SaveChangesAsync();

        var staffSvc = new V52StageReviewScheduleService(db, new FixedUser(11, [AppRoles.DepartmentStaff]), DirectProjectProxy.Create(), new NoopAudit(), new FixedClock());
        var coiEx = await Assert.ThrowsAsync<ConflictException>(() => staffSvc.ScheduleAsync(500, new SaveStageReviewSessionRequest(
            601, "OFFLINE", NowUtc.AddDays(3), NowUtc.AddDays(3).AddHours(1), RoomId: 101, RoomCode: "BE-201"), default));
        Assert.Equal(WorkflowErrorCodes.EvaluatorRoleConflict, coiEx.Code);

        // Remove COI reviewer and seed an existing room booking on Room 101 for another gate (602)
        db.GateReviewerAssignments.RemoveRange(db.GateReviewerAssignments);
        db.ProjectGateReviewSessions.Add(new ProjectGateReviewSession
        {
            Id = 950, GateInstanceId = 602, Mode = "OFFLINE",
            ScheduledStartAt = NowUtc.AddDays(3), ScheduledEndAt = NowUtc.AddDays(3).AddHours(1),
            RoomId = 101, RoomCode = "BE-201", Status = "PUBLISHED",
            PublishedBy = 11, PublishedAt = NowUtc
        });
        await db.SaveChangesAsync();

        var roomEx = await Assert.ThrowsAsync<ConflictException>(() => staffSvc.ScheduleAsync(500, new SaveStageReviewSessionRequest(
            601, "OFFLINE", NowUtc.AddDays(3).AddMinutes(15), NowUtc.AddDays(3).AddMinutes(75), RoomId: 101, RoomCode: "BE-201"), default));
        Assert.Equal(WorkflowErrorCodes.ScheduleConflict, roomEx.Code);
    }

    // ─── 4. V52CouncilProposalService (Auto-Solve H1-H6, 15m Buffer, NOT_ELIGIBLE, Excel) ─

    [Fact]
    public async Task CouncilProposal_BlocksNotEligible_Detects15MinRoomSwitchBuffer_AndExportsExcel()
    {
        await using var db = CreateSeededDb();
        var staffSvc = new V52CouncilProposalService(db, new FixedUser(11, [AppRoles.DepartmentStaff]), new NoopAudit(), new FixedClock());

        // Create Council 1 (Room 101, 08:00-09:00) and Council 2 (Room 102, 09:10-10:10 -> only 10 min buffer!)
        var c1 = await staffSvc.CreateProposalAsync(new CreateCouncilProposalRequest(
            1, "HD-01", "Hội đồng 01", "MAIN",
            new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero),
            RoomId: 101, RoomCode: "BE-201"), default);

        var c2 = await staffSvc.CreateProposalAsync(new CreateCouncilProposalRequest(
            1, "HD-02", "Hội đồng 02", "MAIN",
            new DateTimeOffset(2026, 12, 20, 9, 10, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 20, 10, 10, 0, TimeSpan.Zero),
            RoomId: 102, RoomCode: "BE-202"), default);

        // Mark Project 500 as NOT_ELIGIBLE => AssignProject must fail with 409 DEFENSE_NOT_ELIGIBLE
        var proj = await db.Projects.SingleAsync(p => p.Id == 500);
        proj.DefenseEligibility = "NOT_ELIGIBLE";
        await db.SaveChangesAsync();

        var eligEx = await Assert.ThrowsAsync<ConflictException>(() =>
            staffSvc.AssignProjectAsync(c1.Id, new AssignCouncilProjectRequest(500, 1), default));
        Assert.Equal(WorkflowErrorCodes.DefenseNotEligible, eligEx.Code);

        // Restore ELIGIBLE, assign project to HD-01, and put external lecturer 29 on BOTH councils (10 min apart across different rooms)
        proj.DefenseEligibility = "ELIGIBLE";
        await db.SaveChangesAsync();
        await staffSvc.AssignProjectAsync(c1.Id, new AssignCouncilProjectRequest(500, 1), default);
        await staffSvc.NominateMemberAsync(c1.Id, new NominateCouncilMemberRequest(29, "CHAIR"), default);
        await staffSvc.NominateMemberAsync(c2.Id, new NominateCouncilMemberRequest(29, "MEMBER"), default);

        // Auto-Solve must flag H6_ROOM_SWITCH_BUFFER (< 15 minutes)
        var solveConflict = await staffSvc.AutoSolveAsync(new AutoSolveCouncilsRequest(1, "MAIN", 45, 15), default);
        Assert.Equal("HAS_CONFLICTS", solveConflict.OverallStatus);
        Assert.Contains(solveConflict.Conflicts, c => c.ConstraintCode == "H6_ROOM_SWITCH_BUFFER");

        // Export 3-sheet Excel produces valid .xlsx ZIP header ('PK')
        var bytes = await staffSvc.ExportExcelAsync(1, default);
        Assert.True(bytes.Length > 100);
        Assert.Equal((byte)'P', bytes[0]);
        Assert.Equal((byte)'K', bytes[1]);

        // H3: Project 500 is interdisciplinary (Dept 10 + Dept 20) but HD-01 only has Dept 10 lecturer => H3_INTERDISCIPLINARY_COVERAGE with Suggestion
        Assert.Contains(solveConflict.Conflicts, c => c.ConstraintCode == "H3_INTERDISCIPLINARY_COVERAGE" && !string.IsNullOrWhiteSpace(c.Suggestion));

        // Student is blocked from listing draft council proposals (403)
        var studentCouncilSvc = new V52CouncilProposalService(db, new FixedUser(31, [AppRoles.Student]), new NoopAudit(), new FixedClock());
        await Assert.ThrowsAsync<ForbiddenException>(() => studentCouncilSvc.ListProposalsAsync(1, null, default));
    }

    [Fact]
    public async Task PeerEvaluation_BlocksNullAllocationBypass_AndBlocksStudentSummaryAnonymity()
    {
        await using var db = CreateSeededDb();
        var staffSvc = CreatePeerService(db, actorId: 11, roles: [AppRoles.DepartmentStaff], isStaff: true);
        var round = await staffSvc.OpenMilestone4Round(500, default);
        var s31Svc = CreatePeerService(db, actorId: 31, roles: [AppRoles.Student]);

        // Legacy payload omitting AllocationPoints/IsChampionVote MUST NOT bypass BOX_CONSTANT_SUM_100
        var bypassEx = await Assert.ThrowsAsync<AIPMS.Domain.Exceptions.DomainException>(() => s31Svc.Save(500, round.Id,
            new SavePeerEvaluationRequest(null, [new PeerRatingInput(32, 4, "Ok"), new PeerRatingInput(33, 4, "Ok")]), default));
        Assert.Equal(WorkflowErrorCodes.BoxVotingSumInvalid, bypassEx.Code);

        // Students must be blocked from viewing BoxVotingSummaryDto (403 anonymity protection)
        await Assert.ThrowsAsync<ForbiddenException>(() => s31Svc.Summary(500, round.Id, default));
    }

    [Fact]
    public async Task AssignOrphanStudent_EnforcesMajorScopeAndQuota()
    {
        await using var db = CreateSeededDb();
        db.Set<TeamAcademicConfiguration>().Add(new TeamAcademicConfiguration
        {
            TeamId = 400, LeadDepartmentId = 10, ProjectMode = "INTERDISCIPLINARY",
            Requirements = [new TeamMajorRequirement { TeamId = 400, MajorId = 100, MinMembers = 1, MaxMembers = 2, Responsibility = "SE" }]
        });
        db.Users.Add(new User
        {
            Id = 39, Email = "orphan@fpt.edu.vn", PasswordHash = "x", FullName = "Orphan SE", StudentCode = "SE099",
            DepartmentId = 10, MajorId = 100, Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", CreatedAt = NowUtc, UpdatedAt = NowUtc
        });
        db.UserRoles.Add(new UserRole { UserId = 39, RoleId = 3, AssignedAt = NowUtc });
        await db.SaveChangesAsync();

        // Set project 500 to DRAFT so team 400 is pre-submission
        var proj500 = await db.Projects.SingleAsync(p => p.Id == 500);
        proj500.Status = "DRAFT";
        await db.SaveChangesAsync();

        var portalSvc = new V52AcademicPortalService(db, new FixedUser(11, [AppRoles.DepartmentStaff]),
            DirectProjectProxy.Create(), new FapResultSyncAdapter(), new NoopAudit(), new ConfigurationBuilder().Build(), new FixedClock());

        // Team 400 already has 2 SE students (31 & 32), MaxMembers for Major 100 is 2 => 409 MAJOR_QUOTA_FULL
        var quotaEx = await Assert.ThrowsAsync<ConflictException>(() =>
            portalSvc.AssignOrphanStudentAsync(400, new AssignOrphanStudentRequest(39, "Assign orphan student to team"), default));
        Assert.Equal(WorkflowErrorCodes.MajorQuotaFull, quotaEx.Code);

        // Student from Major 200 (not listed in TeamMajorRequirements which only has Major 100) => 422 MAJOR_NOT_IN_TEAM_SCOPE
        db.Users.Add(new User
        {
            Id = 40, Email = "orphan-mkt@fpt.edu.vn", PasswordHash = "x", FullName = "Orphan MKT", StudentCode = "MK099",
            DepartmentId = 20, MajorId = 200, Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", CreatedAt = NowUtc, UpdatedAt = NowUtc
        });
        db.UserRoles.Add(new UserRole { UserId = 40, RoleId = 3, AssignedAt = NowUtc });
        await db.SaveChangesAsync();
        var mktStaffSvc = new V52AcademicPortalService(db, new FixedUser(12, [AppRoles.DepartmentStaff]),
            DirectProjectProxy.Create(), new FapResultSyncAdapter(), new NoopAudit(), new ConfigurationBuilder().Build(), new FixedClock());
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            mktStaffSvc.AssignOrphanStudentAsync(400, new AssignOrphanStudentRequest(40, "Out of scope dept"), default));
    }

    // ─── 5. EduNext Reminder Worker Service & ParticipatingScope Verification ─

    [Fact]
    public async Task EduNextReminder_SendsOncePerDayAndDeduplicatesViaOccurrence()
    {
        await using var db = CreateSeededDb();
        var proj = await db.Projects.SingleAsync(p => p.Id == 500);
        proj.Status = "FINAL_SUBMISSION";
        db.Set<FinalSubmission>().Add(new FinalSubmission
        {
            Id = 990, ProjectId = 500, ProjectPeriodId = 1, SubmittedBy = 31, SubmittedAt = NowUtc, Deadline = NowUtc.AddDays(5),
            LockedBySupervisorId = 25, EdunextSubmittedAt = null
        });
        db.ExternalPortalConfigs.Add(new ExternalPortalConfig
        {
            Id = 50, OrganizationId = 1, AcademicSemesterId = 1, PortalType = "EDUNEXT",
            Url = "https://fu-edunext.fpt.edu.vn/custom-course", UpdatedBy = 11, UpdatedAt = NowUtc
        });
        await db.SaveChangesAsync();

        var cfg = new ConfigurationBuilder().Build();
        var svc = new EduNextSubmissionReminderService(db, cfg);

        var pending = await svc.GetPendingProjectIdsAsync(0, 50, default);
        Assert.Equal(500L, Assert.Single(pending));

        // Within 24h grace period => must NOT send reminder yet (Spec V5-POL-02)
        var sentTooEarly = await svc.ProcessProjectAsync(500, NowUtc.AddHours(12), default);
        Assert.False(sentTooEarly);

        // After >= 24h without receipt => sends once and deduplicates same-day retries
        var after24h = NowUtc.AddHours(25);
        var sentFirst = await svc.ProcessProjectAsync(500, after24h, default);
        Assert.True(sentFirst);

        var sentSecondSameDay = await svc.ProcessProjectAsync(500, after24h.AddHours(2), default);
        Assert.False(sentSecondSameDay);

        var notif = Assert.Single(await db.Notifications.Where(n => n.NotificationType == IEduNextReminderService.NotificationType).ToListAsync());
        Assert.Contains("https://fu-edunext.fpt.edu.vn/custom-course", notif.Content);
    }

    [Fact]
    public async Task ProjectScopeResolver_ParticipatingDeptStaff_ScopedToOwnMajorOnly()
    {
        await using var db = CreateSeededDb();
        var resolver = new ProjectScopeResolver(db);

        // Staff 12 belongs to Dept 20 (Marketing - Participating Dept, Major 200), while Lead Dept is 10 (SE, Major 100)
        var scope = await resolver.ResolveAsync(userId: 12, projectId: 500, default);
        Assert.NotNull(scope);
        Assert.False(scope!.IsFullProjectAccess);
        Assert.Equal(200L, Assert.Single(scope.AllowedMajorIds));
        Assert.False(scope.CanAccessEvidenceScope("MAJOR_SPECIFIC", 100));
        Assert.True(scope.CanAccessEvidenceScope("MAJOR_SPECIFIC", 200));
        Assert.True(scope.CanAccessEvidenceScope("COMMON", null));
    }

    // ─── Helpers & Seed Factory ───────────────────────────────────────────────

    private static AipmsDbContext CreateSeededDb(bool soloStudent = false)
    {
        var options = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase($"v52-tests-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new AipmsDbContext(options);

        var org = new Organization { Id = 1, Code = "FPTU", Name = "FPT University", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc };
        var deptSe = new Department { Id = 10, OrganizationId = 1, Code = "SE", Name = "Software Engineering", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc };
        var deptMkt = new Department { Id = 20, OrganizationId = 1, Code = "MKT", Name = "Marketing", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc };
        var majorSe = new Major { Id = 100, DepartmentId = 10, Code = "SE", Name = "Software Engineering", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc };
        var majorMkt = new Major { Id = 200, DepartmentId = 20, Code = "MKT", Name = "Digital Marketing", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc };
        var sem = new AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc };

        var roleStaff = new Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Department Staff", CreatedAt = NowUtc, UpdatedAt = NowUtc };
        var roleLecturer = new Role { Id = 2, Code = AppRoles.Lecturer, Name = "Lecturer", CreatedAt = NowUtc, UpdatedAt = NowUtc };
        var roleStudent = new Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = NowUtc, UpdatedAt = NowUtc };

        User MakeUser(long id, string code, string name, long deptId, long? majorId, long roleId) => new()
        {
            Id = id, Email = $"{code.ToLowerInvariant()}@fpt.edu.vn", PasswordHash = "x", FullName = name,
            StudentCode = roleId == 3 ? code : null, DepartmentId = deptId, MajorId = majorId,
            Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc
        };

        var uStaffSe = MakeUser(11, "STAFF_SE", "Staff SE", 10, null, 1);
        var uStaffMkt = MakeUser(12, "STAFF_MKT", "Staff MKT", 20, null, 1);
        var uPrimary = MakeUser(25, "GVHD_SE", "Primary SE", 10, 100, 2);
        var uMentorMkt = MakeUser(26, "MENTOR_MKT", "Mentor MKT", 20, 200, 2);
        var uExternal = MakeUser(29, "EXT_LEC", "External Lecturer", 10, 100, 2);
        var uS1 = MakeUser(31, "SE001", "Student Leader", 10, 100, 3);
        var uS2 = MakeUser(32, "SE002", "Student SE 2", 10, 100, 3);
        var uS3 = MakeUser(33, "MK001", "Student MKT 1", 20, 200, 3);

        db.Organizations.Add(org);
        db.Departments.AddRange(deptSe, deptMkt);
        db.Majors.AddRange(majorSe, majorMkt);
        db.AcademicSemesters.Add(sem);
        db.Roles.AddRange(roleStaff, roleLecturer, roleStudent);
        db.Users.AddRange(uStaffSe, uStaffMkt, uPrimary, uMentorMkt, uExternal, uS1, uS2, uS3);
        db.UserRoles.AddRange(
            new UserRole { UserId = 11, RoleId = 1, AssignedAt = NowUtc },
            new UserRole { UserId = 12, RoleId = 1, AssignedAt = NowUtc },
            new UserRole { UserId = 25, RoleId = 2, AssignedAt = NowUtc },
            new UserRole { UserId = 26, RoleId = 2, AssignedAt = NowUtc },
            new UserRole { UserId = 29, RoleId = 2, AssignedAt = NowUtc },
            new UserRole { UserId = 31, RoleId = 3, AssignedAt = NowUtc },
            new UserRole { UserId = 32, RoleId = 3, AssignedAt = NowUtc },
            new UserRole { UserId = 33, RoleId = 3, AssignedAt = NowUtc });

        var team = new Team { Id = 400, AcademicSemesterId = 1, Code = "TM-500", Name = "Interdisciplinary Team", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc };
        db.Teams.Add(team);
        db.TeamMembers.Add(new TeamMember { Id = 401, TeamId = 400, AcademicSemesterId = 1, UserId = 31, IsLeader = true, JoinedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        if (!soloStudent)
        {
            db.TeamMembers.AddRange(
                new TeamMember { Id = 402, TeamId = 400, AcademicSemesterId = 1, UserId = 32, IsLeader = false, JoinedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc },
                new TeamMember { Id = 403, TeamId = 400, AcademicSemesterId = 1, UserId = 33, IsLeader = false, JoinedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        }

        var project = new Project
        {
            Id = 500, TeamId = 400, Code = "PRJ-V52", Title = "AI-PMS V5.2 Capstone",
            Status = "ACTIVE", DefenseEligibility = "ELIGIBLE", RowVersion = [1], CreatedAt = NowUtc, UpdatedAt = NowUtc
        };
        db.Projects.Add(project);
        db.ProjectMajors.AddRange(
            new ProjectMajor { ProjectId = 500, MajorId = 100, CreatedAt = NowUtc },
            new ProjectMajor { ProjectId = 500, MajorId = 200, CreatedAt = NowUtc });

        db.SupervisorProfiles.AddRange(
            new SupervisorProfile { Id = 250, UserId = 25, CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new SupervisorProfile { Id = 260, UserId = 26, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.SupervisorAssignments.AddRange(
            new SupervisorAssignment { Id = 251, ProjectId = 500, SupervisorProfileId = 250, IsPrimary = true, AssignmentType = "PRIMARY", MajorId = 100, AssignedAt = NowUtc, CreatedAt = NowUtc },
            new SupervisorAssignment { Id = 261, ProjectId = 500, SupervisorProfileId = 260, IsPrimary = false, AssignmentType = "DISCIPLINE_MENTOR", MajorId = 200, AssignedAt = NowUtc, CreatedAt = NowUtc });

        db.ProjectGateInstances.AddRange(
            new ProjectGateInstance { Id = 601, ProjectId = 500, Code = "G1", Title = "Chặng 1", Sequence = 1, Status = "PLANNED", ReviewEligibility = "READY", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new ProjectGateInstance { Id = 602, ProjectId = 500, Code = "G2", Title = "Chặng 2", Sequence = 2, Status = "PLANNED", ReviewEligibility = "READY", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new ProjectGateInstance { Id = 603, ProjectId = 500, Code = "G3", Title = "Chặng 3", Sequence = 3, Status = "PASSED", ReviewEligibility = "READY", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() });

        var membersJson = soloStudent
            ? "[{\"UserId\":31,\"MajorId\":100,\"FullName\":\"Student Leader\"}]"
            : "[{\"UserId\":31,\"MajorId\":100,\"FullName\":\"Student Leader\"},{\"UserId\":32,\"MajorId\":100,\"FullName\":\"Student SE 2\"},{\"UserId\":33,\"MajorId\":200,\"FullName\":\"Student MKT 1\"}]";
        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 550,
            ProjectId = 500,
            SnapshotJson = $"{{\"Scope\":{{\"LeadDepartmentId\":10,\"ProjectMode\":\"INTERDISCIPLINARY\",\"Requirements\":[{{\"MajorId\":100}},{{\"MajorId\":200}}]}},\"DepartmentIds\":[10,20],\"MajorDepartmentIds\":{{\"100\":10,\"200\":20}},\"Members\":{membersJson}}}"
        });

        db.SaveChanges();
        return db;
    }

    private static PeerEvaluationService CreatePeerService(AipmsDbContext db, long actorId, string[] roles, bool isStaff = false) =>
        new(db, DirectEvalProxy.Create(isStaff), new FixedUser(actorId, roles), new NoopAudit(), new FixedClock(),
            Options.Create(new PeerEvaluationSettings { Enabled = true }));

    private static ProjectChecklistService CreateChecklistService(AipmsDbContext db, long actorId, string[] roles) =>
        new(db, new FixedUser(actorId, roles), new NoopAudit(), new FixedClock());

    private sealed class FixedUser(long id, string[] roles) : ICurrentUser
    {
        public long? UserId => id;
        public string? Email => $"user{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => roles;
        public bool IsAuthenticated => true;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(NowUtc);
    }

    private sealed class NoopAudit : IAuditTrail
    {
        public Task RecordAsync(AuditEntry entry, CancellationToken ct = default) => Task.CompletedTask;
    }

    private class DirectProjectProxy : DispatchProxy
    {
        private bool _canView = true;
        public static IProjectRepository Create(bool canView = true)
        {
            var proxy = DispatchProxy.Create<IProjectRepository, DirectProjectProxy>();
            ((DirectProjectProxy)(object)proxy!)._canView = canView;
            return proxy;
        }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "InTransactionAsync" && args is { Length: >= 1 } && args[0] is Delegate fn)
                return fn.Method.GetParameters().Length == 0 ? fn.DynamicInvoke() : fn.DynamicInvoke(args.Length > 1 ? args[1] : CancellationToken.None);
            if (targetMethod?.Name == "LockProjectAsync") return Task.CompletedTask;
            if (targetMethod?.Name == "GetLeadDepartmentIdAsync") return Task.FromResult<long?>(10);
            if (targetMethod?.Name == "CanUserViewProjectAsync") return Task.FromResult(_canView);
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private class DirectEvalProxy : DispatchProxy
    {
        private bool _isStaff;
        public static IEvaluationDraftRepository Create(bool isStaff)
        {
            var proxy = DispatchProxy.Create<IEvaluationDraftRepository, DirectEvalProxy>();
            ((DirectEvalProxy)(object)proxy!)._isStaff = isStaff;
            return proxy;
        }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "InTransactionAsync" && args is { Length: >= 1 } && args[0] is Delegate fn)
                return fn.Method.GetParameters().Length == 0 ? fn.DynamicInvoke() : fn.DynamicInvoke(args.Length > 1 ? args[1] : CancellationToken.None);
            if (targetMethod?.Name == "LockProjectAsync") return Task.CompletedTask;
            if (targetMethod?.Name == "GetActorAsync" && args is { Length: >= 1 } && args[0] is long id)
                return Task.FromResult<EvaluationActor?>(new EvaluationActor(id, 10, false, _isStaff, false));
            if (targetMethod?.Name == "GetProjectAsync" && args is { Length: >= 1 } && args[0] is long pid)
                return Task.FromResult<EvaluationProject?>(new EvaluationProject(pid, 1, 1, "ACTIVE", true, [10, 20], 10, "FROZEN_REGISTRATION_SNAPSHOT"));
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
