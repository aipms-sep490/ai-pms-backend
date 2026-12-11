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
using AIPMS.Application.Features.V52;
using AIPMS.Application.Features.V52.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.V52;

public sealed class V52CouncilProposalService(
    AipmsDbContext db,
    ICurrentUser current,
    IAuditTrail audit,
    TimeProvider clock) : IV52CouncilProposalService
{
    private long ActorId => current.IsAuthenticated && current.UserId is long id ? id : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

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

        return new LecturerAvailabilityBlockDto(block.Id, block.LecturerUserId, block.AcademicSemesterId, block.StartAt, block.EndAt, block.Reason);
    }

    public async Task DeleteMyAvailabilityAsync(long blockId, CancellationToken ct = default)
    {
        var block = await db.LecturerAvailabilityBlocks.SingleOrDefaultAsync(b => b.Id == blockId && b.LecturerUserId == ActorId, ct)
            ?? throw new NotFoundException("LecturerAvailabilityBlock", blockId);
        db.LecturerAvailabilityBlocks.Remove(block);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<CouncilProposalDto>> ListProposalsAsync(long semesterId, string? defenseRound = null, CancellationToken ct = default)
    {
        var q = db.DefenseCouncilProposals.AsNoTracking()
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.AcademicSemesterId == semesterId);

        if (!string.IsNullOrWhiteSpace(defenseRound))
            q = q.Where(p => p.DefenseRound == defenseRound.Trim().ToUpperInvariant());

        var rows = await q.OrderBy(p => p.CouncilCode).ToListAsync(ct);
        return await MapProposalsAsync(rows, ct);
    }

    public async Task<CouncilProposalDto> CreateProposalAsync(CreateCouncilProposalRequest request, CancellationToken ct = default)
    {
        var actorDeptId = await RequireDepartmentStaffDeptIdAsync(ct);
        if (string.IsNullOrWhiteSpace(request.CouncilCode) || string.IsNullOrWhiteSpace(request.Name))
            throw new ValidationException(new Dictionary<string, string[]> { ["councilCode"] = ["CouncilCode and Name are required."] });

        var round = request.DefenseRound?.Trim().ToUpperInvariant() is "SECOND_DEFENSE" ? "SECOND_DEFENSE" : "MAIN";
        var now = Now;
        var row = new DefenseCouncilProposal
        {
            AcademicSemesterId = request.AcademicSemesterId,
            LeadDepartmentId = actorDeptId,
            CouncilCode = request.CouncilCode.Trim().ToUpperInvariant(),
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
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(new AuditEntry(ActorId, "COUNCIL_PROPOSAL_CREATED", "DEFENSE_COUNCIL_PROPOSAL", row.Id,
            new Dictionary<string, object?> { ["councilCode"] = row.CouncilCode, ["round"] = round }), ct);

        return (await MapProposalsAsync([row], ct))[0];
    }

    public async Task<CouncilProposalDto> NominateMemberAsync(long proposalId, NominateCouncilMemberRequest request, CancellationToken ct = default)
    {
        var actorDeptId = await RequireDepartmentStaffDeptIdAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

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

        var roleCode = request.RoleCode?.Trim().ToUpperInvariant() is "CHAIR" or "SECRETARY" ? request.RoleCode.Trim().ToUpperInvariant() : "MEMBER";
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

    public async Task<CouncilProposalDto> AssignProjectAsync(long proposalId, AssignCouncilProjectRequest request, CancellationToken ct = default)
    {
        var actorDeptId = await RequireDepartmentStaffDeptIdAsync(ct);
        var proposal = await db.DefenseCouncilProposals.Include(p => p.Members).Include(p => p.Projects)
            .SingleOrDefaultAsync(p => p.Id == proposalId, ct)
            ?? throw new NotFoundException("DefenseCouncilProposal", proposalId);

        if (proposal.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Only the lead department can assign projects to this council proposal.", WorkflowErrorCodes.ScopeAccessDenied);

        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == request.ProjectId, ct)
            ?? throw new NotFoundException("Project", request.ProjectId);

        if (string.Equals(project.DefenseEligibility, "NOT_ELIGIBLE", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("Projects marked NOT_ELIGIBLE cannot be assigned to a defense council.", WorkflowErrorCodes.DefenseNotEligible);

        // H4 / D17 COI check against all council members
        var memberIds = proposal.Members.Select(m => m.LecturerUserId).ToArray();
        if (memberIds.Length > 0)
        {
            var hasCoi = await db.SupervisorAssignments.AsNoTracking()
                .AnyAsync(sa => sa.ProjectId == project.Id && memberIds.Contains(sa.SupervisorProfile.UserId), ct);
            if (hasCoi)
                throw new ConflictException("A council member is a current/former supervisor or mentor of this project (D17).", WorkflowErrorCodes.EvaluatorRoleConflict);
        }

        if (proposal.Projects.Any(p => p.ProjectId == project.Id))
            throw new ConflictException("Project is already assigned to this council proposal.");

        proposal.Projects.Add(new DefenseCouncilProposalProject
        {
            ProposalId = proposal.Id,
            ProjectId = project.Id,
            SlotOrder = Math.Max(1, request.SlotOrder),
            AssignedBy = ActorId,
            AssignedAt = Now
        });
        proposal.UpdatedAt = Now;
        proposal.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);

        return (await MapProposalsAsync([proposal], ct))[0];
    }

    public async Task<AutoSolveCouncilsResultDto> AutoSolveAsync(AutoSolveCouncilsRequest request, CancellationToken ct = default)
    {
        await RequireDepartmentStaffDeptIdAsync(ct);
        var round = request.DefenseRound?.Trim().ToUpperInvariant() is "SECOND_DEFENSE" ? "SECOND_DEFENSE" : "MAIN";
        var minutesPerProject = Math.Clamp(request.MinutesPerProject, 20, 120);
        var bufferMinutes = Math.Clamp(request.RoomSwitchBufferMinutes, 15, 60);

        var proposals = await db.DefenseCouncilProposals
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.AcademicSemesterId == request.AcademicSemesterId && p.DefenseRound == round)
            .OrderBy(p => p.ScheduledStartAt ?? DateTime.MaxValue)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);

        var allMemberIds = proposals.SelectMany(p => p.Members.Select(m => m.LecturerUserId)).Distinct().ToArray();
        var busyBlocks = await db.LecturerAvailabilityBlocks.AsNoTracking()
            .Where(b => b.AcademicSemesterId == request.AcademicSemesterId && allMemberIds.Contains(b.LecturerUserId))
            .ToListAsync(ct);

        var allProjectIds = proposals.SelectMany(p => p.Projects.Select(pr => pr.ProjectId)).Distinct().ToArray();
        var supervisorMap = (await db.SupervisorAssignments.AsNoTracking()
            .Where(sa => allProjectIds.Contains(sa.ProjectId))
            .Select(sa => new { sa.ProjectId, UserId = sa.SupervisorProfile.UserId })
            .ToListAsync(ct))
            .GroupBy(x => x.ProjectId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).ToHashSet());

        var projectEligibility = await db.Projects.AsNoTracking()
            .Where(p => allProjectIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.DefenseEligibility, ct);

        var conflicts = new List<CouncilConflictItemDto>();
        var lecturerTimeline = new Dictionary<long, List<(long ProposalId, string CouncilCode, DateTime Start, DateTime End, long? RoomId)>>();
        var roomTimeline = new Dictionary<long, List<(long ProposalId, string CouncilCode, DateTime Start, DateTime End)>>();
        var totalScheduledProjects = 0;

        foreach (var p in proposals)
        {
            var proposalHasConflict = false;
            var orderedProjects = p.Projects.OrderBy(x => x.SlotOrder).ThenBy(x => x.Id).ToList();

            // H5: 3-5 council members
            if (p.Members.Count is < 3 or > 5)
            {
                conflicts.Add(new("H5_MEMBER_COUNT", p.Id, p.CouncilCode, $"Hội đồng {p.CouncilCode} hiện có {p.Members.Count} thành viên (yêu cầu 3–5 thành viên)."));
                proposalHasConflict = true;
            }

            // Compute project slots inside proposal window
            var cursor = p.ScheduledStartAt ?? Now.Date.AddDays(1).AddHours(1);
            foreach (var pr in orderedProjects)
            {
                if (projectEligibility.GetValueOrDefault(pr.ProjectId) == "NOT_ELIGIBLE")
                {
                    conflicts.Add(new("DEFENSE_NOT_ELIGIBLE", p.Id, p.CouncilCode, $"Đồ án #{pr.ProjectId} ở trạng thái NOT_ELIGIBLE."));
                    proposalHasConflict = true;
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
                            conflicts.Add(new("H4_COI_D17", p.Id, p.CouncilCode, $"GV #{m.LecturerUserId} xung đột lợi ích (D17) với đồ án #{pr.ProjectId}."));
                            proposalHasConflict = true;
                        }
                    }
                }
            }

            var pStart = p.ScheduledStartAt ?? (orderedProjects.FirstOrDefault()?.SlotStartAt ?? cursor);
            var pEnd = p.ScheduledEndAt ?? (orderedProjects.LastOrDefault()?.SlotEndAt ?? cursor.AddMinutes(minutesPerProject));
            p.ScheduledStartAt = pStart;
            p.ScheduledEndAt = pEnd;

            // H2: Room overlap
            if (p.RoomId.HasValue)
            {
                if (!roomTimeline.TryGetValue(p.RoomId.Value, out var rList)) roomTimeline[p.RoomId.Value] = rList = [];
                foreach (var existing in rList)
                {
                    if (existing.Start < pEnd && existing.End > pStart)
                    {
                        conflicts.Add(new("H2_ROOM_OVERLAP", p.Id, p.CouncilCode, $"Trùng phòng #{p.RoomId} với hội đồng {existing.CouncilCode}."));
                        proposalHasConflict = true;
                    }
                }
                rList.Add((p.Id, p.CouncilCode, pStart, pEnd));
            }

            // H1 & H6: Lecturer overlap, busy blocks, and >= 15 min room-switch buffer
            foreach (var m in p.Members)
            {
                if (busyBlocks.Any(b => b.LecturerUserId == m.LecturerUserId && b.StartAt < pEnd && b.EndAt > pStart))
                {
                    conflicts.Add(new("H1_LECTURER_BUSY_BLOCK", p.Id, p.CouncilCode, $"GV #{m.LecturerUserId} đã đăng ký lịch bận trong khung giờ hội đồng {p.CouncilCode}."));
                    proposalHasConflict = true;
                }

                if (!lecturerTimeline.TryGetValue(m.LecturerUserId, out var lList)) lecturerTimeline[m.LecturerUserId] = lList = [];
                foreach (var existing in lList)
                {
                    if (existing.Start < pEnd && existing.End > pStart)
                    {
                        conflicts.Add(new("H1_LECTURER_OVERLAP", p.Id, p.CouncilCode, $"GV #{m.LecturerUserId} bị trùng giờ giữa {existing.CouncilCode} và {p.CouncilCode}."));
                        proposalHasConflict = true;
                    }
                    else if (existing.RoomId != p.RoomId)
                    {
                        var gap = pStart >= existing.End ? (pStart - existing.End).TotalMinutes : (existing.Start - pEnd).TotalMinutes;
                        if (gap < bufferMinutes)
                        {
                            conflicts.Add(new("H6_ROOM_SWITCH_BUFFER", p.Id, p.CouncilCode, $"GV #{m.LecturerUserId} đổi phòng giữa {existing.CouncilCode} và {p.CouncilCode} nhưng khoảng đệm < {bufferMinutes} phút."));
                            proposalHasConflict = true;
                        }
                    }
                }
                lList.Add((p.Id, p.CouncilCode, pStart, pEnd, p.RoomId));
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
        await RequireDepartmentStaffDeptIdAsync(ct);
        var proposals = await ListProposalsAsync(semesterId, null, ct);

        using var wb = new XLWorkbook();

        // Sheet 1: Hội đồng & Thành viên
        var s1 = wb.Worksheets.Add("HoiDong_ThanhVien");
        s1.Cell(1, 1).Value = "Mã Hội đồng";
        s1.Cell(1, 2).Value = "Tên Hội đồng";
        s1.Cell(1, 3).Value = "Đợt";
        s1.Cell(1, 4).Value = "Phòng";
        s1.Cell(1, 5).Value = "Bắt đầu (UTC)";
        s1.Cell(1, 6).Value = "Kết thúc (UTC)";
        s1.Cell(1, 7).Value = "Vai trò";
        s1.Cell(1, 8).Value = "Giảng viên";
        s1.Cell(1, 9).Value = "Trạng thái";
        int r1 = 2;
        foreach (var p in proposals)
        {
            foreach (var m in p.Members)
            {
                s1.Cell(r1, 1).Value = p.CouncilCode;
                s1.Cell(r1, 2).Value = p.Name;
                s1.Cell(r1, 3).Value = p.DefenseRound;
                s1.Cell(r1, 4).Value = p.RoomCode ?? "";
                s1.Cell(r1, 5).Value = p.ScheduledStartAt?.ToString("yyyy-MM-dd HH:mm") ?? "";
                s1.Cell(r1, 6).Value = p.ScheduledEndAt?.ToString("yyyy-MM-dd HH:mm") ?? "";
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
        s2.Cell(1, 6).Value = "Bắt đầu (UTC)";
        s2.Cell(1, 7).Value = "Kết thúc (UTC)";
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
                s2.Cell(r2, 6).Value = pr.SlotStartAt?.ToString("yyyy-MM-dd HH:mm") ?? "";
                s2.Cell(r2, 7).Value = pr.SlotEndAt?.ToString("yyyy-MM-dd HH:mm") ?? "";
                r2++;
            }
        }

        // Sheet 3: Lịch cá nhân từng GV chứng minh 0 trùng
        var s3 = wb.Worksheets.Add("Lich_CaNhan_GV");
        s3.Cell(1, 1).Value = "Giảng viên";
        s3.Cell(1, 2).Value = "Mã Hội đồng";
        s3.Cell(1, 3).Value = "Vai trò";
        s3.Cell(1, 4).Value = "Phòng";
        s3.Cell(1, 5).Value = "Bắt đầu (UTC)";
        s3.Cell(1, 6).Value = "Kết thúc (UTC)";
        int r3 = 2;
        var flatLecturers = proposals.SelectMany(p => p.Members.Select(m => new { m.FullName, m.LecturerUserId, p.CouncilCode, m.RoleCode, p.RoomCode, p.ScheduledStartAt, p.ScheduledEndAt }))
            .OrderBy(x => x.FullName).ThenBy(x => x.ScheduledStartAt);
        foreach (var item in flatLecturers)
        {
            s3.Cell(r3, 1).Value = item.FullName;
            s3.Cell(r3, 2).Value = item.CouncilCode;
            s3.Cell(r3, 3).Value = item.RoleCode;
            s3.Cell(r3, 4).Value = item.RoomCode ?? "";
            s3.Cell(r3, 5).Value = item.ScheduledStartAt?.ToString("yyyy-MM-dd HH:mm") ?? "";
            s3.Cell(r3, 6).Value = item.ScheduledEndAt?.ToString("yyyy-MM-dd HH:mm") ?? "";
            r3++;
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private async Task<long> RequireDepartmentStaffDeptIdAsync(CancellationToken ct)
    {
        if (!current.Roles.Contains(AppRoles.DepartmentStaff))
            throw new ForbiddenException("Only department staff can manage defense council proposals.", WorkflowErrorCodes.ScopeAccessDenied);
        return await db.Users.AsNoTracking().Where(u => u.Id == ActorId).Select(u => u.DepartmentId).SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException("Department scope is required.", WorkflowErrorCodes.ScopeAccessDenied);
    }

    private async Task<IReadOnlyList<CouncilProposalDto>> MapProposalsAsync(IReadOnlyList<DefenseCouncilProposal> rows, CancellationToken ct)
    {
        var userIds = rows.SelectMany(r => r.Members.Select(m => m.LecturerUserId)).Distinct().ToArray();
        var projectIds = rows.SelectMany(r => r.Projects.Select(p => p.ProjectId)).Distinct().ToArray();

        var userNames = userIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var projInfos = projectIds.Length == 0
            ? new Dictionary<long, (string Code, string Title)>()
            : await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => (p.Code, p.Title), ct);

        return rows.Select(r => new CouncilProposalDto(
            r.Id, r.AcademicSemesterId, r.LeadDepartmentId, r.CouncilCode, r.Name, r.DefenseRound,
            r.ScheduledStartAt, r.ScheduledEndAt, r.RoomId, r.RoomCode, r.Status, r.ConcurrencyToken.ToString("N"),
            r.Members.Select(m => new CouncilProposalMemberDto(m.Id, m.LecturerUserId,
                userNames.GetValueOrDefault(m.LecturerUserId, $"GV #{m.LecturerUserId}"), m.DepartmentId, m.MajorId, m.RoleCode)).ToArray(),
            r.Projects.OrderBy(p => p.SlotOrder).Select(p =>
            {
                var info = projInfos.GetValueOrDefault(p.ProjectId, ($"PRJ#{p.ProjectId}", ""));
                return new CouncilProposalProjectDto(p.Id, p.ProjectId, info.Item1, info.Item2, p.SlotOrder, p.SlotStartAt, p.SlotEndAt);
            }).ToArray())).ToArray();
    }
}
