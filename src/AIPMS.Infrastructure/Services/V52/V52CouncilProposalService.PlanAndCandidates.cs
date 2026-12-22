using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.V52;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.V52;

public sealed partial class V52CouncilProposalService
{
    private static readonly JsonSerializerOptions PlanJsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed record CandidateContext(
        long ProjectId,
        string ProjectCode,
        string ProjectTitle,
        long TeamId,
        string TeamCode,
        string ProjectStatus,
        string DefenseEligibility,
        string Bucket, // MANDATORY | EARLY_DRAFT | PENDING | EXCLUDED
        string Reason,
        string ProjectMode, // IT_ONLY | MKT_ONLY | IT_MKT | OTHER
        long LeadDepartmentId,
        long[] DepartmentIds,
        long[] MajorIds,
        string[] MajorCodes,
        long[] StudentUserIds,
        long[] HistoricalSupervisorUserIds,
        SecondDefenseRegistration? SecondDefense);

    internal sealed record ActorScope(
        long UserId,
        long? DepartmentId,
        long? OrganizationId,
        bool IsAdmin,
        bool IsStaff,
        bool IsLecturer);

    private static string NormalizeRound(string? round) =>
        string.Equals(round?.Trim(), "SECOND_DEFENSE", StringComparison.OrdinalIgnoreCase) ? "SECOND_DEFENSE" : "MAIN";

    private static IReadOnlyList<WorkingWindowDto> ParseWorkingWindows(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<WorkingWindowDto>>(json, PlanJsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string SerializeWorkingWindows(IReadOnlyList<WorkingWindowDto>? windows) =>
        JsonSerializer.Serialize(windows ?? [], PlanJsonOptions);

    private async Task<ActorScope> GetActorScopeAsync(CancellationToken ct)
    {
        var isAdmin = current.Roles.Contains(AppRoles.Admin);
        var isStaff = current.Roles.Contains(AppRoles.DepartmentStaff);
        var isLecturer = current.Roles.Contains(AppRoles.Lecturer);
        if (!isAdmin && !isStaff && !isLecturer)
            throw new ForbiddenException("Sinh viên không có quyền truy cập đề xuất hội đồng bảo vệ.", WorkflowErrorCodes.ScopeAccessDenied);

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new
            {
                u.Id,
                u.DepartmentId,
                OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null
            })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        return new ActorScope(actor.Id, actor.DepartmentId, actor.OrganizationId, isAdmin, isStaff, isLecturer);
    }

    private async Task EnsureSemesterInOrgAsync(long semesterId, long? actorOrgId, CancellationToken ct)
    {
        var semOrgId = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.Id == semesterId)
            .Select(s => (long?)s.OrganizationId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("AcademicSemester", semesterId);

        if (actorOrgId.HasValue && semOrgId != actorOrgId.Value)
            throw new ForbiddenException("Học kỳ không thuộc tổ chức của bạn.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    private async Task<DefenseCouncilPlan> EnsureActivePlanEntityAsync(long semesterId, long leadDeptId, string defenseRound, long createdBy, CancellationToken ct)
    {
        var round = NormalizeRound(defenseRound);
        var existing = await db.DefenseCouncilPlans
            .Include(p => p.Nominations)
            .Include(p => p.PlanRooms)
            .Include(p => p.ExportVersions)
            .FirstOrDefaultAsync(p => p.AcademicSemesterId == semesterId
                && p.LeadDepartmentId == leadDeptId
                && p.DefenseRound == round
                && p.IsActive, ct);

        if (existing is not null)
        {
            await AttachOrphanProposalsToPlanAsync(existing, ct);
            return existing;
        }

        var now = Now;
        var plan = new DefenseCouncilPlan
        {
            AcademicSemesterId = semesterId,
            LeadDepartmentId = leadDeptId,
            DefenseRound = round,
            VersionNumber = 1,
            IsActive = true,
            Status = "DRAFT",
            MinutesPerProject = 45,
            RoomSwitchBufferMinutes = 15,
            AllowEarlyDraft = false,
            SourceDataVersion = 1,
            CreatedBy = createdBy,
            CreatedAt = now,
            UpdatedAt = now,
            ConcurrencyToken = Guid.NewGuid()
        };
        db.DefenseCouncilPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        await AttachOrphanProposalsToPlanAsync(plan, ct);
        return plan;
    }

    private async Task AttachOrphanProposalsToPlanAsync(DefenseCouncilPlan plan, CancellationToken ct)
    {
        var orphans = await db.DefenseCouncilProposals
            .Where(p => p.PlanId == null
                && p.AcademicSemesterId == plan.AcademicSemesterId
                && p.LeadDepartmentId == plan.LeadDepartmentId
                && p.DefenseRound == plan.DefenseRound)
            .ToListAsync(ct);

        if (orphans.Count == 0) return;
        foreach (var o in orphans)
            o.PlanId = plan.Id;
        await db.SaveChangesAsync(ct);
    }

    private async Task MarkPlanDirtyAsync(DefenseCouncilPlan plan, bool bumpSourceVersion, CancellationToken ct)
    {
        if (plan.Status == "EXPORTED")
        {
            foreach (var ev in await db.DefenseCouncilExportVersions.Where(x => x.PlanId == plan.Id).ToListAsync(ct))
            {
                ev.HasPostExportWarning = true;
                ev.PostExportWarningNote = "Dữ liệu nguồn thay đổi sau khi xuất. Cần kiểm tra lại hoặc mở phiên bản điều chỉnh.";
            }
        }
        else
        {
            plan.Status = "DRAFT";
        }

        if (bumpSourceVersion) plan.SourceDataVersion++;
        plan.UpdatedAt = Now;
        plan.ConcurrencyToken = Guid.NewGuid();
    }

    private async Task MarkPlansDirtyForLecturerAsync(long semesterId, long lecturerUserId, string reason, CancellationToken ct)
    {
        var affectedPlanIds = await db.DefenseCouncilProposals.AsNoTracking()
            .Where(p => p.AcademicSemesterId == semesterId
                && p.PlanId != null
                && p.Members.Any(m => m.LecturerUserId == lecturerUserId))
            .Select(p => p.PlanId!.Value)
            .Distinct()
            .ToListAsync(ct);

        var nominatedPlanIds = await db.DefenseCouncilPlanNominations.AsNoTracking()
            .Where(n => n.LecturerUserId == lecturerUserId && n.Status == "ACTIVE")
            .Join(db.DefenseCouncilPlans.AsNoTracking().Where(pl => pl.AcademicSemesterId == semesterId && pl.IsActive),
                n => n.PlanId, pl => pl.Id, (n, pl) => pl.Id)
            .Distinct()
            .ToListAsync(ct);

        var allPlanIds = affectedPlanIds.Concat(nominatedPlanIds).Distinct().ToArray();
        if (allPlanIds.Length == 0) return;

        var plans = await db.DefenseCouncilPlans.Where(p => allPlanIds.Contains(p.Id)).ToListAsync(ct);
        var exports = await db.DefenseCouncilExportVersions.Where(e => allPlanIds.Contains(e.PlanId)).ToListAsync(ct);

        foreach (var plan in plans)
        {
            plan.SourceDataVersion++;
            if (plan.Status == "CONFLICT_FREE") plan.Status = "DRAFT";
            plan.UpdatedAt = Now;
            plan.ConcurrencyToken = Guid.NewGuid();
        }
        foreach (var ev in exports)
        {
            ev.HasPostExportWarning = true;
            ev.PostExportWarningNote = reason;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<CouncilPlanDetailDto> GetOrCreatePlanAsync(long semesterId, string defenseRound = "MAIN", long? leadDepartmentId = null, CancellationToken ct = default)
    {
        var actor = await GetActorScopeAsync(ct);
        await EnsureSemesterInOrgAsync(semesterId, actor.OrganizationId, ct);

        var round = NormalizeRound(defenseRound);
        long resolvedDeptId;
        if (leadDepartmentId.HasValue)
        {
            resolvedDeptId = leadDepartmentId.Value;
        }
        else if (actor.DepartmentId.HasValue)
        {
            resolvedDeptId = actor.DepartmentId.Value;
        }
        else
        {
            throw new ForbiddenException("Cần phạm vi Khoa để mở kế hoạch đề xuất hội đồng.", WorkflowErrorCodes.ScopeAccessDenied);
        }

        // Verify read scope if actor is staff of another department (must be participating in interdisciplinary projects)
        if (!actor.IsAdmin && actor.IsStaff && actor.DepartmentId != resolvedDeptId)
        {
            var isParticipating = await IsParticipatingDepartmentInSemesterAsync(semesterId, resolvedDeptId, actor.DepartmentId!.Value, ct);
            if (!isParticipating)
                throw new ForbiddenException("Bạn chỉ có thể xem kế hoạch của Khoa mình hoặc kế hoạch liên ngành có Khoa bạn tham gia.", WorkflowErrorCodes.ScopeAccessDenied);
        }

        DefenseCouncilPlan plan;
        if (actor.IsStaff && actor.DepartmentId == resolvedDeptId)
        {
            plan = await EnsureActivePlanEntityAsync(semesterId, resolvedDeptId, round, actor.UserId, ct);
        }
        else
        {
            plan = await db.DefenseCouncilPlans
                .Include(p => p.Nominations)
                .Include(p => p.PlanRooms)
                .Include(p => p.ExportVersions)
                .FirstOrDefaultAsync(p => p.AcademicSemesterId == semesterId
                    && p.LeadDepartmentId == resolvedDeptId
                    && p.DefenseRound == round
                    && p.IsActive, ct)
                ?? throw new NotFoundException("DefenseCouncilPlan", $"{semesterId}:{resolvedDeptId}:{round}");
        }

        return await BuildPlanDetailDtoAsync(plan, actor, ct);
    }

    public async Task<CouncilPlanDetailDto> UpdatePlanAsync(long planId, UpsertCouncilPlanRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);

        if (plan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được cập nhật cấu hình kế hoạch.", WorkflowErrorCodes.ScopeAccessDenied);

        if (plan.Status == "EXPORTED")
            throw new ConflictException("Phiên bản kế hoạch đã xuất Excel bất biến. Hãy mở phiên bản điều chỉnh mới.", WorkflowErrorCodes.ImmutableVersion);

        ValidateOptionalToken(plan.ConcurrencyToken, request.ConcurrencyToken);

        if (request.MinutesPerProject is < 15 or > 180)
            throw new ValidationException(new Dictionary<string, string[]> { ["minutesPerProject"] = ["Thời lượng mỗi nhóm phải từ 15 đến 180 phút."] });
        if (request.RoomSwitchBufferMinutes is < 15 or > 120)
            throw new ValidationException(new Dictionary<string, string[]> { ["roomSwitchBufferMinutes"] = ["Khoảng đệm đổi phòng tối thiểu 15 phút (15–120 phút)."] });

        if (request.WorkingWindows is not null)
        {
            foreach (var w in request.WorkingWindows)
            {
                if (!DateOnly.TryParse(w.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || !TimeOnly.TryParse(w.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var s)
                    || !TimeOnly.TryParse(w.EndTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var e)
                    || s >= e)
                {
                    throw new ValidationException(new Dictionary<string, string[]> { ["workingWindows"] = [$"Khung giờ làm việc không hợp lệ: {w.Date} {w.StartTime}–{w.EndTime}."] });
                }
            }
            plan.WorkingWindowsJson = SerializeWorkingWindows(request.WorkingWindows);
        }

        plan.MinutesPerProject = request.MinutesPerProject;
        plan.RoomSwitchBufferMinutes = request.RoomSwitchBufferMinutes;
        plan.AllowEarlyDraft = request.AllowEarlyDraft;
        await MarkPlanDirtyAsync(plan, bumpSourceVersion: true, ct);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PLAN_UPDATED", "DEFENSE_COUNCIL_PLAN", plan.Id,
            new Dictionary<string, object?> { ["minutesPerProject"] = plan.MinutesPerProject, ["buffer"] = plan.RoomSwitchBufferMinutes, ["allowEarlyDraft"] = plan.AllowEarlyDraft }), ct);

        return await BuildPlanDetailDtoAsync(plan, await GetActorScopeAsync(ct), ct);
    }

    public async Task<CouncilPlanDetailDto> NominatePlanLecturerAsync(long planId, NominatePlanLecturerRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);

        if (plan.Status == "EXPORTED")
            throw new ConflictException("Phiên bản kế hoạch đã xuất Excel. Hãy mở phiên bản điều chỉnh mới để thay đổi đề cử.", WorkflowErrorCodes.ImmutableVersion);

        if (actorDeptId != plan.LeadDepartmentId)
        {
            var isParticipating = await IsParticipatingDepartmentInSemesterAsync(plan.AcademicSemesterId, plan.LeadDepartmentId, actorDeptId, ct);
            if (!isParticipating)
                throw new ForbiddenException("Chỉ Khoa Chủ trì hoặc Khoa Phối hợp có nhóm liên ngành mới được đề cử giảng viên.", WorkflowErrorCodes.ScopeAccessDenied);
        }

        var lecturer = await db.Users.AsNoTracking()
            .Where(u => u.Id == request.LecturerUserId && u.Status == "ACTIVE" && u.UserRoleUsers.Any(r => r.Role.Code == AppRoles.Lecturer))
            .Select(u => new { u.Id, u.DepartmentId, u.MajorId })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Lecturer", request.LecturerUserId);

        if (lecturer.DepartmentId != actorDeptId)
            throw new ForbiddenException("Cán bộ Khoa chỉ được đề cử giảng viên thuộc Khoa của mình.", WorkflowErrorCodes.ScopeAccessDenied);

        var roles = (request.AllowedRoles is { Count: > 0 } ? request.AllowedRoles : ["CHAIR", "SECRETARY", "MEMBER"])
            .Select(r => r.Trim().ToUpperInvariant())
            .Where(r => r is "CHAIR" or "SECRETARY" or "MEMBER")
            .Distinct()
            .ToArray();
        if (roles.Length == 0) roles = ["MEMBER"];

        var existing = plan.Nominations.SingleOrDefault(n => n.LecturerUserId == lecturer.Id);
        var now = Now;
        if (existing is null)
        {
            db.DefenseCouncilPlanNominations.Add(new DefenseCouncilPlanNomination
            {
                PlanId = plan.Id,
                LecturerUserId = lecturer.Id,
                DepartmentId = lecturer.DepartmentId!.Value,
                MajorId = request.MajorId ?? lecturer.MajorId,
                AllowedRolesCsv = string.Join(',', roles),
                MaxCouncils = request.MaxCouncils,
                Status = "ACTIVE",
                NominatedBy = ActorId,
                NominatedAt = now,
                UpdatedAt = now
            });
        }
        else
        {
            existing.MajorId = request.MajorId ?? lecturer.MajorId;
            existing.AllowedRolesCsv = string.Join(',', roles);
            existing.MaxCouncils = request.MaxCouncils;
            existing.Status = "ACTIVE";
            existing.WithdrawalReason = null;
            existing.UpdatedAt = now;
        }

        await MarkPlanDirtyAsync(plan, bumpSourceVersion: true, ct);
        await db.SaveChangesAsync(ct);

        return await BuildPlanDetailDtoAsync(plan, await GetActorScopeAsync(ct), ct);
    }

    public async Task<CouncilPlanDetailDto> WithdrawPlanLecturerAsync(long planId, long lecturerUserId, WithdrawPlanLecturerRequest? request = null, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);

        var nom = plan.Nominations.SingleOrDefault(n => n.LecturerUserId == lecturerUserId)
            ?? throw new NotFoundException("DefenseCouncilPlanNomination", lecturerUserId);

        if (nom.DepartmentId != actorDeptId && plan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Bạn chỉ có thể rút giảng viên thuộc Khoa mình hoặc trên kế hoạch do Khoa bạn chủ trì.", WorkflowErrorCodes.ScopeAccessDenied);

        var isAssigned = await db.DefenseCouncilProposals.AsNoTracking()
            .Where(p => p.PlanId == plan.Id)
            .AnyAsync(p => p.Members.Any(m => m.LecturerUserId == lecturerUserId), ct);

        if (isAssigned && actorDeptId != plan.LeadDepartmentId)
        {
            // Participating department cannot directly pull an already-assigned lecturer; create withdrawal request
            nom.Status = "WITHDRAWAL_REQUESTED";
            nom.WithdrawalReason = string.IsNullOrWhiteSpace(request?.Reason)
                ? "Khoa Phối hợp đề nghị Khoa Chủ trì thay giảng viên trước khi rút."
                : request!.Reason!.Trim();
        }
        else if (isAssigned)
        {
            throw new ConflictException("Giảng viên đang được xếp trong hội đồng. Vui lòng thay thế giảng viên khỏi các hội đồng trước khi rút.", WorkflowErrorCodes.ScheduleConflict);
        }
        else
        {
            nom.Status = "WITHDRAWN";
            nom.WithdrawalReason = request?.Reason?.Trim();
        }

        nom.UpdatedAt = Now;
        await MarkPlanDirtyAsync(plan, bumpSourceVersion: true, ct);
        await db.SaveChangesAsync(ct);

        return await BuildPlanDetailDtoAsync(plan, await GetActorScopeAsync(ct), ct);
    }

    public async Task<CouncilPlanDetailDto> SetPlanRoomsAsync(long planId, SetPlanRoomsRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);

        if (plan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được cấu hình danh sách phòng của kế hoạch.", WorkflowErrorCodes.ScopeAccessDenied);
        if (plan.Status == "EXPORTED")
            throw new ConflictException("Phiên bản kế hoạch đã xuất Excel. Hãy mở phiên bản điều chỉnh mới.", WorkflowErrorCodes.ImmutableVersion);

        ValidateOptionalToken(plan.ConcurrencyToken, request.ConcurrencyToken);

        var desiredRoomIds = (request.RoomIds ?? []).Distinct().ToArray();
        if (desiredRoomIds.Length > 0)
        {
            var activeRooms = await db.Set<Room>().AsNoTracking()
                .Where(r => desiredRoomIds.Contains(r.Id) && r.Status == "ACTIVE")
                .Select(r => r.Id)
                .ToListAsync(ct);
            var invalid = desiredRoomIds.Except(activeRooms).ToArray();
            if (invalid.Length > 0)
                throw new ConflictException($"Một số phòng không tồn tại hoặc không ở trạng thái ACTIVE: #{string.Join(", #", invalid)}.", WorkflowErrorCodes.CouncilRoomInvalid);
        }

        var existingRooms = await db.DefenseCouncilPlanRooms.Where(r => r.PlanId == plan.Id).ToListAsync(ct);
        db.DefenseCouncilPlanRooms.RemoveRange(existingRooms);
        var now = Now;
        foreach (var rid in desiredRoomIds)
        {
            db.DefenseCouncilPlanRooms.Add(new DefenseCouncilPlanRoom
            {
                PlanId = plan.Id,
                RoomId = rid,
                AddedBy = ActorId,
                AddedAt = now
            });
        }

        await MarkPlanDirtyAsync(plan, bumpSourceVersion: true, ct);
        await db.SaveChangesAsync(ct);

        return await BuildPlanDetailDtoAsync(plan, await GetActorScopeAsync(ct), ct);
    }

    public async Task<SecondDefenseRegistrationDto> UpsertSecondDefenseRegistrationAsync(UpsertSecondDefenseRegistrationRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        await EnsureSemesterInOrgAsync(request.AcademicSemesterId, actorOrgId, ct);

        var project = await db.Projects.AsNoTracking()
            .Include(p => p.Team)
            .SingleOrDefaultAsync(p => p.Id == request.ProjectId, ct)
            ?? throw new NotFoundException("Project", request.ProjectId);

        if (project.Team.AcademicSemesterId != request.AcademicSemesterId)
            throw new ConflictException("Đồ án không thuộc học kỳ đã chọn.");

        var leadDeptId = await ResolveProjectLeadDepartmentIdAsync(project.Id, ct);
        if (leadDeptId.HasValue && leadDeptId.Value != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì của đồ án mới được cập nhật hồ sơ bảo vệ đợt 2.", WorkflowErrorCodes.ScopeAccessDenied);

        DateOnly? firstDate = null;
        if (!string.IsNullOrWhiteSpace(request.FirstDefenseActualDate))
        {
            if (!DateOnly.TryParse(request.FirstDefenseActualDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFirst))
                throw new ValidationException(new Dictionary<string, string[]> { ["firstDefenseActualDate"] = ["Ngày bảo vệ thực tế lần đầu không đúng định dạng yyyy-MM-dd."] });
            firstDate = parsedFirst;
        }

        DateOnly? schoolDeadline = null;
        if (!string.IsNullOrWhiteSpace(request.SchoolDeadlineDate))
        {
            if (!DateOnly.TryParse(request.SchoolDeadlineDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDeadline))
                throw new ValidationException(new Dictionary<string, string[]> { ["schoolDeadlineDate"] = ["Hạn văn bản Trường không đúng định dạng yyyy-MM-dd."] });
            schoolDeadline = parsedDeadline;
        }

        if (request.FirstCouncilMemberCount.HasValue && request.FirstCouncilMemberCount.Value is < 3 or > 5)
            throw new ValidationException(new Dictionary<string, string[]> { ["firstCouncilMemberCount"] = ["Số thành viên hội đồng lần đầu phải từ 3 đến 5."] });

        var status = request.RegistrationStatus?.Trim().ToUpperInvariant() switch
        {
            "CONFIRMED" => "CONFIRMED",
            "REJECTED" => "REJECTED",
            _ => "PENDING"
        };

        var row = await db.SecondDefenseRegistrations
            .SingleOrDefaultAsync(x => x.AcademicSemesterId == request.AcademicSemesterId && x.ProjectId == request.ProjectId, ct);
        var now = Now;
        if (row is null)
        {
            row = new SecondDefenseRegistration
            {
                AcademicSemesterId = request.AcademicSemesterId,
                ProjectId = request.ProjectId,
                RegistrationStatus = status,
                FirstDefenseActualDate = firstDate,
                FirstCouncilMemberCount = request.FirstCouncilMemberCount,
                SchoolReferenceCode = request.SchoolReferenceCode?.Trim(),
                SchoolDeadlineDate = schoolDeadline,
                Reason = request.Reason?.Trim(),
                ConfirmedBy = status == "CONFIRMED" ? ActorId : null,
                ConfirmedAt = status == "CONFIRMED" ? now : null,
                CreatedBy = ActorId,
                CreatedAt = now,
                UpdatedAt = now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.SecondDefenseRegistrations.Add(row);
        }
        else
        {
            row.RegistrationStatus = status;
            row.FirstDefenseActualDate = firstDate;
            row.FirstCouncilMemberCount = request.FirstCouncilMemberCount;
            row.SchoolReferenceCode = request.SchoolReferenceCode?.Trim();
            row.SchoolDeadlineDate = schoolDeadline;
            row.Reason = request.Reason?.Trim();
            row.ConfirmedBy = status == "CONFIRMED" ? ActorId : row.ConfirmedBy;
            row.ConfirmedAt = status == "CONFIRMED" ? now : row.ConfirmedAt;
            row.UpdatedAt = now;
            row.ConcurrencyToken = Guid.NewGuid();
        }

        await db.SaveChangesAsync(ct);

        // Mark active SECOND_DEFENSE plan dirty
        var activePlan = await db.DefenseCouncilPlans
            .FirstOrDefaultAsync(p => p.AcademicSemesterId == request.AcademicSemesterId
                && p.LeadDepartmentId == actorDeptId
                && p.DefenseRound == "SECOND_DEFENSE"
                && p.IsActive, ct);
        if (activePlan is not null)
        {
            await MarkPlanDirtyAsync(activePlan, bumpSourceVersion: true, ct);
            await db.SaveChangesAsync(ct);
        }

        return MapSecondDefenseDto(row, project.Code);
    }

    public async Task<CouncilCandidatePageDto> ListPlanCandidatesAsync(
        long planId,
        int page = 1,
        int pageSize = 20,
        string? search = null,
        string? bucket = null,
        long? majorId = null,
        CancellationToken ct = default)
    {
        var actor = await GetActorScopeAsync(ct);
        var plan = await LoadPlanReadOnlyAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actor.OrganizationId, ct);
        await EnsureCanReadPlanAsync(plan, actor, ct);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var candidates = await LoadCandidateContextsAsync(plan, ct);
        var assignedMap = await db.DefenseCouncilProposalProjects.AsNoTracking()
            .Where(dcpp => db.DefenseCouncilProposals.Any(p => p.Id == dcpp.ProposalId && p.PlanId == plan.Id))
            .Join(db.DefenseCouncilProposals.AsNoTracking(), dcpp => dcpp.ProposalId, p => p.Id,
                (dcpp, p) => new { dcpp.ProjectId, ProposalId = p.Id, p.CouncilCode })
            .ToDictionaryAsync(x => x.ProjectId, x => (x.ProposalId, x.CouncilCode), ct);

        // Coverage is ALWAYS computed over the full scope (never affected by search/bucket/major pagination filters)
        var coverage = await BuildCoverageAsync(plan, candidates, assignedMap.Keys.ToHashSet(), ct);

        IEnumerable<CandidateContext> filtered = candidates;

        // Participating department only sees interdisciplinary projects involving their department
        if (!actor.IsAdmin && actor.IsStaff && actor.DepartmentId.HasValue && actor.DepartmentId.Value != plan.LeadDepartmentId)
        {
            filtered = filtered.Where(c => c.DepartmentIds.Contains(actor.DepartmentId.Value));
        }

        if (!string.IsNullOrWhiteSpace(bucket) && !string.Equals(bucket, "ALL", StringComparison.OrdinalIgnoreCase))
        {
            var b = bucket.Trim().ToUpperInvariant();
            filtered = filtered.Where(c => c.Bucket == b);
        }

        if (majorId.HasValue)
        {
            filtered = filtered.Where(c => c.MajorIds.Contains(majorId.Value));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(c =>
                c.ProjectCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                || c.ProjectTitle.Contains(term, StringComparison.OrdinalIgnoreCase)
                || c.TeamCode.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = filtered
            .OrderBy(c => c.Bucket switch { "MANDATORY" => 0, "EARLY_DRAFT" => 1, "PENDING" => 2, _ => 3 })
            .ThenBy(c => c.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var totalCount = ordered.Count;
        var pageItems = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c =>
            {
                var hasAssigned = assignedMap.TryGetValue(c.ProjectId, out var a);
                return new CouncilCandidateProjectDto(
                    c.ProjectId,
                    c.ProjectCode,
                    c.ProjectTitle,
                    c.TeamCode,
                    c.ProjectStatus,
                    c.DefenseEligibility,
                    c.Bucket,
                    c.Reason,
                    c.ProjectMode,
                    c.MajorIds,
                    c.MajorCodes,
                    c.StudentUserIds.Length,
                    c.HistoricalSupervisorUserIds,
                    hasAssigned ? a.ProposalId : null,
                    hasAssigned ? a.CouncilCode : null,
                    c.SecondDefense is null ? null : MapSecondDefenseDto(c.SecondDefense, c.ProjectCode));
            })
            .ToArray();

        return new CouncilCandidatePageDto(page, pageSize, totalCount, coverage, pageItems);
    }

    internal async Task<List<CandidateContext>> LoadCandidateContextsAsync(DefenseCouncilPlan plan, CancellationToken ct)
    {
        var semesterProjects = await db.Projects.AsNoTracking()
            .Where(p => p.Team.AcademicSemesterId == plan.AcademicSemesterId)
            .Select(p => new
            {
                p.Id,
                p.Code,
                p.Title,
                p.TeamId,
                TeamCode = p.Team.Code,
                p.Status,
                p.DefenseEligibility,
                p.DefenseEligibilityNote,
                Majors = p.ProjectMajors.Select(pm => new { pm.MajorId, pm.Major.Code, pm.Major.DepartmentId }).ToList()
            })
            .ToListAsync(ct);

        if (semesterProjects.Count == 0) return [];

        var projectIds = semesterProjects.Select(p => p.Id).ToArray();
        var teamIds = semesterProjects.Select(p => p.TeamId).Distinct().ToArray();

        // Lead department resolution (registration snapshot -> team config -> first major dept)
        var snapshots = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Where(s => projectIds.Contains(s.ProjectId))
            .OrderByDescending(s => s.Id)
            .ToListAsync(ct);
        var snapshotLeadByProject = new Dictionary<long, long>();
        foreach (var s in snapshots)
        {
            if (snapshotLeadByProject.ContainsKey(s.ProjectId)) continue;
            var lead = TryExtractLeadDeptFromSnapshot(s.SnapshotJson);
            if (lead.HasValue) snapshotLeadByProject[s.ProjectId] = lead.Value;
        }

        var teamConfigs = await db.Set<TeamAcademicConfiguration>().AsNoTracking()
            .Where(c => teamIds.Contains(c.TeamId))
            .ToDictionaryAsync(c => c.TeamId, c => c.LeadDepartmentId, ct);

        // Filter to projects whose lead department == plan.LeadDepartmentId
        var scopedProjects = semesterProjects.Where(p =>
        {
            long? lead = snapshotLeadByProject.TryGetValue(p.Id, out var snapLead)
                ? snapLead
                : (teamConfigs.TryGetValue(p.TeamId, out var cfgLead) && cfgLead > 0
                    ? cfgLead
                    : p.Majors.OrderBy(m => m.MajorId).Select(m => (long?)m.DepartmentId).FirstOrDefault());
            return lead == plan.LeadDepartmentId;
        }).ToList();

        if (scopedProjects.Count == 0) return [];

        var scopedProjectIds = scopedProjects.Select(p => p.Id).ToArray();
        var scopedTeamIds = scopedProjects.Select(p => p.TeamId).Distinct().ToArray();

        // Gate 3 status
        var g3PassedSet = (await db.ProjectGateInstances.AsNoTracking()
            .Where(g => scopedProjectIds.Contains(g.ProjectId) && (g.Code == "G3" || g.Sequence == 3) && g.Status == "PASSED")
            .Select(g => g.ProjectId)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        // FinalSubmission + FinalSubmissionDraft + Mentor MKT reviews for latest cycle
        var finalLockedSet = (await db.Set<FinalSubmission>().AsNoTracking()
            .Where(fs => scopedProjectIds.Contains(fs.ProjectId) && fs.LockedBySupervisorId != null)
            .Select(fs => fs.ProjectId)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        var latestDrafts = await db.Set<FinalSubmissionDraft>().AsNoTracking()
            .Where(d => scopedProjectIds.Contains(d.ProjectId))
            .OrderByDescending(d => d.Id)
            .ToListAsync(ct);
        var draftByProject = new Dictionary<long, FinalSubmissionDraft>();
        foreach (var d in latestDrafts)
            draftByProject.TryAdd(d.ProjectId, d);

        var draftIds = draftByProject.Values.Select(d => d.Id).ToArray();
        var draftReviews = draftIds.Length == 0
            ? []
            : await db.FinalSubmissionDraftReviews.AsNoTracking()
                .Where(r => draftIds.Contains(r.DraftId))
                .ToListAsync(ct);

        // Active team members (actual registered students)
        var membersByTeam = (await db.TeamMembers.AsNoTracking()
            .Where(tm => scopedTeamIds.Contains(tm.TeamId) && tm.LeftAt == null)
            .Select(tm => new { tm.TeamId, tm.UserId })
            .ToListAsync(ct))
            .GroupBy(x => x.TeamId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).Distinct().ToArray());

        // ALL historical & active supervisors/mentors (D17)
        var supRows = await db.SupervisorAssignments.AsNoTracking()
            .Where(sa => scopedProjectIds.Contains(sa.ProjectId))
            .Select(sa => new { sa.ProjectId, sa.SupervisorProfile.UserId, sa.AssignmentType, sa.EndedAt })
            .ToListAsync(ct);
        var supsByProject = supRows
            .GroupBy(x => x.ProjectId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).Distinct().ToArray());
        var activeMentorProjects = supRows
            .Where(x => x.AssignmentType == "DISCIPLINE_MENTOR" && x.EndedAt == null)
            .Select(x => x.ProjectId)
            .ToHashSet();

        // Second defense registrations
        var secondDefenseMap = await db.SecondDefenseRegistrations.AsNoTracking()
            .Where(r => r.AcademicSemesterId == plan.AcademicSemesterId && scopedProjectIds.Contains(r.ProjectId))
            .ToDictionaryAsync(r => r.ProjectId, ct);

        var results = new List<CandidateContext>(scopedProjects.Count);
        foreach (var p in scopedProjects)
        {
            var majorIds = p.Majors.Select(m => m.MajorId).Distinct().ToArray();
            var majorCodes = p.Majors.Select(m => m.Code.Trim().ToUpperInvariant()).Distinct().ToArray();
            var deptIds = p.Majors.Select(m => m.DepartmentId).Distinct().ToArray();
            var projectMode = ClassifyProjectMode(majorCodes, deptIds);
            var students = membersByTeam.GetValueOrDefault(p.TeamId, []);
            var histSups = supsByProject.GetValueOrDefault(p.Id, []);
            var g3Passed = g3PassedSet.Contains(p.Id);
            var hasFinalLock = finalLockedSet.Contains(p.Id);
            var secondReg = secondDefenseMap.GetValueOrDefault(p.Id);

            // Check Mentor MKT approval on latest cycle if project has active discipline mentor and draft
            var mentorApproved = true;
            if (activeMentorProjects.Contains(p.Id) && draftByProject.TryGetValue(p.Id, out var draft) && draft.SubmissionCycle > 0)
            {
                var cycleReviews = draftReviews.Where(r => r.DraftId == draft.Id && r.SubmissionCycle == draft.SubmissionCycle).ToList();
                if (cycleReviews.Count > 0 && cycleReviews.Any(r => r.Decision != "APPROVED"))
                    mentorApproved = false;
            }

            var (bucket, reason) = ClassifyCandidateBucket(
                plan.DefenseRound,
                plan.AllowEarlyDraft,
                p.Status,
                p.DefenseEligibility,
                p.DefenseEligibilityNote,
                g3Passed,
                hasFinalLock,
                mentorApproved,
                secondReg);

            results.Add(new CandidateContext(
                p.Id,
                p.Code,
                p.Title,
                p.TeamId,
                p.TeamCode,
                p.Status,
                p.DefenseEligibility,
                bucket,
                reason,
                projectMode,
                plan.LeadDepartmentId,
                deptIds,
                majorIds,
                majorCodes,
                students,
                histSups,
                secondReg));
        }

        return results;
    }

    private static string ClassifyProjectMode(string[] majorCodes, long[] deptIds)
    {
        var hasIt = majorCodes.Any(c => c is "SE" or "IT" or "AI" or "IA" or "IS" || c.StartsWith("SE", StringComparison.Ordinal) || c.StartsWith("IT", StringComparison.Ordinal));
        var hasMkt = majorCodes.Any(c => c is "MKT" or "DM" or "MC" || c.Contains("MKT", StringComparison.Ordinal) || c.Contains("MARKETING", StringComparison.Ordinal));
        if ((hasIt && hasMkt) || deptIds.Length > 1) return "IT_MKT";
        if (hasIt) return "IT_ONLY";
        if (hasMkt) return "MKT_ONLY";
        return "OTHER";
    }

    private static (string Bucket, string Reason) ClassifyCandidateBucket(
        string defenseRound,
        bool allowEarlyDraft,
        string projectStatus,
        string defenseEligibility,
        string? eligibilityNote,
        bool g3Passed,
        bool hasFinalLock,
        bool mentorApproved,
        SecondDefenseRegistration? secondReg)
    {
        var st = (projectStatus ?? "").Trim().ToUpperInvariant();
        var elig = (defenseEligibility ?? "PENDING").Trim().ToUpperInvariant();

        if (st is "COMPLETED" or "ARCHIVED")
            return ("EXCLUDED", $"Đồ án đã ở trạng thái {st}, không thể gán mới vào đề xuất hội đồng.");

        if (elig == "NOT_ELIGIBLE")
            return ("EXCLUDED", string.IsNullOrWhiteSpace(eligibilityNote)
                ? "Khoa đã đánh dấu đồ án KHÔNG ĐỦ ĐIỀU KIỆN bảo vệ (NOT_ELIGIBLE)."
                : $"Không đủ điều kiện: {eligibilityNote}");

        if (defenseRound == "SECOND_DEFENSE")
        {
            if (secondReg is null)
                return ("EXCLUDED", "Chưa có hồ sơ đăng ký bảo vệ đợt 2.");
            if (secondReg.RegistrationStatus == "REJECTED")
                return ("EXCLUDED", "Hồ sơ đăng ký bảo vệ đợt 2 đã bị từ chối.");
            if (secondReg.RegistrationStatus != "CONFIRMED")
                return ("PENDING", "Hồ sơ đăng ký bảo vệ đợt 2 đang chờ xác nhận.");
            if (!secondReg.FirstDefenseActualDate.HasValue || !secondReg.FirstCouncilMemberCount.HasValue || string.IsNullOrWhiteSpace(secondReg.SchoolReferenceCode))
                return ("PENDING", "Hồ sơ đợt 2 thiếu mốc bảo vệ thực tế lần đầu, số thành viên lần đầu hoặc căn cứ của Trường.");
            return ("MANDATORY", "Đủ điều kiện bảo vệ đợt 2 (có đăng ký xác nhận, mốc lần đầu và căn cứ Trường).");
        }

        // MAIN round
        if (elig == "PENDING")
            return ("PENDING", "Đang chờ Khoa xét điều kiện bảo vệ sau G3.");

        if (!g3Passed)
            return ("PENDING", "Đồ án chưa đạt Chặng 3 (G3 chưa PASSED).");

        if (st == "FINAL_SUBMISSION")
        {
            if (!mentorApproved)
                return ("PENDING", "Đang chờ Cố vấn chuyên ngành (Mentor MKT) xác nhận bản cuối đúng chu kỳ.");
            if (!hasFinalLock)
                return ("PENDING", "Chưa có xác nhận khóa bản bàn giao cuối cùng (Final Submission) từ GVHD chính.");
            return ("MANDATORY", "Đủ điều kiện bắt buộc đợt chính (FINAL_SUBMISSION, G3 PASSED, bản cuối đã xác nhận).");
        }

        if (st == "ACTIVE")
        {
            return allowEarlyDraft
                ? ("EARLY_DRAFT", "Nháp sớm (đồ án đang ACTIVE, G3 PASSED). Được xếp dự thảo nhưng sẽ chặn xuất Excel cho đến khi hoàn tất FINAL_SUBMISSION.")
                : ("PENDING", "Đồ án đang ACTIVE (chưa chuyển FINAL_SUBMISSION); bật chế độ Nháp sớm để đưa vào dự thảo.");
        }

        return ("EXCLUDED", $"Trạng thái đồ án ({st}) không thuộc phạm vi xếp hội đồng đợt chính.");
    }

    private static long? TryExtractLeadDeptFromSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Scope", out var scope)
                && scope.TryGetProperty("LeadDepartmentId", out var leadProp)
                && leadProp.TryGetInt64(out var id) && id > 0)
            {
                return id;
            }
        }
        catch { }
        return null;
    }

    private async Task<long?> ResolveProjectLeadDepartmentIdAsync(long projectId, CancellationToken ct)
    {
        if (projects is not null)
        {
            var resolved = await projects.GetLeadDepartmentIdAsync(projectId, ct);
            if (resolved.HasValue) return resolved;
        }
        return await db.ProjectMajors.AsNoTracking()
            .Where(pm => pm.ProjectId == projectId)
            .OrderBy(pm => pm.MajorId)
            .Select(pm => (long?)pm.Major.DepartmentId)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<bool> IsParticipatingDepartmentInSemesterAsync(long semesterId, long leadDeptId, long actorDeptId, CancellationToken ct)
    {
        return await db.Projects.AsNoTracking()
            .Where(p => p.Team.AcademicSemesterId == semesterId)
            .AnyAsync(p => p.ProjectMajors.Any(pm => pm.Major.DepartmentId == leadDeptId)
                && p.ProjectMajors.Any(pm => pm.Major.DepartmentId == actorDeptId), ct);
    }

    private async Task EnsureCanReadPlanAsync(DefenseCouncilPlan plan, ActorScope actor, CancellationToken ct)
    {
        if (actor.IsAdmin) return;
        if (actor.IsStaff && actor.DepartmentId == plan.LeadDepartmentId) return;
        if (actor.IsStaff && actor.DepartmentId.HasValue
            && await IsParticipatingDepartmentInSemesterAsync(plan.AcademicSemesterId, plan.LeadDepartmentId, actor.DepartmentId.Value, ct))
            return;
        if (actor.IsLecturer)
        {
            var involved = await db.DefenseCouncilProposals.AsNoTracking()
                .Where(p => p.PlanId == plan.Id)
                .AnyAsync(p => p.Members.Any(m => m.LecturerUserId == actor.UserId), ct);
            if (involved) return;
        }
        throw new ForbiddenException("Bạn không có quyền xem kế hoạch đề xuất hội đồng này.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    private async Task<DefenseCouncilPlan> LoadPlanTrackedAsync(long planId, CancellationToken ct) =>
        await db.DefenseCouncilPlans
            .Include(p => p.Nominations)
            .Include(p => p.PlanRooms)
            .Include(p => p.ExportVersions)
            .SingleOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new NotFoundException("DefenseCouncilPlan", planId);

    private async Task<DefenseCouncilPlan> LoadPlanReadOnlyAsync(long planId, CancellationToken ct) =>
        await db.DefenseCouncilPlans.AsNoTracking()
            .Include(p => p.Nominations)
            .Include(p => p.PlanRooms)
            .Include(p => p.ExportVersions)
            .SingleOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new NotFoundException("DefenseCouncilPlan", planId);

    private async Task<CouncilPlanCoverageDto> BuildCoverageAsync(
        DefenseCouncilPlan plan,
        IReadOnlyList<CandidateContext> candidates,
        HashSet<long> scheduledProjectIds,
        CancellationToken ct)
    {
        var mandatory = candidates.Where(c => c.Bucket == "MANDATORY").ToList();
        var mandatoryScheduled = mandatory.Count(c => scheduledProjectIds.Contains(c.ProjectId));
        var earlyDraft = candidates.Where(c => c.Bucket == "EARLY_DRAFT").ToList();
        var earlyScheduled = earlyDraft.Count(c => scheduledProjectIds.Contains(c.ProjectId));
        var pending = candidates.Count(c => c.Bucket == "PENDING");
        var excluded = candidates.Count(c => c.Bucket == "EXCLUDED");

        var planRoomIds = plan.PlanRooms.Select(r => r.RoomId).ToArray();
        var availRooms = planRoomIds.Length > 0
            ? await db.Set<Room>().AsNoTracking().CountAsync(r => planRoomIds.Contains(r.Id) && r.Status == "ACTIVE", ct)
            : await db.Set<Room>().AsNoTracking().CountAsync(r => r.Status == "ACTIVE", ct);

        var availLecturers = plan.Nominations.Count(n => n.Status == "ACTIVE");

        return new CouncilPlanCoverageDto(
            mandatory.Count,
            mandatoryScheduled,
            mandatory.Count - mandatoryScheduled,
            earlyDraft.Count,
            earlyScheduled,
            pending,
            excluded,
            availRooms,
            availLecturers);
    }

    private async Task<CouncilPlanDetailDto> BuildPlanDetailDtoAsync(DefenseCouncilPlan plan, ActorScope actor, CancellationToken ct)
    {
        var leadDeptCode = await db.Departments.AsNoTracking()
            .Where(d => d.Id == plan.LeadDepartmentId)
            .Select(d => d.Code)
            .SingleOrDefaultAsync(ct) ?? $"DEPT-{plan.LeadDepartmentId}";

        var proposals = await db.DefenseCouncilProposals.AsNoTracking()
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.PlanId == plan.Id)
            .OrderBy(p => p.CouncilCode)
            .ToListAsync(ct);

        if (!actor.IsAdmin && actor.IsLecturer && !actor.IsStaff)
            proposals = proposals.Where(p => p.Members.Any(m => m.LecturerUserId == actor.UserId)).ToList();

        var candidates = await LoadCandidateContextsAsync(plan, ct);
        var scheduledIds = proposals.SelectMany(p => p.Projects.Select(pr => pr.ProjectId)).ToHashSet();
        var coverage = await BuildCoverageAsync(plan, candidates, scheduledIds, ct);

        // Compute export readiness summary
        var validation = await EvaluatePlanValidationAsync(plan, proposals, candidates, isExportCheck: true, ct);
        var canEdit = actor.IsStaff && actor.DepartmentId == plan.LeadDepartmentId && plan.Status != "EXPORTED";
        var canNominate = actor.IsStaff && plan.Status != "EXPORTED"
            && (actor.DepartmentId == plan.LeadDepartmentId
                || (actor.DepartmentId.HasValue && await IsParticipatingDepartmentInSemesterAsync(plan.AcademicSemesterId, plan.LeadDepartmentId, actor.DepartmentId.Value, ct)));
        var exportBlockReasons = validation.Conflicts
            .Where(c => c.Severity == "BLOCKING")
            .Select(c => c.Message)
            .Distinct()
            .Take(10)
            .ToArray();
        var canExport = actor.IsStaff && actor.DepartmentId == plan.LeadDepartmentId
            && exportBlockReasons.Length == 0
            && proposals.Count > 0;

        // Nominations DTO
        var nomUserIds = plan.Nominations.Select(n => n.LecturerUserId).Distinct().ToArray();
        var nomDeptIds = plan.Nominations.Select(n => n.DepartmentId).Distinct().ToArray();
        var nomMajorIds = plan.Nominations.Where(n => n.MajorId.HasValue).Select(n => n.MajorId!.Value).Distinct().ToArray();

        var userNames = nomUserIds.Length == 0 ? [] : await db.Users.AsNoTracking().Where(u => nomUserIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var deptCodes = nomDeptIds.Length == 0 ? [] : await db.Departments.AsNoTracking().Where(d => nomDeptIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Code, ct);
        var majorCodes = nomMajorIds.Length == 0 ? [] : await db.Majors.AsNoTracking().Where(m => nomMajorIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Code, ct);
        var assignedCountByLecturer = proposals
            .SelectMany(p => p.Members)
            .GroupBy(m => m.LecturerUserId)
            .ToDictionary(g => g.Key, g => g.Count());

        var nomDtos = plan.Nominations
            .Where(n => n.Status != "WITHDRAWN")
            .OrderBy(n => deptCodes.GetValueOrDefault(n.DepartmentId, ""))
            .ThenBy(n => userNames.GetValueOrDefault(n.LecturerUserId, ""))
            .Select(n => new CouncilPlanNominationDto(
                n.Id,
                n.PlanId,
                n.LecturerUserId,
                userNames.GetValueOrDefault(n.LecturerUserId, $"GV #{n.LecturerUserId}"),
                n.DepartmentId,
                deptCodes.GetValueOrDefault(n.DepartmentId, $"DEPT-{n.DepartmentId}"),
                n.MajorId,
                n.MajorId.HasValue ? majorCodes.GetValueOrDefault(n.MajorId.Value) : null,
                n.AllowedRolesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                n.MaxCouncils,
                n.Status,
                n.WithdrawalReason,
                assignedCountByLecturer.GetValueOrDefault(n.LecturerUserId, 0)))
            .ToArray();

        // Rooms DTO
        var planRoomIds = plan.PlanRooms.Select(r => r.RoomId).ToArray();
        var roomDtos = planRoomIds.Length == 0
            ? []
            : (await db.Set<Room>().AsNoTracking().Where(r => planRoomIds.Contains(r.Id)).OrderBy(r => r.Code).ToListAsync(ct))
                .Select(r => new CouncilPlanRoomDto(r.Id, r.Code, r.Building, r.Capacity, r.Status))
                .ToArray();

        // Export versions DTO
        var exportUserIds = plan.ExportVersions.Select(e => e.ExportedBy).Distinct().ToArray();
        var exportUserNames = exportUserIds.Length == 0
            ? []
            : await db.Users.AsNoTracking().Where(u => exportUserIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var exportDtos = plan.ExportVersions
            .OrderByDescending(e => e.ExportVersion)
            .Select(e => new CouncilExportVersionDto(
                e.Id, e.PlanId, e.ExportVersion, e.DefenseRound, e.FileName, e.ContentSha256,
                e.CouncilCount, e.ProjectCount, e.SourceDataVersion, e.HasPostExportWarning,
                e.PostExportWarningNote, e.ExportedBy,
                exportUserNames.GetValueOrDefault(e.ExportedBy, $"User #{e.ExportedBy}"),
                e.ExportedAt))
            .ToArray();

        var proposalDtos = await MapProposalsAsync(proposals, ct);

        return new CouncilPlanDetailDto(
            plan.Id,
            plan.AcademicSemesterId,
            plan.LeadDepartmentId,
            leadDeptCode,
            plan.DefenseRound,
            plan.VersionNumber,
            plan.Status,
            plan.MinutesPerProject,
            plan.RoomSwitchBufferMinutes,
            plan.AllowEarlyDraft,
            ParseWorkingWindows(plan.WorkingWindowsJson),
            plan.SourceDataVersion,
            plan.LastValidatedAt,
            plan.ConcurrencyToken.ToString("D"),
            canEdit,
            canNominate,
            canExport,
            exportBlockReasons,
            coverage,
            nomDtos,
            roomDtos,
            proposalDtos,
            exportDtos);
    }

    private static SecondDefenseRegistrationDto MapSecondDefenseDto(SecondDefenseRegistration r, string projectCode) =>
        new(
            r.Id,
            r.AcademicSemesterId,
            r.ProjectId,
            projectCode,
            r.RegistrationStatus,
            r.FirstDefenseActualDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.FirstCouncilMemberCount,
            r.SchoolReferenceCode,
            r.SchoolDeadlineDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.Reason);

    private static string ComputeSha256Hex(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
