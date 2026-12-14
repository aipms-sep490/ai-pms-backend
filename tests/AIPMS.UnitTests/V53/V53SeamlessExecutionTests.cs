using System.Reflection;
using System.Text;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Broadcasts;
using AIPMS.Application.Features.Chat;
using AIPMS.Application.Features.Chat.Abstractions;
using AIPMS.Application.Features.Deliverables.Commands;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.DocumentAnnotations;
using AIPMS.Application.Features.Tasks.Commands;
using AIPMS.Application.Features.Tasks.DTOs;
using AIPMS.Application.Features.Tasks.Events;
using AIPMS.Application.Features.WeeklyFocus;
using AIPMS.Domain.Exceptions;
using AIPMS.Domain.Time;
using AIPMS.Infrastructure.Chat;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.Projects;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Task = System.Threading.Tasks.Task;
using TaskEntity = AIPMS.Infrastructure.Persistence.Generated.Models.Task;

namespace AIPMS.UnitTests.V53;

public sealed class V53SeamlessExecutionTests
{
    private static readonly DateTime NowUtc = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc); // Monday 17:00 UTC+7

    // ─── T01: ErrorCodes & VietnamWeekHelper ──────────────────────────────────

    [Fact]
    public void WorkflowErrorCodes_ContainsAllV53Codes_AndVietnamWeekHelperNormalizesMonday()
    {
        Assert.Equal("BROADCAST_PROJECT_OUT_OF_SCOPE", WorkflowErrorCodes.BroadcastProjectOutOfScope);
        Assert.Equal("ANNOTATION_ALREADY_PUBLISHED", WorkflowErrorCodes.AnnotationAlreadyPublished);
        Assert.Equal("CHAT_MESSAGE_NOT_PROMOTABLE", WorkflowErrorCodes.ChatMessageNotPromotable);
        Assert.Equal("WEEKLY_FOCUS_LIMIT_EXCEEDED", WorkflowErrorCodes.WeeklyFocusLimitExceeded);
        Assert.Equal("STREAM_PDF_UNSUPPORTED", WorkflowErrorCodes.StreamPdfUnsupported);

        // Sunday 2026-12-13 18:00 UTC = Monday 2026-12-14 01:00 UTC+7 -> Monday 2026-12-14
        Assert.Equal(new DateOnly(2026, 12, 14), VietnamWeekHelper.GetMonday(new DateTime(2026, 12, 13, 18, 0, 0, DateTimeKind.Utc)));
        // Sunday 2026-12-13 16:00 UTC = Sunday 2026-12-13 23:00 UTC+7 -> Monday 2026-12-07
        Assert.Equal(new DateOnly(2026, 12, 7), VietnamWeekHelper.GetMonday(new DateTime(2026, 12, 13, 16, 0, 0, DateTimeKind.Utc)));
    }

    // ─── T02: Pillar 4 — Weekly Focus & Immutable Progress Report Snapshot ────

    [Fact]
    public async Task WeeklyFocus_Positive_PrefillAndImmutableSubmitSnapshot()
    {
        await using var db = CreateSeededDb();
        var studentFocus = CreateWeeklyFocusService(db, actorId: 31, roles: [AppRoles.Student]);
        var supervisorFocus = CreateWeeklyFocusService(db, actorId: 25, roles: [AppRoles.Lecturer]);

        // Works even when progress_report_periods has no matching row (periodId = null)
        await studentFocus.PinAsync(500, new PinWeeklyFocusRequest(1001), default);
        await studentFocus.PinAsync(500, new PinWeeklyFocusRequest(1002), default);
        await studentFocus.PinAsync(500, new PinWeeklyFocusRequest(1003), default);
        await supervisorFocus.PinAsync(500, new PinWeeklyFocusRequest(1004, Note: "Ưu tiên hoàn thiện API"), default);

        var week = await studentFocus.GetAsync(500, null, null, default);
        Assert.Equal(4, week.TotalCount);
        Assert.Equal(1, week.CompletedCount); // Task 1001 is DONE
        Assert.Equal(3, week.StudentPinnedCount);
        Assert.Equal(1, week.SupervisorPinnedCount);

        // Prefill includes WeeklyFocusComparison + summary prefix
        var reportRepo = new ProgressReportRepository(db);
        var prefill = await reportRepo.GetPrefillDataAsync(500, null, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20), "WEEKLY", default);
        Assert.NotNull(prefill.WeeklyFocusComparison);
        Assert.Equal(4, prefill.WeeklyFocusComparison!.TotalCommitted);
        Assert.Equal(1, prefill.WeeklyFocusComparison.CompletedCount);
        Assert.Contains("hoàn thành 1/4 công việc trọng tâm đã cam kết", prefill.Suggested.Summary ?? "");

        // Submit report freezes weekly_focus_snapshot_json
        db.ProgressReportPeriods.Add(new ProgressReportPeriod
        {
            Id = 900, ProjectId = 500, ProjectPeriodId = 1, ReportType = "WEEKLY",
            PeriodStart = new DateTime(2026, 12, 14), PeriodEnd = new DateTime(2026, 12, 20),
            Deadline = NowUtc.AddDays(5), LatePolicy = "FLAG", ConcurrencyToken = Guid.NewGuid(),
            CreatedBy = 25, CreatedAt = NowUtc, UpdatedAt = NowUtc
        });
        db.ProgressReports.Add(new ProgressReport
        {
            Id = 950, ProjectId = 500, ProgressReportPeriodId = 900, SubmittedBy = 31, ReportType = "WEEKLY",
            PeriodStart = new DateOnly(2026, 12, 14), PeriodEnd = new DateOnly(2026, 12, 20),
            Summary = "Tóm tắt tuần", CompletedWork = "Xong T1", InProgressWork = "Đang làm T2", NextActions = "Tiếp tục T3",
            Status = "DRAFT", ConcurrencyToken = Guid.NewGuid(), CreatedAt = NowUtc, UpdatedAt = NowUtc
        });
        await db.SaveChangesAsync();

        await reportRepo.SubmitAsync(950, 31, NowUtc, null, default);

        // Next week: student finishes Task 1002 -> submitted report snapshot MUST stay frozen at 1/4!
        var t1002 = await db.Tasks.SingleAsync(t => t.Id == 1002);
        t1002.Status = "DONE";
        await db.SaveChangesAsync();

        var submittedDetail = await reportRepo.GetDetailByIdAsync(950, default);
        Assert.NotNull(submittedDetail?.WeeklyFocusComparison);
        Assert.Equal(1, submittedDetail!.WeeklyFocusComparison!.CompletedCount);
        Assert.False(submittedDetail.WeeklyFocusComparison.Items.Single(i => i.TaskId == 1002).IsCompleted);
    }

    [Fact]
    public async Task WeeklyFocus_Negative_LimitExceeded_SupervisorPinLocked_DeletedTask_InactiveProject()
    {
        await using var db = CreateSeededDb();
        var studentFocus = CreateWeeklyFocusService(db, actorId: 31, roles: [AppRoles.Student]);
        var supervisorFocus = CreateWeeklyFocusService(db, actorId: 25, roles: [AppRoles.Lecturer]);

        for (var tid = 1001; tid <= 1005; tid++)
            await studentFocus.PinAsync(500, new PinWeeklyFocusRequest(tid), default);

        // 6th student pin -> 422 WEEKLY_FOCUS_LIMIT_EXCEEDED
        var exLimit = await Assert.ThrowsAsync<DomainException>(() => studentFocus.PinAsync(500, new PinWeeklyFocusRequest(1006), default));
        Assert.Equal(WorkflowErrorCodes.WeeklyFocusLimitExceeded, exLimit.Code);

        // Supervisor can still use reserve slots (6th & 7th)!
        await supervisorFocus.PinAsync(500, new PinWeeklyFocusRequest(1006, Note: "GV ghim"), default);

        // Student cannot unpin supervisor-pinned task -> 403 FORBIDDEN
        await Assert.ThrowsAsync<ForbiddenException>(() => studentFocus.UnpinAsync(500, 1006, null, default));

        // Soft-deleted task -> 404 NotFoundException
        await Assert.ThrowsAsync<NotFoundException>(() => supervisorFocus.PinAsync(500, new PinWeeklyFocusRequest(1099), default));

        // Inactive project -> 409 PROJECT_NOT_ACTIVE
        var exInactive = await Assert.ThrowsAsync<ConflictException>(() =>
            CreateWeeklyFocusService(db, actorId: 31, roles: [AppRoles.Student], activeProjects: []).PinAsync(500, new PinWeeklyFocusRequest(1001), default));
        Assert.Equal(WorkflowErrorCodes.ProjectNotActive, exInactive.Code);
    }

    // ─── T03: Pillar 3 — Multi-Group Broadcast Checklist ──────────────────────

    [Fact]
    public async Task Broadcast_PositiveAndNegative_ScopeAtomic_EvidenceRequired_Remind12h_CrossTeamIdor()
    {
        await using var db = CreateSeededDb();
        var lecturerSvc = CreateBroadcastService(db, actorId: 25, roles: [AppRoles.Lecturer]);
        var studentSvc = CreateBroadcastService(db, actorId: 31, roles: [AppRoles.Student]);
        var otherStudentSvc = CreateBroadcastService(db, actorId: 39, roles: [AppRoles.Student]);

        // Negative: out-of-scope project 502 (not assigned to lecturer 25) -> 403 atomic 0 rows
        var exScope = await Assert.ThrowsAsync<ForbiddenException>(() =>
            lecturerSvc.CreateAsync(new CreateSupervisorBroadcastRequest([500, 502], "Kiểm tra tuần 7", "Nộp sơ đồ", true, NowUtc.AddDays(2)), default));
        Assert.Equal(WorkflowErrorCodes.BroadcastProjectOutOfScope, exScope.Code);
        Assert.Empty(db.SupervisorBroadcasts);

        // Positive: create broadcast for 2 active projects (500 & 501)
        var created = await lecturerSvc.CreateAsync(
            new CreateSupervisorBroadcastRequest([500, 501], "Kiểm tra kiến trúc tuần 7", "Nộp sơ đồ ERD + API", true, NowUtc.AddDays(2)), default);
        Assert.Equal(2, created.TotalTargets);
        Assert.Equal(2, created.UnreadCount);

        var t500 = created.Targets.Single(t => t.ProjectId == 500);

        // Negative: cross-team student (user 39 in project 501) tries to acknowledge target of project 500 -> 403
        await Assert.ThrowsAsync<ForbiddenException>(() => otherStudentSvc.AcknowledgeAsync(500, t500.Id, null, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => otherStudentSvc.AcknowledgeAsync(501, t500.Id, null, default));

        // Positive: student 31 acknowledges with createTask=true + pinWeeklyFocus=true
        var acked = await studentSvc.AcknowledgeAsync(500, t500.Id, new AcknowledgeBroadcastRequest(CreateTask: true, PinWeeklyFocus: true), default);
        Assert.Equal("ACKNOWLEDGED", acked.Status);
        Assert.NotNull(acked.LinkedTaskId);
        Assert.True(await db.WeeklyFocusTasks.AnyAsync(w => w.ProjectId == 500 && w.TaskId == acked.LinkedTaskId!.Value));

        // Negative: respond missing attachment when requireAttachment=true -> 422 EVIDENCE_REQUIRED
        var exEv = await Assert.ThrowsAsync<DomainException>(() =>
            studentSvc.RespondAsync(500, t500.Id, new RespondBroadcastRequest("Đã xong rồi", null, acked.ConcurrencyToken), default));
        Assert.Equal(WorkflowErrorCodes.EvidenceRequired, exEv.Code);

        // Negative: remind twice within 12h -> 429 RATE_LIMITED
        await lecturerSvc.RemindTargetAsync(created.Id, t500.Id, default);
        var exRate = await Assert.ThrowsAsync<DomainException>(() => lecturerSvc.RemindTargetAsync(created.Id, t500.Id, default));
        Assert.Equal(WorkflowErrorCodes.RateLimited, exRate.Code);

        // Positive: respond with valid file -> lecturer requests revision -> student resubmits -> lecturer verifies
        var latestTarget = (await studentSvc.ListForProjectAsync(500, default)).Single();
        var submitted = await studentSvc.RespondAsync(500, t500.Id, new RespondBroadcastRequest("Đã đính kèm sơ đồ ERD", 700, latestTarget.ConcurrencyToken), default);
        Assert.Equal("SUBMITTED", submitted.Status);

        var rev = await lecturerSvc.VerifyTargetAsync(created.Id, t500.Id, new VerifyBroadcastTargetRequest("NEEDS_REVISION", "Bổ sung bảng V5.3", submitted.ConcurrencyToken), default);
        Assert.Equal("NEEDS_REVISION", rev.Status);

        var resubmitted = await studentSvc.RespondAsync(500, t500.Id, new RespondBroadcastRequest("Đã bổ sung bảng V5.3", 700, rev.ConcurrencyToken), default);
        var verified = await lecturerSvc.VerifyTargetAsync(created.Id, t500.Id, new VerifyBroadcastTargetRequest("VERIFIED", "Đạt", resubmitted.ConcurrencyToken), default);
        Assert.Equal("VERIFIED", verified.Status);
    }

    // ─── T04: Pillar 2 — Chat Message-to-Action, Live Cards & Governance ──────

    [Fact]
    public async Task ChatPromotion_PositiveAndNegative_TaskDecisionEvidenceAndRealtimeSync()
    {
        await using var db = CreateSeededDb();
        var notifier = new RecordingChatRealtimeNotifier();
        var storage = new InMemoryFileStorage();
        await storage.WriteAsync("chat-att-key", new MemoryStream(Encoding.UTF8.GetBytes("png-bytes")), default);

        var promoSvc = CreateChatPromotionService(db, notifier, storage);

        // Positive 1: Promote PROJECT message -> Task + Weekly Focus + Realtime event
        var taskLink = await promoSvc.PromoteToTaskAsync(31, 800, 810, new PromoteMessageToTaskRequest("Hoàn thiện API V5.3", 510, PinWeeklyFocus: true), default);
        Assert.Equal("TASK", taskLink.LinkType);
        Assert.Equal("TODO", taskLink.LiveStatus);
        Assert.Single(notifier.Events);
        Assert.True(await db.WeeklyFocusTasks.AnyAsync(w => w.ProjectId == 500 && w.TaskId == taskLink.TargetId));

        // Positive 2: TaskStatusChangedChatSyncHandler pushes liveStatus = "DONE"
        var syncHandler = new TaskStatusChangedChatSyncHandler(db, notifier);
        await syncHandler.Handle(new TaskStatusChangedNotification(taskLink.TargetId, 500, "IN_PROGRESS", "DONE"), default);
        Assert.Equal(2, notifier.Events.Count);
        Assert.Equal("DONE", notifier.Events[1].Link.LiveStatus);

        // Positive 3: Promote -> Decision & verify merged in ProjectGovernanceService.ListDecisionsAsync
        var decLink = await promoSvc.PromoteToDecisionAsync(31, 800, 810, new PromoteMessageToDecisionRequest("Chốt dùng pdfjs-dist tự host"), default);
        Assert.Equal("DECISION", decLink.LinkType);
        var govSvc = new ProjectGovernanceService(db, new FixedUser(31, [AppRoles.Student]), new AllowAllAccess(), null!);
        var decisions = await govSvc.ListDecisionsAsync(500, default);
        Assert.Contains(decisions, d => d.SourceType == "CHAT" && d.Title.Contains("pdfjs-dist"));

        // Positive 4: Promote attachment -> Task Evidence
        var evLink = await promoSvc.PromoteToEvidenceAsync(31, 800, 810, new PromoteMessageToEvidenceRequest("820", 1001), default);
        Assert.Equal("TASK_EVIDENCE", evLink.LinkType);
        Assert.Equal(1001, evLink.SecondaryTaskId);

        // Negative 1: Promote DIRECT chat message -> 422 CHAT_MESSAGE_NOT_PROMOTABLE
        var exDirect = await Assert.ThrowsAsync<DomainException>(() =>
            promoSvc.PromoteToDecisionAsync(31, 801, 811, new PromoteMessageToDecisionRequest("Không hợp lệ"), default));
        Assert.Equal(WorkflowErrorCodes.ChatMessageNotPromotable, exDirect.Code);

        // Negative 2: Promote recalled message -> 422 CHAT_MESSAGE_NOT_PROMOTABLE
        var exRecalled = await Assert.ThrowsAsync<DomainException>(() =>
            promoSvc.PromoteToDecisionAsync(31, 800, 812, new PromoteMessageToDecisionRequest("Tin thu hồi"), default));
        Assert.Equal(WorkflowErrorCodes.ChatMessageNotPromotable, exRecalled.Code);

        // Negative 3: Promote missing attachment -> 422 CHAT_MESSAGE_NOT_PROMOTABLE
        var exNoAtt = await Assert.ThrowsAsync<DomainException>(() =>
            promoSvc.PromoteToEvidenceAsync(31, 800, 810, new PromoteMessageToEvidenceRequest("9999", 1001), default));
        Assert.Equal(WorkflowErrorCodes.ChatMessageNotPromotable, exNoAtt.Code);

        // Negative 4: Non-member -> 403
        var deniedSvc = CreateChatPromotionService(db, notifier, storage, allowChatAccess: false);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            deniedSvc.PromoteToDecisionAsync(99, 800, 810, new PromoteMessageToDecisionRequest("IDOR"), default));
    }

    // ─── T05: Pillar 1 — Inline Document Annotations, Batch Publish & Guards ──

    [Fact]
    public async Task DocumentAnnotations_PositiveAndNegative_BatchPublish_ScopeIsolation_LocksAndRevision()
    {
        await using var db = CreateSeededDb();
        var primarySvc = CreateAnnotationService(db, actorId: 25, roles: [AppRoles.Lecturer]);
        var mentorMktSvc = CreateAnnotationService(db, actorId: 26, roles: [AppRoles.Lecturer]); // Major 200 (MKT)
        var reviewerASvc = CreateAnnotationService(db, actorId: 28, roles: [AppRoles.Lecturer]);
        var reviewerBSvc = CreateAnnotationService(db, actorId: 29, roles: [AppRoles.Lecturer]);
        var studentSvc = CreateAnnotationService(db, actorId: 31, roles: [AppRoles.Student]);

        // Positive 1: Primary creates 3 DRAFT annotations on Gate G1 evidence (req 610, major 100 IT)
        var rect = new AnnotationRectDto(0.1, 0.2, 0.4, 0.05);
        var a1 = await primarySvc.CreateAsync(500, new CreateDocumentAnnotationRequest("GATE_EVIDENCE", 610, 1, 2, "TEXT_HIGHLIGHT", [rect], "Sửa sơ đồ kiến trúc", "System Overview", "MUST_FIX", "G1"), default);
        var a2 = await primarySvc.CreateAsync(500, new CreateDocumentAnnotationRequest("GATE_EVIDENCE", 610, 1, 4, "AREA_BOX", [rect], "Làm rõ luồng bảo mật", null, "CLARIFY", "G1"), default);
        var a3 = await primarySvc.CreateAsync(500, new CreateDocumentAnnotationRequest("GATE_EVIDENCE", 610, 1, 5, "TEXT_HIGHLIGHT", [rect], "Gợi ý bổ sung bảng chỉ số", "Metrics", "SUGGESTION", "G1"), default);

        // Negative 1: Student & Reviewer B MUST NOT see drafts before publish-batch
        var studentBefore = await studentSvc.ListAsync(500, "GATE_EVIDENCE", 610, 1, ct: default);
        Assert.Empty(studentBefore.Items);
        var reviewerBBefore = await reviewerBSvc.ListAsync(500, "GATE_EVIDENCE", 610, 1, ct: default);
        Assert.Empty(reviewerBBefore.Items);

        // Negative 2: Mentor MKT (major 200) blocked on MAJOR_SPECIFIC IT (major 100) doc -> 403 SCOPE_ACCESS_DENIED
        var exScope = await Assert.ThrowsAsync<ForbiddenException>(() =>
            mentorMktSvc.ListAsync(500, "GATE_EVIDENCE", 610, 1, ct: default));
        Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, exScope.Code);

        // Negative 3: PASSED gate G3 (req 630) -> 409 GATE_IMMUTABLE_LOCKED
        var exGateLocked = await Assert.ThrowsAsync<ConflictException>(() =>
            primarySvc.CreateAsync(500, new CreateDocumentAnnotationRequest("GATE_EVIDENCE", 630, 1, 1, "TEXT_HIGHLIGHT", [rect], "Thử sửa cổng PASSED", null, "MUST_FIX", "G3"), default));
        Assert.Equal(WorkflowErrorCodes.GateImmutableLocked, exGateLocked.Code);

        // Negative 4: Rects outside [0..1] -> 422
        await Assert.ThrowsAsync<DomainException>(() =>
            primarySvc.CreateAsync(500, new CreateDocumentAnnotationRequest("GATE_EVIDENCE", 610, 1, 1, "TEXT_HIGHLIGHT", [new AnnotationRectDto(1.2, 0.1, 0.2, 0.1)], "Sai tọa độ", null, "MUST_FIX", "G1"), default));

        // Positive 2: Batch publish -> 3 published, 3 action items, EXACTLY 1 consolidated notification!
        var notifCountBefore = await db.Notifications.CountAsync();
        var published = await primarySvc.PublishBatchAsync(500, new PublishAnnotationBatchRequest("GATE_EVIDENCE", 610, 1, AutoCreateActionItems: true), default);
        Assert.Equal(3, published.PublishedCount);
        Assert.Equal(3, published.CreatedActionItemsCount);
        Assert.Equal(notifCountBefore + 1, await db.Notifications.CountAsync());

        // Negative 5: Delete or edit content of PUBLISHED annotation -> 409 ANNOTATION_ALREADY_PUBLISHED
        var exDel = await Assert.ThrowsAsync<ConflictException>(() => primarySvc.DeleteAsync(500, a1.Id, default));
        Assert.Equal(WorkflowErrorCodes.AnnotationAlreadyPublished, exDel.Code);

        // Positive 3: Student converts annotation to Task + pins Weekly Focus
        var converted = await studentSvc.ConvertToTaskAsync(500, a1.Id, new ConvertAnnotationToTaskRequest(510, PinWeeklyFocus: true), default);
        Assert.True(converted.PinnedToWeeklyFocus);
        Assert.True(await db.WeeklyFocusTasks.AnyAsync(w => w.ProjectId == 500 && w.TaskId == converted.TaskId));

        // Negative 6: Stale concurrency token -> 409 STALE_CONCURRENCY_TOKEN
        var exStale = await Assert.ThrowsAsync<ConflictException>(() =>
            studentSvc.UpdateAsync(500, a1.Id, new UpdateDocumentAnnotationRequest(Guid.NewGuid().ToString("N"), Status: "RESOLVED_BY_STUDENT", ResolutionNote: "Đã sửa sơ đồ"), default));
        Assert.Equal(WorkflowErrorCodes.StaleConcurrencyToken, exStale.Code);

        // Negative 7: Resolve note too short (< 5 chars) -> 422
        var latestA1 = (await studentSvc.ListAsync(500, "GATE_EVIDENCE", 610, 1, ct: default)).Items.Single(x => x.Id == a1.Id);
        await Assert.ThrowsAsync<DomainException>(() =>
            studentSvc.UpdateAsync(500, a1.Id, new UpdateDocumentAnnotationRequest(latestA1.ConcurrencyToken, Status: "RESOLVED_BY_STUDENT", ResolutionNote: "ok"), default));

        // Positive 4: Student resolves -> Revision Checklist -> Primary verifies
        var resolved = await studentSvc.UpdateAsync(500, a1.Id, new UpdateDocumentAnnotationRequest(latestA1.ConcurrencyToken, Status: "RESOLVED_BY_STUDENT", ResolutionNote: "Đã cập nhật sơ đồ kiến trúc ở bản v2"), default);
        Assert.Equal("RESOLVED_BY_STUDENT", resolved.Status);

        var checklist = await primarySvc.GetRevisionChecklistAsync(500, "GATE_EVIDENCE", 610, 1, default);
        Assert.Equal(3, checklist.TotalItems);
        Assert.Equal(1, checklist.ResolvedOrVerifiedCount);

        var verified = await primarySvc.UpdateAsync(500, a1.Id, new UpdateDocumentAnnotationRequest(resolved.ConcurrencyToken, Status: "VERIFIED"), default);
        Assert.Equal("VERIFIED", verified.Status);

        // Positive 5: Reviewer A draft auto-published by gate decision hook
        await reviewerASvc.CreateAsync(500, new CreateDocumentAnnotationRequest("GATE_EVIDENCE", 610, 1, 1, "TEXT_HIGHLIGHT", [rect], "Nháp phản biện A", null, "MUST_FIX", "G1"), default);
        var autoPublished = await DocumentAnnotationService.AutoPublishForGateAsync(db, 500, "G1", 28, NowUtc, default);
        Assert.Equal(1, autoPublished);
    }

    // ─── T07: ActionAggregator Convergence ────────────────────────────────────

    [Fact]
    public async Task ActionAggregator_ConvergesAllV53Items_WithValidRoutesAndWeeklyFocusPriority()
    {
        await using var db = CreateSeededDb();

        // Seed 1 Weekly Focus task, 1 published open annotation, 1 resolved annotation, 1 pending broadcast, 1 submitted broadcast, 1 action item
        db.WeeklyFocusTasks.Add(new WeeklyFocusTask
        {
            ProjectId = 500, WeekStartDate = VietnamWeekHelper.GetMonday(NowUtc), TaskId = 1002,
            PinnedBy = 25, PinnedByRole = "PRIMARY", CreatedAt = NowUtc
        });
        db.DocumentAnnotations.AddRange(
            new DocumentAnnotation
            {
                Id = 3001, ProjectId = 500, TargetType = "GATE_EVIDENCE", TargetId = 610, GateCode = "G1",
                FileVersion = 1, FileSha256 = "abc", AuthorUserId = 25, AuthorRole = "PRIMARY",
                PageNumber = 1, AnchorType = "TEXT_HIGHLIGHT", RectsJson = "[]", Severity = "MUST_FIX",
                CommentBody = "Sửa mục 1", Visibility = "PUBLISHED", Status = "OPEN", CreatedAt = NowUtc, UpdatedAt = NowUtc
            },
            new DocumentAnnotation
            {
                Id = 3002, ProjectId = 500, TargetType = "GATE_EVIDENCE", TargetId = 610, GateCode = "G1",
                FileVersion = 1, FileSha256 = "abc", AuthorUserId = 25, AuthorRole = "PRIMARY",
                PageNumber = 2, AnchorType = "TEXT_HIGHLIGHT", RectsJson = "[]", Severity = "MUST_FIX",
                CommentBody = "Sửa mục 2", Visibility = "PUBLISHED", Status = "RESOLVED_BY_STUDENT", ResolvedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc
            });
        db.SupervisorBroadcasts.Add(new SupervisorBroadcast
        {
            Id = 4001, LecturerUserId = 25, SenderRole = "PRIMARY", Title = "Check Demo", Instructions = "Nộp slide",
            DueAt = NowUtc.AddHours(12), CreatedAt = NowUtc,
            Targets =
            [
                new SupervisorBroadcastTarget { Id = 4101, ProjectId = 500, Status = "UNREAD" },
                new SupervisorBroadcastTarget { Id = 4102, ProjectId = 501, Status = "SUBMITTED", RespondedAt = NowUtc }
            ]
        });
        db.ProjectActionItems.Add(new ProjectActionItem
        {
            Id = 5001, ProjectId = 500, SourceType = "DOCUMENT_ANNOTATION", DocumentAnnotationId = 3001,
            Title = "Fix diagram", OwnerId = 31, Status = "TODO", ConcurrencyToken = Guid.NewGuid(),
            CreatedBy = 25, CreatedAt = NowUtc, UpdatedAt = NowUtc
        });
        await db.SaveChangesAsync();

        var studentAgg = new ActionAggregatorService(db, new FixedUser(31, [AppRoles.Student]), new FixedClock());
        var nextActions = await studentAgg.StudentNextActions(default);
        Assert.Contains(nextActions.Items, i => i.Kind == "TASK" && i.Id == 1002 && i.IsWeeklyFocus == true && i.Severity == "HIGH");
        Assert.Contains(nextActions.Items, i => i.Kind == "DOCUMENT_ANNOTATION_OPEN" && i.DeepLink!.StartsWith("/project/stages?"));
        Assert.Contains(nextActions.Items, i => i.Kind == "SUPERVISOR_BROADCAST_PENDING" && i.DeepLink!.StartsWith("/project/home?"));
        Assert.Contains(nextActions.Items, i => i.Kind == "ACTION_ITEM_OPEN");

        var lecturerAgg = new ActionAggregatorService(db, new FixedUser(25, [AppRoles.Lecturer]), new FixedClock());
        var triage = await lecturerAgg.SupervisorTriage(default);
        Assert.Contains(triage.Items, i => i.Kind == "ANNOTATION_REVISION_READY" && i.DeepLink!.StartsWith("/supervisor/projects/500/"));
        Assert.Contains(triage.Items, i => i.Kind == "BROADCAST_SUBMISSION_REVIEW" && i.DeepLink!.StartsWith("/lecturer/projects?tab=broadcasts"));
    }

    // ─── Seed & Helper Harness ────────────────────────────────────────────────

    private static AipmsDbContext CreateSeededDb()
    {
        var opts = new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase($"v53-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new AipmsDbContext(opts);

        db.Organizations.Add(new Organization { Id = 1, Code = "FPTU", Name = "FPT University", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.Departments.AddRange(
            new Department { Id = 10, OrganizationId = 1, Code = "SE", Name = "Software Engineering", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Department { Id = 20, OrganizationId = 1, Code = "MKT", Name = "Marketing", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.Majors.AddRange(
            new Major { Id = 100, DepartmentId = 10, Code = "SE", Name = "Software Engineering", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Major { Id = 200, DepartmentId = 20, Code = "MKT", Name = "Digital Marketing", IsActive = true, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.AcademicSemesters.Add(new AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });

        db.Users.AddRange(
            new User { Id = 25, DepartmentId = 10, MajorId = 100, Email = "primary@fpt.edu.vn", FullName = "GVHD Chính", PasswordHash = "x", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new User { Id = 26, DepartmentId = 20, MajorId = 200, Email = "mentor@fpt.edu.vn", FullName = "Mentor MKT", PasswordHash = "x", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new User { Id = 28, DepartmentId = 10, MajorId = 100, Email = "revA@fpt.edu.vn", FullName = "Phản biện A", PasswordHash = "x", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new User { Id = 29, DepartmentId = 10, MajorId = 100, Email = "revB@fpt.edu.vn", FullName = "Phản biện B", PasswordHash = "x", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new User { Id = 31, DepartmentId = 10, MajorId = 100, Email = "leader@fpt.edu.vn", FullName = "Trưởng nhóm 1", PasswordHash = "x", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new User { Id = 39, DepartmentId = 10, MajorId = 100, Email = "other@fpt.edu.vn", FullName = "SV Nhóm 2", PasswordHash = "x", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });

        db.Teams.AddRange(
            new Team { Id = 400, AcademicSemesterId = 1, Code = "TM-500", Name = "Team 500", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Team { Id = 401, AcademicSemesterId = 1, Code = "TM-501", Name = "Team 501", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Team { Id = 402, AcademicSemesterId = 1, Code = "TM-502", Name = "Team 502", Status = "ACTIVE", CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.TeamMembers.AddRange(
            new TeamMember { Id = 410, TeamId = 400, AcademicSemesterId = 1, UserId = 31, IsLeader = true, JoinedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new TeamMember { Id = 411, TeamId = 401, AcademicSemesterId = 1, UserId = 39, IsLeader = true, JoinedAt = NowUtc, CreatedAt = NowUtc, UpdatedAt = NowUtc });

        db.Projects.AddRange(
            new Project { Id = 500, TeamId = 400, Code = "PRJ-500", Title = "AI-PMS V5.3", Status = "ACTIVE", RowVersion = [1], CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Project { Id = 501, TeamId = 401, Code = "PRJ-501", Title = "Project 501", Status = "ACTIVE", RowVersion = [1], CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new Project { Id = 502, TeamId = 402, Code = "PRJ-502", Title = "Out of Scope", Status = "ACTIVE", RowVersion = [1], CreatedAt = NowUtc, UpdatedAt = NowUtc });

        db.SupervisorProfiles.AddRange(
            new SupervisorProfile { Id = 250, UserId = 25, CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new SupervisorProfile { Id = 260, UserId = 26, CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.SupervisorAssignments.AddRange(
            new SupervisorAssignment { Id = 251, ProjectId = 500, SupervisorProfileId = 250, IsPrimary = true, AssignmentType = "PRIMARY", MajorId = 100, AssignedAt = NowUtc, CreatedAt = NowUtc },
            new SupervisorAssignment { Id = 252, ProjectId = 501, SupervisorProfileId = 250, IsPrimary = true, AssignmentType = "PRIMARY", MajorId = 100, AssignedAt = NowUtc, CreatedAt = NowUtc },
            new SupervisorAssignment { Id = 261, ProjectId = 500, SupervisorProfileId = 260, IsPrimary = false, AssignmentType = "DISCIPLINE_MENTOR", MajorId = 200, AssignedAt = NowUtc, CreatedAt = NowUtc });

        db.Milestones.Add(new Milestone { Id = 510, ProjectId = 500, Title = "Milestone 1", Status = "IN_PROGRESS", CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.Tasks.AddRange(
            new TaskEntity { Id = 1001, MilestoneId = 510, Title = "Task 1", Status = "DONE", Priority = "HIGH", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, CompletedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new TaskEntity { Id = 1002, MilestoneId = 510, Title = "Task 2", Status = "IN_PROGRESS", Priority = "HIGH", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new TaskEntity { Id = 1003, MilestoneId = 510, Title = "Task 3", Status = "TODO", Priority = "MEDIUM", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new TaskEntity { Id = 1004, MilestoneId = 510, Title = "Task 4", Status = "TODO", Priority = "MEDIUM", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new TaskEntity { Id = 1005, MilestoneId = 510, Title = "Task 5", Status = "TODO", Priority = "LOW", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new TaskEntity { Id = 1006, MilestoneId = 510, Title = "Task 6", Status = "TODO", Priority = "LOW", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new TaskEntity { Id = 1099, MilestoneId = 510, Title = "Deleted Task", Status = "TODO", DeletedAt = NowUtc, CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() });
        db.TaskAssignees.Add(new TaskAssignee { TaskId = 1002, UserId = 31, AssignedAt = NowUtc });

        db.Files.Add(new AIPMS.Infrastructure.Persistence.Generated.Models.File
        {
            Id = 700, UploadedBy = 31, TaskId = 1001, OriginalFileName = "erd-v53.pdf",
            StoragePath = "k-700", MimeType = "application/pdf", FileSizeBytes = 1024, ChecksumSha256 = "sha700",
            ScanStatus = "READY", CreatedAt = NowUtc, UpdatedAt = NowUtc
        });

        // Gate G1 (IN_REVIEW, MAJOR_SPECIFIC IT major 100) + Gate G3 (PASSED)
        var g1 = new ProjectGateInstance { Id = 601, ProjectId = 500, Code = "G1", Title = "Chặng 1", Sequence = 1, Status = "IN_REVIEW", ReviewEligibility = "READY", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() };
        var g3 = new ProjectGateInstance { Id = 603, ProjectId = 500, Code = "G3", Title = "Chặng 3", Sequence = 3, Status = "PASSED", ReviewEligibility = "READY", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() };
        db.ProjectGateInstances.AddRange(g1, g3);
        db.ProjectGateRequirements.AddRange(
            new ProjectGateRequirement { Id = 610, GateInstanceId = 601, Code = "REQ-IT", Title = "SRS IT", Scope = "MAJOR_SPECIFIC", MajorId = 100 },
            new ProjectGateRequirement { Id = 630, GateInstanceId = 603, Code = "REQ-G3", Title = "Final G3", Scope = "COMMON" });
        db.GateEvidence.AddRange(
            new GateEvidence { Id = 611, ProjectId = 500, RequirementId = 610, Version = 1, ArtifactName = "srs.docx", ContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document", SizeBytes = 100, Sha256 = "sha611", StorageKey = "k611", SubmittedBy = 31, SubmittedAt = NowUtc },
            new GateEvidence { Id = 631, ProjectId = 500, RequirementId = 630, Version = 1, ArtifactName = "g3.pdf", ContentType = "application/pdf", SizeBytes = 100, Sha256 = "sha631", StorageKey = "k631", SubmittedBy = 31, SubmittedAt = NowUtc });
        db.GateReviewerAssignments.AddRange(
            new GateReviewerAssignment { Id = 651, GateInstanceId = 601, ReviewerId = 28, Scope = "COMMON", Status = "IN_REVIEW", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() },
            new GateReviewerAssignment { Id = 652, GateInstanceId = 601, ReviewerId = 29, Scope = "COMMON", Status = "IN_REVIEW", CreatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid() });

        // Chat conversations & messages
        db.Set<ChatConversation>().AddRange(
            new ChatConversation { Id = 800, Kind = "PROJECT", ProjectId = 500, Status = "OPEN", CreatedAt = NowUtc, UpdatedAt = NowUtc },
            new ChatConversation { Id = 801, Kind = "DIRECT", FirstUserId = 25, SecondUserId = 31, Status = "OPEN", CreatedAt = NowUtc, UpdatedAt = NowUtc });
        db.Set<ChatMessage>().AddRange(
            new ChatMessage { Id = 810, ConversationId = 800, SenderId = 31, Sequence = 1, ClientMessageId = Guid.NewGuid(), RequestHash = "h1", Body = "Cần chốt thiết kế PDF viewer", CreatedAt = NowUtc },
            new ChatMessage { Id = 811, ConversationId = 801, SenderId = 31, Sequence = 1, ClientMessageId = Guid.NewGuid(), RequestHash = "h2", Body = "Tin nhắn riêng tư", CreatedAt = NowUtc },
            new ChatMessage { Id = 812, ConversationId = 800, SenderId = 31, Sequence = 2, ClientMessageId = Guid.NewGuid(), RequestHash = "h3", Body = null, RecalledAt = NowUtc, CreatedAt = NowUtc });
        db.Set<ChatUpload>().Add(new ChatUpload
        {
            Id = 820, ConversationId = 800, UploadedBy = 31, StorageKey = "chat-att-key", FileName = "screen.png",
            ContentType = "image/png", SizeBytes = 9, Sha256 = "sha820", Status = "ATTACHED", CreatedAt = NowUtc, ExpiresAt = NowUtc.AddHours(24)
        });
        db.Set<ChatMessageAttachment>().Add(new ChatMessageAttachment { MessageId = 810, UploadId = 820 });

        db.SaveChanges();
        return db;
    }

    private static WeeklyFocusService CreateWeeklyFocusService(AipmsDbContext db, long actorId, string[] roles, long[]? activeProjects = null) =>
        new(db, new FixedUser(actorId, roles), new AllowAllAccess(), new FixedExecutionGuard(activeProjects ?? [500, 501, 502]), new NoopAudit(), new FixedClock());

    private static SupervisorBroadcastService CreateBroadcastService(AipmsDbContext db, long actorId, string[] roles) =>
        new(db, new FixedUser(actorId, roles), new AllowAllAccess(), new FixedExecutionGuard([500, 501, 502]),
            CreateWeeklyFocusService(db, actorId, roles), new FakeMediatorSender(db), new NoopAudit(), new FixedClock());

    private static ChatPromotionService CreateChatPromotionService(AipmsDbContext db, RecordingChatRealtimeNotifier notifier, IFileStorage storage, bool allowChatAccess = true) =>
        new(db, new FixedChatAccess(allowChatAccess), new FixedExecutionGuard([500, 501]),
            CreateWeeklyFocusService(db, 31, [AppRoles.Student]), new FakeMediatorSender(db), new NoopAudit(), new FixedClock(), notifier, storage);

    private static DocumentAnnotationService CreateAnnotationService(AipmsDbContext db, long actorId, string[] roles) =>
        new(db, new FixedUser(actorId, roles), new AllowAllAccess(), new FixedExecutionGuard([500, 501]),
            CreateWeeklyFocusService(db, actorId, roles), new FakeMediatorSender(db), new NoopAudit(), new FixedClock());

    private sealed class FixedUser(long id, string[] roles) : ICurrentUser
    {
        public long? UserId => id;
        public string? Email => $"u{id}@fpt.edu.vn";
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

    private sealed class AllowAllAccess : IProjectAccessService
    {
        public Task<bool> CanAccessAsync(long userId, long projectId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class FixedExecutionGuard(long[] activeIds) : IProjectExecutionGuard
    {
        public Task MustBeActiveAsync(long projectId, CancellationToken cancellationToken = default) =>
            activeIds.Contains(projectId) ? Task.CompletedTask : throw new ConflictException("Project not active.", WorkflowErrorCodes.ProjectNotActive);
        public Task MustBeActiveForMilestoneAsync(long milestoneId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MustBeActiveForTaskAsync(long taskId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FixedChatAccess(bool allowed) : IChatAccessService
    {
        public Task<bool> CanAccessAsync(long userId, long conversationId, CancellationToken ct = default) => Task.FromResult(allowed);
        public Task<IReadOnlyList<long>> RecipientsAsync(long conversationId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<long>>([25, 31]);
    }

    private sealed class RecordingChatRealtimeNotifier : IChatRealtimeNotifier
    {
        public List<(long ConversationId, long MessageId, ChatMessageLinkDto Link)> Events { get; } = [];
        public Task NotifyMessageLinksChangedAsync(long conversationId, long messageId, ChatMessageLinkDto link, CancellationToken ct = default)
        {
            Events.Add((conversationId, messageId, link));
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryFileStorage : IFileStorage
    {
        private readonly Dictionary<string, byte[]> store = [];
        public async Task WriteAsync(string key, Stream content, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            store[key] = ms.ToArray();
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(store[key], writable: false));
        public Task DeleteAsync(string key, CancellationToken ct = default) { store.Remove(key); return Task.CompletedTask; }
    }

    private sealed class FakeMediatorSender(AipmsDbContext db) : ISender
    {
        private long nextTaskId = 2000;
        private long nextFileId = 9000;

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is CreateTaskCommand cmd)
            {
                var id = ++nextTaskId;
                db.Tasks.Add(new TaskEntity
                {
                    Id = id, MilestoneId = cmd.MilestoneId, Title = cmd.Title, Description = cmd.Description,
                    Status = "TODO", Priority = cmd.Priority ?? "MEDIUM", CreatedBy = 31, CreatedAt = NowUtc, UpdatedAt = NowUtc, ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync(cancellationToken);
                var dto = new TaskDto(id, cmd.MilestoneId, cmd.ParentTaskId, cmd.Title, cmd.Description, "TODO", cmd.Priority ?? "MEDIUM",
                    cmd.StartAt, cmd.DueAt, null, 31, "Trưởng nhóm 1", NowUtc, NowUtc, [], []);
                return (TResponse)(object)dto;
            }
            if (request is UploadProjectFileCommand up)
            {
                var fid = ++nextFileId;
                var dto = new ProjectFileDto(fid, up.ParentType, up.ParentId, up.File.FileName, up.File.ContentType, up.File.Length, "sha-test", 31, NowUtc, "Trưởng nhóm 1");
                return (TResponse)(object)dto;
            }
            throw new NotSupportedException(request.GetType().Name);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
