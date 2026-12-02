using System.Linq.Expressions;
using AIPMS.Application.Features.Deliverables.DTOs;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.Infrastructure.Persistence.Mappers;

internal static class DeliverableMapper
{
    public static readonly Expression<Func<M.Deliverable, DeliverableDto>> Projection = d =>
        new(d.Id, d.ProjectId, d.MilestoneId, d.Title, d.Description, d.DeliverableType, d.DueAt,
            d.Status, d.CreatedBy, d.DeliverableVersions.Select(v => (int?)v.VersionNumber).Max() ?? 0,
            d.EvidenceScope, d.TargetMajorId, d.TargetStudentId,
            d.CreatedByNavigation.UserRoleUsers.Any(r => r.Role.Code == "LECTURER" || r.Role.Code == "DEPARTMENT_STAFF" || r.Role.Code == "ADMIN"));

    public static readonly Expression<Func<M.File, ProjectFileDto>> FileProjection = f =>
        new(f.Id, f.TaskId != null ? "TASK" : f.DeliverableVersionId != null ? "VERSION" : f.ProgressReportId != null ? "REPORT" : f.MeetingId != null ? "MEETING" : "FEEDBACK",
            f.TaskId ?? f.DeliverableVersionId ?? f.ProgressReportId ?? f.MeetingId ?? f.SupervisorFeedbackId ?? 0,
            f.OriginalFileName, f.MimeType ?? "application/octet-stream", f.FileSizeBytes,
            f.ChecksumSha256 ?? "", f.UploadedBy, f.CreatedAt,
            f.UploadedByNavigation != null ? f.UploadedByNavigation.FullName : null,
            f.ScanStatus, f.ScanDetails);

    public static ProjectFileDto ToDto(this M.File f, string? uploadedByName = null) => new(f.Id,
        f.TaskId.HasValue ? "TASK" : f.DeliverableVersionId.HasValue ? "VERSION" : f.ProgressReportId.HasValue ? "REPORT" : f.MeetingId.HasValue ? "MEETING" : "FEEDBACK",
        f.TaskId ?? f.DeliverableVersionId ?? f.ProgressReportId ?? f.MeetingId ?? f.SupervisorFeedbackId ?? 0,
        f.OriginalFileName, f.MimeType ?? "application/octet-stream", f.FileSizeBytes,
        f.ChecksumSha256 ?? "", f.UploadedBy, f.CreatedAt, uploadedByName ?? f.UploadedByNavigation?.FullName,
        f.ScanStatus, f.ScanDetails);

    public static DeliverableVersionDto ToDto(this M.DeliverableVersion v,
        IReadOnlyDictionary<long, string>? userNames = null) =>
        new(v.Id, v.DeliverableId, v.VersionNumber, v.SubmittedBy, v.SubmissionNote, v.Status,
            v.SubmittedAt,
            v.Files.OrderBy(f => f.Id).Select(f => f.ToDto(userNames?.GetValueOrDefault(f.UploadedBy))).ToArray(),
            userNames?.GetValueOrDefault(v.SubmittedBy) ?? v.SubmittedByNavigation?.FullName);

    public static readonly Expression<Func<M.SupervisorFeedback, DeliverableFeedbackDto>> FeedbackProjection = f =>
        new(f.Id, f.ProjectId, f.DeliverableVersionId!.Value, f.SupervisorAssignmentId,
            f.SupervisorAssignment.SupervisorProfile.UserId, f.FeedbackText, f.CreatedAt);
}
