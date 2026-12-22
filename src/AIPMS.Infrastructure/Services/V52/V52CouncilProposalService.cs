using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.V52;
using AIPMS.Application.Features.V52.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using ClosedXML.Excel;

namespace AIPMS.Infrastructure.Services.V52;

public sealed partial class V52CouncilProposalService(
    AipmsDbContext db,
    ICurrentUser current,
    IAuditTrail audit,
    TimeProvider clock,
    IProjectRepository? projects = null) : IV52CouncilProposalService
{
    private long ActorId => current.IsAuthenticated && current.UserId is long id ? id : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private static string? RoomKey(long? roomId, string? roomCode) =>
        roomId.HasValue
            ? $"ID:{roomId.Value}"
            : (!string.IsNullOrWhiteSpace(roomCode) ? $"CODE:{roomCode.Trim().ToUpperInvariant()}" : null);

    private static string FormatVn(DateTime? utc) =>
        utc.HasValue ? utc.Value.AddHours(7).ToString("yyyy-MM-dd HH:mm") : "";

    private static void ValidateOptionalToken(Guid expected, string? supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied)) return;
        if (!Guid.TryParse(supplied, out var parsed) || parsed != expected)
            throw new ConflictException("Council proposal changed concurrently. Reload and retry.", WorkflowErrorCodes.StaleConcurrencyToken);
    }

    public async Task<IReadOnlyList<LecturerAvailabilityBlockDto>> ListMyAvailabilityAsync(long semesterId, CancellationToken ct = default)
    {
        var rows = await db.LecturerAvailabilityBlocks.AsNoTracking()
            .Where(b => b.LecturerUserId == ActorId && b.AcademicSemesterId == semesterId)
            .OrderBy(b => b.StartAt)
            .ToListAsync(ct);
        return rows.Select(b => new LecturerAvailabilityBlockDto(b.Id, b.LecturerUserId, b.AcademicSemesterId, b.StartAt, b.EndAt, b.Reason)).ToArray();
    }

    public async Task<LecturerAvailabilityBlockDto> AddMyAvailabilityAsync(CreateLecturerAvailabilityBlockRequest request, CancellationToken ct = default)
    {
        if (!current.Roles.Contains(AppRoles.Lecturer) && !current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only lecturers can manage availability blocks.");

        var startUtc = request.StartAt.UtcDateTime;
        var endUtc = request.EndAt.UtcDateTime;
        if (startUtc >= endUtc)
            throw new ValidationException(new Dictionary<string, string[]> { ["endAt"] = ["EndAt must be after StartAt."] });

        var block = new LecturerAvailabilityBlock
        {
            LecturerUserId = ActorId,
            AcademicSemesterId = request.AcademicSemesterId,
            StartAt = startUtc,
            EndAt = endUtc,
            Reason = request.Reason?.Trim(),
            CreatedAt = Now
        };
        db.LecturerAvailabilityBlocks.Add(block);
        await db.SaveChangesAsync(ct);

        await MarkPlansDirtyForLecturerAsync(request.AcademicSemesterId, ActorId,
            "Giảng viên vừa thêm lịch bận mới sau khi xuất/kiểm tra phương án. Vui lòng kiểm tra lại.", ct);

        return new LecturerAvailabilityBlockDto(block.Id, block.LecturerUserId, block.AcademicSemesterId, block.StartAt, block.EndAt, block.Reason);
    }

    public async Task DeleteMyAvailabilityAsync(long blockId, CancellationToken ct = default)
    {
        var block = await db.LecturerAvailabilityBlocks.SingleOrDefaultAsync(b => b.Id == blockId && b.LecturerUserId == ActorId, ct)
            ?? throw new NotFoundException("LecturerAvailabilityBlock", blockId);
        var semId = block.AcademicSemesterId;
        db.LecturerAvailabilityBlocks.Remove(block);
        await db.SaveChangesAsync(ct);

        await MarkPlansDirtyForLecturerAsync(semId, ActorId,
            "Giảng viên vừa cập nhật lịch bận. Vui lòng kiểm tra lại phương án.", ct);
    }

    public async Task<IReadOnlyList<CouncilProposalDto>> ListProposalsAsync(long semesterId, string? defenseRound = null, CancellationToken ct = default)
    {
        var isAdmin = current.Roles.Contains(AppRoles.Admin);
        var isStaff = current.Roles.Contains(AppRoles.DepartmentStaff);
        var isLecturer = current.Roles.Contains(AppRoles.Lecturer);
        if (!isAdmin && !isStaff && !isLecturer)
            throw new ForbiddenException("Students are not permitted to view draft defense council proposals.", WorkflowErrorCodes.ScopeAccessDenied);

        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        var semesterOrgId = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.Id == semesterId)
            .Select(s => (long?)s.OrganizationId)
            .SingleOrDefaultAsync(ct);

        if (semesterOrgId.HasValue && actor.OrganizationId.HasValue && semesterOrgId.Value != actor.OrganizationId.Value)
            throw new ForbiddenException("Cannot view council proposals outside your organization.", WorkflowErrorCodes.ScopeAccessDenied);

        var q = db.DefenseCouncilProposals.AsNoTracking()
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.AcademicSemesterId == semesterId);

        if (!string.IsNullOrWhiteSpace(defenseRound))
            q = q.Where(p => p.DefenseRound == defenseRound.Trim().ToUpperInvariant());

        var rows = await q.OrderBy(p => p.CouncilCode).ToListAsync(ct);

        if (!isAdmin)
        {
            if (isStaff && actor.DepartmentId.HasValue)
            {
                var deptId = actor.DepartmentId.Value;
                var allProjectIds = rows.SelectMany(r => r.Projects.Select(pr => pr.ProjectId)).Distinct().ToArray();
                var participatingProjectIds = allProjectIds.Length == 0
                    ? new HashSet<long>()
                    : (await db.ProjectMajors.AsNoTracking()
                        .Where(pm => allProjectIds.Contains(pm.ProjectId) && pm.Major.DepartmentId == deptId)
                        .Select(pm => pm.ProjectId)
                        .Distinct()
                        .ToListAsync(ct)).ToHashSet();

                rows = rows.Where(r => r.LeadDepartmentId == deptId
                    || r.Members.Any(m => m.DepartmentId == deptId)
                    || r.Projects.Any(pr => participatingProjectIds.Contains(pr.ProjectId))).ToList();
            }
            else if (isLecturer)
            {
                rows = rows.Where(r => r.Members.Any(m => m.LecturerUserId == ActorId)).ToList();
            }
            else
            {
                rows = [];
            }
        }

        return await MapProposalsAsync(rows, ct);
    }

    public async Task<CouncilProposalDto> CreateProposalAsync(CreateCouncilProposalRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        if (string.IsNullOrWhiteSpace(request.CouncilCode) || string.IsNullOrWhiteSpace(request.Name))
            throw new ValidationException(new Dictionary<string, string[]> { ["councilCode"] = ["CouncilCode and Name are required."] });

        var semesterOrgId = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.Id == request.AcademicSemesterId)
            .Select(s => (long?)s.OrganizationId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("AcademicSemester", request.AcademicSemesterId);

        if (actorOrgId.HasValue && semesterOrgId != actorOrgId.Value)
            throw new ForbiddenException("Academic semester does not belong to your organization.", WorkflowErrorCodes.ScopeAccessDenied);

        if (request.ScheduledStartAt.HasValue && request.ScheduledEndAt.HasValue
            && request.ScheduledStartAt.Value >= request.ScheduledEndAt.Value)
            throw new ValidationException(new Dictionary<string, string[]> { ["scheduledEndAt"] = ["ScheduledEndAt must be after ScheduledStartAt."] });

        var normalizedCode = request.CouncilCode.Trim().ToUpperInvariant();
        if (await db.DefenseCouncilProposals.AsNoTracking().AnyAsync(p => p.AcademicSemesterId == request.AcademicSemesterId && p.CouncilCode == normalizedCode, ct))
            throw new ConflictException($"Council code '{normalizedCode}' already exists in this semester.");

        var round = request.DefenseRound?.Trim().ToUpperInvariant() is "SECOND_DEFENSE" ? "SECOND_DEFENSE" : "MAIN";
        var plan = await EnsureActivePlanEntityAsync(request.AcademicSemesterId, actorDeptId, round, ActorId, ct);
        var now = Now;
        var row = new DefenseCouncilProposal
        {
            PlanId = plan.Id,
            AcademicSemesterId = request.AcademicSemesterId,
            LeadDepartmentId = actorDeptId,
            CouncilCode = normalizedCode,
            Name = request.Name.Trim(),
            DefenseRound = round,
            ScheduledStartAt = request.ScheduledStartAt?.UtcDateTime,
            ScheduledEndAt = request.ScheduledEndAt?.UtcDateTime,
            RoomId = request.RoomId,
            RoomCode = request.RoomCode?.Trim(),
            Status = "DRAFT",
            CreatedBy = ActorId,
            CreatedAt = now,
            UpdatedAt = now,
            ConcurrencyToken = Guid.NewGuid()
        };
        db.DefenseCouncilProposals.Add(row);
        await MarkPlanDirtyAsync(plan, bumpSourceVersion: false, ct);
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PROPOSAL_CREATED", "DEFENSE_COUNCIL_PROPOSAL", row.Id,
            new Dictionary<string, object?> { ["councilCode"] = row.CouncilCode, ["round"] = round }), ct);

        return (await MapProposalsAsync([row], ct))[0];
    }

    public async Task<CouncilProposalDto> UpdateProposalAsync(long proposalId, UpdateCouncilProposalRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, _) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        if (proposal.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Only the lead department can update this council proposal.", WorkflowErrorCodes.ScopeAccessDenied);
        if (proposal.IsLocked)
            throw new ConflictException("Hội đồng đang bị cố định. Vui lòng bỏ cố định có lý do trước khi chỉnh sửa.", WorkflowErrorCodes.CouncilPlanLocked);

        ValidateOptionalToken(proposal.ConcurrencyToken, request.ConcurrencyToken);

        var startUtc = request.ScheduledStartAt?.UtcDateTime ?? proposal.ScheduledStartAt;
        var endUtc = request.ScheduledEndAt?.UtcDateTime ?? proposal.ScheduledEndAt;
        if (startUtc.HasValue && endUtc.HasValue && startUtc.Value >= endUtc.Value)
            throw new ValidationException(new Dictionary<string, string[]> { ["scheduledEndAt"] = ["ScheduledEndAt must be after ScheduledStartAt."] });

        if (!string.IsNullOrWhiteSpace(request.Name)) proposal.Name = request.Name.Trim();
        if (request.ScheduledStartAt.HasValue) proposal.ScheduledStartAt = request.ScheduledStartAt.Value.UtcDateTime;
        if (request.ScheduledEndAt.HasValue) proposal.ScheduledEndAt = request.ScheduledEndAt.Value.UtcDateTime;
        if (request.RoomId.HasValue) proposal.RoomId = request.RoomId;
        if (request.RoomCode is not null) proposal.RoomCode = string.IsNullOrWhiteSpace(request.RoomCode) ? null : request.RoomCode.Trim();
        proposal.Status = "DRAFT";
        proposal.UpdatedAt = Now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PROPOSAL_UPDATED", "DEFENSE_COUNCIL_PROPOSAL", proposal.Id,
            new Dictionary<string, object?> { ["councilCode"] = proposal.CouncilCode }), ct);

        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<CouncilProposalDto> NominateMemberAsync(long proposalId, NominateCouncilMemberRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        var semOrgId = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.Id == proposal.AcademicSemesterId)
            .Select(s => (long?)s.OrganizationId)
            .SingleOrDefaultAsync(ct);
        if (actorOrgId.HasValue && semOrgId.HasValue && semOrgId.Value != actorOrgId.Value)
            throw new ForbiddenException("Cannot nominate lecturers across organizations.", WorkflowErrorCodes.ScopeAccessDenied);

        // Verify actor's department is Lead Dept OR a Participating Dept on a project in this proposal/semester
        if (actorDeptId != proposal.LeadDepartmentId)
        {
            var proposalProjectIds = proposal.Projects.Select(p => p.ProjectId).ToArray();
            var isParticipatingOnProposal = proposalProjectIds.Length > 0 && await db.ProjectMajors.AsNoTracking()
                .AnyAsync(pm => proposalProjectIds.Contains(pm.ProjectId) && pm.Major.DepartmentId == actorDeptId, ct);

            var isParticipatingInSemester = !isParticipatingOnProposal && await db.Projects.AsNoTracking()
                .Where(p => p.Team.AcademicSemesterId == proposal.AcademicSemesterId)
                .AnyAsync(p => p.ProjectMajors.Any(pm => pm.Major.DepartmentId == proposal.LeadDepartmentId)
                    && p.ProjectMajors.Any(pm => pm.Major.DepartmentId == actorDeptId), ct);

            if (!isParticipatingOnProposal && !isParticipatingInSemester)
                throw new ForbiddenException("Only the lead department or a participating interdisciplinary department may nominate lecturers to this council.", WorkflowErrorCodes.ScopeAccessDenied);
        }

        ValidateOptionalToken(proposal.ConcurrencyToken, request.ConcurrencyToken);

        var lecturer = await db.Users.AsNoTracking()
            .Where(u => u.Id == request.LecturerUserId && u.Status == "ACTIVE" && u.UserRoleUsers.Any(r => r.Role.Code == "LECTURER"))
            .Select(u => new { u.Id, u.DepartmentId, u.MajorId })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Lecturer", request.LecturerUserId);

        if (lecturer.DepartmentId != actorDeptId)
            throw new ForbiddenException("Department staff can only nominate lecturers belonging to their own department.", WorkflowErrorCodes.ScopeAccessDenied);

        if (proposal.Members.Any(m => m.LecturerUserId == lecturer.Id))
            throw new ConflictException("Lecturer is already nominated to this council proposal.");

        // H4 / D17 COI check against all projects already assigned to this council
        var assignedProjectIds = proposal.Projects.Select(x => x.ProjectId).ToArray();
        if (assignedProjectIds.Length > 0)
        {
            var hasCoi = await db.SupervisorAssignments.AsNoTracking()
                .AnyAsync(sa => assignedProjectIds.Contains(sa.ProjectId) && sa.SupervisorProfile.UserId == lecturer.Id, ct);
            if (hasCoi)
                throw new ConflictException("Nominated lecturer is a current/former supervisor or mentor of a project in this council (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);
        }

        if (proposal.IsLocked)
            throw new ConflictException("Hội đồng đang bị cố định. Vui lòng bỏ cố định có lý do trước khi thêm thành viên.", WorkflowErrorCodes.CouncilPlanLocked);
        if (proposal.Members.Count >= 5)
            throw new ConflictException("Hội đồng tối đa 5 thành viên theo Quy chế Điều 21.", WorkflowErrorCodes.CouncilStructureInvalid);

        var roleCode = request.RoleCode?.Trim().ToUpperInvariant() is "CHAIR" or "SECRETARY" ? request.RoleCode.Trim().ToUpperInvariant() : "MEMBER";
        if (roleCode is "CHAIR" or "SECRETARY" && proposal.Members.Any(m => string.Equals(m.RoleCode, roleCode, StringComparison.OrdinalIgnoreCase)))
            throw new ConflictException($"Hội đồng đã có {roleCode}. Hãy dùng thao tác thay thế hoặc hoán đổi chức danh.", WorkflowErrorCodes.CouncilStructureInvalid);

        proposal.Members.Add(new DefenseCouncilProposalMember
        {
            ProposalId = proposal.Id,
            LecturerUserId = lecturer.Id,
            DepartmentId = lecturer.DepartmentId!.Value,
            MajorId = request.MajorId ?? lecturer.MajorId,
            RoleCode = roleCode,
            NominatedBy = ActorId,
            NominatedAt = Now
        });
        proposal.UpdatedAt = Now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<CouncilProposalDto> RemoveMemberAsync(long proposalId, long lecturerUserId, string? concurrencyToken = null, CancellationToken ct = default)
    {
        var (actorDeptId, _) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        var member = proposal.Members.SingleOrDefault(m => m.LecturerUserId == lecturerUserId)
            ?? throw new NotFoundException("DefenseCouncilProposalMember", lecturerUserId);

        if (proposal.LeadDepartmentId != actorDeptId && member.DepartmentId != actorDeptId)
            throw new ForbiddenException("You may only remove members from your own department or councils led by your department.", WorkflowErrorCodes.ScopeAccessDenied);

        ValidateOptionalToken(proposal.ConcurrencyToken, concurrencyToken);

        proposal.Members.Remove(member);
        db.DefenseCouncilProposalMembers.Remove(member);
        proposal.UpdatedAt = Now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<CouncilProposalDto> AssignProjectAsync(long proposalId, AssignCouncilProjectRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, _) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        if (proposal.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Only the lead department can assign projects to this council proposal.", WorkflowErrorCodes.ScopeAccessDenied);

        ValidateOptionalToken(proposal.ConcurrencyToken, request.ConcurrencyToken);

        var project = await db.Projects.AsNoTracking()
            .Include(p => p.Team)
            .SingleOrDefaultAsync(p => p.Id == request.ProjectId, ct)
            ?? throw new NotFoundException("Project", request.ProjectId);

        if (project.Team.AcademicSemesterId != proposal.AcademicSemesterId)
            throw new ConflictException("Project does not belong to this council proposal's academic semester.");

        if (projects is not null)
        {
            var projectLeadDept = await projects.GetLeadDepartmentIdAsync(project.Id, ct);
            if (projectLeadDept.HasValue && projectLeadDept.Value != proposal.LeadDepartmentId)
                throw new ForbiddenException("Project does not belong to this council proposal's lead department.", WorkflowErrorCodes.ScopeAccessDenied);
        }

        if (proposal.IsLocked)
            throw new ConflictException("Hội đồng đang bị cố định. Vui lòng bỏ cố định có lý do trước khi gán nhóm.", WorkflowErrorCodes.CouncilPlanLocked);

        if (string.Equals(project.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.Status, "ARCHIVED", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException($"Đồ án đã ở trạng thái {project.Status}, không thể gán mới vào hội đồng.", WorkflowErrorCodes.DefenseNotEligible);

        if (string.Equals(project.DefenseEligibility, "NOT_ELIGIBLE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.DefenseEligibility, "PENDING", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException($"Đồ án đang ở trạng thái {project.DefenseEligibility}, chưa đủ điều kiện gán vào hội đồng.", WorkflowErrorCodes.DefenseNotEligible);

        // Prevent assigning the same project to multiple councils in the same defense round
        var alreadyInSameRound = await db.DefenseCouncilProposalProjects.AsNoTracking()
            .AnyAsync(dcpp => dcpp.ProjectId == project.Id
                && db.DefenseCouncilProposals.Any(p => p.Id == dcpp.ProposalId
                    && p.AcademicSemesterId == proposal.AcademicSemesterId
                    && p.DefenseRound == proposal.DefenseRound), ct);
        if (alreadyInSameRound)
            throw new ConflictException("Project is already assigned to a council proposal in this defense round.", WorkflowErrorCodes.ScheduleConflict);

        // H4 / D17 COI check against all council members
        var memberIds = proposal.Members.Select(m => m.LecturerUserId).ToArray();
        if (memberIds.Length > 0)
        {
            var hasCoi = await db.SupervisorAssignments.AsNoTracking()
                .AnyAsync(sa => sa.ProjectId == project.Id && memberIds.Contains(sa.SupervisorProfile.UserId), ct);
            if (hasCoi)
                throw new ConflictException("A council member is a current/former supervisor or mentor of this project (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);
        }

        proposal.Projects.Add(new DefenseCouncilProposalProject
        {
            ProposalId = proposal.Id,
            ProjectId = project.Id,
            AcademicSemesterId = proposal.AcademicSemesterId,
            DefenseRound = proposal.DefenseRound,
            SlotOrder = Math.Max(1, request.SlotOrder),
            AssignedBy = ActorId,
            AssignedAt = Now
        });
        proposal.UpdatedAt = Now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<CouncilProposalDto> RemoveProjectAsync(long proposalId, long projectId, string? concurrencyToken = null, CancellationToken ct = default)
    {
        var (actorDeptId, _) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        if (proposal.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Only the lead department can remove projects from this council proposal.", WorkflowErrorCodes.ScopeAccessDenied);

        ValidateOptionalToken(proposal.ConcurrencyToken, concurrencyToken);

        var entry = proposal.Projects.SingleOrDefault(p => p.ProjectId == projectId)
            ?? throw new NotFoundException("DefenseCouncilProposalProject", projectId);

        proposal.Projects.Remove(entry);
        db.DefenseCouncilProposalProjects.Remove(entry);
        proposal.UpdatedAt = Now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<AutoSolveCouncilsResultDto> AutoSolveAsync(AutoSolveCouncilsRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var semOrgId = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.Id == request.AcademicSemesterId)
            .Select(s => (long?)s.OrganizationId)
            .SingleOrDefaultAsync(ct);
        if (actorOrgId.HasValue && semOrgId.HasValue && semOrgId.Value != actorOrgId.Value)
            throw new ForbiddenException("Academic semester does not belong to your organization.", WorkflowErrorCodes.ScopeAccessDenied);

        var round = request.DefenseRound?.Trim().ToUpperInvariant() is "SECOND_DEFENSE" ? "SECOND_DEFENSE" : "MAIN";
        var minutesPerProject = Math.Clamp(request.MinutesPerProject, 20, 120);
        var bufferMinutes = Math.Clamp(request.RoomSwitchBufferMinutes, 15, 60);

        // Strictly scope auto-solve to actor's LeadDepartment
        var proposals = await db.DefenseCouncilProposals
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.AcademicSemesterId == request.AcademicSemesterId
                && p.DefenseRound == round
                && p.LeadDepartmentId == actorDeptId)
            .OrderBy(p => p.ScheduledStartAt ?? DateTime.MaxValue)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);

        var allMemberIds = proposals.SelectMany(p => p.Members.Select(m => m.LecturerUserId)).Distinct().ToArray();
        var busyBlocks = allMemberIds.Length == 0
            ? new List<LecturerAvailabilityBlock>()
            : await db.LecturerAvailabilityBlocks.AsNoTracking()
                .Where(b => b.AcademicSemesterId == request.AcademicSemesterId && allMemberIds.Contains(b.LecturerUserId))
                .ToListAsync(ct);

        var allProjectIds = proposals.SelectMany(p => p.Projects.Select(pr => pr.ProjectId)).Distinct().ToArray();
        var supervisorMap = allProjectIds.Length == 0
            ? new Dictionary<long, HashSet<long>>()
            : (await db.SupervisorAssignments.AsNoTracking()
                .Where(sa => allProjectIds.Contains(sa.ProjectId))
                .Select(sa => new { sa.ProjectId, UserId = sa.SupervisorProfile.UserId })
                .ToListAsync(ct))
                .GroupBy(x => x.ProjectId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).ToHashSet());

        var projectInfoMap = allProjectIds.Length == 0
            ? new Dictionary<long, (string Eligibility, long[] DeptIds)>()
            : (await db.Projects.AsNoTracking()
                .Where(p => allProjectIds.Contains(p.Id))
                .Select(p => new
                {
                    p.Id,
                    p.DefenseEligibility,
                    DeptIds = p.ProjectMajors.Select(pm => pm.Major.DepartmentId).Distinct().ToArray()
                })
                .ToListAsync(ct))
                .ToDictionary(x => x.Id, x => (Eligibility: x.DefenseEligibility, DeptIds: x.DeptIds));

        var conflicts = new List<CouncilConflictItemDto>();
        var lecturerTimeline = new Dictionary<long, List<(long ProposalId, string CouncilCode, DateTime Start, DateTime End, string? RoomKey)>>();
        var roomTimeline = new Dictionary<string, List<(long ProposalId, string CouncilCode, DateTime Start, DateTime End)>>();
        var totalScheduledProjects = 0;

        foreach (var p in proposals)
        {
            var proposalHasConflict = false;
            var orderedProjects = p.Projects.OrderBy(x => x.SlotOrder).ThenBy(x => x.Id).ToList();
            var durationMinutes = Math.Max(1, orderedProjects.Count) * minutesPerProject;
            var roomKey = RoomKey(p.RoomId, p.RoomCode);

            // H5: 3-5 council members + exact 1 CHAIR and 1 SECRETARY
            if (p.Members.Count is < 3 or > 5)
            {
                conflicts.Add(new("H5_MEMBER_COUNT", p.Id, p.CouncilCode,
                    $"Hội đồng {p.CouncilCode} hiện có {p.Members.Count} thành viên (yêu cầu 3–5 thành viên).",
                    "Bổ sung hoặc điều chỉnh danh sách thành viên Hội đồng để đạt 3–5 giảng viên (Chủ tịch, Thư ký, Ủy viên)."));
                proposalHasConflict = true;
            }
            var chairs = p.Members.Count(m => string.Equals(m.RoleCode, "CHAIR", StringComparison.OrdinalIgnoreCase));
            var secretaries = p.Members.Count(m => string.Equals(m.RoleCode, "SECRETARY", StringComparison.OrdinalIgnoreCase));
            if (chairs != 1 || secretaries != 1)
            {
                conflicts.Add(new("H5_ROLE_STRUCTURE", p.Id, p.CouncilCode,
                    $"Hội đồng {p.CouncilCode} phải có đúng 1 Chủ tịch (hiện {chairs}) và đúng 1 Thư ký (hiện {secretaries}).",
                    "Phân công đúng 1 Chủ tịch (CHAIR) và 1 Thư ký (SECRETARY) cho Hội đồng."));
                proposalHasConflict = true;
            }

            // Greedy solver for unscheduled proposals (ScheduledStartAt == null): find earliest conflict-free slot
            DateTime pStart;
            DateTime pEnd;
            if (!p.ScheduledStartAt.HasValue)
            {
                var candidateStart = Now.Date.AddDays(1).AddHours(1); // 08:00 UTC+7
                for (var attempt = 0; attempt < 96; attempt++)
                {
                    var candidateEnd = candidateStart.AddMinutes(durationMinutes);
                    var roomFree = roomKey is null || !roomTimeline.TryGetValue(roomKey, out var rExisting)
                        || !rExisting.Any(x => x.Start < candidateEnd && x.End > candidateStart);
                    var lecturersFree = p.Members.All(m =>
                        !busyBlocks.Any(b => b.LecturerUserId == m.LecturerUserId && b.StartAt < candidateEnd && b.EndAt > candidateStart)
                        && (!lecturerTimeline.TryGetValue(m.LecturerUserId, out var lExisting)
                            || lExisting.All(x =>
                                !(x.Start < candidateEnd && x.End > candidateStart)
                                && (x.RoomKey == roomKey || (candidateStart >= x.End ? (candidateStart - x.End).TotalMinutes : (x.Start - candidateEnd).TotalMinutes) >= bufferMinutes))));
                    if (roomFree && lecturersFree) break;
                    candidateStart = candidateStart.AddMinutes(bufferMinutes);
                }
                pStart = candidateStart;
                pEnd = candidateStart.AddMinutes(durationMinutes);
                p.ScheduledStartAt = pStart;
                p.ScheduledEndAt = pEnd;
            }
            else
            {
                pStart = p.ScheduledStartAt.Value;
                pEnd = p.ScheduledEndAt ?? pStart.AddMinutes(durationMinutes);
                p.ScheduledEndAt = pEnd;
            }

            var memberDeptIds = p.Members.Select(m => m.DepartmentId).ToHashSet();

            // Compute project slots inside proposal window & check Eligibility + H3 + H4
            var cursor = pStart;
            foreach (var pr in orderedProjects)
            {
                if (projectInfoMap.TryGetValue(pr.ProjectId, out var pInfo))
                {
                    if (string.Equals(pInfo.Eligibility, "NOT_ELIGIBLE", StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new("DEFENSE_NOT_ELIGIBLE", p.Id, p.CouncilCode,
                            $"Đồ án #{pr.ProjectId} ở trạng thái NOT_ELIGIBLE.",
                            $"Gỡ đồ án #{pr.ProjectId} khỏi hội đồng {p.CouncilCode} hoặc cập nhật trạng thái đủ điều kiện."));
                        proposalHasConflict = true;
                    }

                    // H3: Interdisciplinary project (IT_MKT) requires council members covering ALL project departments
                    if (pInfo.DeptIds.Length > 1)
                    {
                        var missingDepts = pInfo.DeptIds.Where(d => !memberDeptIds.Contains(d)).ToArray();
                        if (missingDepts.Length > 0)
                        {
                            conflicts.Add(new("H3_INTERDISCIPLINARY_COVERAGE", p.Id, p.CouncilCode,
                                $"Đồ án liên ngành #{pr.ProjectId} yêu cầu Hội đồng {p.CouncilCode} có đủ thành viên đại diện cả 2 khoa/ngành (thiếu Khoa #{string.Join(", #", missingDepts)}).",
                                $"Đề nghị Khoa Phối hợp (#{string.Join(", #", missingDepts)}) đề cử thêm giảng viên vào Hội đồng {p.CouncilCode} hoặc chuyển nhóm sang hội đồng liên ngành."));
                            proposalHasConflict = true;
                        }
                    }
                }

                pr.SlotStartAt = cursor;
                pr.SlotEndAt = cursor.AddMinutes(minutesPerProject);
                cursor = pr.SlotEndAt.Value;
                totalScheduledProjects++;

                // H4: COI check
                if (supervisorMap.TryGetValue(pr.ProjectId, out var sups))
                {
                    foreach (var m in p.Members)
                    {
                        if (sups.Contains(m.LecturerUserId))
                        {
                            conflicts.Add(new("H4_COI_D17", p.Id, p.CouncilCode,
                                $"GV #{m.LecturerUserId} xung đột lợi ích (D17) với đồ án #{pr.ProjectId}.",
                                $"Chuyển đồ án #{pr.ProjectId} sang hội đồng khác hoặc thay thế GV #{m.LecturerUserId}."));
                            proposalHasConflict = true;
                        }
                    }
                }
            }

            // Detect manual window overflow
            if (orderedProjects.Count > 0 && cursor > pEnd)
            {
                conflicts.Add(new("H2_WINDOW_OVERFLOW", p.Id, p.CouncilCode,
                    $"Tổng thời lượng {orderedProjects.Count} đồ án ({durationMinutes} phút) vượt quá khung giờ kết thúc của Hội đồng {p.CouncilCode}.",
                    $"Kéo dài giờ kết thúc đến ít nhất {FormatVn(cursor)} (UTC+7) hoặc tách bớt đồ án sang hội đồng khác."));
                proposalHasConflict = true;
            }

            // H2: Room overlap (works for BOTH RoomId and RoomCode)
            if (roomKey is not null)
            {
                if (!roomTimeline.TryGetValue(roomKey, out var rList)) roomTimeline[roomKey] = rList = [];
                foreach (var existing in rList)
                {
                    if (existing.Start < pEnd && existing.End > pStart)
                    {
                        conflicts.Add(new("H2_ROOM_OVERLAP", p.Id, p.CouncilCode,
                            $"Trùng phòng {p.RoomCode ?? $"#{p.RoomId}"} với hội đồng {existing.CouncilCode}.",
                            $"Đổi phòng khác cho {p.CouncilCode} hoặc dời khung giờ bắt đầu sau {FormatVn(existing.End)} (UTC+7)."));
                        proposalHasConflict = true;
                    }
                }
                rList.Add((p.Id, p.CouncilCode, pStart, pEnd));
            }

            // H1 & H6: Lecturer overlap, busy blocks, and >= bufferMinutes room-switch buffer
            foreach (var m in p.Members)
            {
                if (busyBlocks.Any(b => b.LecturerUserId == m.LecturerUserId && b.StartAt < pEnd && b.EndAt > pStart))
                {
                    conflicts.Add(new("H1_LECTURER_BUSY_BLOCK", p.Id, p.CouncilCode,
                        $"GV #{m.LecturerUserId} đã đăng ký lịch bận trong khung giờ hội đồng {p.CouncilCode}.",
                        $"Dời khung giờ hội đồng {p.CouncilCode} ra ngoài khoảng bận hoặc thay thế GV #{m.LecturerUserId}."));
                    proposalHasConflict = true;
                }

                if (!lecturerTimeline.TryGetValue(m.LecturerUserId, out var lList)) lecturerTimeline[m.LecturerUserId] = lList = [];
                foreach (var existing in lList)
                {
                    if (existing.Start < pEnd && existing.End > pStart)
                    {
                        conflicts.Add(new("H1_LECTURER_OVERLAP", p.Id, p.CouncilCode,
                            $"GV #{m.LecturerUserId} bị trùng giờ giữa {existing.CouncilCode} và {p.CouncilCode}.",
                            $"Dời {p.CouncilCode} sau {FormatVn(existing.End.AddMinutes(bufferMinutes))} (UTC+7) hoặc thay GV #{m.LecturerUserId}."));
                        proposalHasConflict = true;
                    }
                    else if (existing.RoomKey != roomKey)
                    {
                        var gap = pStart >= existing.End ? (pStart - existing.End).TotalMinutes : (existing.Start - pEnd).TotalMinutes;
                        if (gap < bufferMinutes)
                        {
                            conflicts.Add(new("H6_ROOM_SWITCH_BUFFER", p.Id, p.CouncilCode,
                                $"GV #{m.LecturerUserId} đổi phòng giữa {existing.CouncilCode} và {p.CouncilCode} nhưng khoảng đệm < {bufferMinutes} phút.",
                                $"Xếp {p.CouncilCode} cùng phòng với {existing.CouncilCode} hoặc tăng khoảng cách tối thiểu {bufferMinutes} phút."));
                            proposalHasConflict = true;
                        }
                    }
                }
                lList.Add((p.Id, p.CouncilCode, pStart, pEnd, roomKey));
            }

            p.Status = proposalHasConflict ? "HAS_CONFLICTS" : "CONFLICT_FREE";
            p.UpdatedAt = Now;
            p.ConcurrencyToken = Guid.NewGuid();
        }

        await db.SaveChangesAsync(ct);
        var overall = conflicts.Count == 0 ? "CONFLICT_FREE" : "HAS_CONFLICTS";
        return new AutoSolveCouncilsResultDto(request.AcademicSemesterId, overall, proposals.Count, totalScheduledProjects, conflicts);
    }

    public async Task<byte[]> ExportExcelAsync(long semesterId, CancellationToken ct = default)
    {
        await RequireDepartmentStaffScopeAsync(ct);
        var proposals = await ListProposalsAsync(semesterId, null, ct);

        using var wb = new XLWorkbook();

        // Sheet 1: Hội đồng & Thành viên
        var s1 = wb.Worksheets.Add("HoiDong_ThanhVien");
        s1.Cell(1, 1).Value = "Mã Hội đồng";
        s1.Cell(1, 2).Value = "Tên Hội đồng";
        s1.Cell(1, 3).Value = "Đợt";
        s1.Cell(1, 4).Value = "Phòng";
        s1.Cell(1, 5).Value = "Bắt đầu (UTC+7)";
        s1.Cell(1, 6).Value = "Kết thúc (UTC+7)";
        s1.Cell(1, 7).Value = "Vai trò";
        s1.Cell(1, 8).Value = "Giảng viên";
        s1.Cell(1, 9).Value = "Trạng thái";
        int r1 = 2;
        foreach (var p in proposals)
        {
            if (p.Members.Count == 0)
            {
                s1.Cell(r1, 1).Value = p.CouncilCode;
                s1.Cell(r1, 2).Value = p.Name;
                s1.Cell(r1, 3).Value = p.DefenseRound;
                s1.Cell(r1, 4).Value = p.RoomCode ?? "";
                s1.Cell(r1, 5).Value = FormatVn(p.ScheduledStartAt);
                s1.Cell(r1, 6).Value = FormatVn(p.ScheduledEndAt);
                s1.Cell(r1, 7).Value = "";
                s1.Cell(r1, 8).Value = "(Chưa có thành viên)";
                s1.Cell(r1, 9).Value = p.Status;
                r1++;
                continue;
            }
            foreach (var m in p.Members)
            {
                s1.Cell(r1, 1).Value = p.CouncilCode;
                s1.Cell(r1, 2).Value = p.Name;
                s1.Cell(r1, 3).Value = p.DefenseRound;
                s1.Cell(r1, 4).Value = p.RoomCode ?? "";
                s1.Cell(r1, 5).Value = FormatVn(p.ScheduledStartAt);
                s1.Cell(r1, 6).Value = FormatVn(p.ScheduledEndAt);
                s1.Cell(r1, 7).Value = m.RoleCode;
                s1.Cell(r1, 8).Value = m.FullName;
                s1.Cell(r1, 9).Value = p.Status;
                r1++;
            }
        }

        // Sheet 2: Lịch theo Nhóm
        var s2 = wb.Worksheets.Add("Lich_TheoNhom");
        s2.Cell(1, 1).Value = "Mã Hội đồng";
        s2.Cell(1, 2).Value = "Phòng";
        s2.Cell(1, 3).Value = "Thứ tự";
        s2.Cell(1, 4).Value = "Mã Đồ án";
        s2.Cell(1, 5).Value = "Tên Đồ án";
        s2.Cell(1, 6).Value = "Bắt đầu (UTC+7)";
        s2.Cell(1, 7).Value = "Kết thúc (UTC+7)";
        int r2 = 2;
        foreach (var p in proposals)
        {
            foreach (var pr in p.Projects.OrderBy(x => x.SlotOrder))
            {
                s2.Cell(r2, 1).Value = p.CouncilCode;
                s2.Cell(r2, 2).Value = p.RoomCode ?? "";
                s2.Cell(r2, 3).Value = pr.SlotOrder;
                s2.Cell(r2, 4).Value = pr.ProjectCode;
                s2.Cell(r2, 5).Value = pr.ProjectTitle;
                s2.Cell(r2, 6).Value = FormatVn(pr.SlotStartAt);
                s2.Cell(r2, 7).Value = FormatVn(pr.SlotEndAt);
                r2++;
            }
        }

        // Sheet 3: Lịch cá nhân từng GV chứng minh 0 trùng
        var s3 = wb.Worksheets.Add("Lich_CaNhan_GV");
        s3.Cell(1, 1).Value = "Giảng viên";
        s3.Cell(1, 2).Value = "Mã Hội đồng";
        s3.Cell(1, 3).Value = "Vai trò";
        s3.Cell(1, 4).Value = "Phòng";
        s3.Cell(1, 5).Value = "Bắt đầu (UTC+7)";
        s3.Cell(1, 6).Value = "Kết thúc (UTC+7)";
        int r3 = 2;
        var flatLecturers = proposals.SelectMany(p => p.Members.Select(m => new { m.FullName, m.LecturerUserId, p.CouncilCode, m.RoleCode, p.RoomCode, p.ScheduledStartAt, p.ScheduledEndAt }))
            .OrderBy(x => x.FullName).ThenBy(x => x.ScheduledStartAt);
        foreach (var item in flatLecturers)
        {
            s3.Cell(r3, 1).Value = item.FullName;
            s3.Cell(r3, 2).Value = item.CouncilCode;
            s3.Cell(r3, 3).Value = item.RoleCode;
            s3.Cell(r3, 4).Value = item.RoomCode ?? "";
            s3.Cell(r3, 5).Value = FormatVn(item.ScheduledStartAt);
            s3.Cell(r3, 6).Value = FormatVn(item.ScheduledEndAt);
            r3++;
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private async Task<(long DepartmentId, long? OrganizationId)> RequireDepartmentStaffScopeAsync(CancellationToken ct)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only department staff can manage defense council proposals.", WorkflowErrorCodes.ScopeAccessDenied);
        var actor = await db.Users.AsNoTracking()
            .Where(u => u.Id == ActorId && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId, OrganizationId = u.Department != null ? (long?)u.Department.OrganizationId : null })
            .SingleOrDefaultAsync(ct);
        if (actor?.DepartmentId is null)
            throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);
        return (actor.DepartmentId.Value, actor.OrganizationId);
    }

    private async Task<IReadOnlyList<CouncilProposalDto>> MapProposalsAsync(IReadOnlyList<DefenseCouncilProposal> rows, CancellationToken ct)
    {
        var userIds = rows.SelectMany(r => r.Members.Select(m => m.LecturerUserId)).Distinct().ToArray();
        var projectIds = rows.SelectMany(r => r.Projects.Select(p => p.ProjectId)).Distinct().ToArray();
        var majorIds = rows.SelectMany(r => r.Members.Where(m => m.MajorId.HasValue).Select(m => m.MajorId!.Value)).Distinct().ToArray();

        var userInfos = userIds.Length == 0
            ? new Dictionary<long, (string FullName, string Code)>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => (u.FullName, $"GV{u.Id:00}"), ct);

        var majorCodes = majorIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Majors.AsNoTracking().Where(m => majorIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => m.Code, ct);

        var projInfos = projectIds.Length == 0
            ? new Dictionary<long, (string Code, string Title, string TeamCode, string Mode)>()
            : (await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id))
                .Select(p => new
                {
                    p.Id,
                    p.Code,
                    p.Title,
                    TeamCode = p.Team.Code,
                    MajorCodes = p.ProjectMajors.Select(pm => pm.Major.Code).ToArray(),
                    DeptIds = p.ProjectMajors.Select(pm => pm.Major.DepartmentId).Distinct().ToArray()
                })
                .ToListAsync(ct))
                .ToDictionary(p => p.Id, p => (p.Code, p.Title, p.TeamCode, ClassifyProjectMode(p.MajorCodes.Select(x => x.ToUpperInvariant()).ToArray(), p.DeptIds)));

        return rows.Select(r => new CouncilProposalDto(
            r.Id, r.AcademicSemesterId, r.LeadDepartmentId, r.CouncilCode, r.Name, r.DefenseRound,
            r.ScheduledStartAt, r.ScheduledEndAt, r.RoomId, r.RoomCode, r.Status, r.ConcurrencyToken.ToString("N"),
            r.Members.Select(m =>
            {
                var u = userInfos.GetValueOrDefault(m.LecturerUserId, ($"GV #{m.LecturerUserId}", $"GV{m.LecturerUserId:00}"));
                return new CouncilProposalMemberDto(
                    m.Id, m.LecturerUserId, u.Item1, m.DepartmentId, m.MajorId, m.RoleCode,
                    m.MajorId.HasValue ? majorCodes.GetValueOrDefault(m.MajorId.Value) : null,
                    u.Item2);
            }).ToArray(),
            r.Projects.OrderBy(p => p.SlotOrder).Select(p =>
            {
                var info = projInfos.GetValueOrDefault(p.ProjectId, ($"PRJ#{p.ProjectId}", "", "", ""));
                return new CouncilProposalProjectDto(p.Id, p.ProjectId, info.Item1, info.Item2, p.SlotOrder, p.SlotStartAt, p.SlotEndAt, info.Item3, info.Item4);
            }).ToArray(),
            r.PlanId, r.IsLocked, r.LockReason)).ToArray();
    }
}
