using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Deliverables.DTOs;
using AIPMS.Application.Features.Deliverables.Services;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.Files.Abstractions;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Application.Features.ReviewGates.Abstractions;
using AIPMS.Domain.Exceptions;
using AIPMS.Infrastructure.Persistence.Generated;
using UserModel = AIPMS.Infrastructure.Persistence.Generated.Models.User;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class ReviewGateService(AipmsDbContext db, ICurrentUser current, IProjectRepository transactions,
    IAuditTrail audit, TimeProvider clock, IFileStorage storage, ColdSubmissionService cold,
    IFileSecurityScanner scanner, ISignedPreviewTokenService previewTokens, IOfficePreviewService officePreview,
    AIPMS.Application.Features.Semesters.Abstractions.IWorkingDayCalculator? workingDayCalculator = null,
    IOfficePdfPrewarmer? pdfPrewarmer = null) : IReviewGateService
{
    private long Actor => current.UserId ?? throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private async Task NotifyGateChanged(long projectId, long gateId, string gateCode, string eventName, CancellationToken ct,
        bool enqueueEmail = false, bool includeDepartmentStaff = false)
    {
        var recipientsQuery = db.Users.AsNoTracking()
            .Where(u => u.Status == "ACTIVE" && u.Id != Actor &&
                (u.TeamMembers.Any(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.LeftAt == null) ||
                 db.SupervisorAssignments.Any(a => a.ProjectId == projectId && a.EndedAt == null && a.SupervisorProfile.UserId == u.Id) ||
                 db.GateReviewerAssignments.Any(a => a.GateInstanceId == gateId && a.ReviewerId == u.Id && a.Status != "REVOKED") ||
                 (includeDepartmentStaff
                    && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF")
                    && db.ProjectMajors.Any(pm => pm.ProjectId == projectId && pm.Major.IsActive && pm.Major.DepartmentId == u.DepartmentId))));
        var recipients = await recipientsQuery.Select(u => u.Id).Distinct().ToArrayAsync(ct);
        if (recipients.Length == 0) return;
        var project = await db.Projects.AsNoTracking().Where(p => p.Id == projectId)
            .Select(p => new { p.Code, p.Title, TeamCode = p.Team != null ? p.Team.Code : null, TeamName = p.Team != null ? p.Team.Name : null })
            .FirstOrDefaultAsync(ct);
        var gateMeta = await db.ProjectGateInstances.AsNoTracking().Where(g => g.Id == gateId)
            .Select(g => new { g.Title, g.Status, g.SubmissionDueAt, g.RevisionDueAt, g.WindowEnd, g.OverrideReason })
            .FirstOrDefaultAsync(ct);
        var actorName = await db.Users.AsNoTracking().Where(u => u.Id == Actor)
            .Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var projectCode = project?.Code;
        var projectFull = project is null ? null : NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var rawTitle = string.IsNullOrWhiteSpace(projectCode)
            ? $"Cập nhật cổng kiểm duyệt {gateCode}"
            : $"Cập nhật cổng kiểm duyệt {gateCode} - Đồ án {projectCode}";
        var title = NotificationDetailFormatter.Truncate(rawTitle);
        var now = Now;
        var gateDisplay = string.IsNullOrWhiteSpace(gateMeta?.Title) ? gateCode : $"{gateCode} – {gateMeta.Title}";
        var nextDeadline = gateMeta?.Status == "REVISION_REQUIRED"
            ? (gateMeta.RevisionDueAt ?? gateMeta.WindowEnd)
            : (gateMeta?.SubmissionDueAt ?? gateMeta?.WindowEnd);
        var flmUrl = (await V52.ExternalPortalUrlResolver.ResolveForProjectAsync(db, null, projectId, null, ct)).FlmUrl;
        var lead = projectFull is null ? eventName : $"Đồ án {projectFull}: {eventName}";
        var content = NotificationDetailFormatter.BuildBody(
            lead,
            [
                ("Đồ án", projectFull),
                ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(project?.TeamCode, project?.TeamName)),
                ("Chặng", gateDisplay),
                ("Trạng thái hiện tại", gateMeta is null ? null : GateStatusLabel(gateMeta.Status)),
                ("Hạn mốc liên quan", nextDeadline.HasValue ? $"{NotificationDetailFormatter.FormatVnDateTime(nextDeadline.Value)} (Việt Nam, UTC+7)" : null),
                ("Tài liệu gợi ý tham khảo (FLM)", flmUrl),
                ("Người thực hiện", actorName),
                ("Thời điểm cập nhật", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                ("Lý do ghi đè", eventName.Contains("ghi đè", StringComparison.OrdinalIgnoreCase) ? gateMeta?.OverrideReason : null)
            ]);
        var notification = new AIPMS.Infrastructure.Persistence.Generated.Models.Notification
        {
            CreatedBy = Actor,
            NotificationType = "REVIEW_GATE_UPDATED",
            Title = title,
            Content = content,
            RelatedEntityType = "PROJECT_GATE",
            RelatedEntityId = gateId,
            CreatedAt = now,
            UpdatedAt = now,
            NotificationRecipients = recipients.Select(id => new AIPMS.Infrastructure.Persistence.Generated.Models.NotificationRecipient
            {
                UserId = id, CreatedAt = now, UpdatedAt = now, DeliveredAt = now
            }).ToArray()
        };
        db.Notifications.Add(notification);
        await db.SaveChangesAsync(ct);
        if (enqueueEmail)
        {
            db.AddRange(notification.NotificationRecipients.Select(r => new AIPMS.Infrastructure.Persistence.Models.NotificationEmailDelivery
            {
                NotificationRecipientId = r.Id,
                NextAttemptAt = now
            }));
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task NotifyPrimarySupervisorProcessScoringReadyAsync(ProjectGateInstance gate, string? previousStatus, CancellationToken ct)
    {
        // AI-PMS V5.2 (FPTU): 20% process scoring is decommissioned — do not emit GATE_PASSED_PROCESS_SCORING_READY.
        await Task.CompletedTask;
        return;
#pragma warning disable CS0162
        if (gate.Sequence is < 1 or > 3) return;
        if (!string.Equals(gate.Status, "PASSED", StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(previousStatus, "PASSED", StringComparison.OrdinalIgnoreCase)) return;

        var primarySupervisorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(
            db, gate.ProjectId, primaryOnly: true, ct);
        var allSupervisorAndMentorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(
            db, gate.ProjectId, primaryOnly: false, ct);
        var mentorOnlyIds = allSupervisorAndMentorIds.Except(primarySupervisorIds).ToArray();
        if (primarySupervisorIds.Length == 0 && mentorOnlyIds.Length == 0) return;

        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == gate.ProjectId)
            .Select(p => new { p.Code, p.Title, TeamCode = p.Team != null ? p.Team.Code : null, TeamName = p.Team != null ? p.Team.Name : null })
            .FirstOrDefaultAsync(ct);
        var projectCode = project?.Code ?? $"#{gate.ProjectId}";
        var projectLabel = project is null
            ? projectCode
            : NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var rawTitle = $"Cổng {gate.Code} đã đạt — Mời chấm điểm quá trình 20% ({projectCode})";
        var title = NotificationDetailFormatter.Truncate(rawTitle);
        var gateLabel = string.IsNullOrWhiteSpace(gate.Title) ? gate.Code : $"{gate.Code} – {gate.Title}";

        if (primarySupervisorIds.Length > 0)
        {
            var primaryBody = NotificationDetailFormatter.BuildBody(
                $"Đồ án {projectLabel} vừa đạt cổng kiểm duyệt {gate.Code}. Mời GVHD Chính mở bảng điểm quá trình cá nhân (trọng số 20%) để chấm điểm cho từng sinh viên.",
                [
                    ("Đồ án", projectLabel),
                    ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(project?.TeamCode, project?.TeamName)),
                    ("Cổng kiểm duyệt đã đạt", gateLabel),
                    ("Hạng mục cần chấm", "Điểm quá trình cá nhân (20%)"),
                    ("Thời điểm ghi nhận", $"{NotificationDetailFormatter.FormatVnDateTime(Now)} (Việt Nam, UTC+7)")
                ]);
            await V4WorkflowNotificationHelper.EmitAsync(
                db,
                Actor,
                "GATE_PASSED_PROCESS_SCORING_READY",
                title,
                primaryBody,
                "PROJECT",
                gate.ProjectId,
                primarySupervisorIds,
                Now,
                enqueueEmail: true,
                ct,
                excludeActor: false);
        }

        if (mentorOnlyIds.Length > 0)
        {
            var mentorTitle = $"Cổng {gate.Code} đã đạt ({projectCode})";
            if (mentorTitle.Length > 255) mentorTitle = mentorTitle[..255];
            await V4WorkflowNotificationHelper.EmitAsync(
                db,
                Actor,
                "GATE_PASSED_MENTOR_NOTICE",
                mentorTitle,
                $"Đồ án {projectLabel} vừa đạt cổng kiểm duyệt {gate.Code}. Bạn có thể bổ sung nhận xét chuyên ngành để hỗ trợ GVHD chính đánh giá điểm quá trình.",
                "PROJECT",
                gate.ProjectId,
                mentorOnlyIds,
                Now,
                enqueueEmail: false,
                ct,
                excludeActor: false);
        }
    }

    private static string GateStatusLabel(string status) => status switch
    {
        "PASSED" => "Đạt",
        "REVISION_REQUIRED" => "Cần chỉnh sửa",
        "IN_REVIEW" => "Đang kiểm duyệt",
        "FAILED" => "Không đạt",
        _ => "Đã cập nhật"
    };

    private async Task<bool> IsStaff(CancellationToken ct) => await db.Users.AnyAsync(u => u.Id == Actor && u.Status == "ACTIVE" &&
        u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN" || r.Role.Code == "DEPARTMENT_STAFF"), ct);
    private async Task<bool> IsAdmin(CancellationToken ct) => await db.Users.AnyAsync(u => u.Id == Actor && u.Status == "ACTIVE" &&
        u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN"), ct);

    private async Task RequireStaff(CancellationToken ct)
    { if (!await IsStaff(ct)) throw new ForbiddenException("Academic staff access is required."); }

    private async Task RequireDepartmentStaff(CancellationToken ct)
    {
        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == Actor && u.Status == "ACTIVE")
            .Select(u => new
            {
                IsAdmin = u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN"),
                IsStaff = u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF")
            })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException("An active account is required.");
        if (!actor.IsStaff)
        {
            throw new ForbiddenException(
                actor.IsAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot mutate review gate assignments or decisions."
                    : "Academic department staff access is required.",
                actor.IsAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : null);
        }
    }

    private async Task<UserModel> RequireTemplateStaffUser(CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking()
            .Include(u => u.UserRoleUsers).ThenInclude(r => r.Role)
            .Include(u => u.Department).ThenInclude(d => d!.Organization)
            .FirstOrDefaultAsync(u => u.Id == Actor && u.Status == "ACTIVE", ct);

        if (user == null)
            throw new ForbiddenException("An active account is required.");

        var roles = user.UserRoleUsers.Select(r => r.Role.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool isAdmin = roles.Contains("ADMIN");
        bool isStaff = roles.Contains("DEPARTMENT_STAFF");

        if (isAdmin && !isStaff)
            throw new ForbiddenException("Administrative accounts without academic department staff authority cannot manage review gate templates.", "TEMPLATE_AUTHORITY_ADMIN_NOT_ACADEMIC");

        if (!isStaff)
            throw new ForbiddenException("Academic staff access is required.");

        if (!user.DepartmentId.HasValue)
            throw new ForbiddenException("The account has no academic department scope.", "TEMPLATE_SCOPE_FORBIDDEN");

        return user;
    }

    private async Task RequireTemplateAuthority(long id, CancellationToken ct)
    {
        var user = await RequireTemplateStaffUser(ct);
        var row = await db.ReviewGateTemplates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new NotFoundException("ReviewGateTemplate", id);
        await ValidateTemplateScope(user, row.Mode, row.Major, row.ProjectPeriodId, ct);
    }

    private Task<UserModel> RequireTemplateAuthority(SaveReviewGateTemplateRequest input, CancellationToken ct) =>
        RequireTemplateAuthority(input.Mode, input.Major, input.ProjectPeriodId, ct);

    private async Task<UserModel> RequireTemplateAuthority(string mode, string? major, long? projectPeriodId, CancellationToken ct)
    {
        var user = await RequireTemplateStaffUser(ct);
        await ValidateTemplateScope(user, mode, major, projectPeriodId, ct);
        return user;
    }

    private async Task ValidateTemplateScope(UserModel user, string mode, string? major, long? projectPeriodId, CancellationToken ct)
    {
        var actorDepartmentId = user.DepartmentId!.Value;

        if (!string.IsNullOrWhiteSpace(major))
        {
            var majorNormalized = major.Trim();
            var majorTokens = majorNormalized.Split(new[] { '+', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (majorTokens.Length == 1 && !majorNormalized.Equals("INTERDISCIPLINARY", StringComparison.OrdinalIgnoreCase))
            {
                var majorRow = await db.Majors.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Code == majorNormalized || m.Name == majorNormalized || m.Id.ToString() == majorNormalized, ct);
                if (majorRow != null && majorRow.DepartmentId != actorDepartmentId)
                {
                    throw new ForbiddenException($"The account is outside the requested major scope '{majorNormalized}'.", "TEMPLATE_SCOPE_FORBIDDEN");
                }
            }
        }

        if (projectPeriodId.HasValue)
        {
            var period = await db.ProjectPeriods.AsNoTracking()
                .Include(p => p.AcademicSemester)
                .Include(p => p.Rubric)
                .FirstOrDefaultAsync(p => p.Id == projectPeriodId.Value, ct);

            if (period != null)
            {
                if (period.AcademicSemester != null && user.Department != null && period.AcademicSemester.OrganizationId != user.Department.OrganizationId)
                {
                    throw new ForbiddenException($"The account is outside the requested period organization scope '{projectPeriodId.Value}'.", "TEMPLATE_SCOPE_FORBIDDEN");
                }

                if (mode == "INTERDISCIPLINARY")
                {
                    var snapshotLead = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
                        .Where(s => s.ProjectPeriodId == projectPeriodId.Value)
                        .Select(s => (long?)s.LeadDepartmentId).FirstOrDefaultAsync(ct);

                    var topicLead = await db.Set<ProjectTopic>().AsNoTracking()
                        .Where(t => t.ProjectPeriodId == projectPeriodId.Value)
                        .Select(t => (long?)t.LeadDepartmentId).FirstOrDefaultAsync(ct);

                    var rubricDept = period.Rubric?.DepartmentId;

                    var leadDeptId = snapshotLead ?? topicLead ?? rubricDept;
                    if (leadDeptId.HasValue && leadDeptId.Value != actorDepartmentId)
                    {
                        throw new ForbiddenException($"Only the lead department may manage interdisciplinary templates for period '{projectPeriodId.Value}'.", "TEMPLATE_SCOPE_FORBIDDEN");
                    }
                }
                else
                {
                    if (period.Rubric?.DepartmentId != null && period.Rubric.DepartmentId.Value != actorDepartmentId)
                    {
                        throw new ForbiddenException($"The account is outside the requested period department scope '{projectPeriodId.Value}'.", "TEMPLATE_SCOPE_FORBIDDEN");
                    }
                }
            }
        }
    }

    private static void Page(int page, int size)
    { if (page is < 1 or > 100000 || size is < 1 or > 100) throw new ValidationException(new Dictionary<string, string[]> { ["page"] = ["Invalid bounded pagination."] }); }

    private async Task<IReadOnlyDictionary<long, (string Title, string FileName)>> LoadTemplateDocMetaAsync(
        IEnumerable<long?> docIds, CancellationToken ct)
    {
        var ids = docIds.Where(id => id.HasValue && id.Value > 0).Select(id => id!.Value).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<long, (string, string)>();
        var rows = await db.Set<DepartmentDocumentTemplate>().AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .Select(d => new { d.Id, d.Title, d.FileName })
            .ToArrayAsync(ct);
        return rows.ToDictionary(x => x.Id, x => (x.Title, x.FileName));
    }

    public async Task<IReadOnlyList<ReviewGateTemplateDto>> Templates(CancellationToken ct)
    {
        var user = await RequireTemplateStaffUser(ct);
        var rows = await db.ReviewGateTemplates.AsNoTracking().Include(x => x.Gates).ThenInclude(x => x.Requirements)
            .OrderByDescending(x => x.UpdatedAt).ToArrayAsync(ct);
        var templateDocs = await LoadTemplateDocMetaAsync(
            rows.SelectMany(r => r.Gates).SelectMany(g => g.Requirements).Select(req => req.TemplateDocumentId), ct);
        var visible = new List<ReviewGateTemplateDto>();
        foreach (var row in rows)
        {
            try
            {
                await ValidateTemplateScope(user, row.Mode, row.Major, row.ProjectPeriodId, ct);
                visible.Add(Map(row, templateDocs));
            }
            catch (ForbiddenException) { /* A template outside this department is omitted from the list. */ }
        }
        return visible;
    }

    public async Task<ReviewGateTemplateDto?> Template(long id, CancellationToken ct)
    {
        var user = await RequireTemplateStaffUser(ct);
        var row = await db.ReviewGateTemplates.AsNoTracking().Include(x => x.Gates).ThenInclude(x => x.Requirements)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is not null) await ValidateTemplateScope(user, row.Mode, row.Major, row.ProjectPeriodId, ct);
        if (row is null) return null;
        var templateDocs = await LoadTemplateDocMetaAsync(
            row.Gates.SelectMany(g => g.Requirements).Select(req => req.TemplateDocumentId), ct);
        return Map(row, templateDocs);
    }

    public Task<ReviewGateTemplateDto> SaveTemplate(SaveReviewGateTemplateRequest input, long? id, CancellationToken ct) =>
        transactions.InTransactionAsync(async token =>
        {
            var staffUser = await RequireTemplateAuthority(input, token);
            if (string.IsNullOrWhiteSpace(input.Code) || string.IsNullOrWhiteSpace(input.Name) || input.Gates is null || input.Gates.Count == 0)
                throw new ValidationException(new Dictionary<string, string[]> { ["template"] = ["Code, name and at least one gate are required."] });
            if (input.Mode is not ("SINGLE_MAJOR" or "INTERDISCIPLINARY")) throw new ValidationException(new Dictionary<string, string[]> { ["mode"] = ["Unsupported project mode."] });
            if (input.Gates.Any(g => g.Sequence < 1) || input.Gates.GroupBy(g => g.Sequence).Any(g => g.Count() > 1) || input.Gates.GroupBy(g => g.Code.Trim(), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                throw new ValidationException(new Dictionary<string, string[]> { ["gates"] = ["Gate codes and sequence numbers must be unique positive values."] });
            var weights = input.Gates.Select(g => g.Weight).ToArray();
            if (weights.Any(x => x is < 0 or > 100) || weights.Any(x => x.HasValue) && (weights.Any(x => !x.HasValue) || weights.Sum(x => x ?? 0) != 100m))
                throw new ValidationException(new Dictionary<string, string[]> { ["weights"] = ["Either leave all gate weights unset, or provide non-negative weights totaling 100."] });
            foreach (var requirement in input.Gates.SelectMany(g => g.Requirements ?? []))
            {
                var trimmedCode = requirement.Code?.Trim() ?? string.Empty;
                if (trimmedCode.Length is < 1 or > 50 || !System.Text.RegularExpressions.Regex.IsMatch(trimmedCode, "^[A-Za-z0-9][A-Za-z0-9_.-]{0,49}$"))
                    throw new ValidationException(new Dictionary<string, string[]> { ["requirements"] = ["Mã yêu cầu minh chứng chỉ được gồm chữ không dấu (A-Z), chữ số (0-9), dấu gạch ngang (-) hoặc gạch dưới (_), viết liền không khoảng trắng (tối đa 50 ký tự)."] });
                var normalizedScope = requirement.Scope.Trim().ToUpperInvariant();
                var isEachStudent = string.Equals(requirement.TargetCardinality, "EACH_STUDENT", StringComparison.OrdinalIgnoreCase);
                var validTarget = normalizedScope is "COMMON" or "INTEGRATION" && requirement.MajorId is null && requirement.TargetStudentId is null
                    || normalizedScope == "MAJOR_SPECIFIC" && requirement.MajorId is > 0 && requirement.TargetStudentId is null
                    || normalizedScope == "INDIVIDUAL" && ((requirement.MajorId is > 0 && requirement.TargetStudentId is > 0) || isEachStudent);
                if (normalizedScope is not ("COMMON" or "INTEGRATION" or "MAJOR_SPECIFIC" or "INDIVIDUAL") || !validTarget)
                    throw new ValidationException(new Dictionary<string, string[]> { ["requirements"] = ["Each requirement must have a valid COMMON, INTEGRATION, MAJOR_SPECIFIC, or INDIVIDUAL (or EACH_STUDENT) target."] });
            }

            // CL-05: Validate every non-null TemplateDocumentId exists, is PUBLISHED, and belongs to the actor's Organization.
            var requestedTemplateDocIds = input.Gates
                .SelectMany(g => g.Requirements ?? [])
                .Where(r => r.TemplateDocumentId.HasValue)
                .Select(r => r.TemplateDocumentId!.Value)
                .Distinct()
                .ToArray();
            if (requestedTemplateDocIds.Length > 0)
            {
                if (requestedTemplateDocIds.Any(docId => docId <= 0))
                    throw new DomainException(
                        "Template document reference must point to an active PUBLISHED document in your organization.",
                        "INVALID_TEMPLATE_DOCUMENT");

                var actorOrgId = staffUser.Department?.OrganizationId
                    ?? await db.Departments.AsNoTracking()
                        .Where(d => d.Id == staffUser.DepartmentId!.Value)
                        .Select(d => (long?)d.OrganizationId)
                        .SingleOrDefaultAsync(token);

                var validTemplateDocIds = actorOrgId.HasValue
                    ? (await (from doc in db.Set<DepartmentDocumentTemplate>().AsNoTracking()
                              join major in db.Majors.AsNoTracking() on doc.MajorId equals major.Id
                              join dept in db.Departments.AsNoTracking() on major.DepartmentId equals dept.Id
                              where requestedTemplateDocIds.Contains(doc.Id)
                                  && doc.Status == "PUBLISHED"
                                  && dept.OrganizationId == actorOrgId.Value
                              select doc.Id)
                        .ToListAsync(token)).ToHashSet()
                    : new HashSet<long>();

                if (requestedTemplateDocIds.Any(docId => !validTemplateDocIds.Contains(docId)))
                    throw new DomainException(
                        "One or more referenced template documents do not exist, are not PUBLISHED, or belong to another organization.",
                        "INVALID_TEMPLATE_DOCUMENT");
            }
            ReviewGateTemplate row;
            if (id.HasValue)
            {
                row = await db.ReviewGateTemplates.Include(x => x.Gates).ThenInclude(x => x.Requirements).SingleOrDefaultAsync(x => x.Id == id, token)
                    ?? throw new NotFoundException("ReviewGateTemplate", id.Value);
                await RequireTemplateAuthority(row.Mode, row.Major, row.ProjectPeriodId, token);
                if (row.Status == "PUBLISHED") throw new ConflictException("Published templates are immutable; create a new version.");
                CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
                db.ReviewGateRequirements.RemoveRange(row.Gates.SelectMany(x => x.Requirements));
                db.ReviewGateDefinitions.RemoveRange(row.Gates);
            }
            else row = new ReviewGateTemplate { CreatedBy = Actor, CreatedAt = Now };
            row.ProjectPeriodId = input.ProjectPeriodId; row.Code = input.Code.Trim(); row.Name = input.Name.Trim();
            if (!int.TryParse(input.Version.Split('.', 2)[0], out var version) || version <= 0) throw new ValidationException(new Dictionary<string, string[]> { ["version"] = ["Version must be a positive number such as 1.0."] });
            row.Mode = input.Mode; row.Major = input.Major?.Trim() ?? ""; row.Version = version;
            row.Status = "DRAFT"; row.UpdatedAt = Now; row.ConcurrencyToken = Guid.NewGuid();
            row.Gates = input.Gates.OrderBy(x => x.Sequence).Select(g => new ReviewGateDefinition
            {
                Code = g.Code.Trim(), Sequence = g.Sequence, Title = g.Title.Trim(), Objective = g.Objective?.Trim() ?? "",
                Required = g.Required, BlockNextGate = g.BlockNextGate, BlocksDefense = g.BlocksDefense,
                Weight = g.Weight,
                WindowStart = g.Start?.ToUniversalTime(), WindowEnd = g.End?.ToUniversalTime(),
                ReviewerPolicy = g.ReviewerPolicy.Trim(), ReviewScope = g.ReviewScope.Trim(),
                Requirements = (g.Requirements ?? []).Select(r => new ReviewGateRequirement
                {
                    Code = r.Code.Trim(), Title = r.Title.Trim(), Description = r.Description?.Trim(), Type = r.Type.Trim(),
                    Scope = r.Scope.Trim().ToUpperInvariant(), MajorId = r.MajorId, TargetStudentId = r.TargetStudentId,
                    Verification = r.Verification.Trim(), Required = r.Required,
                    TemplateDocumentId = r.TemplateDocumentId.HasValue && r.TemplateDocumentId.Value > 0 ? r.TemplateDocumentId.Value : null,
                    TargetCardinality = string.IsNullOrWhiteSpace(r.TargetCardinality) ? "PROJECT" : r.TargetCardinality.Trim().ToUpperInvariant()
                }).ToList()
            }).ToList();
            if (!id.HasValue) db.ReviewGateTemplates.Add(row);
            await db.SaveChangesAsync(token);
            await audit.RecordAsync(new(Actor, "REVIEW_GATE_TEMPLATE_SAVED", "REVIEW_GATE_TEMPLATE", row.Id,
                new Dictionary<string, object?> { ["code"] = row.Code, ["version"] = row.Version }), token);
            var fresh = await db.ReviewGateTemplates.AsNoTracking().Include(x => x.Gates).ThenInclude(x => x.Requirements).SingleAsync(x => x.Id == row.Id, token);
            var templateDocs = await LoadTemplateDocMetaAsync(
                fresh.Gates.SelectMany(g => g.Requirements).Select(req => req.TemplateDocumentId), token);
            return Map(fresh, templateDocs);
        }, ct);

    public Task<ReviewGateTemplateDto> PublishTemplate(long id, PublishReviewGateTemplateRequest? input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireTemplateAuthority(id, token);
        var row = await db.ReviewGateTemplates.Include(x => x.Gates).ThenInclude(x => x.Requirements).SingleOrDefaultAsync(x => x.Id == id, token)
            ?? throw new NotFoundException("ReviewGateTemplate", id);
        if (input is null || string.IsNullOrWhiteSpace(input.ConcurrencyToken))
            throw new ValidationException(new Dictionary<string, string[]> { ["concurrencyToken"] = ["A concurrency token is required to publish a template."] });
        CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
        if (row.Gates.Count == 0 || row.Gates.Any(g => g.Requirements.Count == 0)) throw new ValidationException(new Dictionary<string, string[]> { ["gates"] = ["Every gate must have at least one requirement."] });
        var templateDocs = await LoadTemplateDocMetaAsync(
            row.Gates.SelectMany(g => g.Requirements).Select(req => req.TemplateDocumentId), token);
        if (row.Status == "PUBLISHED") return Map(row, templateDocs);
        row.Status = "PUBLISHED"; row.UpdatedAt = Now; row.ConcurrencyToken = Guid.NewGuid(); await db.SaveChangesAsync(token);
        await audit.RecordAsync(new(Actor, "REVIEW_GATE_TEMPLATE_PUBLISHED", "REVIEW_GATE_TEMPLATE", id, new Dictionary<string, object?> { ["version"] = row.Version }), token);
        return Map(row, templateDocs);
    }, ct);

    public Task DeleteTemplate(long id, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireTemplateAuthority(id, token);
        var row = await db.ReviewGateTemplates.Include(x => x.Gates).ThenInclude(x => x.Requirements).SingleOrDefaultAsync(x => x.Id == id, token)
            ?? throw new NotFoundException("ReviewGateTemplate", id);
        if (!string.Equals(row.Status, "DRAFT", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("Chỉ được xóa mẫu tiến trình ở trạng thái Bản nháp (DRAFT). Mẫu đã công bố không thể xóa.");
        if (await db.ProjectGateInstances.AsNoTracking().AnyAsync(x => x.TemplateId == id, token))
            throw new ConflictException("Mẫu tiến trình này đang được sử dụng bởi đồ án nên không thể xóa.");

        var code = row.Code;
        var name = row.Name;
        var version = row.Version;
        db.ReviewGateRequirements.RemoveRange(row.Gates.SelectMany(x => x.Requirements));
        db.ReviewGateDefinitions.RemoveRange(row.Gates);
        db.ReviewGateTemplates.Remove(row);
        await db.SaveChangesAsync(token);

        await audit.RecordAsync(new(Actor, "REVIEW_GATE_TEMPLATE_DELETED", "REVIEW_GATE_TEMPLATE", id,
            new Dictionary<string, object?> { ["code"] = code, ["name"] = name, ["version"] = version }), token);
        return true;
    }, ct);

    public Task<StudentReviewTimelineDto> Timeline(long projectId, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId, token)
            ?? throw new NotFoundException("Project", projectId);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token);
        await RequireProjectRead(projectId, scope, token);
        var instances = await EnsureInstances(project, scope, token);
        return await TimelineDto(project, scope, instances, token);
    }, ct);

    public async Task<StudentReviewTimelineDto> MyTimeline(CancellationToken ct)
    {
        var projectId = await db.Projects.AsNoTracking()
            .Where(x => x.Team.TeamMembers.Any(m => m.UserId == Actor && m.LeftAt == null))
            .OrderByDescending(x => x.Status == "ACTIVE").ThenByDescending(x => x.UpdatedAt)
            .Select(x => (long?)x.Id).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("ActiveProject", Actor);
        return await Timeline(projectId, ct);
    }

    private static bool IsExternalLinkRequirement(string? type) =>
        string.Equals(type, "EXTERNAL_LINK", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "LINK", StringComparison.OrdinalIgnoreCase);

    public Task<StudentReviewTimelineDto> SubmitEvidence(long projectId, string gateCode, SubmitReviewGateEvidenceRequest input, CancellationToken ct) =>
        transactions.InTransactionAsync(async token =>
        {
            var project = await db.Projects.SingleOrDefaultAsync(x => x.Id == projectId, token) ?? throw new NotFoundException("Project", projectId);
            if (project.Status != "ACTIVE")
                throw new ConflictException("Review gate evidence can only be uploaded while the project is ACTIVE (D18).", WorkflowErrorCodes.ProjectNotActive);
            var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token);
            var instances = await EnsureInstances(project, scope, token);
            var gate = instances.SingleOrDefault(x => x.Code == gateCode) ?? throw new NotFoundException("ProjectGate", 0);
            if (gate.Status is "PASSED" or "FAILED" || gate.DecisionSource == "OVERRIDE")
                throw new ConflictException("Passed, failed, or overridden review gates are locked. Lead department staff must reopen the gate first.", WorkflowErrorCodes.GateImmutableLocked);
            var now = Now;
            var effectiveDue = gate.Status == "REVISION_REQUIRED" ? (gate.RevisionDueAt ?? gate.WindowEnd) : (gate.SubmissionDueAt ?? gate.WindowEnd);
            if ((gate.WindowStart.HasValue && now < gate.WindowStart.Value) || (effectiveDue.HasValue && now > effectiveDue.Value))
                throw new ConflictException("The review gate submission window is closed.", WorkflowErrorCodes.GateWindowClosed);
            var requirementId = ParseId(input.RequirementId, "requirementId");
            var req = gate.Requirements.SingleOrDefault(x => x.Id == requirementId) ?? throw new NotFoundException("ReviewGateRequirement", requirementId);
            await RequireEvidenceDraftUploader(projectId, req, token);
            var externalLink = IsExternalLinkRequirement(req.Type);
            if (string.Equals(req.Type, "FILE", StringComparison.OrdinalIgnoreCase))
                throw new ValidationException(new Dictionary<string, string[]> { ["file"] = ["FILE requirements must use multipart upload."] });
            if (externalLink)
            {
                if (!Uri.TryCreate(input.LinkUrl, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(link.Host))
                    throw new ValidationException(new Dictionary<string, string[]> { ["linkUrl"] = ["A valid https URL is required for an external-link requirement."] });
            }
            if (gate.ReviewEligibility == "BLOCKED" && gate.Status != "REVISION_REQUIRED") throw new ConflictException("The previous gate must be passed before submitting evidence.");
            if (!externalLink && (string.IsNullOrWhiteSpace(input.ArtifactName) || input.ArtifactName.Length > 255)) throw new ValidationException(new Dictionary<string, string[]> { ["artifactName"] = ["A valid artifact name is required."] });
            var latest = await db.GateEvidence.Where(x => x.RequirementId == req.Id).OrderByDescending(x => x.Version).FirstOrDefaultAsync(token);
            if (input.ExpectedVersion != (latest?.Version ?? 0)) throw new ConflictException("The evidence changed; reload before submitting.");
            CheckToken(gate.ConcurrencyToken, input.ConcurrencyToken);
            var evidence = new GateEvidence { ProjectId = projectId, RequirementId = req.Id, Version = (latest?.Version ?? 0) + 1,
                ArtifactName = externalLink ? input.LinkUrl!.Trim() : input.ArtifactName.Trim(), LinkUrl = externalLink ? input.LinkUrl!.Trim() : null,
                ContentType = externalLink ? "text/uri-list" : "application/octet-stream", Notes = input.Notes?.Trim(), SubmittedBy = Actor, SubmittedAt = now, Status = "SUBMITTED" };
            db.GateEvidence.Add(evidence);
            await db.SaveChangesAsync(token);
            // TK-W2-07: Draft evidence upload saves the draft only; SubmitForReview freezes the package and transitions to IN_REVIEW.
            req.LatestEvidenceId = evidence.Id; req.VerificationStatus = "SUBMITTED"; gate.ConcurrencyToken = Guid.NewGuid(); await db.SaveChangesAsync(token);
            await audit.RecordAsync(new(Actor, "REVIEW_GATE_EVIDENCE_SUBMITTED", "REVIEW_GATE", gate.Id, new Dictionary<string, object?> { ["requirementId"] = req.Id, ["version"] = evidence.Version }), token);
            var fresh = await db.ProjectGateInstances.AsNoTracking().Include(x => x.Requirements).ThenInclude(x => x.Evidence).Where(x => x.ProjectId == projectId).OrderBy(x => x.Sequence).ToArrayAsync(token);
            return await TimelineDto(project, scope, fresh, token);
        }, ct);

    public async Task<StudentReviewTimelineDto> SubmitEvidenceFile(long projectId, string gateCode, SubmitReviewGateFileRequest input, UploadContent upload, CancellationToken ct)
    {
        var actor = Actor;
        var validated = await UploadValidator.ReadAsync(upload, ct, allowArchiveVideoTier: true, allowQuarantineFallback: true);
        FileScanResult scan;
        using (var scanStream = new MemoryStream(validated.Bytes, writable: false))
        {
            scan = await scanner.ScanAsync(scanStream, validated.FileName, validated.ContentType, ct);
        }
        string? key = null;
        try
        {
            var result = await transactions.InTransactionAsync(async token =>
            {
                var project = await db.Projects.SingleOrDefaultAsync(x => x.Id == projectId, token) ?? throw new NotFoundException("Project", projectId);
                if (project.Status != "ACTIVE")
                    throw new ConflictException("Review gate evidence files can only be uploaded while the project is ACTIVE (D18).", WorkflowErrorCodes.ProjectNotActive);
                var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token);
                var gate = (await EnsureInstances(project, scope, token)).SingleOrDefault(x => x.Code == gateCode) ?? throw new NotFoundException("ProjectGate", gateCode);
                if (gate.Status is "PASSED" or "FAILED" || gate.DecisionSource == "OVERRIDE")
                    throw new ConflictException("Passed, failed, or overridden review gates are locked. Lead department staff must reopen the gate first.", WorkflowErrorCodes.GateImmutableLocked);
                if (gate.ReviewEligibility == "BLOCKED" && gate.Status != "REVISION_REQUIRED") throw new ConflictException("The previous gate must be passed before submitting evidence.");
                var now = Now;
                var effectiveDue = gate.Status == "REVISION_REQUIRED" ? (gate.RevisionDueAt ?? gate.WindowEnd) : (gate.SubmissionDueAt ?? gate.WindowEnd);
                if ((gate.WindowStart.HasValue && now < gate.WindowStart.Value) || (effectiveDue.HasValue && now > effectiveDue.Value))
                    throw new ConflictException("The review gate submission window is closed.", WorkflowErrorCodes.GateWindowClosed);
                var requirementId = ParseId(input.RequirementId, "requirementId");
                var req = gate.Requirements.SingleOrDefault(x => x.Id == requirementId) ?? throw new NotFoundException("ReviewGateRequirement", requirementId);
                await RequireEvidenceDraftUploader(projectId, req, token);
                if (IsExternalLinkRequirement(req.Type))
                    throw new ValidationException(new Dictionary<string, string[]> { ["file"] = ["LINK and EXTERNAL_LINK requirements require an HTTPS link instead of file upload."] });
                CheckToken(gate.ConcurrencyToken, input.ConcurrencyToken);
                var latest = await db.GateEvidence.Where(x => x.RequirementId == req.Id).OrderByDescending(x => x.Version).FirstOrDefaultAsync(token);
                if (input.ExpectedVersion != (latest?.Version ?? 0)) throw new ConflictException("The evidence changed; reload before submitting.");

                var newKey = "";
                if (scan.IsSafe)
                {
                    newKey = Guid.NewGuid().ToString("N");
                    await storage.WriteAsync(newKey, new MemoryStream(validated.Bytes, writable: false), token);
                    key = newKey;
                }
                var evidence = new GateEvidence
                {
                    ProjectId = projectId, RequirementId = req.Id, Version = (latest?.Version ?? 0) + 1,
                    ArtifactName = validated.FileName, ContentType = validated.ContentType, SizeBytes = validated.Bytes.LongLength,
                    Sha256 = validated.Sha256, StorageKey = newKey, Notes = input.Notes?.Trim(), SubmittedBy = actor, SubmittedAt = now,
                    Status = scan.IsSafe ? "SUBMITTED" : FileScanStatuses.Quarantined,
                    ScanStatus = scan.Status, ScanProvider = scan.Provider, ScannedAt = now, ScanDetails = scan.Details
                };
                db.GateEvidence.Add(evidence); await db.SaveChangesAsync(token);
                if (scan.IsSafe)
                {
                    // TK-W2-07: Draft upload never resets override or prematurely transitions the gate to IN_REVIEW.
                    req.LatestEvidenceId = evidence.Id; req.VerificationStatus = "SUBMITTED";
                    gate.ConcurrencyToken = Guid.NewGuid(); await db.SaveChangesAsync(token);
                    // TK-W2-03: If a gate-linked core task exists for this requirement, auto-record it to the project evidence ledger.
                    var linkedTaskId = await db.Tasks.AsNoTracking()
                        .Where(t => t.GateRequirementId == req.Id)
                        .Select(t => (long?)t.Id)
                        .FirstOrDefaultAsync(token);
                    if (linkedTaskId.HasValue)
                    {
                        await ProjectEvidenceAutoRecorder.TryRecordAsync(
                            db, projectId, req.MajorId, "TASK", linkedTaskId.Value,
                            $"Tự động ghi nhận khi tải tệp minh chứng cổng {gate.Code}: {validated.FileName}",
                            actor, now, token);
                    }
                    await audit.RecordAsync(new(actor, "REVIEW_GATE_EVIDENCE_FILE_SUBMITTED", "REVIEW_GATE", gate.Id,
                        new Dictionary<string, object?> { ["requirementId"] = req.Id, ["version"] = evidence.Version, ["sha256"] = evidence.Sha256, ["scanStatus"] = evidence.ScanStatus }), token);
                }
                else
                {
                    req.LatestEvidenceId = evidence.Id; req.VerificationStatus = FileScanStatuses.Quarantined;
                    gate.ConcurrencyToken = Guid.NewGuid(); await db.SaveChangesAsync(token);
                    await audit.RecordAsync(new(actor, "REVIEW_GATE_EVIDENCE_QUARANTINED", "REVIEW_GATE", gate.Id,
                        new Dictionary<string, object?> { ["requirementId"] = req.Id, ["version"] = evidence.Version, ["reason"] = scan.Details }), token);
                }
                var current = await db.ProjectGateInstances.AsNoTracking().Include(x => x.Requirements).ThenInclude(x => x.Evidence).Where(x => x.ProjectId == projectId).OrderBy(x => x.Sequence).ToArrayAsync(token);
                if (scan.IsSafe && !string.IsNullOrWhiteSpace(newKey))
                {
                    pdfPrewarmer?.Enqueue(validated.FileName, newKey);
                }
                return await TimelineDto(project, scope, current, token);
            }, ct);
            return result!;
        }
        catch
        {
            if (key is not null) { try { await storage.DeleteAsync(key, CancellationToken.None); } catch { } }
            throw;
        }
    }

    public async Task<PagedResult<AssignedReviewItemDto>> AssignedReviews(int page, int pageSize, CancellationToken ct)
    {
        Page(page, pageSize);
        if (!await HasReviewerPermission(ct))
            throw new ForbiddenException("An active reviewer permission is required.");
        for (var attempt = 0; ; attempt++)
        {
            try { return await ReadAssignedReviewsPage(page, pageSize, ct); }
            catch (SqlException ex) when (ex.Number is 1205 or 1222)
            {
                if (attempt >= 2) throw new ConflictException("The reviewer queue is busy; retry shortly.", "REVIEW_QUEUE_BUSY");
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), ct);
            }
        }
    }

    private async Task<PagedResult<AssignedReviewItemDto>> ReadAssignedReviewsPage(int page, int pageSize, CancellationToken ct)
    {
        var now = Now;
        var query = db.GateReviewerAssignments.AsNoTracking()
            .Where(x => x.ReviewerId == Actor && x.Status != "REVOKED"
                && (x.Status == "DECIDED"
                    || ((x.ValidFrom == null || x.ValidFrom <= now)
                        && (x.ValidUntil == null || now <= x.ValidUntil)))
                && !db.SupervisorAssignments.Any(a => a.ProjectId == x.GateInstance.ProjectId
                    && ((a.IsPrimary && a.AssignmentType == "PRIMARY") || a.EndedAt == null)
                    && a.SupervisorProfile.UserId == Actor));
        var total = await query.LongCountAsync(ct);
        var ids = await query
            .OrderBy(x => x.Status == "DECIDED" ? 2 : x.GateInstance.Status == "LOCKED" ? 1 : 0)
            .ThenBy(x => x.GateInstance.Sequence)
            .ThenBy(x => x.GateInstance.WindowEnd)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).Select(x => x.Id).ToArrayAsync(ct);
        if (ids.Length == 0) return new([], page, pageSize, total);

        var rows = await db.GateReviewerAssignments.AsNoTracking().AsSplitQuery()
            .Include(x => x.GateInstance).ThenInclude(x => x.Requirements).ThenInclude(x => x.Evidence)
            .Where(x => ids.Contains(x.Id) && x.ReviewerId == Actor && x.Status != "REVOKED"
                && (x.Status == "DECIDED"
                    || ((x.ValidFrom == null || x.ValidFrom <= now)
                        && (x.ValidUntil == null || now <= x.ValidUntil))))
            .ToArrayAsync(ct);
        var byId = rows.ToDictionary(x => x.Id);
        var projectIds = rows.Select(x => x.GateInstance.ProjectId).Distinct().ToArray();
        var projects = await db.Projects.AsNoTracking().Where(x => projectIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var gates = rows.Select(x => x.GateInstance).GroupBy(g => g.Id).Select(g => g.First()).ToArray();
        var submitterNames = await LoadSubmitterNamesAsync(gates, ct);
        var gateIds = gates.Select(g => g.Id).ToArray();
        var latestPackageRows = gateIds.Length == 0
            ? []
            : (await db.Set<ReviewGatePackage>().AsNoTracking()
                .Include(p => p.Items)
                .Where(p => gateIds.Contains(p.GateInstanceId))
                .ToListAsync(ct))
                .GroupBy(p => p.GateInstanceId)
                .Select(g => g.OrderByDescending(p => p.RoundNumber).First())
                .ToArray();
        var latestPackageByGate = latestPackageRows.ToDictionary(p => p.GateInstanceId, p => p.Id);
        var pinnedEvidenceByGate = latestPackageRows.ToDictionary(
            p => p.GateInstanceId,
            p => (IReadOnlyDictionary<long, long>)p.Items.GroupBy(i => i.RequirementId).ToDictionary(g => g.Key, g => g.First().EvidenceId));
        var (verificationsByReq, requiredCountByReq) = await LoadRequirementVerificationMetaAsync(gates, latestPackageByGate, ct);
        var templateDocs = await LoadTemplateDocMetaAsync(
            gates.SelectMany(g => g.Requirements).Select(r => r.TemplateDocumentId), ct);
        var scheduledSessions = await LoadScheduledSessionsByGateAsync(gateIds, ct);
        return new(ids.Where(byId.ContainsKey).Select(id =>
            AssignmentDto(byId[id], projects[byId[id].GateInstance.ProjectId], submitterNames,
                latestPackageByGate.TryGetValue(byId[id].GateInstanceId, out var pkgId) ? pkgId : null,
                verificationsByReq, requiredCountByReq,
                pinnedEvidenceByGate.GetValueOrDefault(byId[id].GateInstanceId),
                templateDocs,
                scheduledSessions.GetValueOrDefault(byId[id].GateInstanceId))).ToArray(), page, pageSize, total);
    }

    public async Task<FileDownload> DownloadEvidence(long projectId, string gateCode, long requirementId, int version, CancellationToken ct)
    {
        await RequireActiveActor(ct);
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId, ct) ?? throw new NotFoundException("Project", projectId);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        var evidence = await db.GateEvidence.AsNoTracking().Include(x => x.Requirement).ThenInclude(x => x.GateInstance)
            .SingleOrDefaultAsync(x => x.ProjectId == projectId && x.RequirementId == requirementId && x.Version == version && x.Requirement.GateInstance.Code == gateCode, ct)
            ?? throw new NotFoundException("ReviewGateEvidence", requirementId);
        if (!await IsAdmin(ct))
        {
            if (!await CanReadEvidence(projectId, scope, evidence.Requirement, ct, evidenceId: evidence.Id))
            {
                var now = Now;
                var hasRevokedOrExpired = await db.GateReviewerAssignments.AsNoTracking().AnyAsync(
                    x => x.GateInstanceId == evidence.Requirement.GateInstanceId && x.ReviewerId == Actor
                        && (x.Status == "REVOKED"
                            || (x.ValidFrom != null && x.ValidFrom > now)
                            || (x.ValidUntil != null && now > x.ValidUntil)), ct);
                if (hasRevokedOrExpired)
                    throw new ForbiddenException("This review assignment has been revoked or expired.", WorkflowErrorCodes.AssignmentRevoked);
                throw new ForbiddenException("The evidence is outside the review assignment scope.", WorkflowErrorCodes.ScopeAccessDenied);
            }
        }
        if (evidence.ScanStatus != FileScanStatuses.Ready)
            throw new ConflictException("Evidence file is quarantined or not ready for download.", "FILE_QUARANTINED");
        if (string.IsNullOrWhiteSpace(evidence.StorageKey)) throw new ValidationException(new Dictionary<string, string[]> { ["evidence"] = ["This evidence is an external link and has no downloadable file."] });
        try { return new(await storage.OpenReadAsync(evidence.StorageKey, ct), evidence.ContentType, evidence.ArtifactName, evidence.SizeBytes); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { throw new NotFoundException("ReviewGateEvidenceFile", evidence.Id); }
    }

    public async Task<SignedPreviewTokenDto> IssueEvidencePreviewToken(long projectId, string gateCode, long requirementId, int version, CancellationToken ct)
    {
        await RequireActiveActor(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        var evidence = await db.GateEvidence.AsNoTracking().Include(x => x.Requirement).ThenInclude(x => x.GateInstance)
            .SingleOrDefaultAsync(x => x.ProjectId == projectId && x.RequirementId == requirementId && x.Version == version && x.Requirement.GateInstance.Code == gateCode, ct)
            ?? throw new NotFoundException("ReviewGateEvidence", requirementId);
        await EnsureCanReadGateEvidenceAsync(projectId, scope, evidence, ct);
        if (evidence.ScanStatus != FileScanStatuses.Ready)
            throw new ConflictException("Evidence file is quarantined or failed preview and cannot be streamed.", "FILE_QUARANTINED");
        var expires = Now.AddMinutes(5);
        var token = previewTokens.Issue(new SignedPreviewClaims("GATE_EVIDENCE", evidence.Id, Actor, null, expires));
        var basePath = $"/api/v1/projects/{projectId}/review-gates/{gateCode}/requirements/{requirementId}/evidence/{version}";
        return new(token, expires, $"{basePath}/stream?token={Uri.EscapeDataString(token)}", $"{basePath}/safe-preview",
            evidence.ContentType, evidence.ArtifactName, evidence.ScanStatus);
    }

    public async Task<FileDownload> StreamEvidence(long projectId, string gateCode, long requirementId, int version, string token, CancellationToken ct)
    {
        await RequireActiveActor(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        var evidence = await db.GateEvidence.AsNoTracking().Include(x => x.Requirement).ThenInclude(x => x.GateInstance)
            .SingleOrDefaultAsync(x => x.ProjectId == projectId && x.RequirementId == requirementId && x.Version == version && x.Requirement.GateInstance.Code == gateCode, ct)
            ?? throw new NotFoundException("ReviewGateEvidence", requirementId);
        if (previewTokens.Validate(token, "GATE_EVIDENCE", evidence.Id, Actor) is null)
            throw new ForbiddenException("Preview stream token is invalid, expired, or bound to another user.", WorkflowErrorCodes.Forbidden);
        await EnsureCanReadGateEvidenceAsync(projectId, scope, evidence, ct);
        if (evidence.ScanStatus != FileScanStatuses.Ready)
            throw new ConflictException("Evidence file is quarantined or not ready for streaming.", "FILE_QUARANTINED");
        if (string.IsNullOrWhiteSpace(evidence.StorageKey))
            throw new ValidationException(new Dictionary<string, string[]> { ["evidence"] = ["External links cannot be streamed."] });
        try { return new(await storage.OpenReadAsync(evidence.StorageKey, ct), evidence.ContentType, evidence.ArtifactName, evidence.SizeBytes); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { throw new NotFoundException("ReviewGateEvidenceFile", evidence.Id); }
    }

    public async Task<OfficePreviewDto> SafePreviewEvidence(long projectId, string gateCode, long requirementId, int version, CancellationToken ct)
    {
        await RequireActiveActor(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        var evidence = await db.GateEvidence.AsNoTracking().Include(x => x.Requirement).ThenInclude(x => x.GateInstance)
            .SingleOrDefaultAsync(x => x.ProjectId == projectId && x.RequirementId == requirementId && x.Version == version && x.Requirement.GateInstance.Code == gateCode, ct)
            ?? throw new NotFoundException("ReviewGateEvidence", requirementId);
        await EnsureCanReadGateEvidenceAsync(projectId, scope, evidence, ct);
        if (evidence.ScanStatus != FileScanStatuses.Ready)
            throw new ConflictException("Quarantined or unready evidence cannot be previewed.", "FILE_QUARANTINED");
        if (string.IsNullOrWhiteSpace(evidence.StorageKey))
            throw new ValidationException(new Dictionary<string, string[]> { ["evidence"] = ["External links do not have binary derivatives."] });

        var cached = await db.Set<FilePreviewDerivative>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.GateEvidenceId == evidence.Id, ct);
        if (cached is { Status: "READY", PayloadJson: not null })
            return JsonSerializer.Deserialize<OfficePreviewDto>(cached.PayloadJson)!;
        if (cached is { Status: "PREVIEW_FAILED" })
            throw new ConflictException(cached.ErrorReason ?? "Preview conversion failed for this file.", "PREVIEW_FAILED");

        await using var stream = await storage.OpenReadAsync(evidence.StorageKey, ct);
        try
        {
            var knownLength = evidence.SizeBytes > 0 ? (long?)evidence.SizeBytes : null;
            var result = officePreview.Preview(evidence.ArtifactName, stream, knownLength);
            var derivType = result.Kind switch
            {
                "PPTX_SLIDES" => "PPTX_SLIDES",
                "XLSX_GRID" => "XLSX_GRID",
                "ZIP_TREE" => "ZIP_TREE",
                _ => "OFFICE_TEXT"
            };
            var now = Now;
            db.Set<FilePreviewDerivative>().Add(new FilePreviewDerivative
            {
                GateEvidenceId = evidence.Id,
                DerivativeType = derivType,
                Status = "READY",
                PayloadJson = JsonSerializer.Serialize(result),
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(ct);
            return result;
        }
        catch (ValidationException ex)
        {
            var now = Now;
            var reason = ex.Errors.Values.SelectMany(v => v).FirstOrDefault() ?? "Unsupported or unsafe preview content.";
            db.Set<FilePreviewDerivative>().Add(new FilePreviewDerivative
            {
                GateEvidenceId = evidence.Id,
                DerivativeType = "OFFICE_TEXT",
                Status = "PREVIEW_FAILED",
                ErrorReason = reason.Length > 500 ? reason[..500] : reason,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(ct);
            throw new ConflictException(reason, "PREVIEW_FAILED");
        }
    }

    private async Task EnsureCanReadGateEvidenceAsync(long projectId, ProjectAcademicScope scope, GateEvidence evidence, CancellationToken ct)
    {
        if (await IsAdmin(ct)) return;
        if (await CanReadEvidence(projectId, scope, evidence.Requirement, ct, evidenceId: evidence.Id)) return;
        var now = Now;
        var hasRevokedOrExpired = await db.GateReviewerAssignments.AsNoTracking().AnyAsync(
            x => x.GateInstanceId == evidence.Requirement.GateInstanceId && x.ReviewerId == Actor
                && (x.Status == "REVOKED"
                    || (x.ValidFrom != null && x.ValidFrom > now)
                    || (x.ValidUntil != null && now > x.ValidUntil)), ct);
        if (hasRevokedOrExpired)
            throw new ForbiddenException("This review assignment has been revoked or expired.", WorkflowErrorCodes.AssignmentRevoked);
        throw new ForbiddenException("The evidence is outside the review assignment scope.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    public async Task<ReviewGateArchiveManifest> ArchiveManifest(long projectId, string gateCode, CancellationToken ct)
    {
        await RequireActiveActor(ct);
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        var gate = await db.ProjectGateInstances.AsNoTracking().AsSplitQuery()
            .Include(g => g.Requirements).ThenInclude(r => r.Evidence)
            .SingleOrDefaultAsync(g => g.ProjectId == projectId && g.Code == gateCode, ct)
            ?? throw new NotFoundException("ProjectGate", projectId);
        var entries = new List<ReviewGateArchiveEntry>();
        foreach (var requirement in gate.Requirements.OrderBy(r => r.Code).ThenBy(r => r.Id))
        {
            var evidence = requirement.Evidence.OrderByDescending(e => e.Version).FirstOrDefault();
            if (evidence is null) continue;
            if (!await IsAdmin(ct) && !await CanReadEvidence(projectId, scope, requirement, ct, evidenceId: evidence.Id))
            {
                var now = Now;
                var hasRevokedOrExpired = await db.GateReviewerAssignments.AsNoTracking().AnyAsync(
                    x => x.GateInstanceId == gate.Id && x.ReviewerId == Actor
                        && (x.Status == "REVOKED"
                            || (x.ValidFrom != null && x.ValidFrom > now)
                            || (x.ValidUntil != null && now > x.ValidUntil)), ct);
                if (hasRevokedOrExpired)
                    throw new ForbiddenException("This review assignment has been revoked or expired.", WorkflowErrorCodes.AssignmentRevoked);
                throw new ForbiddenException("The archive contains evidence outside the actor's academic scope.", WorkflowErrorCodes.ScopeAccessDenied);
            }
            var isLink = string.IsNullOrWhiteSpace(evidence.StorageKey);
            if (isLink && (!Uri.TryCreate(evidence.LinkUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
                throw new ValidationException(new Dictionary<string, string[]> { ["evidence"] = ["The archive contains an invalid external evidence URL."] });
            entries.Add(new(requirement.Id, requirement.Code, requirement.Title, evidence.Version,
                evidence.ArtifactName, isLink, evidence.LinkUrl));
        }
        if (entries.Count == 0) throw new NotFoundException("ReviewGateEvidence", gate.Id);
        return new(project.Code, gate.Code, entries);
    }

    public Task<AssignedReviewItemDto> VerifyEvidence(long assignmentId, VerifyReviewGateEvidenceRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        var row = await db.GateReviewerAssignments.Include(x => x.GateInstance).ThenInclude(x => x.Requirements).ThenInclude(x => x.Evidence).SingleOrDefaultAsync(x => x.Id == assignmentId && x.ReviewerId == Actor, token)
            ?? throw new NotFoundException("ReviewGateAssignment", assignmentId);
        RequireActiveAssignment(row);
        await RequireReviewerCanAct(row, token);
        if (row.GateInstance.Status is "PASSED" or "FAILED")
            throw new ConflictException("Cổng thẩm định đã kết thúc và bị khóa bất biến.", WorkflowErrorCodes.GateImmutableLocked);
        if (row.GateInstance.Status is "LOCKED" or "PLANNED")
            throw new ConflictException("Nhóm sinh viên chưa bấm Gửi hồ sơ thẩm định để đóng băng gói hồ sơ (trạng thái cổng phải là Đang thẩm định / IN_REVIEW).", WorkflowErrorCodes.GateNotInReview);
        CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
        var requirementId = ParseId(input.RequirementId, "requirementId");
        var requirement = row.GateInstance.Requirements.SingleOrDefault(x => x.Id == requirementId) ?? throw new NotFoundException("ReviewGateRequirement", requirementId);
        if (!Covers(row, requirement)) throw new ForbiddenException("The reviewer assignment does not cover this requirement.", WorkflowErrorCodes.ScopeAccessDenied);
        if (!await db.Users.AnyAsync(x => x.Id == Actor && x.Status == "ACTIVE", token)) throw new ForbiddenException("The reviewer account is inactive.");
        if (await AcademicAssignmentGuard.HasSupervisorOrMentorConflictAsync(db, row.GateInstance.ProjectId, Actor, token))
            throw new ConflictException("A project's current or former primary supervisor or discipline mentor cannot review its own gate (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);
        var latestPackage = await db.Set<ReviewGatePackage>().Include(p => p.Items)
            .Where(p => p.GateInstanceId == row.GateInstanceId)
            .OrderByDescending(p => p.RoundNumber)
            .FirstOrDefaultAsync(token);
        if (input.PackageId.HasValue && (latestPackage is null || latestPackage.Id != input.PackageId.Value))
            throw new ConflictException("The review package snapshot is stale. Reload the latest submitted gate snapshot.", WorkflowErrorCodes.StaleEvidenceVersion);

        GateEvidence? evidence;
        if (latestPackage is not null && latestPackage.Items.SingleOrDefault(i => i.RequirementId == requirement.Id) is { } pinnedItem)
        {
            evidence = requirement.Evidence.SingleOrDefault(e => e.Id == pinnedItem.EvidenceId)
                ?? await db.GateEvidence.SingleOrDefaultAsync(e => e.Id == pinnedItem.EvidenceId, token);
        }
        else
        {
            evidence = requirement.Evidence.OrderByDescending(x => x.Version).FirstOrDefault();
        }
        if (evidence is null) throw new ConflictException("No evidence has been submitted.");
        if ((input.EvidenceId.HasValue && input.EvidenceId.Value != evidence.Id)
            || (input.EvidenceVersion.HasValue && input.EvidenceVersion.Value != evidence.Version))
            throw new ConflictException("The evidence version is stale or does not match the frozen gate snapshot.", WorkflowErrorCodes.StaleEvidenceVersion);
        if (evidence.ScanStatus != FileScanStatuses.Ready)
            throw new ConflictException("Quarantined or unready evidence cannot be verified.", "FILE_QUARANTINED");
        if (input.Decision is not ("ACCEPTED" or "REJECTED")) throw new ValidationException(new Dictionary<string, string[]> { ["decision"] = ["Decision must be ACCEPTED or REJECTED."] });
        db.GateEvidenceVerifications.Add(new GateEvidenceVerification
        {
            EvidenceId = evidence.Id, AssignmentId = row.Id, PackageId = latestPackage?.Id, RequirementId = requirement.Id,
            Decision = input.Decision, Feedback = input.Feedback?.Trim(), ReviewerId = Actor, CreatedAt = Now
        });
        row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(token);
        await RecomputeRequirementAggregateStatusAsync(row.GateInstance, requirement, evidence, latestPackage?.Id, token);
        await audit.RecordAsync(new(Actor, "REVIEW_GATE_EVIDENCE_VERIFIED", "REVIEW_GATE_ASSIGNMENT", row.Id,
            new Dictionary<string, object?> { ["requirementId"] = requirement.Id, ["evidenceId"] = evidence.Id, ["evidenceVersion"] = evidence.Version, ["packageId"] = latestPackage?.Id, ["decision"] = input.Decision }), token);
        var project = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == row.GateInstance.ProjectId, token);
        var pkgMap = latestPackage is not null
            ? new Dictionary<long, long> { [row.GateInstanceId] = latestPackage.Id }
            : new Dictionary<long, long>();
        var (verificationsByReq, requiredCountByReq) = await LoadRequirementVerificationMetaAsync([row.GateInstance], pkgMap, token);
        var pinnedMap = latestPackage?.Items.GroupBy(i => i.RequirementId).ToDictionary(g => g.Key, g => g.First().EvidenceId);
        return AssignmentDto(row, project, await LoadSubmitterNamesAsync([row.GateInstance], token), latestPackage?.Id, verificationsByReq, requiredCountByReq, pinnedMap);
    }, ct);

    private async Task RecomputeRequirementAggregateStatusAsync(
        ProjectGateInstance gate,
        ProjectGateRequirement requirement,
        GateEvidence evidence,
        long? latestPackageId,
        CancellationToken ct)
    {
        var coveringAssignments = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == gate.Id && a.Status != "REVOKED")
            .ToArrayAsync(ct);
        var coveringIds = coveringAssignments.Where(a => CoversRequirement(a, requirement)).Select(a => a.Id).ToArray();
        if (coveringIds.Length == 0) return;

        var verifications = await db.GateEvidenceVerifications.AsNoTracking()
            .Where(v => coveringIds.Contains(v.AssignmentId) && v.EvidenceId == evidence.Id)
            .OrderByDescending(v => v.Id)
            .ToArrayAsync(ct);

        var latestByAssignment = verifications
            .GroupBy(v => v.AssignmentId)
            .ToDictionary(g => g.Key, g => g.First());

        var isInterdisciplinary = await db.ProjectMajors.AsNoTracking()
            .CountAsync(pm => pm.ProjectId == gate.ProjectId, ct) > 1;
        var minRequired = (requirement.Scope is "COMMON" or "INTEGRATION" && isInterdisciplinary) ? 2 : 1;

        var reviewerIds = latestByAssignment.Values.Select(v => v.ReviewerId).Distinct().ToArray();
        var reviewerNames = reviewerIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => reviewerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        if (latestByAssignment.Values.Any(v => v.Decision == "REJECTED"))
        {
            requirement.VerificationStatus = "REJECTED";
            evidence.Status = "REJECTED";
        }
        else if (coveringIds.Length >= minRequired
            && coveringIds.All(id => latestByAssignment.TryGetValue(id, out var v) && v.Decision == "ACCEPTED"))
        {
            requirement.VerificationStatus = "ACCEPTED";
            evidence.Status = "ACCEPTED";
        }
        else
        {
            requirement.VerificationStatus = "SUBMITTED";
            evidence.Status = "SUBMITTED";
        }

        var notes = latestByAssignment.Values
            .Where(v => !string.IsNullOrWhiteSpace(v.Feedback))
            .OrderBy(v => v.AssignmentId)
            .Select(v => $"[{reviewerNames.GetValueOrDefault(v.ReviewerId, $"PB#{v.ReviewerId}")}] {v.Feedback!.Trim()}")
            .ToArray();
        if (notes.Length > 0)
        {
            var joined = string.Join(" | ", notes);
            requirement.ReviewerFeedback = joined.Length <= 2000 ? joined : joined[..2000];
        }
        else
        {
            requirement.ReviewerFeedback = null;
        }
        await db.SaveChangesAsync(ct);
    }

    public Task<AssignedReviewItemDto> Decide(long assignmentId, SubmitReviewGateDecisionRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        var row = await db.GateReviewerAssignments.Include(x => x.GateInstance).ThenInclude(x => x.Requirements).ThenInclude(x => x.Evidence).SingleOrDefaultAsync(x => x.Id == assignmentId && x.ReviewerId == Actor, token)
            ?? throw new NotFoundException("ReviewGateAssignment", assignmentId);
        RequireActiveAssignment(row);
        await RequireReviewerCanAct(row, token);
        if (row.GateInstance.Status is "PASSED" or "FAILED")
            throw new ConflictException("Cổng thẩm định đã kết thúc và bị khóa bất biến.", WorkflowErrorCodes.GateImmutableLocked);
        if (row.GateInstance.Status is "LOCKED" or "PLANNED")
            throw new ConflictException("Nhóm sinh viên chưa bấm Gửi hồ sơ thẩm định để đóng băng gói hồ sơ (trạng thái cổng phải là Đang thẩm định / IN_REVIEW).", WorkflowErrorCodes.GateNotInReview);
        CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
        if (input.Decision is not ("PASSED" or "REVISION_REQUIRED") || string.IsNullOrWhiteSpace(input.Notes)) throw new ValidationException(new Dictionary<string, string[]> { ["decision"] = ["A decision and notes are required."] });
        var latestPkg = await db.Set<ReviewGatePackage>().AsNoTracking()
            .Include(p => p.Items)
            .Where(p => p.GateInstanceId == row.GateInstanceId)
            .OrderByDescending(p => p.RoundNumber)
            .FirstOrDefaultAsync(token);
        var latestPkgId = latestPkg?.Id;
        if (input.PackageId.HasValue && latestPkgId != input.PackageId.Value)
            throw new ConflictException("The review package snapshot is stale.", WorkflowErrorCodes.StaleEvidenceVersion);

        // TK-W2-06 + STG-01: Per-assignment verification check covering only this reviewer's mandatory requirements,
        // matched consistently by pinned/latest EvidenceId so unchanged ACCEPTED evidence carries over to Round 2+.
        if (input.Decision == "PASSED")
        {
            var coveredMandatory = row.GateInstance.Requirements
                .Where(r => r.Required && r.VerificationStatus != "WAIVED_WITHDRAWN" && CoversRequirement(row, r))
                .ToArray();
            if (coveredMandatory.Length > 0)
            {
                var myVerifications = await db.GateEvidenceVerifications.AsNoTracking()
                    .Where(v => v.AssignmentId == row.Id)
                    .OrderByDescending(v => v.Id)
                    .ToArrayAsync(token);

                var pinnedByReq = latestPkg?.Items.ToDictionary(i => i.RequirementId, i => i.EvidenceId)
                    ?? new Dictionary<long, long>();

                var unaccepted = coveredMandatory.Any(req =>
                {
                    long? latestEvId = pinnedByReq.TryGetValue(req.Id, out var pinnedEvId)
                        ? pinnedEvId
                        : (req.LatestEvidenceId ?? req.Evidence.OrderByDescending(e => e.Version).FirstOrDefault()?.Id);
                    if (!latestEvId.HasValue && req.VerificationStatus == "ACCEPTED") return false;
                    var latestVer = latestEvId.HasValue
                        ? myVerifications.FirstOrDefault(v => v.EvidenceId == latestEvId.Value)
                        : myVerifications.FirstOrDefault(v => v.RequirementId == req.Id);
                    return latestVer is null || latestVer.Decision != "ACCEPTED";
                });
                if (unaccepted)
                    throw new ValidationException(new Dictionary<string, string[]> { ["gate"] = ["All mandatory evidence within your assigned scope must be verified ACCEPTED before passing the gate."] });
            }
        }

        db.GateDecisions.Add(new GateDecision { AssignmentId = row.Id, PackageId = latestPkgId, Decision = input.Decision, Notes = input.Notes.Trim(), DecidedBy = Actor, DecidedAt = Now });
        row.LatestDecision = input.Decision; row.ReviewerNotes = input.Notes.Trim(); row.Status = input.Decision == "PASSED" ? "DECIDED" : "PENDING_REVIEW"; row.ConcurrencyToken = Guid.NewGuid();
        await SyncReviewerDecisionToRoundScopeAsync(row, latestPkg?.RoundNumber ?? 1, input.Decision, input.Notes.Trim(), token);
        var activeAssignments = await db.GateReviewerAssignments.Where(x => x.GateInstanceId == row.GateInstanceId && x.Status != "REVOKED").ToArrayAsync(token);
        var panel = activeAssignments.Select(x => x.ReviewerId).Distinct().ToArray();

        // Check ParticipatingScope veto on current round (IT_MKT)
        var hasScopeVeto = latestPkg is not null && await db.Set<ProjectGateRoundScopeDecision>().AsNoTracking()
            .AnyAsync(d => d.GateInstanceId == row.GateInstanceId && d.RoundNumber == latestPkg.RoundNumber && d.Decision == "REVISION_REQUIRED", token);

        // NEW-03: For G1-G3 require >= 2 distinct reviewers, and for interdisciplinary projects ensure coverage across participating departments.
        var panelMeetsCoverage = row.GateInstance.Sequence is < 1 or > 3 || panel.Length >= 2;
        if (panelMeetsCoverage && row.GateInstance.Sequence is >= 1 and <= 3)
        {
            var projectScope = await ProjectAcademicScopeReader.ReadAsync(db, row.GateInstance.ProjectId, token, requireFrozenScope: false);
            if (projectScope.DepartmentIds.Count >= 2)
            {
                var panelDeptIds = await db.Users.AsNoTracking()
                    .Where(u => panel.Contains(u.Id) && u.DepartmentId.HasValue)
                    .Select(u => u.DepartmentId!.Value)
                    .Distinct()
                    .ToArrayAsync(token);
                var coveredProjectDepts = panelDeptIds.Intersect(projectScope.DepartmentIds).Count();
                if (coveredProjectDepts < 2)
                {
                    var distinctAssignedMajors = activeAssignments.Where(a => a.MajorId.HasValue).Select(a => a.MajorId!.Value).Distinct().Count();
                    panelMeetsCoverage = distinctAssignedMajors >= 2;
                }
            }
        }

        var gatePassed = input.Decision == "PASSED"
            && !hasScopeVeto
            && panelMeetsCoverage
            && activeAssignments.All(x => x.Id == row.Id || x.LatestDecision == "PASSED");
        var previousGateStatus = row.GateInstance.Status;
        ResetOverride(row.GateInstance);
        row.GateInstance.Status = input.Decision == "REVISION_REQUIRED" || hasScopeVeto || activeAssignments.Any(x => x.Id != row.Id && x.LatestDecision == "REVISION_REQUIRED")
            ? "REVISION_REQUIRED"
            : gatePassed ? "PASSED" : "IN_REVIEW";
        row.GateInstance.ReviewEligibility = row.GateInstance.Status == "REVISION_REQUIRED" ? "BLOCKED" : "READY";
        await db.SaveChangesAsync(token);
        // V5.3 Pillar 1: Auto-publish reviewer's DRAFT annotations on this gate inside the decision transaction
        await DocumentAnnotationService.AutoPublishForGateAsync(db, row.GateInstance.ProjectId, row.GateInstance.Code, Actor, Now, token);
        await NotifyGateChanged(row.GateInstance.ProjectId, row.GateInstance.Id, row.GateInstance.Code, $"Quyết định kiểm duyệt cổng {row.GateInstance.Code}: {GateStatusLabel(input.Decision)}.", token, enqueueEmail: true, includeDepartmentStaff: true);
        if (gatePassed)
        {
            await OpenNextGate(row.GateInstance, token);
            await NotifyPrimarySupervisorProcessScoringReadyAsync(row.GateInstance, previousGateStatus, token);
        }
        await audit.RecordAsync(new(Actor, "REVIEW_GATE_DECISION_RECORDED", "REVIEW_GATE_ASSIGNMENT", row.Id, new Dictionary<string, object?> { ["decision"] = input.Decision }), token);
        var project = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == row.GateInstance.ProjectId, token);
        var pkgMap = latestPkgId.HasValue
            ? new Dictionary<long, long> { [row.GateInstanceId] = latestPkgId.Value }
            : new Dictionary<long, long>();
        var (verificationsByReq, requiredCountByReq) = await LoadRequirementVerificationMetaAsync([row.GateInstance], pkgMap, token);
        var decidePinnedMap = latestPkg?.Items.GroupBy(i => i.RequirementId).ToDictionary(g => g.Key, g => g.First().EvidenceId);
        return AssignmentDto(row, project, await LoadSubmitterNamesAsync([row.GateInstance], token), latestPkgId, verificationsByReq, requiredCountByReq, decidePinnedMap);
    }, ct);

    public Task<AssignedReviewItemDto> Assign(CreateReviewGateAssignmentRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireDepartmentStaff(token);
        if (!long.TryParse(input.ProjectId, out var projectId) || projectId <= 0 || input.ReviewerId <= 0 || string.IsNullOrWhiteSpace(input.GateCode))
            throw new ValidationException(new Dictionary<string, string[]> { ["assignment"] = ["Project, gate and reviewer are required."] });
        if (db.Database.IsRelational())
            await AcademicAssignmentGuard.LockProjectAsync(db, projectId, token);
        var projectStatus = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.Status).SingleOrDefaultAsync(token)
            ?? throw new NotFoundException("Project", projectId);
        if (projectStatus is not ("ACTIVE" or "FINAL_SUBMISSION"))
            throw new ConflictException("Review gate reviewers can only be assigned while the project is ACTIVE (D18).", WorkflowErrorCodes.ProjectNotActive);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token, true);
        await RequireProjectRead(projectId, scope, token);
        var gate = await db.ProjectGateInstances.Include(x => x.Requirements).ThenInclude(x => x.Evidence).SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Code == input.GateCode, token)
            ?? throw new NotFoundException("ProjectGate", 0);
        if (gate.Status is "PASSED" or "FAILED")
            throw new ConflictException("Cổng thẩm định đã kết thúc và bị khóa, không thể phân công thêm phản biện.", WorkflowErrorCodes.GateImmutableLocked);
        ProjectGateInstance[] targetGates;
        if (input.ApplyToAllGates && gate.Sequence is >= 1 and <= 3)
        {
            targetGates = await db.ProjectGateInstances
                .Include(x => x.Requirements).ThenInclude(x => x.Evidence)
                .Where(x => x.ProjectId == projectId && x.Sequence >= 1 && x.Sequence <= 3
                    && x.Status != "PASSED" && x.Status != "FAILED")
                .OrderBy(x => x.Sequence)
                .ToArrayAsync(token);
            if (targetGates.All(g => g.Id != gate.Id))
                targetGates = [.. targetGates, gate];
        }
        else
        {
            targetGates = [gate];
        }
        if (input.Scope is not ("COMMON" or "MAJOR_SPECIFIC" or "INDIVIDUAL")) throw new ValidationException(new Dictionary<string, string[]> { ["scope"] = ["Unsupported review scope."] });
        if (input.Scope == "MAJOR_SPECIFIC" && (!input.MajorId.HasValue || !scope.MajorIds.Contains(input.MajorId.Value))) throw new ValidationException(new Dictionary<string, string[]> { ["majorId"] = ["Major is outside the frozen project scope."] });
        if (input.Scope == "INDIVIDUAL" && (!input.StudentId.HasValue || !await db.TeamMembers.AnyAsync(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.UserId == input.StudentId && m.LeftAt == null, token)))
            throw new ValidationException(new Dictionary<string, string[]> { ["studentId"] = ["Individual assignment must target an active project member."] });
        var normalizedAssignmentScope = input.Scope == "COMMON" ? "COMMON" : input.Scope == "MAJOR_SPECIFIC"
            ? input.MajorId?.ToString() ?? input.Scope
            : (input.StudentId.HasValue ? (await db.Users.Where(x => x.Id == input.StudentId.Value).Select(x => x.MajorId).SingleOrDefaultAsync(token))?.ToString() ?? input.Scope : input.Scope);
        if (input.Scope == "INDIVIDUAL" && normalizedAssignmentScope == "INDIVIDUAL")
            throw new ValidationException(new Dictionary<string, string[]> { ["studentId"] = ["The target student's academic major is required for an individual assignment."] });
        await RequireScopeMutationAuthority(scope, normalizedAssignmentScope, token);
        if (input.SessionRole is not ("MEMBER" or "CHAIR" or "SECRETARY"))
            throw new ValidationException(new Dictionary<string, string[]> { ["sessionRole"] = ["Unsupported gate session role."] });
        var isLeadStaff = await db.Users.AsNoTracking().AnyAsync(u =>
            u.Id == Actor && u.Status == "ACTIVE" && u.DepartmentId == scope.LeadDepartmentId
            && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"), token);
        if (input.SessionRole is "CHAIR" or "SECRETARY" && !isLeadStaff)
            throw new ForbiddenException("Only lead department staff can appoint a session chair or secretary.");
        var reviewer = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.ReviewerId && x.Status == "ACTIVE"
            && x.UserRoleUsers.Any(r => r.Role.Code == "LECTURER" || r.Role.Code == "DEPARTMENT_STAFF"), token)
            ?? throw new NotFoundException("EligibleReviewer", input.ReviewerId);
        if (await AcademicAssignmentGuard.HasSupervisorOrMentorConflictAsync(db, projectId, reviewer.Id, token))
            throw new ConflictException("A project's current or former primary supervisor or discipline mentor cannot review its own gate (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);
        long? replacedReviewerId = null;
        string? normalizedReplacementReason = null;
        var revokedReplacementGateIds = new HashSet<long>();
        var skippedDecidedReplacementGateIds = new HashSet<long>();
        if (gate.Sequence is >= 1 and <= 3)
        {
            var fixedPanelRows = await db.GateReviewerAssignments.AsNoTracking()
                .Where(a => a.GateInstance.ProjectId == projectId && a.GateInstance.Sequence >= 1
                    && a.GateInstance.Sequence <= 3 && a.Status != "REVOKED")
                .Select(a => new { a.Id, a.GateInstanceId, a.GateInstance.Sequence, a.ReviewerId, a.MajorId, a.Status })
                .ToArrayAsync(token);
            var fixedPanel = fixedPanelRows.Select(a => a.ReviewerId).Distinct().ToArray();

            var effectivePanelRows = fixedPanelRows;
            var effectivePanel = fixedPanel;

            if (input.ReplacingReviewerId is long replacingId)
            {
                if (!isLeadStaff)
                    throw new ForbiddenException("Only lead department staff can replace a fixed gate panel reviewer.", WorkflowErrorCodes.ScopeAccessDenied);

                normalizedReplacementReason = input.ReplacementReason?.Trim();
                if (string.IsNullOrWhiteSpace(normalizedReplacementReason) || normalizedReplacementReason.Length < 10)
                    throw new ValidationException(new Dictionary<string, string[]>
                    {
                        ["replacementReason"] = ["Replacing a gate reviewer requires an audit reason of at least 10 characters."]
                    });

                if (replacingId == reviewer.Id)
                    throw new ValidationException(new Dictionary<string, string[]>
                    {
                        ["replacingReviewerId"] = ["Replacement reviewer must be different from the reviewer being replaced."]
                    });

                if (!fixedPanel.Contains(replacingId))
                    throw new ConflictException("The specified reviewer to replace is not currently on this project's Gate 1–3 panel.", "REVIEW_ASSIGNMENT_INACTIVE");

                var targetGateIds = targetGates.Select(g => g.Id).ToArray();
                var targetGateReplacedRows = await db.GateReviewerAssignments
                    .Where(a => targetGateIds.Contains(a.GateInstanceId) && a.ReviewerId == replacingId && a.Status != "REVOKED")
                    .ToListAsync(token);
                if (targetGateReplacedRows.Any(a => a.GateInstanceId == gate.Id && a.Status == "DECIDED"))
                    throw new ConflictException("Cannot replace a reviewer who has already decided on this gate.", "REVIEW_ASSIGNMENT_INACTIVE");

                foreach (var decidedGateId in targetGateReplacedRows.Where(a => a.Status == "DECIDED").Select(a => a.GateInstanceId).Distinct())
                    skippedDecidedReplacementGateIds.Add(decidedGateId);

                foreach (var oldRow in targetGateReplacedRows.Where(a => a.Status != "DECIDED"))
                {
                    oldRow.Status = "REVOKED";
                    oldRow.RevokedAt = Now;
                    oldRow.RevokedBy = Actor;
                    oldRow.RevocationReason = $"Thay thế bởi giảng viên #{reviewer.Id}: {normalizedReplacementReason}";
                    oldRow.ConcurrencyToken = Guid.NewGuid();
                    revokedReplacementGateIds.Add(oldRow.GateInstanceId);
                }

                // For QD-09 checks during replacement, prefer active reviewers already on this target gate
                // (or else the most recent preceding gate), excluding the reviewer being replaced.
                var targetGateOtherRows = fixedPanelRows
                    .Where(a => a.GateInstanceId == gate.Id && a.ReviewerId != replacingId)
                    .ToArray();
                if (targetGateOtherRows.Length > 0)
                {
                    effectivePanelRows = targetGateOtherRows;
                }
                else
                {
                    var latestPriorSeq = fixedPanelRows
                        .Where(a => a.Sequence < gate.Sequence)
                        .Select(a => (int?)a.Sequence)
                        .DefaultIfEmpty(null)
                        .Max();
                    effectivePanelRows = (latestPriorSeq.HasValue
                        ? fixedPanelRows.Where(a => a.Sequence == latestPriorSeq.Value && a.ReviewerId != replacingId)
                        : fixedPanelRows.Where(a => a.ReviewerId != replacingId))
                        .ToArray();
                }
                effectivePanel = effectivePanelRows.Select(a => a.ReviewerId).Distinct().ToArray();
                replacedReviewerId = replacingId;
            }
            else if (!fixedPanel.Contains(reviewer.Id) && fixedPanel.Length >= 2)
            {
                throw new ConflictException("Gate 1–3 use the same two evaluators for this project.", "GATE_FIXED_PANEL_CONFLICT");
            }

            // Hard per-gate cap: each Gate 1-3 may have at most 2 active distinct reviewers at any time.
            var effectiveTargetGates = targetGates.Where(g => !skippedDecidedReplacementGateIds.Contains(g.Id)).ToArray();
            foreach (var targetGate in effectiveTargetGates)
            {
                var activeOtherOnTargetGate = fixedPanelRows
                    .Where(a => a.GateInstanceId == targetGate.Id
                        && a.ReviewerId != reviewer.Id
                        && (!replacedReviewerId.HasValue || !revokedReplacementGateIds.Contains(targetGate.Id) || a.ReviewerId != replacedReviewerId.Value))
                    .Select(a => a.ReviewerId)
                    .Distinct()
                    .Count();
                if (activeOtherOnTargetGate >= 2)
                    throw new ConflictException("Each gate can have at most two active reviewers.", "GATE_FIXED_PANEL_CONFLICT");
            }

            // QD-09: Interdisciplinary projects (IT_MKT) allow at most 1 reviewer per major/department across Gates 1–3.
            if (scope.MajorIds.Count >= 2 && !effectivePanel.Contains(reviewer.Id))
            {
                if (input.MajorId.HasValue && effectivePanelRows.Any(a => a.MajorId == input.MajorId.Value && a.ReviewerId != reviewer.Id))
                    throw new ConflictException("Interdisciplinary projects allow at most one reviewer per major (QD-09).", WorkflowErrorCodes.GateMajorReviewerLimit);

                if (reviewer.DepartmentId.HasValue && effectivePanel.Length > 0)
                {
                    var existingSameDept = await db.Users.AsNoTracking()
                        .AnyAsync(u => effectivePanel.Contains(u.Id) && u.DepartmentId == reviewer.DepartmentId.Value, token);
                    if (existingSameDept)
                        throw new ConflictException("Interdisciplinary projects require one reviewer from each participating department/major (QD-09).", WorkflowErrorCodes.GateMajorReviewerLimit);
                }
            }
        }
        if (input.Scope == "MAJOR_SPECIFIC" && input.MajorId is not null)
        {
            var majorDepartment = await db.Majors.Where(m => m.Id == input.MajorId).Select(m => (long?)m.DepartmentId).SingleOrDefaultAsync(token);
            var sameDepartment = majorDepartment.HasValue && await db.Users.AnyAsync(u => u.Id == reviewer.Id && u.DepartmentId == majorDepartment, token);
            var assignedMajor = await db.SupervisorAssignments.AnyAsync(a => a.ProjectId == projectId && a.EndedAt == null
                && a.SupervisorProfile.UserId == reviewer.Id && a.MajorId == input.MajorId, token);
            if (!sameDepartment && !assignedMajor) throw new ForbiddenException("Reviewer is outside the requested major scope.");
        }

        var gatesToAssign = targetGates.Where(g => !skippedDecidedReplacementGateIds.Contains(g.Id)).ToArray();
        var gatesToAssignIds = gatesToAssign.Select(g => g.Id).ToArray();
        var existingRows = await db.GateReviewerAssignments
            .Include(x => x.GateInstance).ThenInclude(x => x.Requirements).ThenInclude(x => x.Evidence)
            .Where(x => gatesToAssignIds.Contains(x.GateInstanceId) && x.ReviewerId == reviewer.Id
                && x.Scope == input.Scope && x.MajorId == input.MajorId && x.StudentId == input.StudentId)
            .ToListAsync(token);
        var existingByGate = existingRows.ToDictionary(x => x.GateInstanceId);

        GateReviewerAssignment? primaryRow = null;
        var appliedGates = new List<ProjectGateInstance>(gatesToAssign.Length);
        foreach (var targetGate in gatesToAssign)
        {
            var isPrimaryTarget = targetGate.Id == gate.Id;
            existingByGate.TryGetValue(targetGate.Id, out var row);
            if (row is { SessionRole: "CHAIR" or "SECRETARY" } && row.SessionRole != input.SessionRole && !isLeadStaff)
                throw new ForbiddenException("Only lead department staff can change a gate session officer.");

            if (row is null)
            {
                row = new GateReviewerAssignment
                {
                    GateInstanceId = targetGate.Id,
                    GateInstance = targetGate,
                    ReviewerId = reviewer.Id,
                    Scope = input.Scope,
                    MajorId = input.MajorId,
                    StudentId = input.StudentId,
                    SessionRole = input.SessionRole,
                    CreatedAt = Now
                };
                db.GateReviewerAssignments.Add(row);
            }
            else if (!isPrimaryTarget && row.Status == "DECIDED")
            {
                // Preserve completed historical decision on another gate when propagating.
                continue;
            }
            else if (!isPrimaryTarget && row.Status != "REVOKED")
            {
                row.SessionRole = input.SessionRole;
                row.ConcurrencyToken = Guid.NewGuid();
            }
            else
            {
                row.MajorId = input.MajorId;
                row.StudentId = input.StudentId;
                row.SessionRole = input.SessionRole;
                row.Status = "PENDING_REVIEW";
                row.LatestDecision = null;
                row.ReviewerNotes = null;
                row.RevokedAt = null;
                row.RevokedBy = null;
                row.RevocationReason = null;
                row.ConcurrencyToken = Guid.NewGuid();
            }

            appliedGates.Add(targetGate);
            if (isPrimaryTarget) primaryRow = row;
        }

        await db.SaveChangesAsync(token);
        await MeetingAccessHelper.SyncGateMeetingParticipantsAsync(
            db,
            appliedGates.Select(g => g.Id).Concat(revokedReplacementGateIds).Distinct().ToArray(),
            Now,
            token);
        primaryRow ??= existingByGate[gate.Id];
        var appliedGateCodes = appliedGates.Select(g => g.Code).ToArray();
        var project = await db.Projects.AsNoTracking().Include(x => x.Team).SingleAsync(x => x.Id == projectId, token);
        var majorName = input.MajorId.HasValue
            ? await db.Majors.AsNoTracking().Where(m => m.Id == input.MajorId.Value).Select(m => m.Name).FirstOrDefaultAsync(token)
            : null;
        var targetStudentName = input.StudentId.HasValue
            ? await db.Users.AsNoTracking().Where(u => u.Id == input.StudentId.Value).Select(u => u.FullName).FirstOrDefaultAsync(token)
            : null;
        var assignerName = await db.Users.AsNoTracking().Where(u => u.Id == Actor).Select(u => u.FullName).FirstOrDefaultAsync(token);
        var assignProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var isMultiGate = appliedGateCodes.Length > 1;
        var assignGateLabel = isMultiGate
            ? string.Join(", ", appliedGates.Select(g => string.IsNullOrWhiteSpace(g.Title) ? g.Code : $"{g.Code} – {g.Title}"))
            : (string.IsNullOrWhiteSpace(gate.Title) ? gate.Code : $"{gate.Code} – {gate.Title}");
        var assignDeadline = gate.ReviewWindowEndAt ?? gate.WindowEnd;
        var assignTitle = isMultiGate
            ? $"Phân công phản biện các cổng {string.Join(", ", appliedGateCodes)} - Đồ án {project.Code}"
            : $"Phân công phản biện cổng {gate.Code} - Đồ án {project.Code}";
        var assignLead = isMultiGate
            ? $"Bạn đã được phân công làm Hội đồng Phản biện cố định cho các cổng {string.Join(", ", appliedGateCodes)} của đồ án {assignProjectFull}."
            : $"Bạn đã được phân công thẩm định cổng kiểm duyệt {gate.Code} cho đồ án {assignProjectFull}.";
        var assignBody = NotificationDetailFormatter.BuildBody(
            assignLead,
            [
                ("Đồ án", assignProjectFull),
                ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(project.Team?.Code, project.Team?.Name)),
                ("Cổng kiểm duyệt", assignGateLabel),
                ("Vai trò thẩm định", NotificationDetailFormatter.GateSessionRoleLabel(input.SessionRole)),
                ("Phạm vi thẩm định", NotificationDetailFormatter.ScopeLabel(input.Scope, majorName, targetStudentName)),
                ("Hạn hoàn tất thẩm định", assignDeadline.HasValue ? $"{NotificationDetailFormatter.FormatVnDateTime(assignDeadline.Value)} (Việt Nam, UTC+7)" : null),
                ("Người phân công", assignerName)
            ]);
        await V4WorkflowNotificationHelper.EmitAsync(
            db, Actor, "REVIEW_GATE_ASSIGNED",
            NotificationDetailFormatter.Truncate(assignTitle),
            assignBody,
            "REVIEW_GATE_ASSIGNMENT", primaryRow.Id, [reviewer.Id], Now, enqueueEmail: true, token);
        await audit.RecordAsync(new(Actor,
            replacedReviewerId.HasValue ? "REVIEW_GATE_REVIEWER_REPLACED" : "REVIEW_GATE_ASSIGNMENT_CREATED",
            "REVIEW_GATE_ASSIGNMENT", primaryRow.Id,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["gateCode"] = gate.Code,
                ["appliedGateCodes"] = appliedGateCodes,
                ["reviewerId"] = reviewer.Id,
                ["scope"] = input.Scope,
                ["replacingReviewerId"] = replacedReviewerId,
                ["replacementReason"] = normalizedReplacementReason
            }), token);
        return AssignmentDto(primaryRow, project, await LoadSubmitterNamesAsync([gate], token));
    }, ct);

    public Task<AssignGatePanelResultDto> AssignPanel(long projectId, AssignGatePanelRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireDepartmentStaff(token);
        if (projectId <= 0 || input.Reviewers is null || input.Reviewers.Count is < 1 or > 2)
            throw new ValidationException(new Dictionary<string, string[]> { ["reviewers"] = ["Phải chọn từ 1 đến 2 phản biện hợp lệ cho Hội đồng Phản biện G1–G3."] });
        if (input.Reviewers.Any(r => r.ReviewerId <= 0) || input.Reviewers.Select(r => r.ReviewerId).Distinct().Count() != input.Reviewers.Count)
            throw new ValidationException(new Dictionary<string, string[]> { ["reviewers"] = ["Danh sách phản biện không hợp lệ hoặc bị trùng giảng viên."] });
        if (db.Database.IsRelational())
            await AcademicAssignmentGuard.LockProjectAsync(db, projectId, token);

        var project = await db.Projects.Include(x => x.Team).SingleOrDefaultAsync(p => p.Id == projectId, token)
            ?? throw new NotFoundException("Project", projectId);
        if (project.Status is not ("ACTIVE" or "FINAL_SUBMISSION"))
            throw new ConflictException("Review gate reviewers can only be assigned while the project is ACTIVE (D18).", WorkflowErrorCodes.ProjectNotActive);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token, true);
        await RequireProjectRead(projectId, scope, token);

        var allGates = await db.ProjectGateInstances
            .Include(x => x.Requirements).ThenInclude(x => x.Evidence)
            .Where(x => x.ProjectId == projectId)
            .OrderBy(x => x.Sequence)
            .ToArrayAsync(token);
        if (allGates.Length == 0)
            allGates = await EnsureInstances(project, scope, token);

        ProjectGateInstance[] requestedGates;
        if (input.GateCodes is { Count: > 0 })
        {
            var normalizedCodes = input.GateCodes
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (normalizedCodes.Length == 0)
                throw new ValidationException(new Dictionary<string, string[]> { ["gateCodes"] = ["Cần ít nhất một mã cổng hợp lệ."] });
            requestedGates = allGates
                .Where(g => normalizedCodes.Contains(g.Code, StringComparer.OrdinalIgnoreCase))
                .OrderBy(g => g.Sequence)
                .ToArray();
            if (requestedGates.Length != normalizedCodes.Length)
                throw new NotFoundException("ProjectGate", 0);
        }
        else
        {
            requestedGates = allGates
                .Where(g => g.Sequence is >= 1 and <= 3)
                .OrderBy(g => g.Sequence)
                .ToArray();
            if (requestedGates.Length == 0)
                throw new NotFoundException("ProjectGate", 0);
        }

        var closedGates = requestedGates.Where(g => g.Status is "PASSED" or "FAILED").ToArray();
        var openGates = input.ApplyToAllOpenGates
            ? requestedGates.Where(g => g.Status is not ("PASSED" or "FAILED")).ToArray()
            : requestedGates.Where(g => g.Status is not ("PASSED" or "FAILED")).Take(1).ToArray();
        if (openGates.Length == 0)
            throw new ConflictException("Tất cả các cổng thẩm định mục tiêu đã kết thúc và bị khóa, không thể phân công thêm phản biện.", WorkflowErrorCodes.GateImmutableLocked);

        var isLeadStaff = await db.Users.AsNoTracking().AnyAsync(u =>
            u.Id == Actor && u.Status == "ACTIVE" && u.DepartmentId == scope.LeadDepartmentId
            && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"), token);

        var validatedItems = new List<(GatePanelReviewerInput Input, UserModel User)>(input.Reviewers.Count);
        foreach (var item in input.Reviewers)
        {
            if (item.Scope is not ("COMMON" or "MAJOR_SPECIFIC" or "INDIVIDUAL"))
                throw new ValidationException(new Dictionary<string, string[]> { ["scope"] = ["Unsupported review scope."] });
            if (item.Scope == "MAJOR_SPECIFIC" && (!item.MajorId.HasValue || !scope.MajorIds.Contains(item.MajorId.Value)))
                throw new ValidationException(new Dictionary<string, string[]> { ["majorId"] = ["Major is outside the frozen project scope."] });
            if (item.Scope == "INDIVIDUAL" && (!item.StudentId.HasValue || !await db.TeamMembers.AnyAsync(m => m.Team.Project != null && m.Team.Project.Id == projectId && m.UserId == item.StudentId && m.LeftAt == null, token)))
                throw new ValidationException(new Dictionary<string, string[]> { ["studentId"] = ["Individual assignment must target an active project member."] });
            var normalizedScope = item.Scope == "COMMON" ? "COMMON" : item.Scope == "MAJOR_SPECIFIC"
                ? item.MajorId?.ToString() ?? item.Scope
                : (item.StudentId.HasValue ? (await db.Users.Where(x => x.Id == item.StudentId.Value).Select(x => x.MajorId).SingleOrDefaultAsync(token))?.ToString() ?? item.Scope : item.Scope);
            if (item.Scope == "INDIVIDUAL" && normalizedScope == "INDIVIDUAL")
                throw new ValidationException(new Dictionary<string, string[]> { ["studentId"] = ["The target student's academic major is required for an individual assignment."] });
            await RequireScopeMutationAuthority(scope, normalizedScope, token);
            if (item.SessionRole is not ("MEMBER" or "CHAIR" or "SECRETARY"))
                throw new ValidationException(new Dictionary<string, string[]> { ["sessionRole"] = ["Unsupported gate session role."] });
            if (item.SessionRole is "CHAIR" or "SECRETARY" && !isLeadStaff)
                throw new ForbiddenException("Only lead department staff can appoint a session chair or secretary.");

            var reviewer = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == item.ReviewerId && x.Status == "ACTIVE"
                && x.UserRoleUsers.Any(r => r.Role.Code == "LECTURER" || r.Role.Code == "DEPARTMENT_STAFF"), token)
                ?? throw new NotFoundException("EligibleReviewer", item.ReviewerId);
            if (await AcademicAssignmentGuard.HasSupervisorOrMentorConflictAsync(db, projectId, reviewer.Id, token))
                throw new ConflictException("A project's current or former primary supervisor or discipline mentor cannot review its own gate (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);

            if (item.Scope == "MAJOR_SPECIFIC" && item.MajorId is not null)
            {
                var majorDepartment = await db.Majors.Where(m => m.Id == item.MajorId).Select(m => (long?)m.DepartmentId).SingleOrDefaultAsync(token);
                var sameDepartment = majorDepartment.HasValue && reviewer.DepartmentId == majorDepartment.Value;
                if (!sameDepartment)
                    throw new ForbiddenException("Reviewer is outside the requested major scope.");
            }

            validatedItems.Add((item, reviewer));
        }

        var touchesFixedGates = openGates.Any(g => g.Sequence is >= 1 and <= 3);
        if (touchesFixedGates)
        {
            var fixedPanelRows = await db.GateReviewerAssignments.AsNoTracking()
                .Where(a => a.GateInstance.ProjectId == projectId && a.GateInstance.Sequence >= 1
                    && a.GateInstance.Sequence <= 3 && a.Status != "REVOKED")
                .Select(a => new { a.GateInstanceId, a.ReviewerId, a.MajorId })
                .ToArrayAsync(token);

            var combinedPanelIds = fixedPanelRows.Select(a => a.ReviewerId)
                .Concat(validatedItems.Select(v => v.User.Id))
                .Distinct()
                .ToArray();
            if (combinedPanelIds.Length > 2)
                throw new ConflictException("Gate 1–3 use the same two evaluators for this project.", "GATE_FIXED_PANEL_CONFLICT");

            foreach (var openGate in openGates.Where(g => g.Sequence is >= 1 and <= 3))
            {
                var gateDistinct = fixedPanelRows
                    .Where(a => a.GateInstanceId == openGate.Id)
                    .Select(a => a.ReviewerId)
                    .Concat(validatedItems.Select(v => v.User.Id))
                    .Distinct()
                    .Count();
                if (gateDistinct > 2)
                    throw new ConflictException("Each gate can have at most two active reviewers.", "GATE_FIXED_PANEL_CONFLICT");
            }

            if (scope.MajorIds.Count >= 2)
            {
                var majorOwners = fixedPanelRows
                    .Where(a => a.MajorId.HasValue)
                    .Select(a => (MajorId: a.MajorId!.Value, a.ReviewerId))
                    .Concat(validatedItems.Where(v => v.Input.MajorId.HasValue).Select(v => (MajorId: v.Input.MajorId!.Value, ReviewerId: v.User.Id)))
                    .GroupBy(x => x.MajorId);
                if (majorOwners.Any(grp => grp.Select(x => x.ReviewerId).Distinct().Count() > 1))
                    throw new ConflictException("Interdisciplinary projects allow at most one reviewer per major (QD-09).", WorkflowErrorCodes.GateMajorReviewerLimit);

                var existingIds = fixedPanelRows.Select(a => a.ReviewerId).Distinct().ToArray();
                var deptByUser = existingIds.Length == 0
                    ? new Dictionary<long, long?>()
                    : await db.Users.AsNoTracking().Where(u => existingIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DepartmentId, token);
                foreach (var v in validatedItems)
                    deptByUser[v.User.Id] = v.User.DepartmentId;

                var deptOwners = combinedPanelIds
                    .Where(uid => deptByUser.TryGetValue(uid, out var d) && d.HasValue)
                    .GroupBy(uid => deptByUser[uid]!.Value);
                if (deptOwners.Any(grp => grp.Distinct().Count() > 1))
                    throw new ConflictException("Interdisciplinary projects require one reviewer from each participating department/major (QD-09).", WorkflowErrorCodes.GateMajorReviewerLimit);
            }
        }

        var openGateIds = openGates.Select(g => g.Id).ToArray();
        var requestedReviewerIds = validatedItems.Select(v => v.User.Id).ToArray();
        var existingAssignments = await db.GateReviewerAssignments
            .Include(x => x.GateInstance).ThenInclude(x => x.Requirements).ThenInclude(x => x.Evidence)
            .Where(x => openGateIds.Contains(x.GateInstanceId) && requestedReviewerIds.Contains(x.ReviewerId))
            .ToListAsync(token);

        var touchedAssignments = new List<GateReviewerAssignment>(validatedItems.Count * openGates.Length);
        var perReviewerGates = new Dictionary<long, (GatePanelReviewerInput Input, List<ProjectGateInstance> Gates, GateReviewerAssignment? AnchorRow)>();

        foreach (var (item, reviewer) in validatedItems)
        {
            var assignedForReviewer = new List<ProjectGateInstance>(openGates.Length);
            GateReviewerAssignment? anchorRow = null;
            foreach (var openGate in openGates)
            {
                var row = existingAssignments.FirstOrDefault(x =>
                    x.GateInstanceId == openGate.Id && x.ReviewerId == reviewer.Id
                    && x.Scope == item.Scope && x.MajorId == item.MajorId && x.StudentId == item.StudentId);
                if (row is { SessionRole: "CHAIR" or "SECRETARY" } && row.SessionRole != item.SessionRole && !isLeadStaff)
                    throw new ForbiddenException("Only lead department staff can change a gate session officer.");

                if (row is null)
                {
                    row = new GateReviewerAssignment
                    {
                        GateInstanceId = openGate.Id,
                        GateInstance = openGate,
                        ReviewerId = reviewer.Id,
                        Scope = item.Scope,
                        MajorId = item.MajorId,
                        StudentId = item.StudentId,
                        SessionRole = item.SessionRole,
                        CreatedAt = Now
                    };
                    db.GateReviewerAssignments.Add(row);
                    existingAssignments.Add(row);
                }
                else if (row.Status == "DECIDED")
                {
                    touchedAssignments.Add(row);
                    anchorRow ??= row;
                    continue;
                }
                else if (row.Status == "REVOKED")
                {
                    row.SessionRole = item.SessionRole;
                    row.Status = "PENDING_REVIEW";
                    row.LatestDecision = null;
                    row.ReviewerNotes = null;
                    row.RevokedAt = null;
                    row.RevokedBy = null;
                    row.RevocationReason = null;
                    row.ConcurrencyToken = Guid.NewGuid();
                }
                else
                {
                    row.SessionRole = item.SessionRole;
                    row.ConcurrencyToken = Guid.NewGuid();
                }

                touchedAssignments.Add(row);
                assignedForReviewer.Add(openGate);
                anchorRow ??= row;
            }
            perReviewerGates[reviewer.Id] = (item, assignedForReviewer, anchorRow);
        }

        await db.SaveChangesAsync(token);
        await MeetingAccessHelper.SyncGateMeetingParticipantsAsync(
            db,
            openGates.Select(g => g.Id).Distinct().ToArray(),
            Now,
            token);

        var appliedGateCodes = openGates.Select(g => g.Code).ToArray();
        var skippedClosedGateCodes = closedGates.Select(g => g.Code).ToArray();
        var assignerName = await db.Users.AsNoTracking().Where(u => u.Id == Actor).Select(u => u.FullName).FirstOrDefaultAsync(token);
        var majorIds = validatedItems.Where(v => v.Input.MajorId.HasValue).Select(v => v.Input.MajorId!.Value).Distinct().ToArray();
        var majorNames = majorIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Majors.AsNoTracking().Where(m => majorIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, token);
        var studentIds = validatedItems.Where(v => v.Input.StudentId.HasValue).Select(v => v.Input.StudentId!.Value).Distinct().ToArray();
        var studentNames = studentIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => studentIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, token);
        var projectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);

        foreach (var (reviewerId, info) in perReviewerGates)
        {
            if (info.Gates.Count == 0 || info.AnchorRow is null) continue;
            var codes = info.Gates.Select(g => g.Code).ToArray();
            var isMulti = codes.Length > 1;
            var gateDisplay = string.Join(", ", info.Gates.Select(g => string.IsNullOrWhiteSpace(g.Title) ? g.Code : $"{g.Code} – {g.Title}"));
            var firstDeadline = info.Gates.Select(g => g.ReviewWindowEndAt ?? g.WindowEnd).FirstOrDefault(d => d.HasValue);
            var majorName = info.Input.MajorId.HasValue ? majorNames.GetValueOrDefault(info.Input.MajorId.Value) : null;
            var targetStudentName = info.Input.StudentId.HasValue ? studentNames.GetValueOrDefault(info.Input.StudentId.Value) : null;
            var notifTitle = isMulti
                ? $"Phân công phản biện các cổng {string.Join(", ", codes)} - Đồ án {project.Code}"
                : $"Phân công phản biện cổng {codes[0]} - Đồ án {project.Code}";
            var notifLead = isMulti
                ? $"Bạn đã được phân công làm Hội đồng Phản biện cố định cho các cổng {string.Join(", ", codes)} của đồ án {projectFull}."
                : $"Bạn đã được phân công thẩm định cổng kiểm duyệt {codes[0]} cho đồ án {projectFull}.";
            var notifBody = NotificationDetailFormatter.BuildBody(
                notifLead,
                [
                    ("Đồ án", projectFull),
                    ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(project.Team?.Code, project.Team?.Name)),
                    ("Cổng kiểm duyệt", gateDisplay),
                    ("Vai trò thẩm định", NotificationDetailFormatter.GateSessionRoleLabel(info.Input.SessionRole)),
                    ("Phạm vi thẩm định", NotificationDetailFormatter.ScopeLabel(info.Input.Scope, majorName, targetStudentName)),
                    ("Hạn mốc gần nhất", firstDeadline.HasValue ? $"{NotificationDetailFormatter.FormatVnDateTime(firstDeadline.Value)} (Việt Nam, UTC+7)" : null),
                    ("Người phân công", assignerName)
                ]);
            await V4WorkflowNotificationHelper.EmitAsync(
                db, Actor, "REVIEW_GATE_ASSIGNED",
                NotificationDetailFormatter.Truncate(notifTitle),
                notifBody,
                "REVIEW_GATE_ASSIGNMENT", info.AnchorRow.Id, [reviewerId], Now, enqueueEmail: true, token);
        }

        await audit.RecordAsync(new(Actor, "REVIEW_GATE_PANEL_ASSIGNED", "PROJECT", projectId,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["appliedGateCodes"] = appliedGateCodes,
                ["skippedClosedGateCodes"] = skippedClosedGateCodes,
                ["reviewerIds"] = requestedReviewerIds,
                ["assignmentCount"] = touchedAssignments.Count
            }), token);

        var submitterNames = await LoadSubmitterNamesAsync(openGates, token);
        var dtos = touchedAssignments
            .OrderBy(a => a.GateInstance.Sequence).ThenBy(a => a.Id)
            .Select(a => AssignmentDto(a, project, submitterNames))
            .ToArray();
        return new AssignGatePanelResultDto(projectId, appliedGateCodes, skippedClosedGateCodes, dtos);
    }, ct);

    public Task<AssignedReviewItemDto> Revoke(long assignmentId, RevokeReviewGateAssignmentRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireDepartmentStaff(token);
        if (string.IsNullOrWhiteSpace(input.Reason))
            throw new ValidationException(new Dictionary<string, string[]> { ["reason"] = ["A revocation reason is required."] });
        var row = await db.GateReviewerAssignments.Include(x => x.GateInstance).ThenInclude(x => x.Requirements).ThenInclude(x => x.Evidence)
            .SingleOrDefaultAsync(x => x.Id == assignmentId, token) ?? throw new NotFoundException("ReviewGateAssignment", assignmentId);
        if (row.Status is "REVOKED" or "DECIDED") throw new ConflictException("This review assignment is no longer active.", "REVIEW_ASSIGNMENT_INACTIVE");
        CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, row.GateInstance.ProjectId, token, true);
        await RequireProjectRead(row.GateInstance.ProjectId, scope, token);
        var normalizedRevokeScope = row.Scope == "COMMON" ? "COMMON" : row.Scope == "MAJOR_SPECIFIC"
            ? row.MajorId?.ToString() ?? row.Scope
            : (row.StudentId.HasValue ? (await db.Users.AsNoTracking().Where(x => x.Id == row.StudentId.Value).Select(x => x.MajorId).SingleOrDefaultAsync(token))?.ToString() ?? row.Scope : row.Scope);
        await RequireScopeMutationAuthority(scope, normalizedRevokeScope, token);
        var isLeadStaff = await db.Users.AsNoTracking().AnyAsync(u =>
            u.Id == Actor && u.Status == "ACTIVE" && u.DepartmentId == scope.LeadDepartmentId
            && u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF"), token);
        if (row.SessionRole is "CHAIR" or "SECRETARY" && !isLeadStaff)
            throw new ForbiddenException("Only lead department staff can revoke a gate session chair or secretary.", WorkflowErrorCodes.ScopeAccessDenied);

        var rowsToRevoke = new List<GateReviewerAssignment> { row };
        if (input.RevokeAcrossUnfinishedGates && row.GateInstance.Sequence is >= 1 and <= 3)
        {
            var siblings = await db.GateReviewerAssignments
                .Include(x => x.GateInstance)
                .Where(x => x.Id != row.Id
                    && x.ReviewerId == row.ReviewerId
                    && x.GateInstance.ProjectId == row.GateInstance.ProjectId
                    && x.GateInstance.Sequence >= 1 && x.GateInstance.Sequence <= 3
                    && x.Status != "REVOKED" && x.Status != "DECIDED"
                    && x.GateInstance.Status != "PASSED" && x.GateInstance.Status != "FAILED")
                .ToListAsync(token);
            foreach (var sib in siblings)
            {
                if (sib.SessionRole is "CHAIR" or "SECRETARY" && !isLeadStaff) continue;
                var sibScope = sib.Scope == "COMMON" ? "COMMON" : sib.Scope == "MAJOR_SPECIFIC"
                    ? sib.MajorId?.ToString() ?? sib.Scope
                    : (sib.StudentId.HasValue ? (await db.Users.AsNoTracking().Where(x => x.Id == sib.StudentId.Value).Select(x => x.MajorId).SingleOrDefaultAsync(token))?.ToString() ?? sib.Scope : sib.Scope);
                if (!string.Equals(sibScope, normalizedRevokeScope, StringComparison.OrdinalIgnoreCase))
                    await RequireScopeMutationAuthority(scope, sibScope, token);
                rowsToRevoke.Add(sib);
            }
        }

        var trimmedReason = input.Reason.Trim();
        foreach (var target in rowsToRevoke)
        {
            target.Status = "REVOKED";
            target.RevokedAt = Now;
            target.RevokedBy = Actor;
            target.RevocationReason = trimmedReason;
            target.ConcurrencyToken = Guid.NewGuid();
        }
        await db.SaveChangesAsync(token);
        await MeetingAccessHelper.SyncGateMeetingParticipantsAsync(
            db,
            rowsToRevoke.Select(r => r.GateInstanceId).Distinct().ToArray(),
            Now,
            token);
        var revokedGateCodes = rowsToRevoke.OrderBy(r => r.GateInstance.Sequence).Select(r => r.GateInstance.Code).Distinct().ToArray();
        var project = await db.Projects.AsNoTracking().Include(x => x.Team).SingleAsync(x => x.Id == row.GateInstance.ProjectId, token);
        var revokeMajorName = row.MajorId.HasValue
            ? await db.Majors.AsNoTracking().Where(m => m.Id == row.MajorId.Value).Select(m => m.Name).FirstOrDefaultAsync(token)
            : null;
        var revokeStudentName = row.StudentId.HasValue
            ? await db.Users.AsNoTracking().Where(u => u.Id == row.StudentId.Value).Select(u => u.FullName).FirstOrDefaultAsync(token)
            : null;
        var revokerName = await db.Users.AsNoTracking().Where(u => u.Id == Actor).Select(u => u.FullName).FirstOrDefaultAsync(token);
        var revokeProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        var isMultiRevoke = revokedGateCodes.Length > 1;
        var revokeGateLabel = isMultiRevoke
            ? string.Join(", ", rowsToRevoke.OrderBy(r => r.GateInstance.Sequence).Select(r => string.IsNullOrWhiteSpace(r.GateInstance.Title) ? r.GateInstance.Code : $"{r.GateInstance.Code} – {r.GateInstance.Title}").Distinct())
            : (string.IsNullOrWhiteSpace(row.GateInstance.Title) ? row.GateInstance.Code : $"{row.GateInstance.Code} – {row.GateInstance.Title}");
        var revokeTitle = isMultiRevoke
            ? $"Thu hồi phân công phản biện các cổng {string.Join(", ", revokedGateCodes)} - Đồ án {project.Code}"
            : $"Thu hồi phân công phản biện cổng {row.GateInstance.Code} - Đồ án {project.Code}";
        var revokeLead = isMultiRevoke
            ? $"Phân công thẩm định các cổng {string.Join(", ", revokedGateCodes)} của bạn cho đồ án {revokeProjectFull} đã được thu hồi."
            : $"Phân công thẩm định cổng {row.GateInstance.Code} của bạn cho đồ án {revokeProjectFull} đã được thu hồi.";
        var revokeBody = NotificationDetailFormatter.BuildBody(
            revokeLead,
            [
                ("Đồ án", revokeProjectFull),
                ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(project.Team?.Code, project.Team?.Name)),
                ("Cổng kiểm duyệt", revokeGateLabel),
                ("Phạm vi trước đó", NotificationDetailFormatter.ScopeLabel(row.Scope, revokeMajorName, revokeStudentName)),
                ("Người thực hiện", revokerName),
                ("Thời điểm thu hồi", $"{NotificationDetailFormatter.FormatVnDateTime(Now)} (Việt Nam, UTC+7)"),
                ("Lý do", row.RevocationReason)
            ]);
        await V4WorkflowNotificationHelper.EmitAsync(
            db, Actor, "REVIEW_GATE_REVOKED",
            NotificationDetailFormatter.Truncate(revokeTitle),
            revokeBody,
            "REVIEW_GATE_ASSIGNMENT", row.Id, [row.ReviewerId], Now, enqueueEmail: true, token);
        await audit.RecordAsync(new(Actor, "REVIEW_GATE_ASSIGNMENT_REVOKED", "REVIEW_GATE_ASSIGNMENT", row.Id,
            new Dictionary<string, object?>
            {
                ["projectId"] = row.GateInstance.ProjectId,
                ["revokedGateCodes"] = revokedGateCodes,
                ["reason"] = row.RevocationReason
            }), token);
        return AssignmentDto(row, project, await LoadSubmitterNamesAsync([row.GateInstance], token));
    }, ct);

    public async Task<IReadOnlyList<GateAssignmentSummaryDto>> GateAssignments(long projectId, string gateCode, CancellationToken ct)
    {
        await RequireStaff(ct);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        await RequireProjectRead(projectId, scope, ct);
        var gate = await db.ProjectGateInstances.AsNoTracking()
            .SingleOrDefaultAsync(g => g.ProjectId == projectId && g.Code == gateCode, ct)
            ?? throw new NotFoundException("ProjectGate", 0);

        var rows = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == gate.Id)
            .OrderByDescending(a => a.Status != "REVOKED").ThenBy(a => a.Id)
            .ToArrayAsync(ct);

        var userIds = rows.Select(r => r.ReviewerId).Distinct().ToArray();
        var majorIds = rows.Where(r => r.MajorId.HasValue).Select(r => r.MajorId!.Value).Distinct().ToArray();
        var userNames = userIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var majorNames = majorIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Majors.AsNoTracking().Where(m => majorIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, ct);

        return rows.Select(r => new GateAssignmentSummaryDto(
            r.Id, r.ReviewerId, userNames.GetValueOrDefault(r.ReviewerId, $"GV#{r.ReviewerId}"),
            r.Scope, r.MajorId, r.MajorId.HasValue ? majorNames.GetValueOrDefault(r.MajorId.Value) : null,
            r.StudentId, r.Status, r.SessionRole, r.LatestDecision, r.ReviewerNotes,
            r.ValidFrom, r.ValidUntil, r.ConcurrencyToken.ToString("N"))).ToArray();
    }

    public async Task<PagedResult<GateReviewerCandidateDto>> ReviewerCandidates(
        long projectId, string gateCode, long? majorId, string? search, int page, int pageSize, CancellationToken ct)
    {
        await RequireStaff(ct);
        Page(page, pageSize);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        await RequireProjectRead(projectId, scope, ct);
        if (!await db.ProjectGateInstances.AsNoTracking().AnyAsync(g => g.ProjectId == projectId && g.Code == gateCode, ct))
            throw new NotFoundException("ProjectGate", 0);

        long[] targetDepartmentIds;
        if (majorId.HasValue)
        {
            var majorDept = await db.Majors.AsNoTracking()
                .Where(m => m.Id == majorId.Value)
                .Select(m => (long?)m.DepartmentId)
                .SingleOrDefaultAsync(ct);
            if (!majorDept.HasValue || !scope.MajorIds.Contains(majorId.Value))
                throw new ValidationException(new Dictionary<string, string[]> { ["majorId"] = ["Major is outside the project scope."] });
            targetDepartmentIds = [majorDept.Value];
        }
        else
        {
            targetDepartmentIds = scope.DepartmentIds.ToArray();
        }

        // D17 + QD-06: Pre-filter ALL current AND former Primary Supervisors and Discipline Mentors on this project.
        var conflictedUserIds = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId)
            .Select(a => a.SupervisorProfile.UserId)
            .Distinct()
            .ToArrayAsync(ct);

        var fixedPanelIds = (await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstance.ProjectId == projectId && a.GateInstance.Sequence >= 1
                && a.GateInstance.Sequence <= 3 && a.Status != "REVOKED")
            .Select(a => a.ReviewerId)
            .Distinct()
            .ToArrayAsync(ct)).ToHashSet();

        var query = db.Users.AsNoTracking()
            .Where(u => u.Status == "ACTIVE"
                && u.DepartmentId.HasValue && targetDepartmentIds.Contains(u.DepartmentId.Value)
                && u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive
                && u.UserRoleUsers.Any(r => r.Role.Code == "LECTURER" || r.Role.Code == "DEPARTMENT_STAFF")
                && !conflictedUserIds.Contains(u.Id));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(u => u.FullName.ToLower().Contains(term) || u.Email.ToLower().Contains(term));
        }

        var total = await query.LongCountAsync(ct);
        var items = await query
            .OrderBy(u => u.FullName).ThenBy(u => u.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(u => new { u.Id, u.FullName, u.Email, u.DepartmentId, DepartmentName = u.Department != null ? u.Department.Name : null })
            .ToArrayAsync(ct);

        return new PagedResult<GateReviewerCandidateDto>(
            items.Select(u => new GateReviewerCandidateDto(
                u.Id, u.FullName, u.Email, u.DepartmentId, u.DepartmentName, fixedPanelIds.Contains(u.Id))).ToArray(),
            page, pageSize, total);
    }

    public Task<StudentReviewTimelineDto> SubmitForReview(long projectId, string gateCode, SubmitReviewGateForReviewRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        var idempotencyKey = input.IdempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new ValidationException(new Dictionary<string, string[]> { ["idempotencyKey"] = ["Idempotency-Key header (1..128 characters) is required to submit a gate package snapshot."] });

        if (db.Database.IsRelational())
            await AcademicAssignmentGuard.LockProjectAsync(db, projectId, token);
        var project = await db.Projects.SingleOrDefaultAsync(x => x.Id == projectId, token) ?? throw new NotFoundException("Project", projectId);
        if (project.Status != "ACTIVE")
            throw new ConflictException("Review gate packages can only be submitted while the project is ACTIVE (D18).", WorkflowErrorCodes.ProjectNotActive);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token, true); await RequireProjectLeader(projectId, token);
        var gate = await db.ProjectGateInstances.Include(x => x.Requirements).ThenInclude(x => x.Evidence).SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Code == gateCode, token) ?? throw new NotFoundException("ProjectGate", 0);
        if (gate.Status is "PASSED" or "FAILED" || gate.DecisionSource == "OVERRIDE")
            throw new ConflictException("Passed, failed, or overridden review gates are locked. Lead department staff must reopen the gate first.", WorkflowErrorCodes.GateImmutableLocked);
        var submitNow = Now;
        var submitDue = gate.Status == "REVISION_REQUIRED" ? (gate.RevisionDueAt ?? gate.WindowEnd) : (gate.SubmissionDueAt ?? gate.WindowEnd);
        if ((gate.WindowStart.HasValue && submitNow < gate.WindowStart.Value) || (submitDue.HasValue && submitNow > submitDue.Value))
            throw new ConflictException("The review gate submission window is closed.", WorkflowErrorCodes.GateWindowClosed);

        // Collect latest evidence per requirement to compute deterministic payload hash before checking idempotency.
        var latestByReq = gate.Requirements.OrderBy(r => r.Id).Select(r => new
        {
            Req = r,
            Latest = r.Evidence.OrderByDescending(e => e.Version).FirstOrDefault()
        }).ToArray();

        var hashMaterial = $"{projectId}|{gate.Id}|{input.Notes?.Trim() ?? ""}|"
            + string.Join(";", latestByReq.Where(x => x.Latest is not null).Select(x => $"{x.Req.Id}:{x.Latest!.Id}:{x.Latest.Version}:{x.Latest.Sha256}"));
        var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashMaterial))).ToLowerInvariant();

        var existingPkg = await db.Set<ReviewGatePackage>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.GateInstanceId == gate.Id && p.IdempotencyKey == idempotencyKey, token);
        if (existingPkg is not null)
        {
            if (!string.Equals(existingPkg.RequestHash, requestHash, StringComparison.Ordinal))
                throw new ConflictException("This Idempotency-Key was already used with a different gate package payload.", WorkflowErrorCodes.IdempotencyConflict);
            var existingTimeline = await db.ProjectGateInstances.AsNoTracking().Include(x => x.Requirements).ThenInclude(x => x.Evidence)
                .Where(x => x.ProjectId == projectId).OrderBy(x => x.Sequence).ToArrayAsync(token);
            return await TimelineDto(project, scope, existingTimeline, token);
        }

        if (gate.Status == "IN_REVIEW")
            throw new ConflictException(
                $"Hồ sơ cổng {gate.Code} đã được gửi và đóng băng để Phản biện thẩm định. Chỉ có thể nộp vòng mới khi cổng chuyển sang trạng thái Cần chỉnh sửa (REVISION_REQUIRED).",
                WorkflowErrorCodes.GateAlreadySubmitted);

        CheckToken(gate.ConcurrencyToken, input.ConcurrencyToken);
        if (gate.ReviewEligibility == "BLOCKED" && gate.Status != "REVISION_REQUIRED") throw new ConflictException("The previous gate must be passed before submitting this gate.");
        var missingOrUnready = latestByReq
            .Where(x => x.Req.Required && x.Req.VerificationStatus != "WAIVED_WITHDRAWN" && (x.Latest is null || x.Latest.ScanStatus != FileScanStatuses.Ready))
            .Select(x => new BlockingRequirement(
                x.Latest is null ? $"MISSING_EVIDENCE:{x.Req.Code}" : $"EVIDENCE_NOT_READY:{x.Req.Code}:{x.Latest.ScanStatus}",
                x.Latest is null
                    ? $"Mandatory evidence '{x.Req.Title}' has not been uploaded."
                    : $"Mandatory evidence '{x.Req.Title}' is '{x.Latest.ScanStatus}' and must be READY."))
            .ToArray();
        if (missingOrUnready.Length > 0)
            throw new DomainException("Every mandatory evidence item must be uploaded and READY before submitting the gate snapshot.",
                "EVIDENCE_NOT_READY", new ProblemMetadata(BlockingRequirements: missingOrUnready));

        var openCriticalComments = await db.Set<EvidenceAnchoredComment>().AsNoTracking()
            .CountAsync(c => c.ProjectId == projectId && c.GateInstanceId == gate.Id
                && c.Severity == "CRITICAL" && c.Status == "OPEN", token);
        if (openCriticalComments > 0)
            throw new DomainException(
                $"Cannot submit gate '{gate.Code}' while {openCriticalComments} CRITICAL anchored comment(s) remain OPEN.",
                WorkflowErrorCodes.UnresolvedCriticalComments);

        var maxRound = await db.Set<ReviewGatePackage>().Where(p => p.GateInstanceId == gate.Id).MaxAsync(p => (int?)p.RoundNumber, token) ?? 0;
        var now = Now;
        var package = new ReviewGatePackage
        {
            ProjectId = projectId,
            GateInstanceId = gate.Id,
            RoundNumber = maxRound + 1,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            Notes = input.Notes?.Trim(),
            SubmittedBy = Actor,
            SubmittedAt = now,
            Items = latestByReq
                .Where(x => x.Latest is not null && x.Latest.ScanStatus == FileScanStatuses.Ready)
                .Select(x => new ReviewGatePackageItem
                {
                    RequirementId = x.Req.Id,
                    EvidenceId = x.Latest!.Id,
                    EvidenceVersion = x.Latest.Version,
                    Sha256 = x.Latest.Sha256
                }).ToList()
        };
        db.Set<ReviewGatePackage>().Add(package);

        ResetOverride(gate); gate.Status = "IN_REVIEW"; gate.ReviewEligibility = "READY"; gate.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(token);
        var assignedReviewerCount = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => a.GateInstanceId == gate.Id && a.Status != "REVOKED")
            .Select(a => a.ReviewerId)
            .Distinct()
            .CountAsync(token);
        var needsReviewerAssignment = gate.Sequence is >= 1 and <= 3 && assignedReviewerCount < 2;
        await NotifyGateChanged(
            projectId,
            gate.Id,
            gate.Code,
            needsReviewerAssignment
                ? $"Hồ sơ cổng kiểm duyệt {gate.Code} đã được nộp để đánh giá (hiện mới có {assignedReviewerCount}/2 phản biện — Khoa cần bổ sung phân công)."
                : "Hồ sơ cổng kiểm duyệt đã được nộp để đánh giá.",
            token,
            enqueueEmail: needsReviewerAssignment,
            includeDepartmentStaff: needsReviewerAssignment);
        await ReopenAssignmentsForRevision(gate, token);
        await audit.RecordAsync(new(Actor, "REVIEW_GATE_SUBMITTED_FOR_REVIEW", "PROJECT_GATE", gate.Id,
            new Dictionary<string, object?> { ["projectId"] = projectId, ["gateCode"] = gateCode, ["packageId"] = package.Id, ["roundNumber"] = package.RoundNumber, ["notes"] = input.Notes }), token);
        var current = await db.ProjectGateInstances.AsNoTracking().Include(x => x.Requirements).ThenInclude(x => x.Evidence).Where(x => x.ProjectId == projectId).OrderBy(x => x.Sequence).ToArrayAsync(token);
        return await TimelineDto(project, scope, current, token);
    }, ct);

    public Task<SupervisorFeedbackDto> AddFeedback(long projectId, string gateCode, AddReviewGateFeedbackRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        var text = input.Feedback?.Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2000)
            throw new ValidationException(new Dictionary<string, string[]> { ["feedback"] = ["Feedback must contain 1 to 2000 characters."] });
        var project = await db.Projects.SingleOrDefaultAsync(x => x.Id == projectId, token) ?? throw new NotFoundException("Project", projectId);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token, true);
        var gate = await db.ProjectGateInstances.AsNoTracking().Include(x => x.Requirements)
            .SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Code == gateCode, token) ?? throw new NotFoundException("ProjectGate", 0);
        var assignments = await db.SupervisorAssignments.AsNoTracking()
            .Where(x => x.ProjectId == projectId && x.EndedAt == null && x.SupervisorProfile.UserId == Actor)
            .Select(x => new { x.Id, x.AssignmentType, x.IsPrimary, x.MajorId }).ToArrayAsync(token);
        var assignment = assignments.FirstOrDefault(x => x.AssignmentType == "PRIMARY" && x.IsPrimary)
            ?? assignments.FirstOrDefault(x => x.AssignmentType == "DISCIPLINE_MENTOR" && x.MajorId.HasValue
                && gate.Requirements.Any(r => r.Scope == "MAJOR_SPECIFIC" && r.MajorId == x.MajorId));
        if (assignment is null) throw new ForbiddenException("The supervisor is outside this gate's academic scope.");
        var row = new AIPMS.Infrastructure.Persistence.Generated.Models.SupervisorFeedback
        {
            ProjectId = projectId, GateCode = gateCode, SupervisorAssignmentId = assignment.Id,
            FeedbackText = text, CreatedAt = Now, UpdatedAt = Now
        };
        db.SupervisorFeedbacks.Add(row);
        await db.SaveChangesAsync(token);
        await audit.RecordAsync(new(Actor, "REVIEW_GATE_FEEDBACK_ADDED", "REVIEW_GATE", gate.Id,
            new Dictionary<string, object?> { ["projectId"] = projectId, ["gateCode"] = gateCode }), token);
        var name = await db.Users.AsNoTracking().Where(x => x.Id == Actor).Select(x => x.FullName).SingleAsync(token);
        return new SupervisorFeedbackDto(gateCode, text, row.CreatedAt, name);
    }, ct);

    public Task<ProjectReviewMatrixRowDto> UpdateDecision(long projectId, string gateCode, UpdateReviewGateDecisionRequest input, CancellationToken ct) => transactions.InTransactionAsync<ProjectReviewMatrixRowDto>(async token =>
    {
        await RequireDepartmentStaff(token);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token, true); await RequireProjectRead(projectId, scope, token);
        if (input.NewStatus is not ("PASSED" or "REVISION_REQUIRED" or "IN_REVIEW")) throw new ValidationException(new Dictionary<string, string[]> { ["newStatus"] = ["Unsupported gate status."] });
        var gate = await db.ProjectGateInstances.Include(x => x.Requirements).SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Code == gateCode, token) ?? throw new NotFoundException("ProjectGate", 0);
        await RequireGateMutationAuthority(scope, gate, token);
        throw new ConflictException(
            "Direct gate status updates are disabled to prevent bypassing the two-reviewer panel. Use reviewer decisions, round-scope decisions, or the audited Lead Override workflow.",
            WorkflowErrorCodes.UseOverrideOrRoundDecision);
    }, ct);

    public Task<ProjectReviewMatrixRowDto> UpdateScope(long projectId, string scopeCode, UpdateReviewGateScopeRequest input, CancellationToken ct) => transactions.InTransactionAsync(async token =>
    {
        await RequireDepartmentStaff(token);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, token, true); await RequireProjectRead(projectId, scope, token);
        if (scope.MajorIds.Count < 2) throw new ValidationException(new Dictionary<string, string[]> { ["scope"] = ["Scope decisions require an interdisciplinary project."] });
        if (input.NewStatus is not ("PASSED" or "REVISION_REQUIRED" or "IN_REVIEW")) throw new ValidationException(new Dictionary<string, string[]> { ["newStatus"] = ["Unsupported scope status."] });
        var majorId = long.TryParse(scopeCode, out var parsed) ? parsed : await db.Majors.Where(x => x.Code == scopeCode || x.Name == scopeCode).Select(x => (long?)x.Id).SingleOrDefaultAsync(token);
        var normalized = scopeCode.Equals("COMMON", StringComparison.OrdinalIgnoreCase) ? "COMMON" : majorId.HasValue && scope.MajorIds.Contains(majorId.Value) ? majorId.Value.ToString() : throw new ValidationException(new Dictionary<string, string[]> { ["scope"] = ["Scope is outside the frozen project scope."] });
        await RequireScopeMutationAuthority(scope, normalized, token);
        var row = await db.ProjectGateScopeDecisions.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Scope == normalized, token);
        if (row is null) { row = new ProjectGateScopeDecision { ProjectId = projectId, Scope = normalized, MajorId = normalized == "COMMON" ? null : long.Parse(normalized), Status = input.NewStatus, DecidedBy = Actor, DecidedAt = Now }; db.ProjectGateScopeDecisions.Add(row); }
        else { CheckToken(row.ConcurrencyToken, input.ConcurrencyToken); row.Status = input.NewStatus; row.DecidedBy = Actor; row.DecidedAt = Now; row.ConcurrencyToken = Guid.NewGuid(); }
        await db.SaveChangesAsync(token); await audit.RecordAsync(new(Actor, "REVIEW_GATE_SCOPE_UPDATED", "PROJECT_GATE_SCOPE", row.Id, new Dictionary<string, object?> { ["projectId"] = projectId, ["scope"] = normalized, ["status"] = input.NewStatus }), token); return await MatrixRow(projectId, token);
    }, ct);

    public async Task<IReadOnlyList<ProjectReviewMatrixRowDto>> Matrix(string? mode, long? departmentId, CancellationToken ct)
    {
        await RequireStaff(ct);
        if (!await IsAdmin(ct))
        {
            var actorDepartment = await db.Users.Where(x => x.Id == Actor).Select(x => x.DepartmentId).SingleOrDefaultAsync(ct);
            if (!actorDepartment.HasValue) throw new ForbiddenException("The account has no academic department scope.");
            if (departmentId.HasValue && actorDepartment != departmentId) throw new ForbiddenException("The account is outside the requested department scope.");
            departmentId = actorDepartment;
        }
        var projectIds = await db.ProjectGateInstances.AsNoTracking()
            .Where(x => (departmentId == null || x.Project.ProjectMajors.Any(pm => pm.Major.DepartmentId == departmentId.Value))
                && (mode == null || mode == "ALL" || (mode == "INTERDISCIPLINARY" && x.Project.ProjectMajors.Count > 1) || (mode == "SINGLE_MAJOR" && x.Project.ProjectMajors.Count == 1)))
            .Select(x => x.ProjectId).Distinct().ToArrayAsync(ct);
        var result = new List<ProjectReviewMatrixRowDto>(projectIds.Length);
        foreach (var projectId in projectIds) result.Add(await MatrixRow(projectId, ct));
        return result;
    }

    public async Task<DefenseReadinessDto> DefenseReadiness(long projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct);
        await RequireProjectRead(projectId, scope, ct);
        var gates = await db.ProjectGateInstances.AsNoTracking().Where(x => x.ProjectId == projectId).OrderBy(x => x.Sequence).ToArrayAsync(ct);
        var conditions = gates.Where(g => g.Sequence < 4).Select(g => new DefenseConditionDto(g.Code, g.Title,
            !g.BlocksDefense || g.Status == "PASSED", !g.BlocksDefense || g.Status == "PASSED" ? "Đã đạt hoặc không chặn bảo vệ" : "Chưa đạt Review Gate", g.BlocksDefense)).ToList();
        if (!gates.Any(g => g.Sequence == 3 && g.Status == "PASSED"))
            conditions.Add(new("REVIEW_GATE_3_PASSED", "Đạt Review Gate 3", false,
                "Chưa đạt Review Gate 3.", true));
        if (gates.Length == 0)
            conditions.Add(new("REVIEW_GATES_CONFIGURED", "Cấu hình Review Gates", false,
                "Chưa áp dụng template Review Gates cho project.", true));
        var hasLockedPackage = await db.Set<FinalSubmission>().AsNoTracking()
            .AnyAsync(x => x.ProjectId == projectId && x.Items.Any(), ct);
        conditions.Add(new("FINAL_PACKAGE", "Hồ sơ bàn giao cuối kỳ", hasLockedPackage,
            hasLockedPackage ? "Đã khóa hồ sơ bàn giao" : "Chưa có hồ sơ bàn giao đã khóa", true));
        var committeeConfirmed = await db.Set<DefenseCommittee>().AsNoTracking()
            .AnyAsync(c => c.ProjectId == projectId && c.Status == "CONFIRMED", ct);
        conditions.Add(new("DEFENSE_COMMITTEE", "Hội đồng bảo vệ", committeeConfirmed,
            committeeConfirmed ? "Hội đồng đã xác nhận" : "Bộ môn chưa xác nhận hội đồng", true));
        var coldProgress = await cold.ProgressCore(projectId, ct, system: true);
        conditions.Add(new("COLD_READY", "Chấm Cold", coldProgress.Ready,
            coldProgress.Ready ? "Gói Cold đã khóa và đủ bài chấm" : string.Join(", ", coldProgress.Blockers), true));
        // TK-W2-06: Dual-department consensus is unified into Gate 3 PASSED; no legacy project_gate_scope_decisions blocker.
        return new(projectId.ToString(), project.Title, conditions.All(x => x.Satisfied == true), conditions.Count(x => x.Satisfied != true), conditions, project.Code);
    }

    public async Task<DefenseReadinessDto> DefenseReadinessByKey(string projectKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectKey)) throw new ValidationException(new Dictionary<string, string[]> { ["projectId"] = ["Project id or code is required."] });
        var id = long.TryParse(projectKey, out var numeric)
            ? (long?)numeric
            : await db.Projects.AsNoTracking().Where(x => x.Code == projectKey).Select(x => (long?)x.Id).SingleOrDefaultAsync(ct);
        if (!id.HasValue) throw new NotFoundException("Project", projectKey);
        return await DefenseReadiness(id.Value, ct);
    }

    private async Task<ProjectGateInstance[]> EnsureInstances(AIPMS.Infrastructure.Persistence.Generated.Models.Project project, ProjectAcademicScope scope, CancellationToken ct)
    {
        var current = await db.ProjectGateInstances.Include(x => x.Requirements).ThenInclude(x => x.Evidence).Where(x => x.ProjectId == project.Id).OrderBy(x => x.Sequence).ToArrayAsync(ct);
        if (current.Length > 0)
        {
            // Self-heal legacy blueprint-created gates that have 0 requirements when their template defines requirements.
            if (current.All(g => g.Requirements.Count == 0))
            {
                var templateIds = current.Select(g => g.TemplateId).Distinct().ToArray();
                var templatesById = await db.ReviewGateTemplates.AsNoTracking()
                    .Include(x => x.Gates).ThenInclude(x => x.Requirements)
                    .Where(x => templateIds.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, ct);
                var healMembersRaw = await db.TeamMembers.AsNoTracking()
                    .Where(m => m.TeamId == project.TeamId && m.LeftAt == null)
                    .OrderBy(m => m.UserId)
                    .Select(m => new { m.UserId, m.User.MajorId })
                    .ToArrayAsync(ct);
                var healMembers = healMembersRaw.Select(m => (m.UserId, m.MajorId)).ToArray();
                var healed = false;
                foreach (var gate in current)
                {
                    if (!templatesById.TryGetValue(gate.TemplateId, out var tpl)) continue;
                    var def = tpl.Gates.FirstOrDefault(g => string.Equals(g.Code, gate.Code, StringComparison.OrdinalIgnoreCase) || g.Sequence == gate.Sequence);
                    if (def is null || def.Requirements.Count == 0) continue;
                    var cloned = CloneTemplateRequirements(def.Requirements, healMembers, scope.MajorIds);
                    foreach (var req in cloned) gate.Requirements.Add(req);
                    if (cloned.Count > 0) healed = true;
                }
                if (healed) await db.SaveChangesAsync(ct);
            }
            return current;
        }
        var mode = scope.MajorIds.Count > 1 ? "INTERDISCIPLINARY" : "SINGLE_MAJOR";
        var semesterId = await db.Teams.AsNoTracking().Where(t => t.Id == project.TeamId).Select(t => (long?)t.AcademicSemesterId).SingleOrDefaultAsync(ct);
        var execPeriodId = semesterId.HasValue
            ? await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.AcademicSemesterId == semesterId.Value && p.PeriodType == "EXECUTION" && p.Status != "ARCHIVED")
                .OrderBy(p => p.StartAt).ThenBy(p => p.Id)
                .Select(p => (long?)p.Id)
                .FirstOrDefaultAsync(ct)
            : null;
        var regPeriodId = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking().Where(x => x.ProjectId == project.Id)
            .OrderByDescending(x => x.Id).Select(x => (long?)x.ProjectPeriodId).FirstOrDefaultAsync(ct);

        async Task<ReviewGateTemplate[]> LoadCandidatesAsync(long? periodFilter)
        {
            var q = db.ReviewGateTemplates.Include(x => x.Gates).ThenInclude(x => x.Requirements)
                .Where(x => x.Status == "PUBLISHED" && x.Mode == mode);
            q = periodFilter.HasValue ? q.Where(x => x.ProjectPeriodId == periodFilter.Value) : q.Where(x => x.ProjectPeriodId == null);
            return await q.OrderByDescending(x => x.Version).ThenByDescending(x => x.UpdatedAt).ToArrayAsync(ct);
        }

        var candidates = execPeriodId.HasValue ? await LoadCandidatesAsync(execPeriodId) : [];
        if (candidates.Length == 0 && regPeriodId.HasValue && regPeriodId != execPeriodId)
            candidates = await LoadCandidatesAsync(regPeriodId);
        if (candidates.Length == 0)
            candidates = await LoadCandidatesAsync(null);
        var major = scope.MajorIds.Count == 1
            ? await db.Majors.AsNoTracking().Where(x => x.Id == scope.MajorIds[0]).Select(x => new { x.Id, x.Code, x.Name }).SingleOrDefaultAsync(ct)
            : null;
        string[] exactTokens = major is null ? [] : [major.Id.ToString(), major.Code, major.Name];
        var exact = candidates.Where(x => exactTokens.Contains(x.Major, StringComparer.OrdinalIgnoreCase)).ToArray();
        var generic = candidates.Where(x => string.IsNullOrWhiteSpace(x.Major)).ToArray();
        ReviewGateTemplate? interdisciplinary = null;
        if (scope.MajorIds.Count > 1)
        {
            var projectMajors = await db.Majors.AsNoTracking()
                .Where(x => scope.MajorIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Code, x.Name })
                .ToArrayAsync(ct);
            var projectCodes = projectMajors.Select(m => m.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            interdisciplinary = candidates.FirstOrDefault(c =>
            {
                if (string.IsNullOrWhiteSpace(c.Major) || c.Major.Equals("INTERDISCIPLINARY", StringComparison.OrdinalIgnoreCase))
                    return false;
                var tokens = c.Major.Split(new[] { '+', ',', '/', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return projectCodes.All(code => tokens.Contains(code, StringComparer.OrdinalIgnoreCase));
            });

            interdisciplinary ??= candidates.FirstOrDefault(x => x.Major.Equals("INTERDISCIPLINARY", StringComparison.OrdinalIgnoreCase))
                               ?? candidates.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.Major));
        }
        var template = scope.MajorIds.Count > 1 ? interdisciplinary : exact.FirstOrDefault() ?? (generic.Length == 1 ? generic[0] : null);
        if (template is null) return [];
        var activeMembersRaw = await db.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == project.TeamId && m.LeftAt == null)
            .OrderBy(m => m.UserId)
            .Select(m => new { m.UserId, m.User.MajorId })
            .ToArrayAsync(ct);
        var activeMembers = activeMembersRaw.Select(m => (m.UserId, m.MajorId)).ToArray();
        var orderedDefs = template.Gates.OrderBy(x => x.Sequence).ToArray();
        var created = orderedDefs.Select((g, idx) =>
        {
            var openImmediately = idx == 0 || !orderedDefs[idx - 1].BlockNextGate;
            return new ProjectGateInstance
            {
                ProjectId = project.Id, TemplateId = template.Id, TemplateVersion = template.Version, Code = g.Code, Sequence = g.Sequence,
                Title = g.Title, Objective = g.Objective, Status = openImmediately ? "PLANNED" : "LOCKED",
                ReviewEligibility = openImmediately ? "READY" : "BLOCKED", Required = g.Required, BlockNextGate = g.BlockNextGate,
                BlocksDefense = g.BlocksDefense, Weight = g.Weight, WindowStart = g.WindowStart, WindowEnd = g.WindowEnd,
                CreatedAt = Now, Requirements = CloneTemplateRequirements(g.Requirements, activeMembers, scope.MajorIds)
            };
        }).ToArray();
        db.ProjectGateInstances.AddRange(created); await db.SaveChangesAsync(ct); return created;
    }

    private static List<ProjectGateRequirement> CloneTemplateRequirements(
        IEnumerable<ReviewGateRequirement> source,
        IReadOnlyList<(long UserId, long? MajorId)> activeMembers,
        IReadOnlyList<long> scopeMajorIds)
    {
        var list = new List<ProjectGateRequirement>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long? singleScopeMajorId = scopeMajorIds.Count == 1 ? scopeMajorIds[0] : null;
        foreach (var r in source.OrderBy(x => x.Id))
        {
            if (string.Equals(r.TargetCardinality, "EACH_STUDENT", StringComparison.OrdinalIgnoreCase) && activeMembers.Count > 0)
            {
                foreach (var member in activeMembers)
                {
                    var raw = $"{r.Code}-S{member.UserId}";
                    var code = raw.Length <= 50 ? raw : raw[..50];
                    if (!seen.Add(code)) continue;
                    list.Add(new ProjectGateRequirement
                    {
                        Code = code, Title = r.Title, Type = r.Type, Scope = r.Scope, MajorId = r.MajorId ?? member.MajorId ?? singleScopeMajorId,
                        TargetStudentId = member.UserId, Required = r.Required, TargetCardinality = r.TargetCardinality,
                        DeliveryStage = r.DeliveryStage, FeedsCold = r.FeedsCold, FeedsDefense = r.FeedsDefense,
                        InputKind = r.InputKind, TemplateDocumentId = r.TemplateDocumentId,
                        CarryForwardFromCode = r.CarryForwardFromCode, PolicyTag = r.PolicyTag, RubricCriterionRef = r.RubricCriterionRef
                    });
                }
            }
            else
            {
                var code = r.Code.Length <= 50 ? r.Code : r.Code[..50];
                if (!seen.Add(code)) continue;
                var resolvedMajorId = r.MajorId;
                if (!resolvedMajorId.HasValue && r.TargetStudentId.HasValue)
                    resolvedMajorId = activeMembers.FirstOrDefault(m => m.UserId == r.TargetStudentId.Value).MajorId ?? singleScopeMajorId;
                list.Add(new ProjectGateRequirement
                {
                    Code = code, Title = r.Title, Type = r.Type, Scope = r.Scope, MajorId = resolvedMajorId,
                    TargetStudentId = r.TargetStudentId, Required = r.Required, TargetCardinality = r.TargetCardinality,
                    DeliveryStage = r.DeliveryStage, FeedsCold = r.FeedsCold, FeedsDefense = r.FeedsDefense,
                    InputKind = r.InputKind, TemplateDocumentId = r.TemplateDocumentId,
                    CarryForwardFromCode = r.CarryForwardFromCode, PolicyTag = r.PolicyTag, RubricCriterionRef = r.RubricCriterionRef
                });
            }
        }
        return list;
    }

    private async Task<StudentReviewTimelineDto> TimelineDto(AIPMS.Infrastructure.Persistence.Generated.Models.Project project, ProjectAcademicScope scope, ProjectGateInstance[] gates, CancellationToken ct)
    {
        var current = gates.FirstOrDefault(x => x.Status != "PASSED") ?? gates.LastOrDefault();
        var leader = await db.TeamMembers.AnyAsync(x => x.TeamId == project.TeamId && x.UserId == Actor && x.IsLeader && x.LeftAt == null, ct);
        var mode = scope.MajorIds.Count > 1 ? "INTERDISCIPLINARY" : "SINGLE_MAJOR";
        var majorNames = await db.Majors.AsNoTracking().Where(x => scope.MajorIds.Contains(x.Id)).OrderBy(x => x.Id).Select(x => x.Name).ToArrayAsync(ct);
        var policyVersion = gates.FirstOrDefault()?.TemplateVersion.ToString("0.##") ?? "UNKNOWN";
        var submitterNames = await LoadSubmitterNamesAsync(gates, ct);
        var gateIds = gates.Select(g => g.Id).ToArray();
        var allPackages = gateIds.Length == 0
            ? []
            : await db.Set<ReviewGatePackage>().AsNoTracking()
                .Where(p => gateIds.Contains(p.GateInstanceId))
                .Select(p => new { p.GateInstanceId, p.Id, p.RoundNumber })
                .ToListAsync(ct);
        var latestPackages = allPackages
            .GroupBy(p => p.GateInstanceId)
            .ToDictionary(grp => grp.Key, grp => grp.OrderByDescending(p => p.RoundNumber).First());
        var latestPackageIds = latestPackages.ToDictionary(kv => kv.Key, kv => kv.Value.Id);
        var packageRoundById = allPackages.ToDictionary(p => p.Id, p => p.RoundNumber);
        var (verificationsByReq, requiredCountByReq) = await LoadRequirementVerificationMetaAsync(gates, latestPackageIds, ct);
        var gateDecisionRows = gateIds.Length == 0
            ? []
            : await (from d in db.GateDecisions.AsNoTracking()
                     join a in db.GateReviewerAssignments.AsNoTracking() on d.AssignmentId equals a.Id
                     where gateIds.Contains(a.GateInstanceId)
                     orderby d.DecidedAt descending
                     select new
                     {
                         a.GateInstanceId,
                         a.ReviewerId,
                         a.Scope,
                         d.Decision,
                         d.Notes,
                         d.PackageId,
                         d.DecidedAt
                     }).ToListAsync(ct);
        var decisionReviewerIds = gateDecisionRows.Select(x => x.ReviewerId).Distinct().ToArray();
        var decisionReviewerNames = decisionReviewerIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking()
                .Where(u => decisionReviewerIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var reviewerFeedbacksByGate = gateDecisionRows
            .GroupBy(x => x.GateInstanceId)
            .ToDictionary(
                grp => grp.Key,
                grp => (IReadOnlyList<GateReviewerSummaryFeedbackDto>)grp
                    .Select(x =>
                    {
                        int? roundNum = x.PackageId.HasValue && packageRoundById.TryGetValue(x.PackageId.Value, out var rn) ? rn : null;
                        return new GateReviewerSummaryFeedbackDto(
                            x.ReviewerId,
                            decisionReviewerNames.GetValueOrDefault(x.ReviewerId, $"GV #{x.ReviewerId}"),
                            x.Scope,
                            x.Decision,
                            (x.Notes ?? string.Empty).Trim(),
                            roundNum,
                            DateTime.SpecifyKind(x.DecidedAt, DateTimeKind.Utc));
                    })
                    .ToArray());
        var templateDocs = await LoadTemplateDocMetaAsync(
            gates.SelectMany(g => g.Requirements).Select(r => r.TemplateDocumentId), ct);
        var scheduledSessions = await LoadScheduledSessionsByGateAsync(gates.Select(g => g.Id).ToArray(), ct);
        var timelineGatesList = new List<StudentGateInstanceDto>(gates.Length);
        foreach (var g in gates)
        {
            var visibleRequirements = new List<ProjectGateRequirement>(g.Requirements.Count);
            foreach (var r in g.Requirements)
            {
                if (await CanReadEvidence(project.Id, scope, r, ct, forTimeline: true))
                    visibleRequirements.Add(r);
            }
            var gateFeedbacks = reviewerFeedbacksByGate.GetValueOrDefault(g.Id);
            var blockingReasons = Blocking(g, visibleRequirements, gateFeedbacks);
            var pkg = latestPackages.GetValueOrDefault(g.Id);
            timelineGatesList.Add(new StudentGateInstanceDto(
                g.Id.ToString(), g.Code, g.Title, g.Objective, g.Status, g.ReviewEligibility, g.Required,
                g.WindowStart, g.WindowEnd, blockingReasons,
                visibleRequirements.Select(r =>
                {
                    var docMeta = r.TemplateDocumentId.HasValue && templateDocs.TryGetValue(r.TemplateDocumentId.Value, out var d)
                        ? d : default;
                    return new StudentGateRequirementDto(
                        r.Id.ToString(), r.Code, r.Title, r.Type, r.Scope, r.Required,
                        r.VerificationStatus, Artifact(r, g.Code, submitterNames), r.ReviewerFeedback,
                        r.MajorId, r.TargetStudentId, verificationsByReq.GetValueOrDefault(r.Id),
                        requiredCountByReq.GetValueOrDefault(r.Id, 1),
                        r.TemplateDocumentId, docMeta.Title, docMeta.FileName);
                }).ToArray(),
                g.ConcurrencyToken.ToString("N"), g.Weight, g.DecisionSource, pkg?.Id, pkg?.RoundNumber,
                g.SubmissionDueAt, g.ReviewWindowEndAt, g.RevisionDueAt, gateFeedbacks,
                scheduledSessions.GetValueOrDefault(g.Id)));
        }
        var timelineGates = timelineGatesList.ToArray();
        var weights = gates.Select(g => g.Weight).ToArray();
        var configured = gates.Length > 0 && weights.All(x => x.HasValue) && weights.Sum(x => x ?? 0) > 0;
        var academicProgress = configured ? Math.Round(gates.Sum(g => g.Status == "PASSED" ? g.Weight ?? 0 : 0) * 100m / weights.Sum(x => x ?? 0), 2) : (decimal?)null;
        var academicSource = configured ? "FROZEN_GATE_WEIGHTS" : "NOT_CONFIGURED";
        var taskCount = await db.Tasks.CountAsync(x => x.Milestone.ProjectId == project.Id && x.Status != "CANCELLED", ct);
        var doneTasks = await db.Tasks.CountAsync(x => x.Milestone.ProjectId == project.Id && (x.Status == "DONE" || x.Status == "COMPLETED"), ct);
        var taskProgress = taskCount == 0 ? (decimal?)null : Math.Round(doneTasks * 100m / taskCount, 2);
        var disciplineProgress = new List<DisciplineBranchProgressDto>();
        var commonGates = gates.Where(g => g.Requirements.Any(r => r.Scope == "COMMON")).ToArray();
        disciplineProgress.Add(BranchProgress("COMMON", "Phạm vi chung", commonGates));
        foreach (var major in scope.MajorIds.Select((id, index) => (id, name: majorNames.ElementAtOrDefault(index) ?? id.ToString())))
            disciplineProgress.Add(BranchProgress($"MAJOR:{major.id}", major.name,
                gates.Where(g => g.Requirements.Any(r => r.Scope == "MAJOR_SPECIFIC" && r.MajorId == major.id)).ToArray()));
        var defenseReady = gates.Length == 0 ? (bool?)null : gates.Any(g => g.Sequence == 3 && g.Status == "PASSED")
            && gates.Where(g => g.Sequence < 4 && g.BlocksDefense).All(g => g.Status == "PASSED");
        var feedbacks = await db.Set<AIPMS.Infrastructure.Persistence.Generated.Models.SupervisorFeedback>().AsNoTracking()
            .Where(x => x.ProjectId == project.Id).OrderByDescending(x => x.CreatedAt).Take(20)
            .Select(x => new SupervisorFeedbackDto(x.GateCode ?? "GENERAL", x.FeedbackText, x.CreatedAt, x.SupervisorAssignment.SupervisorProfile.User.FullName)).ToArrayAsync(ct);
        var currentAlreadySubmitted = current is not null && current.Status == "IN_REVIEW";
        var canSubmitPackage = leader
            && current is not null
            && current.ReviewEligibility == "READY"
            && current.Status == "PLANNED";
        var canSubmitRevision = leader
            && current is not null
            && current.Status == "REVISION_REQUIRED";
        var currentRoundNumber = current is not null && latestPackages.TryGetValue(current.Id, out var currentPkg)
            ? currentPkg.RoundNumber
            : (int?)null;
        var capabilityBlockingReasons = !leader
            ? new[] { "Chỉ trưởng nhóm mới được nộp minh chứng." }
            : currentAlreadySubmitted
                ? new[] { currentRoundNumber.HasValue
                    ? $"Đã gửi gói hồ sơ thẩm định Vòng {currentRoundNumber.Value} — đang chờ Hội đồng Phản biện duyệt."
                    : "Đã gửi gói hồ sơ thẩm định — đang chờ Hội đồng Phản biện duyệt." }
                : Array.Empty<string>();
        return new(project.Id.ToString(), project.Code, project.Title, mode, string.Join(" + ", majorNames), policyVersion, current?.Code ?? "", timelineGates,
            new(canSubmitPackage, canSubmitRevision, capabilityBlockingReasons, leader),
            academicProgress, academicSource, defenseReady, defenseReady is null ? "NOT_CONFIGURED" : defenseReady.Value ? "READY" : "BLOCKED", disciplineProgress, feedbacks, taskProgress, project.Status);
    }

    private static DisciplineBranchProgressDto BranchProgress(string scope, string name, IReadOnlyList<ProjectGateInstance> gates)
    {
        var weighted = gates.Where(x => x.Weight.HasValue).ToArray();
        if (weighted.Length == 0) return new(scope, name, null, null, "NOT_CONFIGURED");
        var total = weighted.Sum(x => x.Weight!.Value);
        var progress = total <= 0 ? (decimal?)null : Math.Round(weighted.Sum(x => x.Status == "PASSED" ? x.Weight!.Value : 0) * 100m / total, 2);
        return new(scope, name, progress, Math.Round(total, 2), progress == 100m ? "PASSED" : "IN_PROGRESS");
    }

    private async Task<IReadOnlyDictionary<long, string>> LoadSubmitterNamesAsync(IEnumerable<ProjectGateInstance> gates, CancellationToken ct)
    {
        var userIds = gates.SelectMany(g => g.Requirements).SelectMany(r => r.Evidence)
            .Select(e => e.SubmittedBy).Distinct().ToArray();
        if (userIds.Length == 0) return new Dictionary<long, string>();
        return await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
    }

    private static IReadOnlyList<ReviewGateBlockingReasonDto> Blocking(
        ProjectGateInstance g,
        IReadOnlyList<ProjectGateRequirement> requirements,
        IReadOnlyList<GateReviewerSummaryFeedbackDto>? reviewerFeedbacks = null)
    {
        if (g.Status == "PASSED") return [];
        if (g.Status == "FAILED")
            return [new("GATE_FAILED", null, !string.IsNullOrWhiteSpace(g.OverrideReason) ? g.OverrideReason : "Cổng đã bị đánh không đạt.")];
        if (g.Status == "REVISION_REQUIRED")
        {
            var reqNotes = requirements
                .Where(x => !string.IsNullOrWhiteSpace(x.ReviewerFeedback))
                .Select(x => new ReviewGateBlockingReasonDto("REVISION_REQUIRED", x.Code, x.ReviewerFeedback!.Trim()))
                .ToList();
            if (reviewerFeedbacks is { Count: > 0 })
            {
                var latestRound = reviewerFeedbacks.Max(x => x.RoundNumber ?? 0);
                foreach (var fb in reviewerFeedbacks.Where(x => (x.RoundNumber ?? 0) == latestRound && x.Decision == "REVISION_REQUIRED" && !string.IsNullOrWhiteSpace(x.Notes)))
                {
                    reqNotes.Add(new("REVISION_REQUIRED", null, $"{fb.ReviewerName}: {fb.Notes}"));
                }
            }
            return reqNotes.Count > 0
                ? reqNotes.ToArray()
                : [new("REVISION_REQUIRED", null, "Cổng đang yêu cầu chỉnh sửa và nộp lại theo góp ý thẩm định.")];
        }
        if (g.Status == "LOCKED" || (g.ReviewEligibility == "BLOCKED" && g.Sequence > 1))
            return [new("PREVIOUS_GATE_REQUIRED", null, "Cổng trước chưa đạt.")];
        var blockers = new List<ReviewGateBlockingReasonDto>();
        foreach (var x in requirements)
        {
            if (!x.Required || x.VerificationStatus is "ACCEPTED" or "WAIVED_WITHDRAWN") continue;
            var latest = x.Evidence.OrderByDescending(e => e.Version).FirstOrDefault();
            if (latest?.ScanStatus == FileScanStatuses.Quarantined || x.VerificationStatus == FileScanStatuses.Quarantined)
            {
                blockers.Add(new("EVIDENCE_QUARANTINED", x.Code, "Tệp minh chứng bị cách ly an toàn — vui lòng tải lên tệp hợp lệ khác."));
                continue;
            }
            if (x.VerificationStatus == "REJECTED")
            {
                blockers.Add(new("EVIDENCE_REJECTED", x.Code,
                    !string.IsNullOrWhiteSpace(x.ReviewerFeedback)
                        ? x.ReviewerFeedback!.Trim()
                        : "Minh chứng bị từ chối — cần chỉnh sửa và nộp lại."));
                continue;
            }
            if (g.Status == "PLANNED" && x.LatestEvidenceId is null && latest is null)
            {
                blockers.Add(new("EVIDENCE_MISSING", x.Code, "Chưa tải lên minh chứng bắt buộc."));
            }
        }
        return blockers;
    }
    private static ReviewGateArtifactDto? Artifact(
        ProjectGateRequirement r,
        string gateCode,
        IReadOnlyDictionary<long, string>? submitterNames = null,
        long? pinnedEvidenceId = null)
    {
        var latest = pinnedEvidenceId.HasValue
            ? r.Evidence.FirstOrDefault(x => x.Id == pinnedEvidenceId.Value)
            : r.Evidence.OrderByDescending(x => x.Version).FirstOrDefault();
        return latest is null ? null : new(latest.Version, latest.ArtifactName, latest.SubmittedAt, latest.SubmittedBy.ToString(), latest.Notes,
            latest.ContentType, latest.SizeBytes, latest.Sha256,
            $"/api/v1/projects/{latest.ProjectId}/review-gates/{gateCode}/requirements/{latest.RequirementId}/evidence/{latest.Version}/download",
            latest.LinkUrl, latest.Id, latest.ScanStatus, latest.ScanDetails,
            submitterNames is not null && submitterNames.TryGetValue(latest.SubmittedBy, out var name) ? name : null);
    }
    private static void CheckToken(Guid current, string? input) { if (!Guid.TryParse(input, out var value) || value != current) throw new ConflictException("The review gate changed; reload before retrying."); }
    private static void ResetOverride(ProjectGateInstance gate)
    {
        gate.DecisionSource = "REVIEW";
        gate.OverriddenBy = null;
        gate.OverriddenAt = null;
        gate.OverrideReason = null;
    }
    private void RequireActiveAssignment(GateReviewerAssignment row)
    {
        if (row.Status == "REVOKED" || !IsAssignmentWithinValidity(row))
            throw new ForbiddenException("This review assignment has been revoked or expired.", WorkflowErrorCodes.AssignmentRevoked);
        if (row.Status == "DECIDED")
            throw new ConflictException("This review assignment is no longer active.", "REVIEW_ASSIGNMENT_INACTIVE");
    }

    private async Task RequireReviewerCanAct(GateReviewerAssignment row, CancellationToken ct)
    {
        if (!await HasReviewerPermission(ct))
            throw new ForbiddenException("An active reviewer permission is required.");
        if (await AcademicAssignmentGuard.HasSupervisorOrMentorConflictAsync(db, row.GateInstance.ProjectId, Actor, ct))
            throw new ConflictException("A project's current or former primary supervisor or discipline mentor cannot review its own gate (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);
    }

    private Task<bool> HasReviewerPermission(CancellationToken ct) => db.Users.AnyAsync(x => x.Id == Actor && x.Status == "ACTIVE" &&
        x.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF" || r.Role.Code == "LECTURER"), ct);
    private static bool Covers(GateReviewerAssignment assignment, ProjectGateRequirement requirement) =>
        CoversRequirement(assignment, requirement);

    private async Task RequireScopeMutationAuthority(ProjectAcademicScope scope, string normalizedScope, CancellationToken ct)
    {
        await RequireDepartmentStaff(ct);
        var actorDepartment = await db.Users.Where(x => x.Id == Actor).Select(x => x.DepartmentId).SingleOrDefaultAsync(ct);
        if (!actorDepartment.HasValue) throw new ForbiddenException("The account has no academic department scope.");
        if (normalizedScope == "COMMON")
        {
            if (scope.LeadDepartmentId != actorDepartment) throw new ForbiddenException("Only the lead department may mutate COMMON review scope.");
            return;
        }
        if (!long.TryParse(normalizedScope, out var majorId)) throw new ForbiddenException("The review scope is invalid.");
        var departmentId = await db.Majors.Where(x => x.Id == majorId).Select(x => (long?)x.DepartmentId).SingleOrDefaultAsync(ct);
        if (departmentId != actorDepartment) throw new ForbiddenException("The account is outside the requested major scope.");
    }

    private async Task RequireGateMutationAuthority(ProjectAcademicScope scope, ProjectGateInstance gate, CancellationToken ct)
    {
        await RequireDepartmentStaff(ct);
        var scopedMajors = gate.Requirements.Where(x => x.Scope == "MAJOR_SPECIFIC" && x.MajorId.HasValue).Select(x => x.MajorId!.Value).Distinct().ToArray();
        if (scopedMajors.Length > 0)
        {
            var actorDepartment = await db.Users.Where(x => x.Id == Actor).Select(x => x.DepartmentId).SingleOrDefaultAsync(ct);
            var allowed = await db.Majors.AnyAsync(x => scopedMajors.Contains(x.Id) && x.DepartmentId == actorDepartment, ct);
            if (!allowed) throw new ForbiddenException("The account is outside the gate's major scope.");
            return;
        }
        await RequireScopeMutationAuthority(scope, "COMMON", ct);
    }

    private async Task ReopenAssignmentsForRevision(ProjectGateInstance gate, CancellationToken ct)
    {
        var assignments = await db.GateReviewerAssignments.Where(x => x.GateInstanceId == gate.Id && x.Status != "REVOKED").ToListAsync(ct);
        foreach (var assignment in assignments)
        {
            assignment.Status = "PENDING_REVIEW";
            assignment.LatestDecision = null;
            assignment.ReviewerNotes = null;
            assignment.ConcurrencyToken = Guid.NewGuid();
        }
        if (assignments.Count > 0) await db.SaveChangesAsync(ct);
    }

    private async Task OpenNextGate(ProjectGateInstance gate, CancellationToken ct)
    {
        var next = await db.ProjectGateInstances.Where(x => x.ProjectId == gate.ProjectId && x.Sequence > gate.Sequence)
            .Where(x => x.Status == "LOCKED" || x.ReviewEligibility == "BLOCKED")
            .OrderBy(x => x.Sequence).FirstOrDefaultAsync(ct);
        if (next is null) return;
        next.Status = "PLANNED";
        next.ReviewEligibility = "READY";
        next.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await NotifyGateChanged(next.ProjectId, next.Id, next.Code, $"Chặng {next.Code} đã được mở — xem đề cương và tài liệu tham khảo tại FLM.", ct);
    }
    private static long ParseId(string value, string field) => long.TryParse(value, out var id) && id > 0 ? id : throw new ValidationException(new Dictionary<string, string[]> { [field] = ["A positive numeric id is required."] });

    private async Task RequireProjectRead(long projectId, ProjectAcademicScope scope, CancellationToken ct)
    {
        if (await CanReadProjectScope(projectId, scope, ct)) return;
        throw new ForbiddenException("The account is outside the project academic scope.");
    }
    private async Task<bool> CanReadProjectScope(long projectId, ProjectAcademicScope scope, CancellationToken ct)
    {
        if (await IsAdmin(ct)) return true;
        if (await db.TeamMembers.AnyAsync(x => x.Team.Project != null && x.Team.Project.Id == projectId && x.UserId == Actor && x.LeftAt == null, ct)) return true;
        if (await db.SupervisorAssignments.AnyAsync(x => x.ProjectId == projectId && x.EndedAt == null && x.SupervisorProfile.UserId == Actor, ct)) return true;
        var now = Now;
        if (await db.GateReviewerAssignments.AnyAsync(x => x.GateInstance.ProjectId == projectId && x.ReviewerId == Actor
            && x.Status != "REVOKED"
            && (x.ValidFrom == null || x.ValidFrom <= now)
            && (x.ValidUntil == null || now <= x.ValidUntil), ct)) return true;
        var actorDept = await db.Users.Where(x => x.Id == Actor).Select(x => x.DepartmentId).SingleOrDefaultAsync(ct);
        return await IsStaff(ct) && actorDept.HasValue && scope.DepartmentIds.Contains(actorDept.Value);
    }
    private async Task RequireProjectLeader(long projectId, CancellationToken ct)
    { if (!await db.TeamMembers.AnyAsync(x => x.Team.Project != null && x.Team.Project.Id == projectId && x.UserId == Actor && x.IsLeader && x.LeftAt == null, ct)) throw new ForbiddenException("Only the active project leader may submit evidence."); }

    private async Task RequireEvidenceDraftUploader(long projectId, ProjectGateRequirement requirement, CancellationToken ct)
    {
        var member = await db.TeamMembers.AsNoTracking()
            .Where(x => x.Team.Project != null && x.Team.Project.Id == projectId && x.UserId == Actor && x.LeftAt == null)
            .Select(x => new { x.IsLeader, x.User.MajorId })
            .FirstOrDefaultAsync(ct)
            ?? throw new ForbiddenException("Only active team members may upload draft gate evidence.");

        if (requirement.Scope == "MAJOR_SPECIFIC")
        {
            if (member.IsLeader) return;
            var frozenMajor = await FrozenMemberMajor(projectId, Actor, ct) ?? member.MajorId;
            if (requirement.MajorId.HasValue && frozenMajor == requirement.MajorId.Value) return;
            throw new ForbiddenException("Only the project leader or a team member belonging to the target major may upload MAJOR_SPECIFIC draft evidence.");
        }

        if (requirement.Scope == "INDIVIDUAL")
        {
            if (requirement.TargetStudentId == Actor) return;
            throw new ForbiddenException("Only the target student may upload INDIVIDUAL gate evidence.");
        }

        if (!member.IsLeader)
            throw new ForbiddenException("Only the active project leader may upload COMMON or INTEGRATION gate evidence.");
    }

    private static ReviewGateTemplateDto Map(ReviewGateTemplate x, IReadOnlyDictionary<long, (string Title, string FileName)>? templateDocs = null) =>
        new(x.Id.ToString(), x.ProjectPeriodId, x.Code, x.Name, x.Mode, x.Major, x.Status, x.Version.ToString("0.##"), x.ConcurrencyToken.ToString("N"), x.Gates.Count,
            x.Gates.OrderBy(g => g.Sequence).Select(g => new ReviewGateDefinitionDto(
                g.Id.ToString(), g.Code, g.Sequence, g.Title, g.Objective, g.Required, g.BlockNextGate, g.BlocksDefense,
                g.WindowStart, g.WindowEnd, g.WindowStart, g.WindowEnd, g.ReviewerPolicy, g.ReviewScope,
                g.Requirements.OrderBy(r => r.Id).Select(r =>
                {
                    var docMeta = r.TemplateDocumentId.HasValue && templateDocs is not null && templateDocs.TryGetValue(r.TemplateDocumentId.Value, out var d)
                        ? d : default;
                    return new ReviewGateRequirementDto(
                        r.Id.ToString(), r.Code, r.Title, r.Description, r.Type, r.Scope, r.MajorId, r.TargetStudentId,
                        r.Verification, r.Required,
                        string.IsNullOrWhiteSpace(r.TargetCardinality) ? "PROJECT" : r.TargetCardinality,
                        r.TemplateDocumentId, docMeta.Title, docMeta.FileName);
                }).ToArray(),
                g.Weight)).ToArray());
    private async Task<(IReadOnlyDictionary<long, IReadOnlyList<GateEvidenceVerificationSummaryDto>> Verifications, IReadOnlyDictionary<long, int> RequiredCounts)> LoadRequirementVerificationMetaAsync(
        IEnumerable<ProjectGateInstance> gates,
        IReadOnlyDictionary<long, long> latestPackageByGate,
        CancellationToken ct)
    {
        var gateList = gates.ToArray();
        var gateIds = gateList.Select(g => g.Id).Distinct().ToArray();
        var reqList = gateList.SelectMany(g => g.Requirements).ToArray();
        var allReqIds = reqList.Select(r => r.Id).Distinct().ToArray();
        var requiredCounts = new Dictionary<long, int>();
        if (allReqIds.Length == 0)
            return (new Dictionary<long, IReadOnlyList<GateEvidenceVerificationSummaryDto>>(), requiredCounts);

        var projectIds = gateList.Select(g => g.ProjectId).Distinct().ToArray();
        var majorCountByProject = await db.ProjectMajors.AsNoTracking()
            .Where(pm => projectIds.Contains(pm.ProjectId))
            .GroupBy(pm => pm.ProjectId)
            .Select(grp => new { ProjectId = grp.Key, Count = grp.Count() })
            .ToDictionaryAsync(x => x.ProjectId, x => x.Count, ct);

        var activeAssignments = gateIds.Length == 0
            ? []
            : await db.GateReviewerAssignments.AsNoTracking()
                .Where(a => gateIds.Contains(a.GateInstanceId) && a.Status != "REVOKED")
                .ToArrayAsync(ct);
        var assignmentsByGate = activeAssignments
            .GroupBy(a => a.GateInstanceId)
            .ToDictionary(g => g.Key, g => g.ToArray());

        var gateByReqId = new Dictionary<long, ProjectGateInstance>();
        var latestEvidenceIdByReq = new Dictionary<long, long?>();
        foreach (var g in gateList)
        {
            var isInterdisciplinary = majorCountByProject.GetValueOrDefault(g.ProjectId, 1) > 1;
            var gateAssigns = assignmentsByGate.GetValueOrDefault(g.Id) ?? [];
            foreach (var r in g.Requirements)
            {
                gateByReqId[r.Id] = g;
                latestEvidenceIdByReq[r.Id] = r.LatestEvidenceId ?? r.Evidence.OrderByDescending(e => e.Version).FirstOrDefault()?.Id;
                var coveringCount = gateAssigns.Count(a => CoversRequirement(a, r));
                var minRequired = (r.Scope is "COMMON" or "INTEGRATION" && isInterdisciplinary) ? 2 : 1;
                requiredCounts[r.Id] = Math.Max(minRequired, coveringCount);
            }
        }

        var activeAssignmentIds = activeAssignments.Select(a => a.Id).ToHashSet();
        var rawVerifications = await db.GateEvidenceVerifications.AsNoTracking()
            .Where(v => v.RequirementId.HasValue && allReqIds.Contains(v.RequirementId.Value))
            .Join(db.Users.AsNoTracking(), v => v.ReviewerId, u => u.Id,
                (v, u) => new { v.Id, RequirementId = v.RequirementId!.Value, v.EvidenceId, v.AssignmentId, v.PackageId, v.ReviewerId, ReviewerName = u.FullName, v.Decision, v.Feedback, v.CreatedAt })
            .OrderByDescending(v => v.Id)
            .ToArrayAsync(ct);

        var verificationsByReq = new Dictionary<long, IReadOnlyList<GateEvidenceVerificationSummaryDto>>();
        foreach (var grp in rawVerifications.GroupBy(v => v.RequirementId))
        {
            var reqId = grp.Key;
            var gate = gateByReqId.GetValueOrDefault(reqId);
            long? latestPkgId = gate is not null && latestPackageByGate.TryGetValue(gate.Id, out var pid) ? pid : null;
            var latestEvId = latestEvidenceIdByReq.GetValueOrDefault(reqId);

            // STG-01: Match strictly by latestEvidenceId when present so a newly uploaded draft v2
            // never inherits a stale REJECTED badge from v1, while unchanged ACCEPTED v1 carries into Round 2.
            var nonRevoked = activeAssignmentIds.Count > 0
                ? grp.Where(v => activeAssignmentIds.Contains(v.AssignmentId)).ToArray()
                : grp.ToArray();
            var scoped = latestEvId.HasValue
                ? nonRevoked.Where(v => v.EvidenceId == latestEvId.Value).ToArray()
                : (latestPkgId.HasValue
                    ? nonRevoked.Where(v => v.PackageId == latestPkgId.Value).ToArray()
                    : nonRevoked);
            var source = (latestEvId.HasValue || latestPkgId.HasValue) ? scoped : nonRevoked;

            var latestPerAssignment = source
                .GroupBy(v => v.AssignmentId)
                .Select(ag => ag.First())
                .OrderBy(v => v.AssignmentId)
                .Select(v => new GateEvidenceVerificationSummaryDto(v.AssignmentId, v.ReviewerId, v.ReviewerName, v.Decision, v.Feedback, DateTime.SpecifyKind(v.CreatedAt, DateTimeKind.Utc)))
                .ToArray();
            if (latestPerAssignment.Length > 0)
                verificationsByReq[reqId] = latestPerAssignment;
        }

        return (verificationsByReq, requiredCounts);
    }

    private async Task<Dictionary<long, GateScheduledSessionSummaryDto>> LoadScheduledSessionsByGateAsync(
        long[] gateIds, CancellationToken ct)
    {
        if (gateIds.Length == 0) return [];

        var scripts = await db.Set<GateSessionScript>().AsNoTracking()
            .Where(s => gateIds.Contains(s.ProjectGateInstanceId) && s.PublishedAt != null)
            .ToArrayAsync(ct);
        if (scripts.Length == 0) return [];

        var meetingIds = scripts.Where(s => s.MeetingId.HasValue).Select(s => s.MeetingId!.Value).Distinct().ToArray();
        var meetingStatuses = meetingIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Meetings.AsNoTracking()
                .Where(m => meetingIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => m.Status, ct);

        var roomIds = scripts.Where(s => s.RoomId.HasValue).Select(s => s.RoomId!.Value).Distinct().ToArray();
        var roomCodes = roomIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Set<Room>().AsNoTracking()
                .Where(r => roomIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Code, ct);

        var scriptGateIds = scripts.Select(s => s.ProjectGateInstanceId).Distinct().ToArray();
        var reviewers = await db.GateReviewerAssignments.AsNoTracking()
            .Where(a => scriptGateIds.Contains(a.GateInstanceId) && a.Status != "REVOKED")
            .Join(db.Users.AsNoTracking(), a => a.ReviewerId, u => u.Id,
                (a, u) => new { a.GateInstanceId, a.ReviewerId, u.FullName, a.SessionRole })
            .ToArrayAsync(ct);

        return scripts.ToDictionary(
            s => s.ProjectGateInstanceId,
            s =>
            {
                var gateReviewers = reviewers
                    .Where(r => r.GateInstanceId == s.ProjectGateInstanceId)
                    .GroupBy(r => r.ReviewerId)
                    .Select(grp =>
                    {
                        var best = grp.OrderBy(x => x.SessionRole == "CHAIR" ? 0 : x.SessionRole == "SECRETARY" ? 1 : 2).First();
                        return new GateScheduledSessionReviewerDto(best.ReviewerId, best.FullName, best.SessionRole);
                    })
                    .OrderBy(r => r.SessionRole == "CHAIR" ? 0 : r.SessionRole == "SECRETARY" ? 1 : 2)
                    .ThenBy(r => r.UserId)
                    .ToArray();

                string? mStatus = s.MeetingId.HasValue && meetingStatuses.TryGetValue(s.MeetingId.Value, out var ms) ? ms : null;
                string? rCode = s.RoomId.HasValue && roomCodes.TryGetValue(s.RoomId.Value, out var rc) ? rc : null;

                return new GateScheduledSessionSummaryDto(
                    s.Id,
                    s.Mode,
                    s.MeetingId,
                    mStatus,
                    rCode,
                    s.ScheduledStartAt,
                    s.ScheduledEndAt,
                    gateReviewers);
            });
    }

    private static AssignedReviewItemDto AssignmentDto(
        GateReviewerAssignment x,
        AIPMS.Infrastructure.Persistence.Generated.Models.Project project,
        IReadOnlyDictionary<long, string>? submitterNames = null,
        long? latestPackageId = null,
        IReadOnlyDictionary<long, IReadOnlyList<GateEvidenceVerificationSummaryDto>>? verificationsByReq = null,
        IReadOnlyDictionary<long, int>? requiredCountByReq = null,
        IReadOnlyDictionary<long, long>? pinnedEvidenceByReq = null,
        IReadOnlyDictionary<long, (string Title, string FileName)>? templateDocs = null,
        GateScheduledSessionSummaryDto? scheduledSession = null)
    {
        // TK-W2-07: Never leak unsubmitted draft uploads to reviewers before the team submits the gate package.
        var hideUnsubmittedDrafts = string.Equals(x.GateInstance.Status, "PLANNED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.GateInstance.Status, "LOCKED", StringComparison.OrdinalIgnoreCase);

        var requirementDtos = x.GateInstance.Requirements.Where(r => CoversRequirement(x, r))
            .Select(r =>
            {
                var docMeta = r.TemplateDocumentId.HasValue && templateDocs is not null && templateDocs.TryGetValue(r.TemplateDocumentId.Value, out var d)
                    ? d : default;
                if (hideUnsubmittedDrafts)
                {
                    return new StudentGateRequirementDto(
                        r.Id.ToString(), r.Code, r.Title, r.Type, r.Scope, r.Required,
                        "PENDING", null, null,
                        r.MajorId, r.TargetStudentId, null,
                        requiredCountByReq?.GetValueOrDefault(r.Id, 1) ?? 1,
                        r.TemplateDocumentId, docMeta.Title, docMeta.FileName);
                }

                ReviewGateArtifactDto? artifact;
                if (pinnedEvidenceByReq is not null)
                {
                    artifact = pinnedEvidenceByReq.TryGetValue(r.Id, out var pinnedId)
                        ? Artifact(r, x.GateInstance.Code, submitterNames, pinnedId)
                        : null;
                }
                else
                {
                    artifact = Artifact(r, x.GateInstance.Code, submitterNames);
                }

                return new StudentGateRequirementDto(
                    r.Id.ToString(), r.Code, r.Title, r.Type, r.Scope, r.Required,
                    artifact is null ? "PENDING" : r.VerificationStatus, artifact, r.ReviewerFeedback,
                    r.MajorId, r.TargetStudentId,
                    verificationsByReq?.GetValueOrDefault(r.Id),
                    requiredCountByReq?.GetValueOrDefault(r.Id, 1) ?? 1,
                    r.TemplateDocumentId, docMeta.Title, docMeta.FileName);
            }).ToArray();

        return new(
            x.Id.ToString(), project.Id.ToString(), project.Code, project.Title, x.GateInstance.Code, x.GateInstance.Title,
            x.Scope, x.GateInstance.WindowEnd, x.Status, x.LatestDecision,
            requirementDtos,
            x.ReviewerNotes, x.ConcurrencyToken.ToString("N"), LatestPackageId: latestPackageId, GateInstanceId: x.GateInstanceId,
            GateStatus: x.GateInstance.Status, ScheduledSession: scheduledSession);
    }
    private async Task<ProjectReviewMatrixRowDto> MatrixRow(long projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().Include(x => x.ProjectMajors).ThenInclude(x => x.Major).ThenInclude(x => x.Department).SingleAsync(x => x.Id == projectId, ct);
        var gates = await db.ProjectGateInstances.AsNoTracking()
            .Include(x => x.Requirements)
            .Where(x => x.ProjectId == projectId)
            .OrderBy(x => x.Sequence)
            .ToArrayAsync(ct);
        var gateIds = gates.Select(g => g.Id).ToArray();
        var reviewerRevisionNotes = gateIds.Length == 0
            ? []
            : await db.GateReviewerAssignments.AsNoTracking()
                .Where(a => gateIds.Contains(a.GateInstanceId) && a.Status != "REVOKED" && a.LatestDecision == "REVISION_REQUIRED" && a.ReviewerNotes != null)
                .Select(a => new { a.GateInstanceId, Notes = a.ReviewerNotes! })
                .ToArrayAsync(ct);
        var scopeRevisionNotes = gateIds.Length == 0
            ? []
            : await db.Set<ProjectGateRoundScopeDecision>().AsNoTracking()
                .Where(d => gateIds.Contains(d.GateInstanceId) && d.Decision == "REVISION_REQUIRED" && d.Notes != null)
                .Select(d => new { d.GateInstanceId, Notes = d.Notes! })
                .ToArrayAsync(ct);
        var scopeRows = await db.ProjectGateScopeDecisions.AsNoTracking().Where(x => x.ProjectId == projectId).ToArrayAsync(ct);
        var scopes = scopeRows.ToDictionary(x => x.Scope, x => x.Status);
        var scopeTokens = scopeRows.ToDictionary(x => x.Scope, x => x.ConcurrencyToken.ToString("N"));
        var majors = project.ProjectMajors.Select(x => x.Major.Name).ToArray();
        var taskCount = await db.Tasks.CountAsync(x => x.Milestone.ProjectId == projectId && x.Status != "CANCELLED", ct);
        var doneCount = await db.Tasks.CountAsync(x => x.Milestone.ProjectId == projectId && (x.Status == "DONE" || x.Status == "COMPLETED"), ct);
        var hasTasks = taskCount > 0;
        var taskProgress = hasTasks ? Math.Round(doneCount * 100m / taskCount, 2) : 0m;
        var blocking = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var gate in gates)
        {
            // Future LOCKED/PLANNED gates waiting on an earlier gate are not reviewer rejection/blocker issues for the active gate.
            if (gate.Status is "PASSED" or "LOCKED" or "PLANNED")
                continue;

            var reasons = new List<string>();
            if (gate.Status == "REVISION_REQUIRED")
            {
                reasons.AddRange(reviewerRevisionNotes
                    .Where(n => n.GateInstanceId == gate.Id && !string.IsNullOrWhiteSpace(n.Notes))
                    .Select(n => n.Notes.Trim()));
                reasons.AddRange(scopeRevisionNotes
                    .Where(n => n.GateInstanceId == gate.Id && !string.IsNullOrWhiteSpace(n.Notes))
                    .Select(n => n.Notes.Trim()));
                reasons.AddRange(gate.Requirements
                    .Where(r => !string.IsNullOrWhiteSpace(r.ReviewerFeedback))
                    .Select(r => $"{r.Code}: {r.ReviewerFeedback!.Trim()}"));
                if (reasons.Count == 0)
                    reasons.Add("Phản biện / Khoa yêu cầu chỉnh sửa và nộp lại.");
            }
            else if (gate.Status == "FAILED")
            {
                reasons.Add(!string.IsNullOrWhiteSpace(gate.OverrideReason)
                    ? gate.OverrideReason.Trim()
                    : "Cổng đã bị đánh không đạt.");
            }

            var distinct = reasons.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (distinct.Length > 0)
                blocking[gate.Code] = distinct;
        }
        var labels = scopes.Keys.ToDictionary(scope => scope, scope => scope == "COMMON"
            ? "Tích hợp chung"
            : project.ProjectMajors.FirstOrDefault(x => x.MajorId.ToString() == scope)?.Major.Name ?? $"Ngành {scope}");
        return new(project.Id.ToString(), project.Title, majors.Length > 1 ? "INTERDISCIPLINARY" : "SINGLE_MAJOR", string.Join(" + ", majors), string.Join(" + ", project.ProjectMajors.Select(x => x.Major.Department.Name).Distinct()), taskProgress, gates.ToDictionary(x => x.Code, x => x.Status), blocking, scopes, labels, hasTasks,
            gates.ToDictionary(x => x.Code, x => x.DecisionSource), project.Code, scopeTokens);
    }
}
