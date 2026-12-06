using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Security;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using AppDelivery = AIPMS.Application.Features.Notifications.Abstractions.NotificationEmailDelivery;

namespace AIPMS.Infrastructure.Persistence.Repositories;

internal static class NotificationEmailEnricher
{
    internal static async Task<AppDelivery> EnrichAsync(
        AipmsDbContext db,
        AppDelivery delivery,
        long userId,
        string notificationType,
        string? relatedEntityType,
        long? relatedEntityId,
        string? frontendBaseUrl,
        CancellationToken ct)
    {
        var enrichedBody = await EnrichLegacyBodyIfNeededAsync(
            db, delivery.Body, relatedEntityType, relatedEntityId, ct);

        var baseUrl = NormalizeBaseUrl(frontendBaseUrl);
        if (baseUrl is null)
            return enrichedBody == delivery.Body ? delivery : delivery with { Body = enrichedBody };

        var (path, label) = await ResolveActionAsync(
            db, userId, notificationType, relatedEntityType, relatedEntityId, ct);

        var actionUrl = $"{baseUrl}{path}";
        return delivery with
        {
            Body = enrichedBody,
            ActionUrl = actionUrl,
            ActionLabel = label
        };
    }

    private static async Task<string> EnrichLegacyBodyIfNeededAsync(
        AipmsDbContext db,
        string currentBody,
        string? relatedEntityType,
        long? relatedEntityId,
        CancellationToken ct)
    {
        if (relatedEntityId is not long entityId || entityId <= 0 || string.IsNullOrWhiteSpace(relatedEntityType))
            return currentBody;

        // Already structured with detailed bullets -> keep as-is.
        if (currentBody.Contains("• Thời gian:", StringComparison.Ordinal))
            return currentBody;

        var entity = relatedEntityType.Trim().ToUpperInvariant();
        if (entity == "DEFENSE_SESSION")
        {
            var session = await db.Set<DefenseSession>().AsNoTracking()
                .Where(s => s.Id == entityId)
                .Select(s => new { s.ProjectId, s.CommitteeId })
                .FirstOrDefaultAsync(ct);
            if (session is null) return currentBody;

            var details = await NotificationDetailFormatter.LoadDefenseDetailsAsync(
                db, session.ProjectId, session.CommitteeId, entityId, ct);
            if (details.Count == 0) return currentBody;

            return NotificationDetailFormatter.BuildBody(currentBody, details);
        }

        if (entity == "GATE_SESSION_SCRIPT")
        {
            var script = await db.Set<GateSessionScript>().AsNoTracking()
                .Where(s => s.Id == entityId)
                .Select(s => new { s.ProjectGateInstanceId, s.Mode })
                .FirstOrDefaultAsync(ct);
            if (script is null) return currentBody;

            var gate = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => g.Id == script.ProjectGateInstanceId)
                .Select(g => new { g.Id, g.ProjectId })
                .FirstOrDefaultAsync(ct);
            if (gate is null) return currentBody;

            var details = string.Equals(script.Mode, "ONLINE", StringComparison.OrdinalIgnoreCase)
                ? await NotificationDetailFormatter.LoadGateOnlineDetailsAsync(db, gate.ProjectId, gate.Id, entityId, null, ct)
                : await NotificationDetailFormatter.LoadGate3DetailsAsync(db, gate.ProjectId, gate.Id, entityId, ct);
            if (details.Count == 0) return currentBody;

            return NotificationDetailFormatter.BuildBody(currentBody, details);
        }

        return currentBody;
    }

    private sealed record RecipientContext(
        HashSet<string> Roles,
        bool IsActiveStudentMember,
        bool IsPrimarySupervisor,
        long? DisciplineMentorMajorId)
    {
        public bool IsStudent => Roles.Contains(AppRoles.Student);
        public bool IsLecturer => Roles.Contains(AppRoles.Lecturer);
        public bool IsDepartmentStaff => Roles.Contains(AppRoles.DepartmentStaff);
        public bool IsAdmin => Roles.Contains(AppRoles.Admin);
    }

    private static async Task<(string Path, string Label)> ResolveActionAsync(
        AipmsDbContext db,
        long userId,
        string notificationType,
        string? relatedEntityType,
        long? relatedEntityId,
        CancellationToken ct)
    {
        var type = (notificationType ?? string.Empty).Trim().ToUpperInvariant();
        var entity = (relatedEntityType ?? string.Empty).Trim().ToUpperInvariant();
        var id = relatedEntityId ?? 0;

        var roles = (await db.UserRoles.AsNoTracking()
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.Role.Code)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (entity == "SUPERVISOR_FEEDBACK" && id > 0)
        {
            var fb = await db.SupervisorFeedbacks.AsNoTracking()
                .Where(f => f.Id == id)
                .Select(f => new { f.ProjectId, f.ProgressReportId, f.DeliverableVersionId, f.MeetingId })
                .FirstOrDefaultAsync(ct);
            if (fb is not null)
            {
                if (fb.ProgressReportId is long rptId)
                    return ($"/project/reports/{rptId}", "Xem nhận xét báo cáo tiến độ");
                if (fb.MeetingId is long mtgId)
                    return ($"/project/meetings/{mtgId}", "Xem nhận xét cuộc họp");
                if (fb.DeliverableVersionId.HasValue)
                    return ("/project/deliverables", "Xem nhận xét sản phẩm bàn giao");
            }
        }

        if (entity == "DEFENSE_SESSION" && id > 0)
        {
            var session = await db.Set<DefenseSession>().AsNoTracking()
                .Where(s => s.Id == id)
                .Select(s => new { s.ProjectId, s.CommitteeId })
                .FirstOrDefaultAsync(ct);
            var ctx = await LoadProjectContextAsync(db, userId, roles, session?.ProjectId, ct);
            if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                return ("/project/defense", "Xem lịch bảo vệ đồ án");

            var isCommitteeMember = session is not null && await db.Set<DefenseCommitteeMember>().AsNoTracking()
                .AnyAsync(m => m.CommitteeId == session.CommitteeId && m.UserId == userId, ct);
            if (isCommitteeMember)
                return ($"/lecturer/defense-sessions/{id}", "Xem phiên bảo vệ được phân công");

            if (session is not null && ctx.IsPrimarySupervisor)
                return ($"/supervisor/projects/{session.ProjectId}/defense", "Xem lịch bảo vệ đồ án");

            if (session is not null && ctx.DisciplineMentorMajorId is long mentorMajorId)
                return ($"/mentor/projects/{session.ProjectId}/majors/{mentorMajorId}/workspace", "Mở không gian hướng dẫn chuyên ngành");

            if (session is not null && ctx.IsDepartmentStaff)
                return ($"/department/projects/{session.ProjectId}/defense", "Quản lý lịch bảo vệ đồ án");

            if (ctx.IsLecturer)
                return ($"/lecturer/defense-sessions/{id}", "Xem phiên bảo vệ");
        }

        if (entity == "GATE_SESSION_SCRIPT" && id > 0)
        {
            var gate = await db.Set<GateSessionScript>().AsNoTracking()
                .Where(s => s.Id == id)
                .Join(db.ProjectGateInstances.AsNoTracking(), s => s.ProjectGateInstanceId, g => g.Id,
                    (s, g) => new { g.Id, g.ProjectId, g.Code, s.Mode, s.MeetingId })
                .FirstOrDefaultAsync(ct);
            var ctx = await LoadProjectContextAsync(db, userId, roles, gate?.ProjectId, ct);
            var isOnlineMeeting = gate is not null
                && string.Equals(gate.Mode, "ONLINE", StringComparison.OrdinalIgnoreCase)
                && gate.MeetingId.HasValue;
            var gateCodeLabel = string.IsNullOrWhiteSpace(gate?.Code) ? "G3" : gate!.Code;

            if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                return isOnlineMeeting
                    ? ($"/project/meetings/{gate!.MeetingId!.Value}", $"Mở phòng họp trực tuyến Cổng {gateCodeLabel}")
                    : ("/project/timeline", $"Xem lịch Cổng kiểm duyệt {gateCodeLabel}");

            var isAssignedReviewer = gate is not null && await db.GateReviewerAssignments.AsNoTracking()
                .AnyAsync(a => a.GateInstanceId == gate.Id && a.ReviewerId == userId && a.Status != "REVOKED", ct);
            if (isAssignedReviewer)
                return isOnlineMeeting
                    ? ($"/review/projects/{gate!.ProjectId}/meetings/{gate.MeetingId!.Value}", $"Mở phòng họp trực tuyến Cổng {gateCodeLabel}")
                    : ("/review/gate-assignments", $"Xem lịch thẩm định {gateCodeLabel} được phân công");

            if (gate is not null && ctx.IsPrimarySupervisor)
                return ($"/supervisor/projects/{gate.ProjectId}/review-gates", "Xem tiến trình Cổng kiểm duyệt");

            if (gate is not null && ctx.DisciplineMentorMajorId is long mentorMajorId)
                return ($"/mentor/projects/{gate.ProjectId}/majors/{mentorMajorId}/review-gates", "Xem tiến trình Cổng kiểm duyệt");

            if (gate is not null && ctx.IsDepartmentStaff)
                return isOnlineMeeting
                    ? ("/department/projects/progress-matrix?tab=online-schedule", $"Quản lý lịch họp trực tuyến {gateCodeLabel}")
                    : ($"/department/projects/{gate.ProjectId}/review-gates", "Xem tiến trình Cổng kiểm duyệt");

            if (ctx.IsLecturer)
                return ("/review/gate-assignments", $"Xem lịch thẩm định {gateCodeLabel}");
        }

        if (entity == "REVIEW_GATE_ASSIGNMENT" || type is "REVIEW_GATE_ASSIGNED" or "REVIEW_GATE_REVOKED")
            return ("/review/gate-assignments", "Mở hàng đợi thẩm định cổng");

        if (entity == "PROJECT_GATE" && id > 0)
        {
            var projectId = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => g.Id == id)
                .Select(g => (long?)g.ProjectId)
                .FirstOrDefaultAsync(ct);
            var ctx = await LoadProjectContextAsync(db, userId, roles, projectId, ct);
            if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                return ("/project/timeline", "Xem tiến trình Cổng kiểm duyệt");

            var isAssignedReviewer = await db.GateReviewerAssignments.AsNoTracking()
                .AnyAsync(a => a.GateInstanceId == id && a.ReviewerId == userId && a.Status != "REVOKED", ct);
            if (isAssignedReviewer)
                return ("/review/gate-assignments", "Mở hàng đợi thẩm định cổng");

            if (projectId is long pid && ctx.IsPrimarySupervisor)
                return ($"/supervisor/projects/{pid}/review-gates", "Xem tiến trình Cổng kiểm duyệt");
            if (projectId is long mpid && ctx.DisciplineMentorMajorId is long mentorMajorId)
                return ($"/mentor/projects/{mpid}/majors/{mentorMajorId}/review-gates", "Xem tiến trình Cổng kiểm duyệt");
            if (projectId is long dpid && ctx.IsDepartmentStaff)
                return ($"/department/projects/{dpid}/review-gates", "Xem tiến trình Cổng kiểm duyệt");
            if (ctx.IsDepartmentStaff)
                return ("/department/projects/progress-matrix", "Mở ma trận tiến trình cổng");
        }

        if (entity == "PROGRESS_REPORT" && id > 0)
        {
            var projectId = await db.ProgressReports.AsNoTracking()
                .Where(r => r.Id == id)
                .Select(r => (long?)r.ProjectId)
                .FirstOrDefaultAsync(ct);
            var ctx = await LoadProjectContextAsync(db, userId, roles, projectId, ct);
            if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer))
                return ($"/project/reports/{id}", "Xem chi tiết báo cáo tiến độ");
            if (projectId is long pid && ctx.IsPrimarySupervisor)
                return ($"/supervisor/projects/{pid}/reports/{id}", "Xem và nhận xét báo cáo tiến độ");
            if (projectId is long mpid && ctx.DisciplineMentorMajorId is long mentorMajorId)
                return ($"/mentor/projects/{mpid}/majors/{mentorMajorId}/reports/{id}", "Xem báo cáo tiến độ");
            if (ctx.IsLecturer)
                return ("/supervisor/workspace", "Xem báo cáo tiến độ đồ án");
        }

        if (entity == "EVALUATION_ASSIGNMENT" && id > 0)
        {
            if (type == "EVALUATOR_REVOKED")
                return ("/evaluator/workspace", "Xem không gian chấm điểm");
            return ($"/evaluator/assignments/{id}",
                type == "COLD_EVALUATOR_ASSIGNED" ? "Mở phiếu chấm phản biện kín" : "Mở phiếu chấm đánh giá");
        }

        if (entity == "EVALUATION" && id > 0)
        {
            var projectId = await db.Evaluations.AsNoTracking()
                .Where(e => e.Id == id)
                .Select(e => (long?)e.ProjectId)
                .FirstOrDefaultAsync(ct);
            if (projectId is long pid && roles.Contains(AppRoles.DepartmentStaff))
                return ($"/department/projects/{pid}/evaluations", "Xem tiến độ chấm điểm đồ án");
            return ("/department/portfolio", "Xem danh mục đồ án Bộ môn");
        }

        if (entity == "TASK" && id > 0)
        {
            var projectId = await db.Tasks.AsNoTracking()
                .Where(t => t.Id == id)
                .Select(t => (long?)t.Milestone.ProjectId)
                .FirstOrDefaultAsync(ct);
            var ctx = await LoadProjectContextAsync(db, userId, roles, projectId, ct);
            if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer))
                return ($"/project/tasks/{id}", "Xem chi tiết công việc");
            if (projectId is long pid && ctx.IsPrimarySupervisor)
                return ($"/supervisor/projects/{pid}/tasks/{id}", "Xem chi tiết công việc");
            if (projectId is long mpid && ctx.DisciplineMentorMajorId is long mentorMajorId)
                return ($"/mentor/projects/{mpid}/majors/{mentorMajorId}/tasks/{id}", "Xem chi tiết công việc");
            if (ctx.IsLecturer)
                return ("/supervisor/workspace", "Xem công việc đồ án hướng dẫn");
        }

        if (entity is "DELIVERABLE" or "DELIVERABLE_VERSION" && id > 0)
        {
            var projectId = entity == "DELIVERABLE"
                ? await db.Deliverables.AsNoTracking().Where(d => d.Id == id).Select(d => (long?)d.ProjectId).FirstOrDefaultAsync(ct)
                : await db.DeliverableVersions.AsNoTracking().Where(v => v.Id == id).Select(v => (long?)v.Deliverable.ProjectId).FirstOrDefaultAsync(ct);
            var ctx = await LoadProjectContextAsync(db, userId, roles, projectId, ct);
            if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer))
                return ("/project/deliverables", "Xem sản phẩm bàn giao");
            if (projectId is long pid && ctx.IsPrimarySupervisor)
                return ($"/supervisor/projects/{pid}/deliverables", "Xem sản phẩm bàn giao");
            if (projectId is long mpid && ctx.DisciplineMentorMajorId is long mentorMajorId)
                return ($"/mentor/projects/{mpid}/majors/{mentorMajorId}/deliverables", "Xem sản phẩm bàn giao");
            if (ctx.IsLecturer)
                return ("/supervisor/workspace", "Xem đồ án hướng dẫn");
        }

        if (entity == "STUDENT_RESULT" || type is "STUDENT_RESULT_PUBLISHED" or "PROJECT_RESULT_PUBLISHED")
        {
            long? projectId = entity == "PROJECT" && id > 0
                ? id
                : entity == "STUDENT_RESULT" && id > 0
                    ? await db.Set<StudentResult>().AsNoTracking().Where(r => r.Id == id).Select(r => (long?)r.ProjectId).FirstOrDefaultAsync(ct)
                    : null;
            var ctx = await LoadProjectContextAsync(db, userId, roles, projectId, ct);
            if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                return ("/project/result", "Xem kết quả đồ án");
            if (projectId is long pid && ctx.IsPrimarySupervisor)
                return ($"/supervisor/projects/{pid}/result", "Xem kết quả đồ án hướng dẫn");
            if (projectId is long dpid && ctx.IsDepartmentStaff)
                return ($"/department/projects/{dpid}/result", "Xem bảng kết quả đồ án");
        }

        if (entity == "TEAM_INVITATION" || entity == "TEAM" || entity == "TEAM_LEADER_CHANGE_REQUEST"
            || type is "TEAM_LEADER_FORCED" or "TEAM_LEADER_TRANSFERRED_ON_WITHDRAWAL")
        {
            if (roles.Contains(AppRoles.Student))
                return ("/team", "Mở quản lý nhóm");
            if (roles.Contains(AppRoles.Lecturer))
                return ("/supervisor/workspace", "Xem đồ án hướng dẫn");
            if (roles.Contains(AppRoles.DepartmentStaff))
                return ("/department/portfolio", "Xem danh mục đồ án Bộ môn");
        }

        if (entity is "SUPERVISOR_REQUEST" or "SUPERVISOR_ASSIGNMENT"
            || type is "SUPERVISOR_DIRECTLY_ASSIGNED" or "SUPERVISOR_REPLACED" or "SUPERVISOR_SLOT_RELEASED")
        {
            if (roles.Contains(AppRoles.Student) && !roles.Contains(AppRoles.Lecturer))
                return ("/project/supervisor", "Xem thông tin giảng viên hướng dẫn");
            if (roles.Contains(AppRoles.Lecturer))
                return ("/supervisor/workspace", "Mở không gian giảng viên hướng dẫn");
        }

        if (entity == "RUBRIC")
            return ("/academic/rubrics", "Mở quản lý bộ tiêu chí Rubric");

        if (entity == "DEPARTMENT" || type == "DEPARTMENT_DAILY_DIGEST")
            return ("/department/portfolio", "Mở danh mục đồ án Bộ môn");

        if (entity == "PROJECT_REVIEW")
            return ("/department/projects/review", "Mở hàng đợi thẩm định đề cương");

        if (entity == "REVIEW_GATE")
            return roles.Contains(AppRoles.DepartmentStaff)
                ? ("/department/projects/progress-matrix", "Mở ma trận tiến trình cổng")
                : ("/review/gate-assignments", "Mở hàng đợi thẩm định cổng");

        if (entity == "USER" && type == "ACCOUNT_LOCKED_WITH_OBLIGATIONS")
        {
            if (roles.Contains(AppRoles.DepartmentStaff))
                return ("/department/portfolio", "Kiểm tra đồ án bị ảnh hưởng");
            if (roles.Contains(AppRoles.Admin) && id > 0)
                return ($"/admin/access/users/{id}", "Xem hồ sơ tài khoản");
        }

        // Project-scoped & PROJECT_STATUS_HISTORY notifications
        long? resolvedProjectId = entity == "PROJECT" && id > 0 ? id : null;
        if (resolvedProjectId is null && entity == "PROJECT_STATUS_HISTORY" && id > 0)
        {
            resolvedProjectId = await db.ProjectStatusHistories.AsNoTracking()
                .Where(h => h.Id == id)
                .Select(h => (long?)h.ProjectId)
                .FirstOrDefaultAsync(ct);
        }

        if (resolvedProjectId is long projId)
        {
            var ctx = await LoadProjectContextAsync(db, userId, roles, projId, ct);

            if (type.StartsWith("APPEAL_", StringComparison.Ordinal))
            {
                if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                    return ("/project/result", "Xem thông tin phúc khảo kết quả");
                if (ctx.IsLecturer || ctx.IsDepartmentStaff)
                    return ($"/review/projects/{projId}/corrections", "Xem và xử lý yêu cầu phúc khảo");
            }

            if (type is "FINAL_SUBMISSION_LOCKED" or "FINAL_LOCK_REQUESTED" or "FINAL_LOCK_RETURNED"
                or "FINAL_SUBMISSION_REOPENED" or "FINAL_SUBMISSION_DEADLINE_REMINDER" or "FINAL_SUBMISSION_OVERDUE")
            {
                if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                    return ("/project/final-submission", "Xem hồ sơ bàn giao cuối kỳ");
                if (ctx.IsPrimarySupervisor)
                    return ($"/supervisor/projects/{projId}/final-submission", "Xem hồ sơ bàn giao cuối kỳ");
                if (ctx.DisciplineMentorMajorId is long mmId)
                    return ($"/mentor/projects/{projId}/majors/{mmId}/final-submission", "Xem hồ sơ bàn giao cuối kỳ");
                if (ctx.IsDepartmentStaff)
                    return type == "FINAL_SUBMISSION_LOCKED"
                        ? ($"/department/projects/{projId}/evaluators", "Phân công người chấm ngay")
                        : ($"/department/projects/{projId}/final-submission", "Xem hồ sơ bàn giao cuối kỳ");
            }

            if (type == "COLD_DEADLINE_EXTENDED")
            {
                if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                    return ("/project/cold-reports", "Xem hồ sơ Chấm nguội");
                if (ctx.IsPrimarySupervisor)
                    return ($"/supervisor/projects/{projId}/cold-reports", "Xem hồ sơ Chấm nguội");
                if (ctx.DisciplineMentorMajorId is long mmId)
                    return ($"/mentor/projects/{projId}/majors/{mmId}/cold-reports", "Xem hồ sơ Chấm nguội");
                if (ctx.IsDepartmentStaff)
                    return ($"/department/projects/{projId}/cold-reports", "Xem hồ sơ Chấm nguội");
            }

            if (type is "GATE_PASSED_PROCESS_SCORING_READY" or "GATE_INDIVIDUAL_PROCESS_SCORE_REOPENED")
            {
                if (ctx.IsLecturer)
                    return ($"/supervisor/projects/{projId}/individual-process", "Mở bảng điểm quá trình 20%");
            }

            if (type is "PROJECT_RISK_ALERT" or "PROJECT_RISK_HIGH" or "PROJECT_RISK_CRITICAL" or "PROJECT_RISK_MEDIUM")
            {
                if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                    return ("/project/overview", "Xem tình trạng tiến độ đồ án");
                if (ctx.IsPrimarySupervisor)
                    return ($"/supervisor/projects/{projId}/workspace", "Mở không gian đồ án hướng dẫn");
                if (ctx.IsDepartmentStaff)
                    return ($"/department/projects/{projId}/risk", "Xem cảnh báo rủi ro đồ án");
            }

            if (type == "ACADEMIC_BLUEPRINT_APPLIED")
            {
                if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                    return ("/project/timeline", "Xem lộ trình Cổng kiểm duyệt");
                if (ctx.IsPrimarySupervisor)
                    return ($"/supervisor/projects/{projId}/review-gates", "Xem lộ trình đồ án");
                if (ctx.DisciplineMentorMajorId is long mmId)
                    return ($"/mentor/projects/{projId}/majors/{mmId}/review-gates", "Xem lộ trình đồ án");
                if (ctx.IsDepartmentStaff)
                    return ($"/department/projects/{projId}/governance", "Xem điều phối đồ án");
            }

            if (type is "PROJECT_APPROVED" or "PROJECT_REJECTED" or "PROJECT_REVISION_REQUESTED"
                or "PROJECT_PROPOSAL_LEAD_OVERRIDE" or "PROJECT_SUBMITTED_FOR_REVIEW")
            {
                if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                    return ("/projects/lifecycle", "Xem hồ sơ đề tài đồ án");
                if (ctx.IsDepartmentStaff)
                    return ($"/department/projects/review/{projId}", "Xem hồ sơ thẩm định đề tài");
                if (ctx.IsLecturer)
                    return ("/supervisor/workspace", "Xem đồ án hướng dẫn");
            }

            if (type is "PROJECT_ACTIVATED" or "PROJECT_FORCE_ACTIVATED")
            {
                if (ctx.IsActiveStudentMember || (ctx.IsStudent && !ctx.IsLecturer && !ctx.IsDepartmentStaff))
                    return ("/project/workspace", "Mở không gian thực hiện đồ án");
                if (ctx.IsPrimarySupervisor)
                    return ($"/supervisor/projects/{projId}/workspace", "Mở không gian đồ án hướng dẫn");
                if (ctx.DisciplineMentorMajorId is long mmId)
                    return ($"/mentor/projects/{projId}/majors/{mmId}/workspace", "Mở không gian hướng dẫn chuyên ngành");
                if (ctx.IsDepartmentStaff)
                    return ($"/department/projects/{projId}/governance", "Xem điều phối đồ án");
            }
        }

        return ("/notifications", "Mở trung tâm thông báo AI-PMS");
    }

    private static async Task<RecipientContext> LoadProjectContextAsync(
        AipmsDbContext db,
        long userId,
        HashSet<string> roles,
        long? projectId,
        CancellationToken ct)
    {
        if (projectId is not long pid || pid <= 0)
            return new(roles, false, false, null);

        var isStudentMember = await db.TeamMembers.AsNoTracking()
            .AnyAsync(m => m.UserId == userId && m.LeftAt == null
                && m.Team.Project != null && m.Team.Project.Id == pid, ct);

        if (isStudentMember)
            return new(roles, true, false, null);

        var assignment = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == pid && a.EndedAt == null && a.SupervisorProfile.UserId == userId)
            .OrderByDescending(a => a.IsPrimary)
            .Select(a => new { a.IsPrimary, a.AssignmentType, a.MajorId })
            .FirstOrDefaultAsync(ct);

        if (assignment is null)
            return new(roles, false, false, null);

        var isPrimary = assignment.IsPrimary || string.Equals(assignment.AssignmentType, "PRIMARY", StringComparison.OrdinalIgnoreCase);
        var mentorMajor = !isPrimary && string.Equals(assignment.AssignmentType, "DISCIPLINE_MENTOR", StringComparison.OrdinalIgnoreCase)
            ? assignment.MajorId
            : null;
        return new(roles, false, isPrimary, mentorMajor);
    }

    private static string? NormalizeBaseUrl(string? baseUrl)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri.GetLeftPart(UriPartial.Authority);
        }
        return null;
    }
}
