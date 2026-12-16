using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.DocumentAnnotations;
using AIPMS.Application.Features.DocumentAnnotations.Abstractions;
using AIPMS.Application.Features.Tasks.Commands;
using AIPMS.Application.Features.WeeklyFocus.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class DocumentAnnotationService(
    AipmsDbContext db,
    ICurrentUser currentUser,
    IProjectAccessService projectAccess,
    IProjectExecutionGuard executionGuard,
    IWeeklyFocusService weeklyFocus,
    ISender sender,
    IAuditTrail audit,
    TimeProvider clock) : IDocumentAnnotationService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private long ActorId => currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;

    private sealed record TargetMeta(
        string TargetType,
        long TargetId,
        int FileVersion,
        string FileSha256,
        string? GateCode,
        string? GateStatus,
        long? TargetMajorId,
        string DisplayName,
        long? BoundMilestoneId = null,
        string? BoundMilestoneTitle = null);

    private sealed record ActorContext(
        bool IsStudent,
        bool IsPrimarySupervisor,
        bool IsDisciplineMentor,
        long? MentorMajorId,
        bool IsStageReviewer,
        bool IsStaffOrAdmin)
    {
        public string? PrimaryAuthorRole =>
            IsPrimarySupervisor ? "PRIMARY"
            : IsDisciplineMentor ? "DISCIPLINE_MENTOR"
            : IsStageReviewer ? "STAGE_REVIEWER"
            : null;
    }

    public async Task<DocumentAnnotationListDto> ListAsync(
        long projectId,
        string targetType,
        long targetId,
        int fileVersion,
        string? visibility = null,
        string? status = null,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var normType = NormalizeTargetType(targetType);
        var meta = await ResolveTargetMetaAsync(projectId, normType, targetId, fileVersion, ct);
        var actor = await ResolveActorContextAsync(projectId, meta.GateCode, actorId, ct);
        EnsureCanRead(actor, meta);

        var query = db.DocumentAnnotations.AsNoTracking()
            .Include(a => a.Replies)
            .Where(a => a.ProjectId == projectId
                && a.TargetType == normType
                && a.TargetId == targetId
                && a.FileVersion == fileVersion);

        if (actor.IsStudent)
        {
            query = query.Where(a => a.Visibility == "PUBLISHED");
        }
        else
        {
            // Reviewers/mentors/supervisors see PUBLISHED + ONLY their own DRAFTs
            query = query.Where(a => a.Visibility == "PUBLISHED" || a.AuthorUserId == actorId);
        }

        if (!string.IsNullOrWhiteSpace(visibility))
        {
            var vis = visibility.Trim().ToUpperInvariant();
            query = query.Where(a => a.Visibility == vis);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var st = status.Trim().ToUpperInvariant();
            query = query.Where(a => a.Status == st);
        }

        var rows = await query
            .OrderBy(a => a.PageNumber)
            .ThenBy(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            .ToListAsync(ct);

        var dtos = await HydrateAsync(rows, ct);
        return new DocumentAnnotationListDto(
            dtos.Count(x => x.Visibility == "DRAFT"),
            dtos.Count(x => x.Visibility == "PUBLISHED" && x.Status == "OPEN"),
            dtos.Count(x => x.Visibility == "PUBLISHED" && x.Status == "RESOLVED_BY_STUDENT"),
            dtos.Count(x => x.Visibility == "PUBLISHED" && x.Status == "VERIFIED"),
            dtos.Count(x => x.Visibility == "PUBLISHED" && x.Status == "REOPENED"),
            dtos,
            meta.BoundMilestoneId,
            meta.BoundMilestoneTitle);
    }

    public async Task<DocumentAnnotationDto> CreateAsync(
        long projectId,
        CreateDocumentAnnotationRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var normType = NormalizeTargetType(request.TargetType);
        var normAnchor = (request.AnchorType ?? "").Trim().ToUpperInvariant();
        if (normAnchor is not ("TEXT_HIGHLIGHT" or "AREA_BOX"))
            throw new DomainException("AnchorType phải là TEXT_HIGHLIGHT hoặc AREA_BOX.", WorkflowErrorCodes.ValidationFailed);

        var normSeverity = string.IsNullOrWhiteSpace(request.Severity) ? "MUST_FIX" : request.Severity.Trim().ToUpperInvariant();
        if (normSeverity is not ("MUST_FIX" or "CLARIFY" or "SUGGESTION"))
            throw new DomainException("Severity phải là MUST_FIX, CLARIFY hoặc SUGGESTION.", WorkflowErrorCodes.ValidationFailed);

        if (request.PageNumber < 1)
            throw new DomainException("Số trang phải lớn hơn hoặc bằng 1.", WorkflowErrorCodes.ValidationFailed);

        ValidateRects(request.Rects);

        var commentBody = request.CommentBody?.Trim() ?? "";
        if (commentBody.Length is < 1 or > 2000)
            throw new DomainException("Nội dung góp ý phải từ 1 đến 2000 ký tự.", WorkflowErrorCodes.ValidationFailed);

        var quoteText = string.IsNullOrWhiteSpace(request.QuoteText) ? null : request.QuoteText.Trim();
        if (quoteText is not null && quoteText.Length > 1000)
            throw new DomainException("Đoạn trích dẫn tối đa 1000 ký tự.", WorkflowErrorCodes.ValidationFailed);

        await executionGuard.MustBeActiveAsync(projectId, ct);

        var meta = await ResolveTargetMetaAsync(projectId, normType, request.TargetId, request.FileVersion > 0 ? request.FileVersion : 1, ct);
        var gateCode = !string.IsNullOrWhiteSpace(request.GateCode) ? request.GateCode.Trim().ToUpperInvariant() : meta.GateCode;
        var actor = await ResolveActorContextAsync(projectId, gateCode, actorId, ct);
        EnsureCanRead(actor, meta);

        var authorRole = actor.PrimaryAuthorRole
            ?? throw new ForbiddenException("Chỉ GVHD Chính, Cố vấn chuyên ngành hoặc Phản biện Chặng mới có quyền tạo điểm tô đen nhận xét.");

        if (meta.GateStatus is "PASSED" or "FAILED")
        {
            throw new ConflictException(
                "Chặng thẩm định đã kết thúc và khóa bất biến, không thể thêm góp ý mới.",
                WorkflowErrorCodes.GateImmutableLocked);
        }

        var now = NowUtc;
        var entity = new DocumentAnnotation
        {
            ProjectId = projectId,
            TargetType = normType,
            TargetId = request.TargetId,
            GateCode = gateCode,
            FileVersion = meta.FileVersion,
            FileSha256 = meta.FileSha256,
            TargetMajorId = meta.TargetMajorId,
            AuthorUserId = actorId,
            AuthorRole = authorRole,
            PageNumber = request.PageNumber,
            AnchorType = normAnchor,
            RectsJson = JsonSerializer.Serialize(request.Rects, JsonOpts),
            QuoteText = quoteText,
            Severity = normSeverity,
            RubricCriterionId = request.RubricCriterionId,
            CommentBody = commentBody,
            Visibility = "DRAFT",
            Status = "OPEN",
            CreatedAt = now,
            UpdatedAt = now,
            ConcurrencyToken = Guid.NewGuid()
        };

        db.DocumentAnnotations.Add(entity);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "DOCUMENT_ANNOTATION_DRAFT_CREATED",
            "DOCUMENT_ANNOTATION",
            entity.Id,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["targetType"] = normType,
                ["targetId"] = request.TargetId,
                ["fileVersion"] = meta.FileVersion,
                ["pageNumber"] = request.PageNumber,
                ["severity"] = normSeverity
            }), ct);

        return (await HydrateAsync([entity], ct))[0];
    }

    public async Task<PublishAnnotationBatchResultDto> PublishBatchAsync(
        long projectId,
        PublishAnnotationBatchRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var normType = NormalizeTargetType(request.TargetType);
        await executionGuard.MustBeActiveAsync(projectId, ct);

        var meta = await ResolveTargetMetaAsync(projectId, normType, request.TargetId, request.FileVersion > 0 ? request.FileVersion : 1, ct);
        if (meta.GateStatus is "PASSED" or "FAILED")
            throw new ConflictException("Chặng thẩm định đã khóa bất biến.", WorkflowErrorCodes.GateImmutableLocked);

        var ownsTx = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;

        var drafts = await db.DocumentAnnotations
            .Include(a => a.Replies)
            .Where(a => a.ProjectId == projectId
                && a.TargetType == normType
                && a.TargetId == request.TargetId
                && a.FileVersion == meta.FileVersion
                && a.AuthorUserId == actorId
                && a.Visibility == "DRAFT")
            .OrderBy(a => a.PageNumber)
            .ThenBy(a => a.Id)
            .ToListAsync(ct);

        if (drafts.Count == 0)
        {
            if (tx is not null) await tx.CommitAsync(ct);
            return new PublishAnnotationBatchResultDto(0, 0, []);
        }

        var now = NowUtc;
        var createdActionItems = 0;
        var authorRole = drafts[0].AuthorRole;

        foreach (var item in drafts)
        {
            item.Visibility = "PUBLISHED";
            item.PublishedAt = now;
            item.UpdatedAt = now;
            item.ConcurrencyToken = Guid.NewGuid();

            if (request.AutoCreateActionItems)
            {
                db.ProjectActionItems.Add(new ProjectActionItem
                {
                    ProjectId = projectId,
                    SourceType = "DOCUMENT_ANNOTATION",
                    DocumentAnnotationId = item.Id,
                    Title = Truncate($"[Trang {item.PageNumber}] {item.CommentBody}", 250),
                    Description = item.QuoteText is not null ? $"Trích đoạn: \"{item.QuoteText}\"\n{item.CommentBody}" : item.CommentBody,
                    Status = "TODO",
                    ConcurrencyToken = Guid.NewGuid(),
                    CreatedBy = actorId,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                createdActionItems++;
            }
        }

        await db.SaveChangesAsync(ct);

        // Emit EXACTLY ONE consolidated notification to team students (+ Primary Supervisor if author is DISCIPLINE_MENTOR)
        var recipients = new List<long>(await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct));
        if (authorRole == "DISCIPLINE_MENTOR")
        {
            recipients.AddRange(await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: true, ct));
        }

        var mustFixCount = drafts.Count(d => d.Severity == "MUST_FIX");
        var firstId = drafts[0].Id;
        await V4WorkflowNotificationHelper.EmitAsync(
            db,
            actorId,
            "DOCUMENT_ANNOTATIONS_PUBLISHED",
            $"Danh sách cần sửa ({drafts.Count} mục) trên {meta.DisplayName}",
            $"Giảng viên vừa gửi {drafts.Count} góp ý trực tiếp trên tài liệu \"{meta.DisplayName}\"" +
                (mustFixCount > 0 ? $" (gồm {mustFixCount} mục Bắt buộc sửa)." : "."),
            "DOCUMENT_ANNOTATION",
            firstId,
            recipients,
            now,
            enqueueEmail: false,
            ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "DOCUMENT_ANNOTATIONS_BATCH_PUBLISHED",
            "PROJECT",
            projectId,
            new Dictionary<string, object?>
            {
                ["targetType"] = normType,
                ["targetId"] = request.TargetId,
                ["fileVersion"] = meta.FileVersion,
                ["publishedCount"] = drafts.Count,
                ["createdActionItems"] = createdActionItems
            }), ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return new PublishAnnotationBatchResultDto(drafts.Count, createdActionItems, await HydrateAsync(drafts, ct));
    }

    public async Task<DocumentAnnotationDto> UpdateAsync(
        long projectId,
        long annotationId,
        UpdateDocumentAnnotationRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var entity = await db.DocumentAnnotations
            .Include(a => a.Replies)
            .FirstOrDefaultAsync(a => a.Id == annotationId && a.ProjectId == projectId, ct)
            ?? throw new NotFoundException("DocumentAnnotation", annotationId);

        VerifyToken(entity.ConcurrencyToken, request.ConcurrencyToken);

        var meta = await ResolveTargetMetaAsync(projectId, entity.TargetType, entity.TargetId, entity.FileVersion, ct);
        if (meta.GateStatus is "PASSED" or "FAILED")
            throw new ConflictException("Chặng thẩm định đã khóa bất biến.", WorkflowErrorCodes.GateImmutableLocked);

        var actor = await ResolveActorContextAsync(projectId, entity.GateCode, actorId, ct);
        EnsureCanRead(actor, meta);

        var now = NowUtc;
        var editingContent = request.CommentBody is not null || request.Severity is not null || request.QuoteText is not null || request.Rects is not null;

        if (editingContent)
        {
            if (entity.Visibility != "DRAFT")
                throw new ConflictException("Không thể sửa nội dung điểm tô đen đã công bố (PUBLISHED).", WorkflowErrorCodes.AnnotationAlreadyPublished);
            if (entity.AuthorUserId != actorId)
                throw new ForbiddenException("Chỉ tác giả mới có quyền sửa bản nháp góp ý.");

            if (request.CommentBody is not null)
            {
                var body = request.CommentBody.Trim();
                if (body.Length is < 1 or > 2000)
                    throw new DomainException("Nội dung góp ý phải từ 1 đến 2000 ký tự.", WorkflowErrorCodes.ValidationFailed);
                entity.CommentBody = body;
            }
            if (request.Severity is not null)
            {
                var sev = request.Severity.Trim().ToUpperInvariant();
                if (sev is not ("MUST_FIX" or "CLARIFY" or "SUGGESTION"))
                    throw new DomainException("Severity không hợp lệ.", WorkflowErrorCodes.ValidationFailed);
                entity.Severity = sev;
            }
            if (request.QuoteText is not null)
            {
                var q = request.QuoteText.Trim();
                if (q.Length > 1000)
                    throw new DomainException("Đoạn trích dẫn tối đa 1000 ký tự.", WorkflowErrorCodes.ValidationFailed);
                entity.QuoteText = q.Length == 0 ? null : q;
            }
            if (request.Rects is not null)
            {
                ValidateRects(request.Rects);
                entity.RectsJson = JsonSerializer.Serialize(request.Rects, JsonOpts);
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (entity.Visibility != "PUBLISHED")
                throw new ConflictException("Chỉ cập nhật trạng thái xử lý cho góp ý đã công bố (PUBLISHED).");

            var nextStatus = request.Status.Trim().ToUpperInvariant();
            if (nextStatus == "RESOLVED_BY_STUDENT")
            {
                if (!actor.IsStudent)
                    throw new ForbiddenException("Chỉ sinh viên trong nhóm mới có quyền báo Đã khắc phục.");
                if (entity.Status is not ("OPEN" or "REOPENED"))
                    throw new ConflictException("Chỉ có thể báo khắc phục từ trạng thái OPEN hoặc REOPENED.");

                var resNote = request.ResolutionNote?.Trim() ?? "";
                if (resNote.Length < 5 || resNote.Length > 1000)
                    throw new DomainException("Vui lòng nhập giải trình khắc phục từ 5 đến 1000 ký tự.", WorkflowErrorCodes.ValidationFailed);

                entity.Status = "RESOLVED_BY_STUDENT";
                entity.ResolutionNote = resNote;
                entity.ResolvedBy = actorId;
                entity.ResolvedAt = now;
            }
            else if (nextStatus is "VERIFIED" or "REOPENED")
            {
                if (actor.PrimaryAuthorRole is null)
                    throw new ForbiddenException("Chỉ giảng viên hướng dẫn, cố vấn chuyên ngành hoặc phản biện mới có quyền xác nhận hoặc mở lại.");
                if (entity.Status != "RESOLVED_BY_STUDENT")
                    throw new ConflictException("Chỉ có thể xác nhận hoặc mở lại sau khi sinh viên báo Đã khắc phục.");

                entity.Status = nextStatus;
                if (nextStatus == "VERIFIED")
                {
                    entity.VerifiedBy = actorId;
                    entity.VerifiedAt = now;
                }
                else
                {
                    entity.VerifiedBy = null;
                    entity.VerifiedAt = null;
                    if (!string.IsNullOrWhiteSpace(request.ResolutionNote))
                    {
                        entity.Replies.Add(new DocumentAnnotationReply
                        {
                            AnnotationId = entity.Id,
                            AuthorUserId = actorId,
                            Body = $"[Mở lại] {request.ResolutionNote.Trim()}",
                            CreatedAt = now
                        });
                    }
                }
            }
            else
            {
                throw new DomainException("Trạng thái cập nhật không hợp lệ.", WorkflowErrorCodes.ValidationFailed);
            }
        }

        entity.UpdatedAt = now;
        entity.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        // If student just resolved and ALL published MUST_FIX annotations on this target are now resolved/verified, notify author once
        if (string.Equals(request.Status, "RESOLVED_BY_STUDENT", StringComparison.OrdinalIgnoreCase))
        {
            var hasRemainingMustFix = await db.DocumentAnnotations.AsNoTracking()
                .AnyAsync(a => a.ProjectId == projectId
                    && a.TargetType == entity.TargetType
                    && a.TargetId == entity.TargetId
                    && a.FileVersion == entity.FileVersion
                    && a.Visibility == "PUBLISHED"
                    && a.Severity == "MUST_FIX"
                    && (a.Status == "OPEN" || a.Status == "REOPENED"), ct);

            if (!hasRemainingMustFix)
            {
                await V4WorkflowNotificationHelper.EmitAsync(
                    db,
                    actorId,
                    "DOCUMENT_ANNOTATIONS_RESOLVED",
                    $"Nhóm đã khắc phục toàn bộ lỗi bắt buộc trên {meta.DisplayName}",
                    $"Tất cả góp ý Bắt buộc sửa trên tài liệu \"{meta.DisplayName}\" đã được nhóm đánh dấu Đã khắc phục và chờ bạn xác nhận.",
                    "DOCUMENT_ANNOTATION",
                    entity.Id,
                    [entity.AuthorUserId],
                    now,
                    enqueueEmail: false,
                    ct);
            }
        }
        else if (string.Equals(request.Status, "VERIFIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Status, "REOPENED", StringComparison.OrdinalIgnoreCase))
        {
            var isVerified = string.Equals(request.Status, "VERIFIED", StringComparison.OrdinalIgnoreCase);
            var students = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
            await V4WorkflowNotificationHelper.EmitAsync(
                db,
                actorId,
                isVerified ? "DOCUMENT_ANNOTATION_VERIFIED" : "DOCUMENT_ANNOTATION_REOPENED",
                isVerified
                    ? $"GV đã xác nhận sửa đạt (Trang {entity.PageNumber}) trên {meta.DisplayName}"
                    : $"GV mở lại lỗi cần sửa tiếp (Trang {entity.PageNumber}) trên {meta.DisplayName}",
                isVerified
                    ? $"Góp ý tại Trang {entity.PageNumber} trên tài liệu \"{meta.DisplayName}\" đã được giảng viên xác nhận đạt."
                    : $"Giảng viên yêu cầu chỉnh sửa lại góp ý tại Trang {entity.PageNumber} trên tài liệu \"{meta.DisplayName}\": {Truncate(entity.CommentBody, 200)}",
                "DOCUMENT_ANNOTATION",
                entity.Id,
                students,
                now,
                enqueueEmail: false,
                ct);
        }

        return (await HydrateAsync([entity], ct))[0];
    }

    public async Task DeleteAsync(long projectId, long annotationId, CancellationToken ct = default)
    {
        var actorId = ActorId;
        var entity = await db.DocumentAnnotations
            .FirstOrDefaultAsync(a => a.Id == annotationId && a.ProjectId == projectId, ct)
            ?? throw new NotFoundException("DocumentAnnotation", annotationId);

        if (entity.AuthorUserId != actorId)
            throw new ForbiddenException("Chỉ tác giả mới có quyền xóa bản nháp góp ý này.");

        if (entity.Visibility != "DRAFT")
            throw new ConflictException("Không thể xóa góp ý đã công bố (PUBLISHED) để đảm bảo tính bất biến lịch sử.", WorkflowErrorCodes.AnnotationAlreadyPublished);

        db.DocumentAnnotations.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    public async Task<DocumentAnnotationReplyDto> AddReplyAsync(
        long projectId,
        long annotationId,
        AddAnnotationReplyRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var body = request.Body?.Trim() ?? "";
        if (body.Length is < 1 or > 2000)
            throw new DomainException("Nội dung phản hồi phải từ 1 đến 2000 ký tự.", WorkflowErrorCodes.ValidationFailed);

        var entity = await db.DocumentAnnotations.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == annotationId && a.ProjectId == projectId, ct)
            ?? throw new NotFoundException("DocumentAnnotation", annotationId);

        if (entity.Visibility != "PUBLISHED")
            throw new ConflictException("Chỉ có thể trao đổi trên góp ý đã công bố (PUBLISHED).");

        var meta = await ResolveTargetMetaAsync(projectId, entity.TargetType, entity.TargetId, entity.FileVersion, ct);
        if (meta.GateStatus is "PASSED" or "FAILED")
            throw new ConflictException("Chặng thẩm định đã khóa bất biến.", WorkflowErrorCodes.GateImmutableLocked);

        var actor = await ResolveActorContextAsync(projectId, entity.GateCode, actorId, ct);
        EnsureCanRead(actor, meta);

        var now = NowUtc;
        var reply = new DocumentAnnotationReply
        {
            AnnotationId = annotationId,
            AuthorUserId = actorId,
            Body = body,
            CreatedAt = now
        };
        db.DocumentAnnotationReplies.Add(reply);
        await db.SaveChangesAsync(ct);

        var authorName = await db.Users.AsNoTracking()
            .Where(u => u.Id == actorId)
            .Select(u => u.FullName)
            .FirstOrDefaultAsync(ct) ?? "Thành viên";

        return new DocumentAnnotationReplyDto(reply.Id, reply.AnnotationId, reply.AuthorUserId, authorName, reply.Body, reply.CreatedAt);
    }

    public async Task<ConvertAnnotationToTaskResultDto> ConvertToTaskAsync(
        long projectId,
        long annotationId,
        ConvertAnnotationToTaskRequest request,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        await executionGuard.MustBeActiveAsync(projectId, ct);

        var entity = await db.DocumentAnnotations
            .Include(a => a.Replies)
            .FirstOrDefaultAsync(a => a.Id == annotationId && a.ProjectId == projectId, ct)
            ?? throw new NotFoundException("DocumentAnnotation", annotationId);

        if (entity.Visibility != "PUBLISHED")
            throw new ConflictException("Chỉ có thể chuyển góp ý đã công bố (PUBLISHED) thành công việc.");

        var isStudent = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .AnyAsync(p => p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null), ct);
        if (!isStudent)
            throw new ForbiddenException("Chỉ thành viên sinh viên đang hoạt động của nhóm mới có quyền chuyển góp ý thành công việc.");

        if (entity.LinkedTaskId.HasValue)
        {
            var pinnedExisting = false;
            if (request.PinWeeklyFocus)
            {
                var pinnedDto = await weeklyFocus.TryPinInternalAsync(projectId, entity.LinkedTaskId.Value, actorId, "STUDENT", null, $"Sửa lỗi tài liệu Trang {entity.PageNumber}", ct);
                pinnedExisting = pinnedDto is not null;
            }
            var hydratedExisting = (await HydrateAsync([entity], ct))[0];
            return new ConvertAnnotationToTaskResultDto(entity.Id, entity.LinkedTaskId.Value, $"TASK-{entity.LinkedTaskId.Value}", pinnedExisting, hydratedExisting);
        }

        var meta = await ResolveTargetMetaAsync(projectId, entity.TargetType, entity.TargetId, entity.FileVersion, ct);
        var effectiveMilestoneId = meta.BoundMilestoneId ?? request.MilestoneId;
        var defaultTitle = Truncate($"[Trang {entity.PageNumber}] {entity.CommentBody}", 200);
        var title = string.IsNullOrWhiteSpace(request.Title) ? defaultTitle : request.Title.Trim();
        var description = $"Nguồn góp ý tài liệu (Trang {entity.PageNumber}):\n" +
            (string.IsNullOrWhiteSpace(entity.QuoteText) ? "" : $"Trích đoạn: \"{entity.QuoteText}\"\n") +
            $"Yêu cầu sửa: {entity.CommentBody}";

        var assignees = request.AssigneeUserIds is { Count: > 0 } ? request.AssigneeUserIds : [actorId];
        var priority = string.IsNullOrWhiteSpace(request.Priority)
            ? (entity.Severity == "MUST_FIX" ? "HIGH" : "MEDIUM")
            : request.Priority.Trim().ToUpperInvariant();
        var disciplines = await ProjectTaskDisciplineHelper.ResolveEffectiveDisciplinesAsync(
            db, projectId, actorId, request.Disciplines, entity.TargetMajorId ?? meta.TargetMajorId, ct);
        var labels = request.Labels?
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var createdTask = await sender.Send(new CreateTaskCommand(
            MilestoneId: effectiveMilestoneId,
            ParentTaskId: null,
            Title: title,
            Description: description,
            Priority: priority,
            StartAt: request.StartAt,
            DueAt: request.DueAt,
            AssigneeUserIds: assignees,
            Disciplines: disciplines,
            Labels: labels is { Length: > 0 } ? labels : null,
            TaskCategory: string.IsNullOrWhiteSpace(request.TaskCategory) ? null : request.TaskCategory.Trim()), ct);

        var now = NowUtc;
        entity.LinkedTaskId = createdTask.Id;
        entity.UpdatedAt = now;
        entity.ConcurrencyToken = Guid.NewGuid();

        var hasActionItem = await db.ProjectActionItems.AsNoTracking()
            .AnyAsync(a => a.ProjectId == projectId && a.DocumentAnnotationId == entity.Id, ct);
        if (!hasActionItem)
        {
            db.ProjectActionItems.Add(new ProjectActionItem
            {
                ProjectId = projectId,
                SourceType = "DOCUMENT_ANNOTATION",
                DocumentAnnotationId = entity.Id,
                Title = title,
                Description = description,
                OwnerId = assignees[0],
                TaskId = createdTask.Id,
                MilestoneId = effectiveMilestoneId,
                DueAt = request.DueAt,
                Status = "TODO",
                ConcurrencyToken = Guid.NewGuid(),
                CreatedBy = actorId,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        await db.SaveChangesAsync(ct);

        var pinned = false;
        if (request.PinWeeklyFocus)
        {
            var pinResult = await weeklyFocus.TryPinInternalAsync(
                projectId, createdTask.Id, actorId, "STUDENT", null, $"Khắc phục góp ý tài liệu Trang {entity.PageNumber}", ct);
            pinned = pinResult is not null;
        }

        var hydrated = (await HydrateAsync([entity], ct))[0];
        return new ConvertAnnotationToTaskResultDto(entity.Id, createdTask.Id, $"TASK-{createdTask.Id}", pinned, hydrated);
    }

    public async Task<RevisionChecklistDto> GetRevisionChecklistAsync(
        long projectId,
        string targetType,
        long targetId,
        int previousVersion,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        var normType = NormalizeTargetType(targetType);
        var version = previousVersion > 0 ? previousVersion : 1;
        var meta = await ResolveTargetMetaAsync(projectId, normType, targetId, version, ct);
        var actor = await ResolveActorContextAsync(projectId, meta.GateCode, actorId, ct);
        EnsureCanRead(actor, meta);

        var rows = await db.DocumentAnnotations.AsNoTracking()
            .Include(a => a.Replies)
            .Where(a => a.ProjectId == projectId
                && a.TargetType == normType
                && a.TargetId == targetId
                && a.FileVersion == version
                && a.Visibility == "PUBLISHED")
            .OrderBy(a => a.PageNumber)
            .ThenBy(a => a.Id)
            .ToListAsync(ct);

        var items = await HydrateAsync(rows, ct);
        return new RevisionChecklistDto(
            normType,
            targetId,
            version,
            items.Count,
            items.Count(i => i.Status is "RESOLVED_BY_STUDENT" or "VERIFIED"),
            items.Count(i => i.Status == "VERIFIED"),
            items);
    }

    public async Task<DocumentAnnotationSummaryDto> GetSummaryAsync(
        long projectId,
        string? targetType = null,
        IReadOnlyList<long>? targetIds = null,
        bool includeItems = false,
        CancellationToken ct = default)
    {
        var actorId = ActorId;
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);

        var actor = await ResolveActorContextAsync(projectId, null, actorId, ct);
        if (!actor.IsStudent && !actor.IsPrimarySupervisor && !actor.IsDisciplineMentor && !actor.IsStageReviewer && !actor.IsStaffOrAdmin)
            throw new ForbiddenException("Bạn không có quyền truy cập tổng hợp góp ý của đồ án này.", WorkflowErrorCodes.ScopeAccessDenied);

        var query = db.DocumentAnnotations.AsNoTracking()
            .Where(a => a.ProjectId == projectId);

        if (!string.IsNullOrWhiteSpace(targetType))
        {
            var norm = NormalizeTargetType(targetType);
            query = query.Where(a => a.TargetType == norm);
        }

        if (targetIds is { Count: > 0 })
        {
            query = query.Where(a => targetIds.Contains(a.TargetId));
        }

        if (actor.IsStudent)
        {
            query = query.Where(a => a.Visibility == "PUBLISHED");
        }
        else
        {
            query = query.Where(a => a.Visibility == "PUBLISHED" || a.AuthorUserId == actorId);
        }

        if (actor.IsDisciplineMentor && !actor.IsPrimarySupervisor && !actor.IsStageReviewer && !actor.IsStaffOrAdmin && actor.MentorMajorId.HasValue)
        {
            var mId = actor.MentorMajorId.Value;
            query = query.Where(a => a.TargetMajorId == null || a.TargetMajorId == mId);
        }

        var rows = includeItems
            ? await query.Include(a => a.Replies).OrderBy(a => a.TargetId).ThenBy(a => a.PageNumber).ThenBy(a => a.Id).ToListAsync(ct)
            : await query.OrderBy(a => a.TargetId).ThenBy(a => a.PageNumber).ThenBy(a => a.Id).ToListAsync(ct);

        if (rows.Count == 0)
            return new DocumentAnnotationSummaryDto([], []);

        var fileIds = rows.Where(r => r.TargetType == "PROJECT_FILE").Select(r => r.TargetId).Distinct().ToArray();
        var fileNameMap = fileIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Files.AsNoTracking()
                .Where(f => fileIds.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, f => f.OriginalFileName, ct);

        var targets = rows
            .GroupBy(r => new { r.TargetType, r.TargetId, r.FileVersion })
            .Select(g =>
            {
                var published = g.Where(x => x.Visibility == "PUBLISHED").ToArray();
                var openItems = published.Where(x => x.Status is "OPEN" or "REOPENED").ToArray();
                var displayName = g.Key.TargetType == "PROJECT_FILE"
                    ? fileNameMap.GetValueOrDefault(g.Key.TargetId)
                    : null;
                return new DocumentAnnotationTargetSummaryDto(
                    g.Key.TargetType,
                    g.Key.TargetId,
                    g.Key.FileVersion,
                    displayName,
                    g.Count(),
                    g.Count(x => x.Visibility == "DRAFT"),
                    openItems.Length,
                    openItems.Count(x => x.Severity == "MUST_FIX"),
                    published.Count(x => x.Status == "RESOLVED_BY_STUDENT"),
                    published.Count(x => x.Status == "VERIFIED"),
                    openItems.OrderBy(x => x.PageNumber).ThenBy(x => x.Id).Select(x => (long?)x.Id).FirstOrDefault(),
                    g.OrderBy(x => x.PageNumber).ThenBy(x => x.Id).Select(x => (long?)x.Id).FirstOrDefault());
            })
            .ToArray();

        var hydratedItems = includeItems
            ? await HydrateAsync(rows.Where(r => r.Visibility == "PUBLISHED").ToArray(), ct)
            : [];

        return new DocumentAnnotationSummaryDto(targets, hydratedItems);
    }

    /// <summary>
    /// Auto-publish hook called inside ReviewGateService.Decide transaction.
    /// </summary>
    internal static async Task<int> AutoPublishForGateAsync(
        AipmsDbContext db,
        long projectId,
        string gateCode,
        long authorUserId,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var normGate = gateCode.Trim().ToUpperInvariant();
        var drafts = await db.DocumentAnnotations
            .Where(a => a.ProjectId == projectId
                && a.AuthorUserId == authorUserId
                && a.Visibility == "DRAFT"
                && (a.GateCode == normGate || a.TargetType == "GATE_EVIDENCE"))
            .ToListAsync(ct);

        if (drafts.Count == 0) return 0;

        foreach (var d in drafts)
        {
            d.Visibility = "PUBLISHED";
            d.PublishedAt = nowUtc;
            d.UpdatedAt = nowUtc;
            d.ConcurrencyToken = Guid.NewGuid();
        }
        await db.SaveChangesAsync(ct);
        return drafts.Count;
    }

    /// <summary>
    /// Auto-publish hook called inside ProjectChecklistService.PreDefenseLock RETURN_TO_OPEN branches.
    /// </summary>
    internal static async Task<int> AutoPublishForProjectAuthorAsync(
        AipmsDbContext db,
        long projectId,
        long authorUserId,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var drafts = await db.DocumentAnnotations
            .Where(a => a.ProjectId == projectId
                && a.AuthorUserId == authorUserId
                && a.Visibility == "DRAFT")
            .ToListAsync(ct);

        if (drafts.Count == 0) return 0;

        foreach (var d in drafts)
        {
            d.Visibility = "PUBLISHED";
            d.PublishedAt = nowUtc;
            d.UpdatedAt = nowUtc;
            d.ConcurrencyToken = Guid.NewGuid();
        }
        await db.SaveChangesAsync(ct);
        return drafts.Count;
    }

    private async Task<TargetMeta> ResolveTargetMetaAsync(
        long projectId,
        string targetType,
        long targetId,
        int fileVersion,
        CancellationToken ct)
    {
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct))
            throw new NotFoundException("Project", projectId);

        if (targetType == "GATE_EVIDENCE")
        {
            // TargetId may be GateEvidence.Id or ProjectGateRequirement.Id (with FileVersion)
            var ev = await db.GateEvidence.AsNoTracking()
                .Include(e => e.Requirement).ThenInclude(r => r.GateInstance)
                .FirstOrDefaultAsync(e => e.ProjectId == projectId && e.Id == targetId, ct)
                ?? await db.GateEvidence.AsNoTracking()
                    .Include(e => e.Requirement).ThenInclude(r => r.GateInstance)
                    .Where(e => e.ProjectId == projectId && e.RequirementId == targetId && e.Version == fileVersion)
                    .FirstOrDefaultAsync(ct)
                ?? await db.GateEvidence.AsNoTracking()
                    .Include(e => e.Requirement).ThenInclude(r => r.GateInstance)
                    .Where(e => e.ProjectId == projectId && e.RequirementId == targetId)
                    .OrderByDescending(e => e.Version)
                    .FirstOrDefaultAsync(ct)
                ?? throw new NotFoundException("GateEvidence", targetId);

            long? majorId = ev.Requirement.Scope == "MAJOR_SPECIFIC" ? ev.Requirement.MajorId : null;
            var gateTaskMilestone = await db.Tasks.AsNoTracking()
                .Where(t => t.GateRequirementId == ev.RequirementId && t.DeletedAt == null && t.Milestone.ProjectId == projectId)
                .OrderBy(t => t.Id)
                .Select(t => new { t.MilestoneId, t.Milestone.Title })
                .FirstOrDefaultAsync(ct);
            return new TargetMeta(
                targetType,
                targetId,
                ev.Version,
                string.IsNullOrWhiteSpace(ev.Sha256) ? $"gate-ev-{ev.Id}" : ev.Sha256,
                ev.Requirement.GateInstance.Code,
                ev.Requirement.GateInstance.Status,
                majorId,
                string.IsNullOrWhiteSpace(ev.ArtifactName) ? ev.Requirement.Title : ev.ArtifactName,
                gateTaskMilestone?.MilestoneId,
                gateTaskMilestone?.Title);
        }

        if (targetType == "DELIVERABLE_VERSION")
        {
            var dv = await db.DeliverableVersions.AsNoTracking()
                .Include(v => v.Deliverable).ThenInclude(d => d.Milestone)
                .Include(v => v.Files)
                .FirstOrDefaultAsync(v => v.Id == targetId && v.Deliverable.ProjectId == projectId, ct)
                ?? throw new NotFoundException("DeliverableVersion", targetId);

            var primaryFile = dv.Files.OrderBy(f => f.Id).FirstOrDefault();
            var sha = primaryFile?.ChecksumSha256 ?? $"dv-{dv.Id}-v{dv.VersionNumber}";
            long? majorId = dv.Deliverable.EvidenceScope == "MAJOR_SPECIFIC" ? dv.Deliverable.TargetMajorId : null;

            return new TargetMeta(
                targetType,
                targetId,
                dv.VersionNumber,
                sha,
                null,
                null,
                majorId,
                primaryFile?.OriginalFileName ?? dv.Deliverable.Title,
                dv.Deliverable.MilestoneId,
                dv.Deliverable.Milestone?.Title);
        }

        // PROJECT_FILE
        var file = await db.Files.AsNoTracking()
            .Include(f => f.DeliverableVersion).ThenInclude(dv => dv!.Deliverable).ThenInclude(d => d.Milestone)
            .Include(f => f.ProgressReport)
            .Include(f => f.Meeting)
            .Include(f => f.SupervisorFeedback)
            .Include(f => f.Task).ThenInclude(t => t!.Milestone)
            .FirstOrDefaultAsync(f => f.Id == targetId, ct)
            ?? throw new NotFoundException("File", targetId);

        var fileProjectId = file.DeliverableVersion?.Deliverable.ProjectId
            ?? file.ProgressReport?.ProjectId
            ?? file.Meeting?.ProjectId
            ?? file.SupervisorFeedback?.ProjectId
            ?? file.Task?.Milestone.ProjectId;
        if (fileProjectId != projectId)
            throw new NotFoundException("File", targetId);

        long? fileMajorId = null;
        if (file.DeliverableVersion is not null)
        {
            fileMajorId = file.DeliverableVersion.Deliverable.EvidenceScope == "MAJOR_SPECIFIC"
                ? file.DeliverableVersion.Deliverable.TargetMajorId
                : null;
        }
        else if (file.TaskId.HasValue)
        {
            var taskMajors = await db.TaskDisciplines.AsNoTracking()
                .Where(d => d.TaskId == file.TaskId.Value)
                .Select(d => d.MajorId)
                .ToArrayAsync(ct);
            if (taskMajors.Length == 1) fileMajorId = taskMajors[0];
        }

        long? boundMilestoneId = file.DeliverableVersion?.Deliverable.MilestoneId
            ?? file.Task?.MilestoneId;
        string? boundMilestoneTitle = file.DeliverableVersion?.Deliverable.Milestone?.Title
            ?? file.Task?.Milestone.Title;

        return new TargetMeta(
            targetType,
            targetId,
            fileVersion > 0 ? fileVersion : 1,
            string.IsNullOrWhiteSpace(file.ChecksumSha256) ? $"file-{file.Id}" : file.ChecksumSha256,
            null,
            null,
            fileMajorId,
            file.OriginalFileName,
            boundMilestoneId,
            boundMilestoneTitle);
    }

    private async Task<ActorContext> ResolveActorContextAsync(
        long projectId,
        string? gateCode,
        long actorId,
        CancellationToken ct)
    {
        var isStudent = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .AnyAsync(p => p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null), ct);

        var supervisions = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == actorId)
            .Select(a => new { a.IsPrimary, a.AssignmentType, a.MajorId })
            .ToListAsync(ct);

        var isPrimary = supervisions.Any(s => s.IsPrimary || s.AssignmentType == "PRIMARY");
        var mentor = supervisions.FirstOrDefault(s => s.AssignmentType == "DISCIPLINE_MENTOR");
        var isMentor = mentor is not null;

        var isReviewer = await db.GateReviewerAssignments.AsNoTracking()
            .AnyAsync(a => a.ReviewerId == actorId
                && a.GateInstance.ProjectId == projectId
                && a.Status != "REVOKED"
                && (gateCode == null || a.GateInstance.Code == gateCode), ct);

        var isStaffOrAdmin = currentUser.Roles.Contains(AppRoles.DepartmentStaff)
            || currentUser.Roles.Contains(AppRoles.Admin);

        if (!isStudent && !isPrimary && !isMentor && !isReviewer && isStaffOrAdmin)
        {
            if (!await projectAccess.CanAccessAsync(actorId, projectId, ct))
                isStaffOrAdmin = false;
        }

        return new ActorContext(isStudent, isPrimary, isMentor, mentor?.MajorId, isReviewer, isStaffOrAdmin);
    }

    private static void EnsureCanRead(ActorContext actor, TargetMeta meta)
    {
        if (!actor.IsStudent && !actor.IsPrimarySupervisor && !actor.IsDisciplineMentor && !actor.IsStageReviewer && !actor.IsStaffOrAdmin)
            throw new ForbiddenException("Bạn không có quyền truy cập góp ý trên tài liệu này.", WorkflowErrorCodes.ScopeAccessDenied);

        // Discipline Mentor isolation on MAJOR_SPECIFIC artifacts belonging to another major
        if (actor.IsDisciplineMentor && !actor.IsPrimarySupervisor && !actor.IsStageReviewer && !actor.IsStaffOrAdmin
            && meta.TargetMajorId.HasValue && actor.MentorMajorId.HasValue && meta.TargetMajorId.Value != actor.MentorMajorId.Value)
        {
            throw new ForbiddenException(
                "Cố vấn chuyên ngành không thể truy cập tài liệu chuyên biệt của ngành khác.",
                WorkflowErrorCodes.ScopeAccessDenied);
        }
    }

    private static string NormalizeTargetType(string? targetType)
    {
        var norm = (targetType ?? "").Trim().ToUpperInvariant();
        if (norm is not ("GATE_EVIDENCE" or "DELIVERABLE_VERSION" or "PROJECT_FILE"))
            throw new DomainException("TargetType phải là GATE_EVIDENCE, DELIVERABLE_VERSION hoặc PROJECT_FILE.", WorkflowErrorCodes.ValidationFailed);
        return norm;
    }

    private static void ValidateRects(IReadOnlyList<AnnotationRectDto>? rects)
    {
        if (rects is null || rects.Count is < 1 or > 30)
            throw new DomainException("Số vùng tọa độ (rects) phải từ 1 đến 30.", WorkflowErrorCodes.ValidationFailed);

        foreach (var r in rects)
        {
            if (double.IsNaN(r.X) || double.IsNaN(r.Y) || double.IsNaN(r.W) || double.IsNaN(r.H)
                || r.X < 0 || r.X > 1 || r.Y < 0 || r.Y > 1
                || r.W <= 0 || r.W > 1 || r.H <= 0 || r.H > 1
                || r.X + r.W > 1.005 || r.Y + r.H > 1.005)
            {
                throw new DomainException("Tọa độ vùng bôi đen (rects) phải nằm trong khoảng chuẩn hóa [0..1].", WorkflowErrorCodes.ValidationFailed);
            }
        }
    }

    private static void VerifyToken(Guid current, string? supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied) || !Guid.TryParse(supplied, out var parsed) || parsed != current)
            throw new ConflictException("Góp ý đã thay đổi. Vui lòng tải lại trước khi lưu.", WorkflowErrorCodes.StaleConcurrencyToken);
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private async Task<IReadOnlyList<DocumentAnnotationDto>> HydrateAsync(
        IReadOnlyList<DocumentAnnotation> rows,
        CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var userIds = rows.Select(r => r.AuthorUserId)
            .Concat(rows.Where(r => r.ResolvedBy.HasValue).Select(r => r.ResolvedBy!.Value))
            .Concat(rows.Where(r => r.VerifiedBy.HasValue).Select(r => r.VerifiedBy!.Value))
            .Concat(rows.SelectMany(r => r.Replies.Select(rep => rep.AuthorUserId)))
            .Distinct()
            .ToArray();

        var userNames = userIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        return rows.Select(a =>
        {
            IReadOnlyList<AnnotationRectDto> rects;
            try { rects = JsonSerializer.Deserialize<AnnotationRectDto[]>(a.RectsJson, JsonOpts) ?? []; }
            catch (JsonException) { rects = []; }

            var replies = a.Replies
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .Select(r => new DocumentAnnotationReplyDto(
                    r.Id, r.AnnotationId, r.AuthorUserId, userNames.GetValueOrDefault(r.AuthorUserId, "Thành viên"), r.Body, r.CreatedAt))
                .ToArray();

            return new DocumentAnnotationDto(
                a.Id,
                a.ProjectId,
                a.TargetType,
                a.TargetId,
                a.GateCode,
                a.FileVersion,
                a.FileSha256,
                a.TargetMajorId,
                a.AuthorUserId,
                userNames.GetValueOrDefault(a.AuthorUserId, "Giảng viên"),
                a.AuthorRole,
                a.PageNumber,
                a.AnchorType,
                rects,
                a.QuoteText,
                a.Severity,
                a.RubricCriterionId,
                a.CommentBody,
                a.Visibility,
                a.Status,
                a.ResolutionNote,
                a.ResolvedBy,
                a.ResolvedBy.HasValue ? userNames.GetValueOrDefault(a.ResolvedBy.Value) : null,
                a.ResolvedAt,
                a.VerifiedBy,
                a.VerifiedBy.HasValue ? userNames.GetValueOrDefault(a.VerifiedBy.Value) : null,
                a.VerifiedAt,
                a.LinkedTaskId,
                a.PublishedAt,
                a.CreatedAt,
                a.UpdatedAt,
                a.ConcurrencyToken.ToString("N"),
                replies);
        }).ToArray();
    }
}
