using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.V52;
using AIPMS.Infrastructure.Persistence.Models;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.V52;

public sealed partial class V52CouncilProposalService
{
    public async Task<CouncilPlanDetailDto> ApplyAutoScheduleAsync(long planId, ApplyCouncilAutoScheduleRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);

        if (plan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được áp dụng phương án đề xuất.", WorkflowErrorCodes.ScopeAccessDenied);
        if (plan.Status == "EXPORTED")
            throw new ConflictException("Phiên bản kế hoạch đã xuất Excel bất biến. Hãy mở phiên bản điều chỉnh mới.", WorkflowErrorCodes.ImmutableVersion);

        var opKey = $"APPLY_SCHEDULE:{plan.Id}";
        var reqHash = ComputeSha256Hex(JsonSerializer.Serialize(request, PlanJsonOptions));
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            var existingKey = await db.CouncilProposalIdempotencyKeys.AsNoTracking()
                .SingleOrDefaultAsync(k => k.ActorUserId == ActorId && k.Operation == opKey && k.IdempotencyKey == request.IdempotencyKey, ct);
            if (existingKey is not null)
            {
                if (!string.Equals(existingKey.RequestHash, reqHash, StringComparison.Ordinal))
                    throw new ConflictException("Khóa chống lặp đã dùng cho nội dung khác.", WorkflowErrorCodes.IdempotencyConflict);
                return await BuildPlanDetailDtoAsync(plan, await GetActorScopeAsync(ct), ct);
            }
        }

        ValidateOptionalToken(plan.ConcurrencyToken, request.PlanConcurrencyToken);

        var existingProposals = await db.DefenseCouncilProposals
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.PlanId == plan.Id)
            .ToListAsync(ct);

        var currentFingerprint = ComputePlanSourceFingerprint(plan, existingProposals);
        if (!string.IsNullOrWhiteSpace(request.SourceFingerprint)
            && !string.Equals(currentFingerprint, request.SourceFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException("Dữ liệu nguồn đã thay đổi sau khi xem trước. Vui lòng chạy lại Tự động đề xuất.", WorkflowErrorCodes.PreviewExpiredOrStale);
        }

        var lockedIds = existingProposals.Where(p => p.IsLocked).Select(p => p.Id).ToHashSet();
        var unlockedToRemove = existingProposals.Where(p => !p.IsLocked).ToList();

        var now = Now;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        foreach (var old in unlockedToRemove)
        {
            db.DefenseCouncilProposalMembers.RemoveRange(old.Members);
            db.DefenseCouncilProposalProjects.RemoveRange(old.Projects);
            db.DefenseCouncilProposals.Remove(old);
        }
        await db.SaveChangesAsync(ct);

        var newProposals = new List<DefenseCouncilProposal>();
        foreach (var item in request.ProposedCouncils.Where(c => !c.IsLocked || !c.ExistingProposalId.HasValue || !lockedIds.Contains(c.ExistingProposalId.Value)))
        {
            var proposal = new DefenseCouncilProposal
            {
                PlanId = plan.Id,
                AcademicSemesterId = plan.AcademicSemesterId,
                LeadDepartmentId = plan.LeadDepartmentId,
                CouncilCode = item.CouncilCode.Trim().ToUpperInvariant(),
                Name = string.IsNullOrWhiteSpace(item.Name) ? $"Hội đồng {item.CouncilCode}" : item.Name.Trim(),
                DefenseRound = plan.DefenseRound,
                ScheduledStartAt = item.ScheduledStartAt,
                ScheduledEndAt = item.ScheduledEndAt,
                RoomId = item.RoomId,
                RoomCode = item.RoomCode?.Trim(),
                Status = "DRAFT",
                IsLocked = false,
                CreatedBy = ActorId,
                CreatedAt = now,
                UpdatedAt = now,
                ConcurrencyToken = Guid.NewGuid()
            };
            db.DefenseCouncilProposals.Add(proposal);
            await db.SaveChangesAsync(ct);

            foreach (var m in item.Members)
            {
                proposal.Members.Add(new DefenseCouncilProposalMember
                {
                    ProposalId = proposal.Id,
                    LecturerUserId = m.LecturerUserId,
                    DepartmentId = m.DepartmentId,
                    MajorId = m.MajorId,
                    RoleCode = m.RoleCode.Trim().ToUpperInvariant(),
                    NominatedBy = ActorId,
                    NominatedAt = now
                });
            }

            var ord = 1;
            foreach (var pr in item.Projects.OrderBy(x => x.SlotOrder))
            {
                proposal.Projects.Add(new DefenseCouncilProposalProject
                {
                    ProposalId = proposal.Id,
                    ProjectId = pr.ProjectId,
                    AcademicSemesterId = plan.AcademicSemesterId,
                    DefenseRound = plan.DefenseRound,
                    SlotOrder = ord++,
                    SlotStartAt = pr.SlotStartAt,
                    SlotEndAt = pr.SlotEndAt,
                    AssignedBy = ActorId,
                    AssignedAt = now
                });
            }
            newProposals.Add(proposal);
        }

        await db.SaveChangesAsync(ct);

        var allCurrent = await db.DefenseCouncilProposals
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.PlanId == plan.Id)
            .ToListAsync(ct);

        var candidates = await LoadCandidateContextsAsync(plan, ct);
        var validation = await EvaluatePlanValidationAsync(plan, allCurrent, candidates, isExportCheck: false, ct);

        var hardErrors = validation.Conflicts
            .Where(c => c.Severity == "BLOCKING"
                && (!request.AllowPartialApply || c.ConstraintCode != "H7_UNSCHEDULED_MANDATORY_PROJECT"))
            .ToList();

        if (hardErrors.Count > 0)
        {
            await tx.RollbackAsync(ct);
            throw new ConflictException($"Không thể áp dụng phương án vì còn vi phạm: {hardErrors[0].Message}", WorkflowErrorCodes.ScheduleConflict);
        }

        plan.Status = validation.OverallStatus;
        plan.LastValidatedAt = now;
        plan.LastValidatedSourceVersion = plan.SourceDataVersion;
        plan.UpdatedAt = now;
        plan.ConcurrencyToken = Guid.NewGuid();

        foreach (var p in allCurrent)
            p.Status = validation.Conflicts.Any(c => c.ProposalId == p.Id && c.Severity == "BLOCKING") ? "HAS_CONFLICTS" : "CONFLICT_FREE";

        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            db.CouncilProposalIdempotencyKeys.Add(new CouncilProposalIdempotencyKey
            {
                ActorUserId = ActorId,
                Operation = opKey,
                IdempotencyKey = request.IdempotencyKey.Trim(),
                RequestHash = reqHash,
                ResponseStatus = 200,
                ResponseJson = "{}",
                CreatedAt = now,
                ExpiresAt = now.AddHours(24)
            });
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PLAN_SCHEDULE_APPLIED", "DEFENSE_COUNCIL_PLAN", plan.Id,
            new Dictionary<string, object?> { ["councils"] = allCurrent.Count, ["allowPartial"] = request.AllowPartialApply }), ct);

        return await BuildPlanDetailDtoAsync(plan, await GetActorScopeAsync(ct), ct);
    }

    public async Task<CouncilPlanDetailDto> MoveProjectBetweenCouncilsAsync(long planId, MoveProjectBetweenCouncilsRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);

        if (plan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được chuyển nhóm giữa các hội đồng.", WorkflowErrorCodes.ScopeAccessDenied);
        if (plan.Status == "EXPORTED")
            throw new ConflictException("Phiên bản kế hoạch đã xuất Excel. Hãy mở phiên bản điều chỉnh mới.", WorkflowErrorCodes.ImmutableVersion);

        if (request.SourceProposalId == request.TargetProposalId)
            throw new ValidationException(new Dictionary<string, string[]> { ["targetProposalId"] = ["Hội đồng đích phải khác hội đồng nguồn."] });

        ValidateOptionalToken(plan.ConcurrencyToken, request.PlanConcurrencyToken);

        var source = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == request.SourceProposalId && p.PlanId == plan.Id, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", request.SourceProposalId);
        var target = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == request.TargetProposalId && p.PlanId == plan.Id, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", request.TargetProposalId);

        if (source.IsLocked || target.IsLocked)
            throw new ConflictException("Không thể chuyển nhóm vì hội đồng nguồn hoặc đích đang bị cố định. Vui lòng bỏ cố định có lý do trước.", WorkflowErrorCodes.CouncilPlanLocked);

        ValidateOptionalToken(source.ConcurrencyToken, request.SourceConcurrencyToken);
        ValidateOptionalToken(target.ConcurrencyToken, request.TargetConcurrencyToken);

        var entry = source.Projects.SingleOrDefault(p => p.ProjectId == request.ProjectId)
            ?? throw new NotFoundException("DefenseCouncilProposalProject", request.ProjectId);

        // Pre-check D17 on target council for clear 409 EVALUATOR_ROLE_CONFLICT error
        var targetMemberIds = target.Members.Select(m => m.LecturerUserId).ToArray();
        if (targetMemberIds.Length > 0)
        {
            var coiLect = await db.SupervisorAssignments.AsNoTracking()
                .Where(sa => sa.ProjectId == request.ProjectId && targetMemberIds.Contains(sa.SupervisorProfile.UserId))
                .Select(sa => new { sa.SupervisorProfile.UserId, sa.SupervisorProfile.User.FullName })
                .FirstOrDefaultAsync(ct);
            if (coiLect is not null)
            {
                var role = target.Members.First(m => m.LecturerUserId == coiLect.UserId).RoleCode;
                throw new ConflictException(
                    $"Không thể chuyển đồ án #{request.ProjectId} sang {target.CouncilCode}: {coiLect.FullName} từng/đang hướng dẫn đồ án này và hiện là {role} của {target.CouncilCode} (D17).",
                    WorkflowErrorCodes.EvaluatorRoleConflict);
            }
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var minutes = Math.Clamp(plan.MinutesPerProject, 15, 180);
        var now = Now;

        source.Projects.Remove(entry);
        db.DefenseCouncilProposalProjects.Remove(entry);
        await db.SaveChangesAsync(ct);

        var newOrder = request.TargetSlotOrder.HasValue
            ? Math.Clamp(request.TargetSlotOrder.Value, 1, target.Projects.Count + 1)
            : target.Projects.Count + 1;

        var newEntry = new DefenseCouncilProposalProject
        {
            ProposalId = target.Id,
            ProjectId = request.ProjectId,
            AcademicSemesterId = plan.AcademicSemesterId,
            DefenseRound = plan.DefenseRound,
            SlotOrder = newOrder,
            AssignedBy = ActorId,
            AssignedAt = now
        };
        target.Projects.Add(newEntry);

        var slotBuffer = Math.Max(0, plan.RoomSwitchBufferMinutes);
        RecalculateCouncilSlots(source, minutes, slotBuffer);
        RecalculateCouncilSlots(target, minutes, slotBuffer);

        source.Status = "DRAFT";
        source.UpdatedAt = now;
        source.ConcurrencyToken = Guid.NewGuid();
        target.Status = "DRAFT";
        target.UpdatedAt = now;
        target.ConcurrencyToken = Guid.NewGuid();

        await db.SaveChangesAsync(ct);

        // Validate both councils against H1-H9 (allow empty source council as warning/draft, but block hard H1/H2/H3/H4/H5/H6/H8/H9 on target)
        var allProposals = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .Where(p => p.PlanId == plan.Id).ToListAsync(ct);
        var candidates = await LoadCandidateContextsAsync(plan, ct);
        var validation = await EvaluatePlanValidationAsync(plan, allProposals, candidates, isExportCheck: false, ct);

        var blockingTargetError = validation.Conflicts.FirstOrDefault(c =>
            c.ProposalId == target.Id && c.Severity == "BLOCKING"
            && c.ConstraintCode is "H4_COI_D17" or "H5_MAJOR_COVERAGE" or "H1_LECTURER_OVERLAP" or "H1_LECTURER_BUSY_BLOCK"
                or "H2_ROOM_OVERLAP" or "H2_ROOM_CAPACITY" or "H3_STUDENT_OVERLAP" or "H6_ROOM_SWITCH_BUFFER"
                or "H8_OUTSIDE_WORKING_WINDOW" or "H9_SECOND_DEFENSE_WINDOW" or "H9_SECOND_DEFENSE_MEMBER_COUNT");

        if (blockingTargetError is not null)
        {
            await tx.RollbackAsync(ct);
            var code = blockingTargetError.ConstraintCode == "H4_COI_D17"
                ? WorkflowErrorCodes.EvaluatorRoleConflict
                : WorkflowErrorCodes.ScheduleConflict;
            throw new ConflictException(blockingTargetError.Message, code);
        }

        await MarkPlanDirtyAsync(plan, bumpSourceVersion: false, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PROJECT_MOVED", "DEFENSE_COUNCIL_PLAN", plan.Id,
            new Dictionary<string, object?> { ["projectId"] = request.ProjectId, ["from"] = source.CouncilCode, ["to"] = target.CouncilCode }), ct);

        return await BuildPlanDetailDtoAsync(plan, await GetActorScopeAsync(ct), ct);
    }

    public async Task<CouncilProposalDto> ReplaceOrSwapMemberAsync(long proposalId, ReplaceOrSwapCouncilMemberRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, _) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        if (proposal.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được thay giảng viên hoặc hoán đổi chức danh.", WorkflowErrorCodes.ScopeAccessDenied);
        if (proposal.IsLocked)
            throw new ConflictException("Hội đồng đang bị cố định. Vui lòng bỏ cố định có lý do trước khi sửa.", WorkflowErrorCodes.CouncilPlanLocked);

        ValidateOptionalToken(proposal.ConcurrencyToken, request.ConcurrencyToken);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = Now;

        if (request.SwapWithLecturerUserId.HasValue && request.ReplaceLecturerUserId.HasValue)
        {
            // Atomic role swap between two existing members
            var m1 = proposal.Members.SingleOrDefault(m => m.LecturerUserId == request.ReplaceLecturerUserId.Value)
                ?? throw new NotFoundException("DefenseCouncilProposalMember", request.ReplaceLecturerUserId.Value);
            var m2 = proposal.Members.SingleOrDefault(m => m.LecturerUserId == request.SwapWithLecturerUserId.Value)
                ?? throw new NotFoundException("DefenseCouncilProposalMember", request.SwapWithLecturerUserId.Value);

            (m1.RoleCode, m2.RoleCode) = (m2.RoleCode, m1.RoleCode);
        }
        else if (request.ReplaceLecturerUserId.HasValue && request.NewLecturerUserId.HasValue)
        {
            var oldMember = proposal.Members.SingleOrDefault(m => m.LecturerUserId == request.ReplaceLecturerUserId.Value)
                ?? throw new NotFoundException("DefenseCouncilProposalMember", request.ReplaceLecturerUserId.Value);

            if (proposal.Members.Any(m => m.LecturerUserId == request.NewLecturerUserId.Value && m.Id != oldMember.Id))
                throw new ConflictException("Giảng viên thay thế đã có mặt trong hội đồng này.", WorkflowErrorCodes.ScheduleConflict);

            var newLect = await db.Users.AsNoTracking()
                .Where(u => u.Id == request.NewLecturerUserId.Value && u.Status == "ACTIVE" && u.UserRoleUsers.Any(r => r.Role.Code == AppRoles.Lecturer))
                .Select(u => new { u.Id, u.DepartmentId, u.MajorId })
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Lecturer", request.NewLecturerUserId.Value);

            var projIds = proposal.Projects.Select(p => p.ProjectId).ToArray();
            if (projIds.Length > 0)
            {
                var hasCoi = await db.SupervisorAssignments.AsNoTracking()
                    .AnyAsync(sa => projIds.Contains(sa.ProjectId) && sa.SupervisorProfile.UserId == newLect.Id, ct);
                if (hasCoi)
                    throw new ConflictException("Giảng viên thay thế vi phạm xung đột lợi ích (D17) với đồ án trong hội đồng.", WorkflowErrorCodes.EvaluatorRoleConflict);
            }

            var targetRole = !string.IsNullOrWhiteSpace(request.NewRoleCode)
                ? request.NewRoleCode.Trim().ToUpperInvariant()
                : oldMember.RoleCode;
            if (targetRole is not ("CHAIR" or "SECRETARY" or "MEMBER")) targetRole = "MEMBER";

            proposal.Members.Remove(oldMember);
            db.DefenseCouncilProposalMembers.Remove(oldMember);
            await db.SaveChangesAsync(ct);

            proposal.Members.Add(new DefenseCouncilProposalMember
            {
                ProposalId = proposal.Id,
                LecturerUserId = newLect.Id,
                DepartmentId = newLect.DepartmentId ?? oldMember.DepartmentId,
                MajorId = newLect.MajorId,
                RoleCode = targetRole,
                NominatedBy = ActorId,
                NominatedAt = now
            });
        }
        else if (request.ReplaceLecturerUserId.HasValue && !string.IsNullOrWhiteSpace(request.NewRoleCode))
        {
            var m = proposal.Members.SingleOrDefault(x => x.LecturerUserId == request.ReplaceLecturerUserId.Value)
                ?? throw new NotFoundException("DefenseCouncilProposalMember", request.ReplaceLecturerUserId.Value);
            var role = request.NewRoleCode.Trim().ToUpperInvariant();
            if (role is not ("CHAIR" or "SECRETARY" or "MEMBER"))
                throw new ValidationException(new Dictionary<string, string[]> { ["newRoleCode"] = ["Chức danh chỉ chấp nhận CHAIR, SECRETARY hoặc MEMBER."] });
            m.RoleCode = role;
        }
        else
        {
            throw new ValidationException(new Dictionary<string, string[]> { ["request"] = ["Cần cung cấp thông tin thay giảng viên hoặc hoán đổi chức danh."] });
        }

        proposal.Status = "DRAFT";
        proposal.UpdatedAt = now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        if (proposal.PlanId.HasValue)
        {
            var plan = await LoadPlanTrackedAsync(proposal.PlanId.Value, ct);
            await MarkPlanDirtyAsync(plan, bumpSourceVersion: false, ct);
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<CouncilProposalDto> ReorderCouncilProjectsAsync(long proposalId, ReorderCouncilProjectsRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, _) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        if (proposal.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được đổi thứ tự nhóm trong hội đồng.", WorkflowErrorCodes.ScopeAccessDenied);
        if (proposal.IsLocked)
            throw new ConflictException("Hội đồng đang bị cố định. Vui lòng bỏ cố định có lý do trước khi đổi thứ tự.", WorkflowErrorCodes.CouncilPlanLocked);

        ValidateOptionalToken(proposal.ConcurrencyToken, request.ConcurrencyToken);

        var currentIds = proposal.Projects.Select(p => p.ProjectId).OrderBy(x => x).ToArray();
        var suppliedIds = (request.OrderedProjectIds ?? []).ToArray();
        if (suppliedIds.Length != currentIds.Length || !suppliedIds.OrderBy(x => x).SequenceEqual(currentIds))
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["orderedProjectIds"] = ["Danh sách thứ tự gửi lên phải là hoán vị đầy đủ của tất cả các nhóm trong hội đồng."]
            });
        }

        var minutes = 45;
        DefenseCouncilPlan? plan = null;
        if (proposal.PlanId.HasValue)
        {
            plan = await LoadPlanTrackedAsync(proposal.PlanId.Value, ct);
            minutes = Math.Clamp(plan.MinutesPerProject, 15, 180);
        }

        var map = proposal.Projects.ToDictionary(p => p.ProjectId);
        for (var i = 0; i < suppliedIds.Length; i++)
            map[suppliedIds[i]].SlotOrder = i + 1;

        var slotBuffer = plan is not null ? Math.Max(0, plan.RoomSwitchBufferMinutes) : 15;
        RecalculateCouncilSlots(proposal, minutes, slotBuffer);
        proposal.Status = "DRAFT";
        proposal.UpdatedAt = Now;
        proposal.ConcurrencyToken = Guid.NewGuid();

        if (plan is not null)
            await MarkPlanDirtyAsync(plan, bumpSourceVersion: false, ct);

        await db.SaveChangesAsync(ct);
        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<CouncilProposalDto> ToggleCouncilLockAsync(long proposalId, ToggleCouncilLockRequest request, CancellationToken ct = default)
    {
        var (actorDeptId, _) = await RequireDepartmentStaffScopeAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        if (proposal.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được cố định hoặc bỏ cố định hội đồng.", WorkflowErrorCodes.ScopeAccessDenied);

        ValidateOptionalToken(proposal.ConcurrencyToken, request.ConcurrencyToken);

        if (!request.IsLocked && string.IsNullOrWhiteSpace(request.Reason))
            throw new ValidationException(new Dictionary<string, string[]> { ["reason"] = ["Bắt buộc nhập lý do khi bỏ cố định hội đồng."] });

        var now = Now;
        proposal.IsLocked = request.IsLocked;
        proposal.LockedBy = request.IsLocked ? ActorId : null;
        proposal.LockedAt = request.IsLocked ? now : null;
        proposal.LockReason = request.Reason?.Trim();
        proposal.UpdatedAt = now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, request.IsLocked ? "COUNCIL_LOCKED" : "COUNCIL_UNLOCKED", "DEFENSE_COUNCIL_PROPOSAL", proposal.Id,
            new Dictionary<string, object?> { ["councilCode"] = proposal.CouncilCode, ["reason"] = request.Reason }), ct);

        return (await MapProposalsAsync([proposal], ct))[0];
    }

    private static void RecalculateCouncilSlots(DefenseCouncilProposal proposal, int minutesPerProject, int bufferMinutes)
    {
        var ordered = proposal.Projects.OrderBy(p => p.SlotOrder).ThenBy(p => p.Id).ToList();
        for (var i = 0; i < ordered.Count; i++)
            ordered[i].SlotOrder = i + 1;

        if (!proposal.ScheduledStartAt.HasValue) return;
        var cursor = proposal.ScheduledStartAt.Value;
        for (var i = 0; i < ordered.Count; i++)
        {
            var pr = ordered[i];
            if (i > 0 && bufferMinutes > 0)
                cursor = cursor.AddMinutes(bufferMinutes);
            pr.SlotStartAt = cursor;
            pr.SlotEndAt = cursor.AddMinutes(minutesPerProject);
            cursor = pr.SlotEndAt.Value;
        }
        if (ordered.Count > 0)
            proposal.ScheduledEndAt = cursor;
    }

    // ─── T06: Versioned 3-Sheet Export & Plan Revisions ────────────────────────────────────────

    public async Task<CouncilExportVersionDto> CreatePlanExportAsync(long planId, CreateCouncilExportRequest? request = null, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);

        if (plan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được xuất tệp đề xuất hội đồng.", WorkflowErrorCodes.ScopeAccessDenied);

        // Idempotency replay: return the exact previously created export version
        var idempKey = request?.IdempotencyKey?.Trim();
        if (!string.IsNullOrWhiteSpace(idempKey))
        {
            var replay = plan.ExportVersions.FirstOrDefault(e => string.Equals(e.IdempotencyKey, idempKey, StringComparison.Ordinal));
            if (replay is not null)
            {
                var expName = await db.Users.AsNoTracking().Where(u => u.Id == replay.ExportedBy).Select(u => u.FullName).SingleOrDefaultAsync(ct) ?? $"User #{replay.ExportedBy}";
                return new CouncilExportVersionDto(
                    replay.Id, replay.PlanId, replay.ExportVersion, replay.DefenseRound, replay.FileName,
                    replay.ContentSha256, replay.CouncilCount, replay.ProjectCount, replay.SourceDataVersion,
                    replay.HasPostExportWarning, replay.PostExportWarningNote, replay.ExportedBy, expName, replay.ExportedAt);
            }
        }

        var proposals = await db.DefenseCouncilProposals
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.PlanId == plan.Id)
            .OrderBy(p => p.CouncilCode)
            .ToListAsync(ct);

        if (proposals.Count == 0)
            throw new ConflictException("Kế hoạch chưa có hội đồng nào để xuất đề xuất.", WorkflowErrorCodes.CouncilExportBlocked);

        var candidates = await LoadCandidateContextsAsync(plan, ct);
        var validation = await EvaluatePlanValidationAsync(plan, proposals, candidates, isExportCheck: true, ct);
        if (!validation.CanExport)
        {
            var firstMsg = validation.Conflicts.FirstOrDefault(c => c.Severity == "BLOCKING")?.Message ?? "Phương án còn lỗi chặn.";
            throw new ConflictException($"Không thể xuất Excel đề xuất: {firstMsg}", WorkflowErrorCodes.CouncilExportBlocked);
        }

        var nextExportVer = plan.ExportVersions.Count == 0 ? 1 : plan.ExportVersions.Max(e => e.ExportVersion) + 1;
        var semCode = await db.AcademicSemesters.AsNoTracking().Where(s => s.Id == plan.AcademicSemesterId).Select(s => s.Code).SingleOrDefaultAsync(ct) ?? $"HK{plan.AcademicSemesterId}";
        var deptCode = await db.Departments.AsNoTracking().Where(d => d.Id == plan.LeadDepartmentId).Select(d => d.Code).SingleOrDefaultAsync(ct) ?? $"KHOA{plan.LeadDepartmentId}";
        var proposalDtos = await MapProposalsAsync(proposals, ct);

        var bytes = BuildThreeSheetProposalWorkbook(semCode, deptCode, plan.DefenseRound, plan.VersionNumber, nextExportVer, proposalDtos);
        var sha256 = ComputeSha256Hex(bytes);
        var fileName = $"DeXuat_HoiDong_{semCode}_{deptCode}_{plan.DefenseRound}_v{plan.VersionNumber}.{nextExportVer}.xlsx";
        var snapshotJson = JsonSerializer.Serialize(new { plan.Id, plan.VersionNumber, plan.DefenseRound, plan.SourceDataVersion, Proposals = proposalDtos }, PlanJsonOptions);
        var now = Now;

        var exportEntity = new DefenseCouncilExportVersion
        {
            PlanId = plan.Id,
            AcademicSemesterId = plan.AcademicSemesterId,
            LeadDepartmentId = plan.LeadDepartmentId,
            DefenseRound = plan.DefenseRound,
            ExportVersion = nextExportVer,
            FileName = fileName,
            ContentSha256 = sha256,
            FileContent = bytes,
            SnapshotJson = snapshotJson,
            CouncilCount = proposalDtos.Count,
            ProjectCount = proposalDtos.Sum(p => p.Projects.Count),
            SourceDataVersion = plan.SourceDataVersion,
            HasPostExportWarning = false,
            ExportedBy = ActorId,
            ExportedAt = now,
            IdempotencyKey = idempKey
        };

        db.DefenseCouncilExportVersions.Add(exportEntity);
        plan.Status = "EXPORTED";
        plan.LastValidatedAt = now;
        plan.LastValidatedSourceVersion = plan.SourceDataVersion;
        plan.UpdatedAt = now;
        plan.ConcurrencyToken = Guid.NewGuid();
        foreach (var p in proposals)
        {
            p.Status = "EXPORTED";
            p.UpdatedAt = now;
            p.ConcurrencyToken = Guid.NewGuid();
        }
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PLAN_EXPORTED", "DEFENSE_COUNCIL_EXPORT_VERSION", exportEntity.Id,
            new Dictionary<string, object?> { ["planId"] = plan.Id, ["exportVersion"] = nextExportVer, ["sha256"] = sha256, ["round"] = plan.DefenseRound }), ct);

        var actorName = await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.FullName).SingleOrDefaultAsync(ct) ?? $"User #{ActorId}";
        return new CouncilExportVersionDto(
            exportEntity.Id, exportEntity.PlanId, exportEntity.ExportVersion, exportEntity.DefenseRound,
            exportEntity.FileName, exportEntity.ContentSha256, exportEntity.CouncilCount, exportEntity.ProjectCount,
            exportEntity.SourceDataVersion, exportEntity.HasPostExportWarning, exportEntity.PostExportWarningNote,
            exportEntity.ExportedBy, actorName, exportEntity.ExportedAt);
    }

    public async Task<IReadOnlyList<CouncilExportVersionDto>> ListPlanExportsAsync(long planId, CancellationToken ct = default)
    {
        var actor = await GetActorScopeAsync(ct);
        var plan = await LoadPlanReadOnlyAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actor.OrganizationId, ct);
        await EnsureCanReadPlanAsync(plan, actor, ct);

        var versions = await db.DefenseCouncilExportVersions.AsNoTracking()
            .Where(e => e.AcademicSemesterId == plan.AcademicSemesterId
                && e.LeadDepartmentId == plan.LeadDepartmentId
                && e.DefenseRound == plan.DefenseRound)
            .OrderByDescending(e => e.ExportedAt)
            .ThenByDescending(e => e.ExportVersion)
            .ToListAsync(ct);

        var uids = versions.Select(v => v.ExportedBy).Distinct().ToArray();
        var names = uids.Length == 0 ? [] : await db.Users.AsNoTracking().Where(u => uids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        return versions.Select(e => new CouncilExportVersionDto(
            e.Id, e.PlanId, e.ExportVersion, e.DefenseRound, e.FileName, e.ContentSha256,
            e.CouncilCount, e.ProjectCount, e.SourceDataVersion, e.HasPostExportWarning,
            e.PostExportWarningNote, e.ExportedBy, names.GetValueOrDefault(e.ExportedBy, $"User #{e.ExportedBy}"), e.ExportedAt)).ToArray();
    }

    public async Task<CouncilExportFileResult> DownloadPlanExportAsync(long planId, long exportVersionId, CancellationToken ct = default)
    {
        var actor = await GetActorScopeAsync(ct);
        var plan = await LoadPlanReadOnlyAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actor.OrganizationId, ct);
        await EnsureCanReadPlanAsync(plan, actor, ct);

        var ev = await db.DefenseCouncilExportVersions.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == exportVersionId
                && e.AcademicSemesterId == plan.AcademicSemesterId
                && e.LeadDepartmentId == plan.LeadDepartmentId
                && e.DefenseRound == plan.DefenseRound, ct)
            ?? throw new NotFoundException("DefenseCouncilExportVersion", exportVersionId);

        var expName = await db.Users.AsNoTracking().Where(u => u.Id == ev.ExportedBy).Select(u => u.FullName).SingleOrDefaultAsync(ct) ?? $"User #{ev.ExportedBy}";
        var meta = new CouncilExportVersionDto(
            ev.Id, ev.PlanId, ev.ExportVersion, ev.DefenseRound, ev.FileName, ev.ContentSha256,
            ev.CouncilCount, ev.ProjectCount, ev.SourceDataVersion, ev.HasPostExportWarning,
            ev.PostExportWarningNote, ev.ExportedBy, expName, ev.ExportedAt);

        return new CouncilExportFileResult(ev.FileName, ev.FileContent, meta);
    }

    public async Task<CouncilPlanDetailDto> CreatePlanRevisionAsync(long planId, CreatePlanRevisionRequest? request = null, CancellationToken ct = default)
    {
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var oldPlan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(oldPlan.AcademicSemesterId, actorOrgId, ct);

        if (oldPlan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được mở phiên bản điều chỉnh kế hoạch.", WorkflowErrorCodes.ScopeAccessDenied);

        var oldProposals = await db.DefenseCouncilProposals.AsNoTracking()
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.PlanId == oldPlan.Id)
            .ToListAsync(ct);

        var now = Now;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        oldPlan.IsActive = false;
        oldPlan.UpdatedAt = now;
        oldPlan.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        var newPlan = new DefenseCouncilPlan
        {
            AcademicSemesterId = oldPlan.AcademicSemesterId,
            LeadDepartmentId = oldPlan.LeadDepartmentId,
            DefenseRound = oldPlan.DefenseRound,
            VersionNumber = oldPlan.VersionNumber + 1,
            IsActive = true,
            Status = "DRAFT",
            MinutesPerProject = oldPlan.MinutesPerProject,
            RoomSwitchBufferMinutes = oldPlan.RoomSwitchBufferMinutes,
            AllowEarlyDraft = oldPlan.AllowEarlyDraft,
            WorkingWindowsJson = oldPlan.WorkingWindowsJson,
            SourceDataVersion = oldPlan.SourceDataVersion + 1,
            CreatedBy = ActorId,
            CreatedAt = now,
            UpdatedAt = now,
            ConcurrencyToken = Guid.NewGuid()
        };
        db.DefenseCouncilPlans.Add(newPlan);
        await db.SaveChangesAsync(ct);

        foreach (var n in oldPlan.Nominations.Where(x => x.Status != "WITHDRAWN"))
        {
            db.DefenseCouncilPlanNominations.Add(new DefenseCouncilPlanNomination
            {
                PlanId = newPlan.Id,
                LecturerUserId = n.LecturerUserId,
                DepartmentId = n.DepartmentId,
                MajorId = n.MajorId,
                AllowedRolesCsv = n.AllowedRolesCsv,
                MaxCouncils = n.MaxCouncils,
                Status = n.Status,
                NominatedBy = n.NominatedBy,
                NominatedAt = n.NominatedAt,
                UpdatedAt = now
            });
        }

        foreach (var r in oldPlan.PlanRooms)
        {
            db.DefenseCouncilPlanRooms.Add(new DefenseCouncilPlanRoom
            {
                PlanId = newPlan.Id,
                RoomId = r.RoomId,
                AddedBy = ActorId,
                AddedAt = now
            });
        }

        // Move active working proposals to new revision (preserving locked flags; export snapshot stays immutable in DefenseCouncilExportVersions)
        var trackedOldProposals = await db.DefenseCouncilProposals.Where(p => p.PlanId == oldPlan.Id).ToListAsync(ct);
        foreach (var p in trackedOldProposals)
        {
            p.PlanId = newPlan.Id;
            p.Status = "DRAFT";
            p.UpdatedAt = now;
            p.ConcurrencyToken = Guid.NewGuid();
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PLAN_REVISION_CREATED", "DEFENSE_COUNCIL_PLAN", newPlan.Id,
            new Dictionary<string, object?> { ["fromPlanId"] = oldPlan.Id, ["versionNumber"] = newPlan.VersionNumber, ["reason"] = request?.Reason }), ct);

        return await BuildPlanDetailDtoAsync(await LoadPlanTrackedAsync(newPlan.Id, ct), await GetActorScopeAsync(ct), ct);
    }

    internal static byte[] BuildThreeSheetProposalWorkbook(
        string semesterCode,
        string departmentCode,
        string defenseRound,
        int planVersion,
        int exportVersion,
        IReadOnlyList<CouncilProposalDto> proposals)
    {
        using var wb = new XLWorkbook();
        var versionLabel = $"v{planVersion}.{exportVersion}";
        var notice = $"ĐỀ XUẤT HỘI ĐỒNG BẢO VỆ (GỬI TRƯỜNG) — Học kỳ: {semesterCode} | Khoa: {departmentCode} | Đợt: {defenseRound} | Phiên bản: {versionLabel} | Múi giờ: Việt Nam (UTC+7)";

        // Sheet 1: HoiDong_ThanhVien
        var s1 = wb.Worksheets.Add("HoiDong_ThanhVien");
        s1.Cell(1, 1).Value = notice;
        var s1Headers = new[] { "Mã HĐ", "Tên HĐ", "Kỳ", "Đợt", "Khoa", "Phiên bản", "Ngày (UTC+7)", "Giờ (UTC+7)", "Phòng", "Mã GV", "Họ tên GV", "Vai trò", "Ngành" };
        for (var c = 0; c < s1Headers.Length; c++) s1.Cell(2, c + 1).Value = s1Headers[c];
        var r1 = 3;
        foreach (var p in proposals.OrderBy(x => x.CouncilCode, StringComparer.OrdinalIgnoreCase))
        {
            var vnDate = p.ScheduledStartAt.HasValue ? p.ScheduledStartAt.Value.AddHours(7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            var vnTime = p.ScheduledStartAt.HasValue && p.ScheduledEndAt.HasValue
                ? $"{p.ScheduledStartAt.Value.AddHours(7):HH:mm}-{p.ScheduledEndAt.Value.AddHours(7):HH:mm}"
                : "";
            foreach (var m in p.Members.OrderBy(x => x.RoleCode == "CHAIR" ? 0 : x.RoleCode == "SECRETARY" ? 1 : 2).ThenBy(x => x.LecturerUserId))
            {
                s1.Cell(r1, 1).Value = p.CouncilCode;
                s1.Cell(r1, 2).Value = p.Name;
                s1.Cell(r1, 3).Value = semesterCode;
                s1.Cell(r1, 4).Value = defenseRound;
                s1.Cell(r1, 5).Value = departmentCode;
                s1.Cell(r1, 6).Value = versionLabel;
                s1.Cell(r1, 7).Value = vnDate;
                s1.Cell(r1, 8).Value = vnTime;
                s1.Cell(r1, 9).Value = p.RoomCode ?? "";
                s1.Cell(r1, 10).Value = m.LecturerCode ?? $"GV{m.LecturerUserId:00}";
                s1.Cell(r1, 11).Value = m.FullName;
                s1.Cell(r1, 12).Value = m.RoleCode;
                s1.Cell(r1, 13).Value = m.MajorCode ?? "";
                r1++;
            }
        }

        // Sheet 2: Lich_TheoNhom
        var s2 = wb.Worksheets.Add("Lich_TheoNhom");
        s2.Cell(1, 1).Value = notice;
        var s2Headers = new[] { "Mã HĐ", "Phòng", "Thứ tự", "Mã nhóm", "Mã đồ án", "Tên đồ án", "Ngành", "Ngày (UTC+7)", "Bắt đầu (UTC+7)", "Kết thúc (UTC+7)" };
        for (var c = 0; c < s2Headers.Length; c++) s2.Cell(2, c + 1).Value = s2Headers[c];
        var r2 = 3;
        foreach (var p in proposals.OrderBy(x => x.CouncilCode, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var pr in p.Projects.OrderBy(x => x.SlotOrder))
            {
                var startVn = pr.SlotStartAt?.AddHours(7);
                var endVn = pr.SlotEndAt?.AddHours(7);
                s2.Cell(r2, 1).Value = p.CouncilCode;
                s2.Cell(r2, 2).Value = p.RoomCode ?? "";
                s2.Cell(r2, 3).Value = pr.SlotOrder;
                s2.Cell(r2, 4).Value = pr.TeamCode ?? pr.ProjectCode;
                s2.Cell(r2, 5).Value = pr.ProjectCode;
                s2.Cell(r2, 6).Value = pr.ProjectTitle;
                s2.Cell(r2, 7).Value = pr.ProjectMode ?? "";
                s2.Cell(r2, 8).Value = startVn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
                s2.Cell(r2, 9).Value = startVn?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
                s2.Cell(r2, 10).Value = endVn?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
                r2++;
            }
        }

        // Sheet 3: Lich_CaNhan_GV
        var s3 = wb.Worksheets.Add("Lich_CaNhan_GV");
        s3.Cell(1, 1).Value = notice;
        var s3Headers = new[] { "Mã GV", "Họ tên GV", "Vai trò", "Mã HĐ", "Phòng", "Ngày (UTC+7)", "Bắt đầu (UTC+7)", "Kết thúc (UTC+7)" };
        for (var c = 0; c < s3Headers.Length; c++) s3.Cell(2, c + 1).Value = s3Headers[c];
        var r3 = 3;
        var flatLecturers = proposals
            .SelectMany(p => p.Members.Select(m => new
            {
                Code = m.LecturerCode ?? $"GV{m.LecturerUserId:00}",
                m.FullName,
                m.RoleCode,
                p.CouncilCode,
                Room = p.RoomCode ?? "",
                p.ScheduledStartAt,
                p.ScheduledEndAt
            }))
            .OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ScheduledStartAt ?? DateTime.MaxValue);

        foreach (var item in flatLecturers)
        {
            var startVn = item.ScheduledStartAt?.AddHours(7);
            var endVn = item.ScheduledEndAt?.AddHours(7);
            s3.Cell(r3, 1).Value = item.Code;
            s3.Cell(r3, 2).Value = item.FullName;
            s3.Cell(r3, 3).Value = item.RoleCode;
            s3.Cell(r3, 4).Value = item.CouncilCode;
            s3.Cell(r3, 5).Value = item.Room;
            s3.Cell(r3, 6).Value = startVn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            s3.Cell(r3, 7).Value = startVn?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
            s3.Cell(r3, 8).Value = endVn?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
            r3++;
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
