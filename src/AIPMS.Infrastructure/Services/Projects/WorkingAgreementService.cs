using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.Services;
using AIPMS.Application.Features.ExecutionCapabilities.DTOs;
using AIPMS.Application.Features.WorkingAgreements;
using AIPMS.Application.Features.WorkingAgreements.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class WorkingAgreementService(AipmsDbContext db, IEvaluationDraftRepository transactions,
    ICurrentUser current, IAuditTrail audit, TimeProvider clock, IOptions<WorkingAgreementSettings> settings,
    AIPMS.Application.Features.Projects.Abstractions.IProjectRepository? projectRepository = null,
    AIPMS.Application.Abstractions.Projects.IProjectActivationService? activationService = null) : IWorkingAgreementService
{
    private long Actor => current.IsAuthenticated && current.UserId.HasValue ? current.UserId.Value : throw new UnauthorizedException();
    private sealed record Access(bool Leader, bool Member, bool Writable);
    private static ValidationException Invalid(string value) => new(new Dictionary<string, string[]> { ["workingAgreement"] = [value] });
    private async Task<bool> IsFeatureAvailableAsync(long projectId, CancellationToken ct)
    {
        if (settings.Value.Enabled) return true;
        var exists = await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);
        if (!exists) return false;
        return (await WorkingAgreementGuard.Read(db, projectId, ct)).Required;
    }

    private async Task<Access> Scope(long projectId, CancellationToken ct)
    {
        if (!await IsFeatureAvailableAsync(projectId, ct)) throw new NotFoundException("WorkingAgreementFeature", projectId);
        var actor = await transactions.GetActorAsync(Actor, ct) ?? throw new ForbiddenException();
        var project = await transactions.GetProjectAsync(projectId, ct) ?? throw new NotFoundException("Project", projectId);
        var member = await db.TeamMembers.AsNoTracking().Where(m => m.Team.Project != null && m.Team.Project.Id == projectId
            && m.LeftAt == null && m.UserId == Actor && m.User.UserRoleUsers.Any(r => r.Role.Code == "STUDENT"))
            .Select(m => new { m.IsLeader }).SingleOrDefaultAsync(ct);
        var supervisorOrMentor = actor.IsLecturer && await db.SupervisorAssignments.AnyAsync(a => a.ProjectId == projectId
            && a.EndedAt == null && a.SupervisorProfile.UserId == Actor, ct);
        if (member is null && !supervisorOrMentor && !AcademicAuthority.HasScope(actor, project)) throw new ForbiddenException();
        var writable = project.Status is "DRAFT" or "REVISION_REQUIRED" or "SUBMITTED" or "APPROVED" or "SUPERVISOR_PENDING" or "ACTIVE";
        writable &= project.ActiveScope || project.Status is "DRAFT" or "REVISION_REQUIRED";
        return new(member?.IsLeader == true, member is not null, writable);
    }
    private static void Token(WorkingAgreement row, string? token)
    {
        if (!Guid.TryParse(token, out var value) || row.ConcurrencyToken != value)
            throw new ConflictException("Agreement version changed; reload.", "WORKING_AGREEMENT_STALE");
    }
    private static void Write(Access access, bool leader)
    {
        if (leader ? !access.Leader : !access.Member) throw new ForbiddenException();
        if (!access.Writable) throw new ConflictException("The project is read-only.", "WORKING_AGREEMENT_READ_ONLY");
    }
    private Task Audit(string action, WorkingAgreement row, CancellationToken ct) => audit.RecordAsync(new(Actor, action,
        "WORKING_AGREEMENT", row.Id, new Dictionary<string, object?> { ["projectId"] = row.ProjectId, ["version"] = row.Version }), ct);
    private static ExecutionActionDto Action(string code, bool allowed, string reason) => new(code, allowed, allowed ? [] : [reason]);
    private async Task<IReadOnlyList<ExecutionActionDto>> Actions(long projectId, Access access, CancellationToken ct)
    {
        var latest = await db.Set<WorkingAgreement>().Include(a => a.Members).Where(a => a.ProjectId == projectId)
            .OrderByDescending(a => a.Version).FirstOrDefaultAsync(ct);
        var active = latest?.Status == "ACTIVE" ? latest : await db.Set<WorkingAgreement>().Include(a => a.Members)
            .SingleOrDefaultAsync(a => a.ProjectId == projectId && a.Status == "ACTIVE", ct);
        var roster = await WorkingAgreementGuard.Roster(db, projectId, ct);
        var currentRoster = active is not null && WorkingAgreementGuard.Matches(active, roster);
        var mine = active?.Members.SingleOrDefault(m => m.UserId == Actor);
        return [Action("manage_working_agreement", access.Leader && access.Writable, "ACTIVE_LEADER_AND_WRITABLE_PROJECT_REQUIRED"),
            Action("publish_working_agreement", access.Leader && access.Writable && latest?.Status == "DRAFT" && roster.Length > 0, "WRITABLE_DRAFT_AND_LEADER_REQUIRED"),
            Action("accept_working_agreement", access.Member && access.Writable && currentRoster && mine is not null && !mine.AcceptedAt.HasValue,
                "CURRENT_UNACCEPTED_AGREEMENT_REQUIRED")];
    }
    private static WorkingAgreementDto Map(WorkingAgreement row, long actor, WorkingAgreementReadiness readiness,
        IReadOnlyList<ExecutionActionDto> actions) => new(row.Id,
        row.ProjectId, row.Version, row.Status, row.ContentJson, row.CreatedBy, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
        row.ConcurrencyToken.ToString("N"), readiness.Required,
        row.Members.Count, row.Members.Any(m => m.UserId == actor && m.AcceptedAt.HasValue),
        row.Members.Where(m => m.AcceptedAt.HasValue).Select(m => new AgreementAcceptanceDto(m.UserId,
            DateTime.SpecifyKind(m.AcceptedAt!.Value, DateTimeKind.Utc))).OrderBy(m => m.UserId).ToArray(),
        readiness, actions.Select(a => a.Code == "accept_working_agreement" && row.Status != "ACTIVE"
            || a.Code == "publish_working_agreement" && row.Status != "DRAFT"
                ? Action(a.Code, false, "AGREEMENT_VERSION_NOT_ACTIONABLE") : a).ToArray());
    private async Task<WorkingAgreementDto> Dto(WorkingAgreement row, Access access, CancellationToken ct) =>
        Map(row, Actor, await WorkingAgreementGuard.Read(db, row.ProjectId, ct), await Actions(row.ProjectId, access, ct));
    public async Task<IReadOnlyList<ExecutionActionDto>> Capabilities(long projectId, CancellationToken ct)
    {
        if (!await IsFeatureAvailableAsync(projectId, ct)) return [Action("manage_working_agreement", false, "FEATURE_DISABLED"),
            Action("publish_working_agreement", false, "FEATURE_DISABLED"), Action("accept_working_agreement", false, "FEATURE_DISABLED")];
        try { return await Actions(projectId, await Scope(projectId, ct), ct); }
        catch (ForbiddenException) { return [Action("manage_working_agreement", false, "AGREEMENT_SCOPE_REQUIRED"),
            Action("publish_working_agreement", false, "AGREEMENT_SCOPE_REQUIRED"), Action("accept_working_agreement", false, "AGREEMENT_SCOPE_REQUIRED")]; }
    }
    public async Task<WorkingAgreementReadiness?> Readiness(long projectId, CancellationToken ct)
    {
        if (!await IsFeatureAvailableAsync(projectId, ct)) return null;
        try { await Scope(projectId, ct); return await WorkingAgreementGuard.Read(db, projectId, ct); }
        catch (ForbiddenException) { return null; }
    }
    public async Task<WorkingAgreementDto?> Get(long projectId, CancellationToken ct)
    {
        var access = await Scope(projectId, ct);
        var row = await db.Set<WorkingAgreement>().Include(a => a.Members).Where(a => a.ProjectId == projectId)
            .OrderByDescending(a => a.Version).FirstOrDefaultAsync(ct);
        return row is null ? null : await Dto(row, access, ct);
    }
    public async Task<PagedResult<WorkingAgreementDto>> History(long projectId, int page, int pageSize, CancellationToken ct)
    {
        if (page is < 1 or > 100000 || pageSize is < 1 or > 100) throw Invalid("Invalid bounded paging.");
        var access = await Scope(projectId, ct);
        var query = db.Set<WorkingAgreement>().Include(a => a.Members).Where(a => a.ProjectId == projectId);
        var count = await query.LongCountAsync(ct);
        var rows = await query.OrderByDescending(a => a.Version).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var readiness = await WorkingAgreementGuard.Read(db, projectId, ct);
        var actions = await Actions(projectId, access, ct);
        var items = rows.Select(row => Map(row, Actor, readiness, actions)).ToArray();
        return new(items, page, pageSize, count);
    }
    public Task<WorkingAgreementDto> Save(long projectId, SaveWorkingAgreementRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct); Write(access, true);
        if (input.ExpectedLatestVersion < 0 || input.Sections is null || input.Sections.Count is < 1 or > 20
            || input.Sections.Any(s => s is null || string.IsNullOrWhiteSpace(s.Title) || s.Title.Length > 200
                || string.IsNullOrWhiteSpace(s.Body) || s.Body.Length > 4000)) throw Invalid("Provide 1-20 sections with title <=200 and body <=4000 characters.");
        var latest = await db.Set<WorkingAgreement>().Include(a => a.Members).Where(a => a.ProjectId == projectId).OrderByDescending(a => a.Version).FirstOrDefaultAsync(ct);
        if ((latest?.Version ?? 0) != input.ExpectedLatestVersion) throw new ConflictException("Agreement latest version changed.", "WORKING_AGREEMENT_STALE");
        WorkingAgreement row;
        if (latest?.Status == "DRAFT") { Token(latest, input.ConcurrencyToken); row = latest; }
        else
        {
            if (input.ConcurrencyToken is not null) throw Invalid("A successor uses expectedLatestVersion and no draft token.");
            row = new() { ProjectId = projectId, Version = (latest?.Version ?? 0) + 1, CreatedBy = Actor, CreatedAt = clock.GetUtcNow().UtcDateTime };
            db.Add(row);
        }
        row.ContentJson = JsonSerializer.Serialize(new { sections = input.Sections.Select(s => new { title = s.Title.Trim(), body = s.Body.Trim() }) });
        row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct); await Audit("WORKING_AGREEMENT_DRAFT_SAVED", row, ct);
        return await Dto(row, access, ct);
    }, ct);
    private async Task<WorkingAgreement> Find(long projectId, long id, CancellationToken ct) =>
        await db.Set<WorkingAgreement>().Include(a => a.Members).SingleOrDefaultAsync(a => a.ProjectId == projectId && a.Id == id, ct)
            ?? throw new NotFoundException("WorkingAgreement", id);
    public Task<WorkingAgreementDto> Publish(long projectId, AgreementTokenRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct); Write(access, true);
        var row = await Find(projectId, input.AgreementId, ct); Token(row, input.ConcurrencyToken);
        if (row.Status != "DRAFT") throw new ConflictException("Only a draft can be published.");
        var roster = await WorkingAgreementGuard.Roster(db, projectId, ct);
        if (roster.Length == 0) throw new ConflictException("A current roster is required.");
        var previous = await db.Set<WorkingAgreement>().SingleOrDefaultAsync(a => a.ProjectId == projectId && a.Status == "ACTIVE", ct);
        if (previous is not null) { previous.Status = "SUPERSEDED"; previous.ConcurrencyToken = Guid.NewGuid(); await db.SaveChangesAsync(ct); }
        row.Status = "ACTIVE"; row.PublishedAt = clock.GetUtcNow().UtcDateTime; row.ConcurrencyToken = Guid.NewGuid();
        row.Members = roster.Select(m => new AgreementMember { UserId = m.UserId, TeamMemberId = m.TeamMemberId,
            MembershipJoinedAt = m.JoinedAt, MembershipGeneration = m.MembershipGeneration }).ToList();
        await db.SaveChangesAsync(ct); await Audit("WORKING_AGREEMENT_PUBLISHED", row, ct);

        // TK-W1-18: Notify active team members to sign the published working agreement
        var projectCode = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.Code).FirstOrDefaultAsync(ct) ?? $"#{projectId}";
        await V4WorkflowNotificationHelper.EmitAsync(
            db, Actor, "WORKING_AGREEMENT_PUBLISHED",
            $"Cam kết nhóm v{row.Version} đã công bố — Đồ án {projectCode}",
            $"Trưởng nhóm đã công bố Cam kết nhóm (phiên bản v{row.Version}) cho đồ án {projectCode}. Vui lòng xem và xác nhận đồng ý để hoàn tất kích hoạt đồ án.",
            "WORKING_AGREEMENT", row.Id, roster.Select(m => m.UserId), row.PublishedAt ?? clock.GetUtcNow().UtcDateTime,
            enqueueEmail: false, ct, excludeActor: true);

        return await Dto(row, access, ct);
    }, ct);
    public Task<WorkingAgreementDto> Accept(long projectId, AgreementTokenRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct); Write(access, false);
        var row = await Find(projectId, input.AgreementId, ct); Token(row, input.ConcurrencyToken);
        if (row.Status != "ACTIVE") throw new ConflictException("Only the active agreement can be accepted.");
        var roster = await WorkingAgreementGuard.Roster(db, projectId, ct);
        if (!WorkingAgreementGuard.Matches(row, roster)) throw new ConflictException("Publish a new version for the changed roster.", "WORKING_AGREEMENT_ROSTER_CHANGED");
        var mine = row.Members.SingleOrDefault(m => m.UserId == Actor) ?? throw new ForbiddenException();
        if (!mine.AcceptedAt.HasValue)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            mine.AcceptedAt = now;
            // Acceptances do not alter the immutable content token; concurrent members can accept the same version.
            await db.SaveChangesAsync(ct); await Audit("WORKING_AGREEMENT_ACCEPTED", row, ct);

            // Auto-activate SUPERVISOR_PENDING -> ACTIVE once all 3 conditions hold (Supervision + WorkingAgreement READY).
            var project = await db.Projects.SingleOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is { Status: "SUPERVISOR_PENDING" })
            {
                var readiness = await WorkingAgreementGuard.Read(db, projectId, ct);
                if (!readiness.Required || readiness.Status == "READY")
                {
                    var confirmation = await (projectRepository ?? new AIPMS.Infrastructure.Persistence.Repositories.ProjectRepository(db, clock, activationService))
                        .GetSupervisorConfirmationAsync(projectId, ct);
                    if (confirmation.HasConfirmedPrimarySupervisor && confirmation.MissingMentorMajorIds.Count == 0)
                    {
                        project.Status = "ACTIVE";
                        project.UpdatedAt = now;
                        db.ProjectStatusHistories.Add(new AIPMS.Infrastructure.Persistence.Generated.Models.ProjectStatusHistory
                        {
                            ProjectId = projectId,
                            OldStatus = "SUPERVISOR_PENDING",
                            NewStatus = "ACTIVE",
                            ChangedBy = Actor,
                            Reason = "All members accepted working agreement with supervision confirmed.",
                            ChangedAt = now
                        });
                        await db.SaveChangesAsync(ct);
                        await (activationService ?? new ProjectActivationService(db)).ApplyMilestoneTemplateAsync(projectId, Actor, now, ct);
                        await audit.RecordAsync(new(Actor, "PROJECT_ACTIVATED", "PROJECT", projectId,
                            new Dictionary<string, object?>
                            {
                                ["oldStatus"] = "SUPERVISOR_PENDING",
                                ["newStatus"] = "ACTIVE",
                                ["source"] = "WORKING_AGREEMENT_ACCEPTED"
                            }), ct);
                        var activatedStudents = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
                        var activatedSupervisors = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
                        var activatedTeam = await db.Teams.AsNoTracking().Where(t => t.Id == project.TeamId).Select(t => new { t.Code, t.Name }).FirstOrDefaultAsync(ct);
                        var activatedProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
                        await V4WorkflowNotificationHelper.EmitAsync(
                            db, Actor, "PROJECT_ACTIVATED",
                            NotificationDetailFormatter.Truncate($"Đồ án {project.Code} đã chính thức kích hoạt"),
                            NotificationDetailFormatter.BuildBody(
                                $"Đồ án {activatedProjectFull} đã hoàn tất cam kết làm việc nhóm và chính thức chuyển sang giai đoạn thực hiện (ACTIVE).",
                                [
                                    ("Đồ án", activatedProjectFull),
                                    ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(activatedTeam?.Code, activatedTeam?.Name)),
                                    ("Trạng thái mới", "Đang thực hiện (ACTIVE)"),
                                    ("Thời điểm kích hoạt", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)")
                                ]),
                            "PROJECT", projectId, activatedStudents.Concat(activatedSupervisors), now, enqueueEmail: true, ct);
                    }
                }
            }
        }
        return await Dto(row, access, ct);
    }, ct);

    public Task<ForceActivateProjectResponse> ForceActivateAsync(long projectId, ForceActivateProjectRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        var isStaff = current.Roles.Contains(AIPMS.Application.Common.Security.AppRoles.DepartmentStaff, StringComparer.Ordinal);
        var isAdmin = current.Roles.Contains(AIPMS.Application.Common.Security.AppRoles.Admin, StringComparer.Ordinal);
        if (!isStaff)
        {
            throw new ForbiddenException(
                isAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot force-activate projects."
                    : "Only Lead Department Staff can force-activate a project.",
                isAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.Forbidden);
        }

        var trimmedReason = input.Reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length < 15)
        {
            throw new AIPMS.Domain.Exceptions.DomainException(
                "Force-activate reason must be at least 15 characters.",
                WorkflowErrorCodes.ReasonRequired);
        }

        await transactions.LockProjectAsync(projectId, ct);
        var project = await db.Projects.SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException("Project", projectId);

        var actor = await transactions.GetActorAsync(Actor, ct) ?? throw new ForbiddenException();
        var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
        if (!actor.DepartmentId.HasValue || !scope.LeadDepartmentId.HasValue || actor.DepartmentId.Value != scope.LeadDepartmentId.Value)
            throw new ForbiddenException("Only the lead department can force-activate this project.", WorkflowErrorCodes.ScopeAccessDenied);

        if (project.Status != "SUPERVISOR_PENDING")
            throw new ConflictException($"Force-activate requires project status SUPERVISOR_PENDING (current: {project.Status}).");

        var confirmation = await (projectRepository ?? new AIPMS.Infrastructure.Persistence.Repositories.ProjectRepository(db, clock, activationService))
            .GetSupervisorConfirmationAsync(projectId, ct);
        if (!confirmation.HasConfirmedPrimarySupervisor || confirmation.MissingMentorMajorIds.Count > 0)
        {
            throw new ConflictException(
                "Supervision is incomplete; confirm Primary Supervisor and all required Discipline Mentors before force-activating.",
                WorkflowErrorCodes.SupervisionIncomplete);
        }

        var readiness = await WorkingAgreementGuard.Read(db, projectId, ct);
        var bypassed = readiness.Required && readiness.Status != "READY";
        var now = clock.GetUtcNow().UtcDateTime;

        project.Status = "ACTIVE";
        project.UpdatedAt = now;
        db.ProjectStatusHistories.Add(new AIPMS.Infrastructure.Persistence.Generated.Models.ProjectStatusHistory
        {
            ProjectId = projectId,
            OldStatus = "SUPERVISOR_PENDING",
            NewStatus = "ACTIVE",
            ChangedBy = Actor,
            Reason = $"[Force-Activate] {trimmedReason}",
            ChangedAt = now
        });
        await db.SaveChangesAsync(ct);

        await (activationService ?? new ProjectActivationService(db)).ApplyMilestoneTemplateAsync(projectId, Actor, now, ct);

        await audit.RecordAsync(new(Actor, "PROJECT_FORCE_ACTIVATED", "PROJECT", projectId,
            new Dictionary<string, object?>
            {
                ["oldStatus"] = "SUPERVISOR_PENDING",
                ["newStatus"] = "ACTIVE",
                ["workingAgreementBypassed"] = bypassed,
                ["reason"] = trimmedReason
            }), ct);

        var studentIds = await V4WorkflowNotificationHelper.GetActiveTeamStudentIdsAsync(db, projectId, ct);
        var supervisorIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: false, ct);
        var forceTeam = await db.Teams.AsNoTracking().Where(t => t.Id == project.TeamId).Select(t => new { t.Code, t.Name }).FirstOrDefaultAsync(ct);
        var forceActorName = await db.Users.AsNoTracking().Where(u => u.Id == Actor).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var forceProjectFull = NotificationDetailFormatter.FormatProject(project.Code, project.Title);
        await V4WorkflowNotificationHelper.EmitAsync(
            db, Actor, "PROJECT_FORCE_ACTIVATED",
            NotificationDetailFormatter.Truncate($"Khoa đã kích hoạt đồ án {project.Code}"),
            NotificationDetailFormatter.BuildBody(
                $"Khoa chủ trì đã kích hoạt đồ án {forceProjectFull} chuyển sang giai đoạn thực hiện (ACTIVE).",
                [
                    ("Đồ án", forceProjectFull),
                    ("Nhóm thực hiện", NotificationDetailFormatter.FormatTeam(forceTeam?.Code, forceTeam?.Name)),
                    ("Trạng thái mới", "Đang thực hiện (ACTIVE)"),
                    ("Người thực hiện", forceActorName),
                    ("Thời điểm kích hoạt", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                    ("Lý do", trimmedReason)
                ]),
            "PROJECT", projectId, studentIds.Concat(supervisorIds), now, enqueueEmail: true, ct);

        return new ForceActivateProjectResponse(projectId, project.Status, bypassed, trimmedReason);
    }, ct);
}
