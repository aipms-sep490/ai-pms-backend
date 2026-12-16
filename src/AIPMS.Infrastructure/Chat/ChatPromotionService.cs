using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Chat;
using AIPMS.Application.Features.Chat.Abstractions;
using AIPMS.Application.Features.Deliverables.Commands;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Tasks.Commands;
using AIPMS.Application.Features.WeeklyFocus.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace AIPMS.Infrastructure.Chat;

internal sealed class NullChatRealtimeNotifier : IChatRealtimeNotifier
{
    public Task NotifyMessageLinksChangedAsync(long conversationId, long messageId, ChatMessageLinkDto link, CancellationToken ct = default) =>
        Task.CompletedTask;
}

/// <summary>
/// Two-phase Chat Message-to-Action service running OUTSIDE ChatService.InConversation
/// to eliminate nested Serializable transaction deadlocks (SQL 1205).
/// </summary>
internal sealed class ChatPromotionService(
    AipmsDbContext db,
    IChatAccessService chatAccess,
    IProjectExecutionGuard executionGuard,
    IWeeklyFocusService weeklyFocus,
    ISender sender,
    IAuditTrail audit,
    TimeProvider clock,
    IChatRealtimeNotifier realtimeNotifier,
    IFileStorage? storage = null) : IChatPromotionService
{
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;

    public async Task<ChatMessageLinkDto> PromoteToTaskAsync(
        long actorId,
        long conversationId,
        long messageId,
        PromoteMessageToTaskRequest request,
        CancellationToken ct = default)
    {
        var (projectId, message) = await ValidatePhase1Async(actorId, conversationId, messageId, ct);

        var title = string.IsNullOrWhiteSpace(request.Title)
            ? FirstLine(message.Body, 250)
            : request.Title.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 250)
            throw new ValidationException(new Dictionary<string, string[]> { ["title"] = ["Tiêu đề công việc phải từ 1 đến 250 ký tự."] });

        var description = string.IsNullOrWhiteSpace(request.Description) ? message.Body : request.Description.Trim();
        var assignees = request.AssigneeUserIds ?? [];
        var disciplines = await ProjectTaskDisciplineHelper.ResolveEffectiveDisciplinesAsync(
            db, projectId, actorId, request.Disciplines, null, ct);
        var labels = request.Labels?
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Phase 2: Execute CreateTaskCommand in its own independent transaction
        var createdTask = await sender.Send(new CreateTaskCommand(
            MilestoneId: request.MilestoneId,
            ParentTaskId: null,
            Title: title,
            Description: description,
            Priority: string.IsNullOrWhiteSpace(request.Priority) ? "MEDIUM" : request.Priority.Trim().ToUpperInvariant(),
            StartAt: null,
            DueAt: request.DueAt,
            AssigneeUserIds: assignees,
            Disciplines: disciplines,
            SprintId: request.SprintId,
            Labels: labels is { Length: > 0 } ? labels : null), ct);

        var createdTaskEntity = await db.Tasks.FirstOrDefaultAsync(t => t.Id == createdTask.Id, ct);
        if (createdTaskEntity is not null && createdTaskEntity.SourceMessageId != messageId)
        {
            createdTaskEntity.SourceMessageId = messageId;
            await db.SaveChangesAsync(ct);
        }

        if (request.PinWeeklyFocus)
        {
            var actorRole = await ResolveActorFocusRoleAsync(projectId, actorId, ct);
            if (actorRole is not null)
            {
                await weeklyFocus.TryPinInternalAsync(projectId, createdTask.Id, actorId, actorRole, request.WeekStartDate, $"Tạo từ tin nhắn Chat #{messageId}", ct);
            }
        }

        // Phase 3: Persist ChatMessageLink idempotently + broadcast SignalR live card update
        var link = await UpsertLinkAsync(
            conversationId,
            messageId,
            projectId,
            "TASK",
            createdTask.Id,
            secondaryTaskId: null,
            targetLabel: createdTask.Title,
            actorId,
            ct);

        var dto = new ChatMessageLinkDto(
            link.Id,
            link.LinkType,
            link.TargetId,
            link.SecondaryTaskId,
            link.TargetLabel,
            createdTask.Status,
            $"TASK-{createdTask.Id}");

        await realtimeNotifier.NotifyMessageLinksChangedAsync(conversationId, messageId, dto, ct);
        return dto;
    }

    public async Task<ChatMessageLinkDto> PromoteToDecisionAsync(
        long actorId,
        long conversationId,
        long messageId,
        PromoteMessageToDecisionRequest request,
        CancellationToken ct = default)
    {
        var (projectId, message) = await ValidatePhase1Async(actorId, conversationId, messageId, ct);

        var title = string.IsNullOrWhiteSpace(request.Title)
            ? FirstLine(message.Body, 300)
            : request.Title.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 300)
            throw new ValidationException(new Dictionary<string, string[]> { ["title"] = ["Tiêu đề quyết định phải từ 1 đến 300 ký tự."] });

        var content = string.IsNullOrWhiteSpace(request.Content) ? (message.Body ?? title) : request.Content.Trim();
        if (content.Length > 4000) content = content[..4000];

        var now = NowUtc;
        var decision = new ProjectDecision
        {
            ProjectId = projectId,
            SourceType = "CHAT",
            SourceConversationId = conversationId,
            SourceMessageId = messageId,
            Title = title,
            Content = content,
            DecidedBy = actorId,
            DecidedAt = now,
            CreatedAt = now
        };
        db.ProjectDecisions.Add(decision);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "PROJECT_DECISION_PROMOTED_FROM_CHAT",
            "PROJECT_DECISION",
            decision.Id,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["conversationId"] = conversationId,
                ["messageId"] = messageId,
                ["title"] = title
            }), ct);

        var link = await UpsertLinkAsync(
            conversationId,
            messageId,
            projectId,
            "DECISION",
            decision.Id,
            secondaryTaskId: null,
            targetLabel: title,
            actorId,
            ct);

        var dto = new ChatMessageLinkDto(
            link.Id,
            link.LinkType,
            link.TargetId,
            null,
            link.TargetLabel,
            "RECORDED",
            $"DEC-{decision.Id}");

        await realtimeNotifier.NotifyMessageLinksChangedAsync(conversationId, messageId, dto, ct);
        return dto;
    }

    public async Task<ChatMessageLinkDto> PromoteToEvidenceAsync(
        long actorId,
        long conversationId,
        long messageId,
        PromoteMessageToEvidenceRequest request,
        CancellationToken ct = default)
    {
        var (projectId, _) = await ValidatePhase1Async(actorId, conversationId, messageId, ct);

        if (!long.TryParse(request.AttachmentId, NumberStyles.None, CultureInfo.InvariantCulture, out var attachmentId) || attachmentId <= 0)
            throw new DomainException("Tệp đính kèm không hợp lệ để đẩy vào minh chứng.", WorkflowErrorCodes.ChatMessageNotPromotable);

        var task = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == request.TaskId && t.Milestone.ProjectId == projectId && t.DeletedAt == null)
            .Select(t => new { t.Id, t.Title, t.Status })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Task", request.TaskId);

        var upload = await (
            from a in db.Set<ChatMessageAttachment>().AsNoTracking()
            join u in db.Set<ChatUpload>().AsNoTracking() on a.UploadId equals u.Id
            where a.MessageId == messageId && a.UploadId == attachmentId && u.ConversationId == conversationId && u.Status == "ATTACHED"
            select u
        ).FirstOrDefaultAsync(ct);

        if (upload is null)
        {
            throw new DomainException(
                "Tin nhắn không có tệp đính kèm hợp lệ để đẩy vào minh chứng Task.",
                WorkflowErrorCodes.ChatMessageNotPromotable);
        }

        if (storage is null)
            throw new ServiceUnavailableException("File storage is not configured.");

        Stream? stream = null;
        try
        {
            stream = await storage.OpenReadAsync(upload.StorageKey, ct);
            var uploadedFile = await sender.Send(new UploadProjectFileCommand(
                "TASK",
                task.Id,
                new UploadContent(upload.FileName, upload.ContentType, upload.SizeBytes, stream)), ct);

            var link = await UpsertLinkAsync(
                conversationId,
                messageId,
                projectId,
                "TASK_EVIDENCE",
                uploadedFile.Id,
                secondaryTaskId: task.Id,
                targetLabel: upload.FileName,
                actorId,
                ct);

            var dto = new ChatMessageLinkDto(
                link.Id,
                link.LinkType,
                link.TargetId,
                task.Id,
                link.TargetLabel,
                task.Status,
                $"TASK-{task.Id}");

            await realtimeNotifier.NotifyMessageLinksChangedAsync(conversationId, messageId, dto, ct);
            return dto;
        }
        finally
        {
            if (stream is not null) await stream.DisposeAsync();
        }
    }

    private async Task<(long ProjectId, ChatMessage Message)> ValidatePhase1Async(
        long actorId,
        long conversationId,
        long messageId,
        CancellationToken ct)
    {
        if (!await chatAccess.CanAccessAsync(actorId, conversationId, ct))
            throw new ForbiddenException("Bạn không có quyền truy cập cuộc trò chuyện này.");

        var conv = await db.Set<ChatConversation>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == conversationId, ct)
            ?? throw new NotFoundException("ChatConversation", conversationId);

        if (!string.Equals(conv.Kind, "PROJECT", StringComparison.OrdinalIgnoreCase) || !conv.ProjectId.HasValue)
        {
            throw new DomainException(
                "Chỉ tin nhắn trong phòng Chat của đồ án (PROJECT) mới có thể chuyển đổi thành Task, Quyết định hoặc Minh chứng.",
                WorkflowErrorCodes.ChatMessageNotPromotable);
        }

        var message = await db.Set<ChatMessage>().AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversationId, ct)
            ?? throw new NotFoundException("ChatMessage", messageId);

        if (message.RecalledAt.HasValue)
        {
            throw new DomainException(
                "Tin nhắn đã bị thu hồi nên không thể chuyển đổi.",
                WorkflowErrorCodes.ChatMessageNotPromotable);
        }

        await executionGuard.MustBeActiveAsync(conv.ProjectId.Value, ct);
        return (conv.ProjectId.Value, message);
    }

    private async Task<ChatMessageLink> UpsertLinkAsync(
        long conversationId,
        long messageId,
        long projectId,
        string linkType,
        long targetId,
        long? secondaryTaskId,
        string? targetLabel,
        long actorId,
        CancellationToken ct)
    {
        var existing = await db.ChatMessageLinks
            .FirstOrDefaultAsync(l => l.MessageId == messageId && l.LinkType == linkType && l.TargetId == targetId, ct);
        if (existing is not null) return existing;

        var now = NowUtc;
        var entity = new ChatMessageLink
        {
            ConversationId = conversationId,
            MessageId = messageId,
            ProjectId = projectId,
            LinkType = linkType,
            TargetId = targetId,
            SecondaryTaskId = secondaryTaskId,
            TargetLabel = targetLabel?.Length > 300 ? targetLabel[..300] : targetLabel,
            CreatedBy = actorId,
            CreatedAt = now
        };
        db.ChatMessageLinks.Add(entity);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(
            actorId,
            "CHAT_MESSAGE_PROMOTED",
            "CHAT_MESSAGE_LINK",
            entity.Id,
            new Dictionary<string, object?>
            {
                ["conversationId"] = conversationId,
                ["messageId"] = messageId,
                ["projectId"] = projectId,
                ["linkType"] = linkType,
                ["targetId"] = targetId,
                ["secondaryTaskId"] = secondaryTaskId
            }), ct);

        return entity;
    }

    private async Task<string?> ResolveActorFocusRoleAsync(long projectId, long actorId, CancellationToken ct)
    {
        var sup = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == actorId)
            .OrderByDescending(a => a.IsPrimary)
            .Select(a => new { a.IsPrimary, a.AssignmentType })
            .FirstOrDefaultAsync(ct);
        if (sup is not null) return sup.IsPrimary || sup.AssignmentType == "PRIMARY" ? "PRIMARY" : "DISCIPLINE_MENTOR";

        var isMember = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .AnyAsync(p => p.Team.TeamMembers.Any(m => m.UserId == actorId && m.LeftAt == null), ct);
        return isMember ? "STUDENT" : null;
    }

    private static string FirstLine(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var first = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return first.Length > maxLen ? first[..maxLen] : first;
    }
}
