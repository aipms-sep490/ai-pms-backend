using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.V52;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.V52;

public sealed partial class V52CouncilProposalService
{
    internal sealed record ExternalLecturerInterval(long LecturerUserId, DateTime Start, DateTime End, string? RoomKey, string SourceLabel);
    internal sealed record ExternalRoomInterval(string RoomKey, DateTime Start, DateTime End, string SourceLabel);
    internal sealed record ExternalStudentInterval(long StudentUserId, DateTime Start, DateTime End, string SourceLabel);

    internal sealed record OrgScheduleContext(
        Dictionary<long, List<ExternalLecturerInterval>> ExternalLecturerIntervals,
        Dictionary<string, List<ExternalRoomInterval>> ExternalRoomIntervals,
        Dictionary<long, List<ExternalStudentInterval>> ExternalStudentIntervals,
        Dictionary<long, List<LecturerAvailabilityBlock>> BusyBlocksByLecturer,
        Dictionary<long, Room> RoomsById,
        Dictionary<string, Room> RoomsByCode,
        Dictionary<long, HashSet<long>> SupervisorsByProject,
        Dictionary<long, long[]> StudentsByProject,
        Dictionary<long, string> MajorCodeById);

    internal async Task<OrgScheduleContext> LoadOrgScheduleContextAsync(
        long semesterId,
        HashSet<long> excludedProposalIds,
        CancellationToken ct)
    {
        var semOrgId = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.Id == semesterId)
            .Select(s => s.OrganizationId)
            .SingleOrDefaultAsync(ct);

        var orgSemesterIds = await db.AcademicSemesters.AsNoTracking()
            .Where(s => s.OrganizationId == semOrgId)
            .Select(s => s.Id)
            .ToArrayAsync(ct);

        // Other councils across the ENTIRE organization (other departments / other rounds)
        var otherProposals = await db.DefenseCouncilProposals.AsNoTracking()
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => orgSemesterIds.Contains(p.AcademicSemesterId) && !excludedProposalIds.Contains(p.Id))
            .ToListAsync(ct);

        var otherProjectIds = otherProposals.SelectMany(p => p.Projects.Select(pr => pr.ProjectId)).Distinct().ToArray();
        var otherTeamIdsByProj = otherProjectIds.Length == 0
            ? []
            : await db.Projects.AsNoTracking()
                .Where(p => otherProjectIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.TeamId, ct);
        var otherTeamIds = otherTeamIdsByProj.Values.Distinct().ToArray();
        var otherMembersByTeam = otherTeamIds.Length == 0
            ? []
            : (await db.TeamMembers.AsNoTracking()
                .Where(tm => otherTeamIds.Contains(tm.TeamId) && tm.LeftAt == null)
                .Select(tm => new { tm.TeamId, tm.UserId })
                .ToListAsync(ct))
                .GroupBy(x => x.TeamId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).Distinct().ToArray());

        var extLect = new Dictionary<long, List<ExternalLecturerInterval>>();
        var extRoom = new Dictionary<string, List<ExternalRoomInterval>>(StringComparer.OrdinalIgnoreCase);
        var extStud = new Dictionary<long, List<ExternalStudentInterval>>();

        foreach (var op in otherProposals)
        {
            if (!op.ScheduledStartAt.HasValue || !op.ScheduledEndAt.HasValue) continue;
            var rk = RoomKey(op.RoomId, op.RoomCode);
            var label = $"Hội đồng khác ({op.CouncilCode})";
            foreach (var m in op.Members)
            {
                if (!extLect.TryGetValue(m.LecturerUserId, out var list)) extLect[m.LecturerUserId] = list = [];
                list.Add(new ExternalLecturerInterval(m.LecturerUserId, op.ScheduledStartAt.Value, op.ScheduledEndAt.Value, rk, label));
            }
            if (rk is not null)
            {
                if (!extRoom.TryGetValue(rk, out var rlist)) extRoom[rk] = rlist = [];
                rlist.Add(new ExternalRoomInterval(rk, op.ScheduledStartAt.Value, op.ScheduledEndAt.Value, label));
            }
            foreach (var pr in op.Projects)
            {
                var pStart = pr.SlotStartAt ?? op.ScheduledStartAt.Value;
                var pEnd = pr.SlotEndAt ?? op.ScheduledEndAt.Value;
                if (otherTeamIdsByProj.TryGetValue(pr.ProjectId, out var tid) && otherMembersByTeam.TryGetValue(tid, out var sids))
                {
                    foreach (var sid in sids)
                    {
                        if (!extStud.TryGetValue(sid, out var slist)) extStud[sid] = slist = [];
                        slist.Add(new ExternalStudentInterval(sid, pStart, pEnd, label));
                    }
                }
            }
        }

        // Confirmed (PUBLISHED) stage review sessions across the organization
        var publishedReviews = await db.ProjectGateReviewSessions.AsNoTracking()
            .Where(s => s.Status == "PUBLISHED")
            .ToListAsync(ct);

        if (publishedReviews.Count > 0)
        {
            var gateIds = publishedReviews.Select(r => r.GateInstanceId).Distinct().ToArray();
            var gateProjectMap = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => gateIds.Contains(g.Id))
                .Select(g => new { g.Id, g.ProjectId })
                .ToDictionaryAsync(g => g.Id, g => g.ProjectId, ct);

            var gateReviewers = await db.GateReviewerAssignments.AsNoTracking()
                .Where(gr => gateIds.Contains(gr.GateInstanceId) && gr.RevokedAt == null && gr.Status != "REVOKED")
                .Select(gr => new { gr.GateInstanceId, gr.ReviewerId })
                .ToListAsync(ct);
            var reviewersByGate = gateReviewers
                .GroupBy(x => x.GateInstanceId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.ReviewerId).Distinct().ToArray());

            foreach (var rev in publishedReviews)
            {
                var rk = RoomKey(rev.RoomId, rev.RoomCode);
                var label = $"Phiên review chặng #{rev.GateInstanceId}";
                if (rk is not null)
                {
                    if (!extRoom.TryGetValue(rk, out var rlist)) extRoom[rk] = rlist = [];
                    rlist.Add(new ExternalRoomInterval(rk, rev.ScheduledStartAt, rev.ScheduledEndAt, label));
                }
                if (reviewersByGate.TryGetValue(rev.GateInstanceId, out var revs))
                {
                    foreach (var uid in revs)
                    {
                        if (!extLect.TryGetValue(uid, out var llist)) extLect[uid] = llist = [];
                        llist.Add(new ExternalLecturerInterval(uid, rev.ScheduledStartAt, rev.ScheduledEndAt, rk, label));
                    }
                }
            }
        }

        // Busy blocks for this semester
        var busyBlocks = (await db.LecturerAvailabilityBlocks.AsNoTracking()
            .Where(b => b.AcademicSemesterId == semesterId)
            .ToListAsync(ct))
            .GroupBy(b => b.LecturerUserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Rooms catalog
        var allRooms = await db.Set<Room>().AsNoTracking().ToListAsync(ct);
        var roomsById = allRooms.ToDictionary(r => r.Id);
        var roomsByCode = allRooms
            .GroupBy(r => r.Code.Trim().ToUpperInvariant())
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Supervisors & students for all projects in this semester
        var semProjects = await db.Projects.AsNoTracking()
            .Where(p => p.Team.AcademicSemesterId == semesterId)
            .Select(p => new { p.Id, p.TeamId })
            .ToListAsync(ct);
        var semProjIds = semProjects.Select(p => p.Id).ToArray();
        var semTeamIds = semProjects.Select(p => p.TeamId).Distinct().ToArray();

        var supervisorsByProject = semProjIds.Length == 0
            ? []
            : (await db.SupervisorAssignments.AsNoTracking()
                .Where(sa => semProjIds.Contains(sa.ProjectId))
                .Select(sa => new { sa.ProjectId, sa.SupervisorProfile.UserId })
                .ToListAsync(ct))
                .GroupBy(x => x.ProjectId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).ToHashSet());

        var membersBySemTeam = semTeamIds.Length == 0
            ? []
            : (await db.TeamMembers.AsNoTracking()
                .Where(tm => semTeamIds.Contains(tm.TeamId) && tm.LeftAt == null)
                .Select(tm => new { tm.TeamId, tm.UserId })
                .ToListAsync(ct))
                .GroupBy(x => x.TeamId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).Distinct().ToArray());

        var studentsByProject = semProjects.ToDictionary(
            p => p.Id,
            p => membersBySemTeam.GetValueOrDefault(p.TeamId, []));

        var majorCodeById = await db.Majors.AsNoTracking()
            .ToDictionaryAsync(m => m.Id, m => m.Code.Trim().ToUpperInvariant(), ct);

        return new OrgScheduleContext(
            extLect, extRoom, extStud, busyBlocks, roomsById, roomsByCode,
            supervisorsByProject, studentsByProject, majorCodeById);
    }

    public async Task<CouncilPlanValidationResultDto> ValidatePlanAsync(long planId, CancellationToken ct = default)
    {
        var actor = await GetActorScopeAsync(ct);
        var plan = await LoadPlanTrackedAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actor.OrganizationId, ct);
        await EnsureCanReadPlanAsync(plan, actor, ct);

        var proposals = await db.DefenseCouncilProposals
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.PlanId == plan.Id)
            .OrderBy(p => p.CouncilCode)
            .ToListAsync(ct);

        var candidates = await LoadCandidateContextsAsync(plan, ct);
        var result = await EvaluatePlanValidationAsync(plan, proposals, candidates, isExportCheck: false, ct);

        // Update statuses on proposals and plan if actor is Lead Dept staff and plan is not EXPORTED
        if (actor.IsStaff && actor.DepartmentId == plan.LeadDepartmentId && plan.Status != "EXPORTED")
        {
            var conflictProposalIds = result.Conflicts
                .Where(c => c.Severity == "BLOCKING" && c.ProposalId > 0)
                .Select(c => c.ProposalId)
                .ToHashSet();

            foreach (var p in proposals)
            {
                p.Status = conflictProposalIds.Contains(p.Id) ? "HAS_CONFLICTS" : "CONFLICT_FREE";
                p.UpdatedAt = Now;
            }

            plan.Status = result.OverallStatus;
            plan.LastValidatedAt = Now;
            plan.LastValidatedSourceVersion = plan.SourceDataVersion;
            plan.UpdatedAt = Now;
            plan.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
        }

        return result;
    }

    internal async Task<CouncilPlanValidationResultDto> EvaluatePlanValidationAsync(
        DefenseCouncilPlan plan,
        IReadOnlyList<DefenseCouncilProposal> proposals,
        IReadOnlyList<CandidateContext> candidates,
        bool isExportCheck,
        CancellationToken ct)
    {
        var proposalIds = proposals.Select(p => p.Id).ToHashSet();
        var orgCtx = await LoadOrgScheduleContextAsync(plan.AcademicSemesterId, proposalIds, ct);
        var candidateByProject = candidates.ToDictionary(c => c.ProjectId);
        var windows = ParseWorkingWindows(plan.WorkingWindowsJson);
        var planRoomIds = plan.PlanRooms.Select(r => r.RoomId).ToHashSet();
        var minutesPerProject = Math.Clamp(plan.MinutesPerProject, 15, 180);
        var bufferMinutes = Math.Clamp(plan.RoomSwitchBufferMinutes, 15, 120);

        var conflicts = new List<CouncilConflictItemDto>();
        var lectTimeline = new Dictionary<long, List<(long ProposalId, string CouncilCode, DateTime Start, DateTime End, string? RoomKey)>>();
        var roomTimeline = new Dictionary<string, List<(long ProposalId, string CouncilCode, DateTime Start, DateTime End)>>(StringComparer.OrdinalIgnoreCase);
        var studentTimeline = new Dictionary<long, List<(long ProposalId, string CouncilCode, long ProjectId, DateTime Start, DateTime End)>>();
        var projectAssignmentsCount = new Dictionary<long, int>();

        foreach (var p in proposals.OrderBy(x => x.ScheduledStartAt ?? DateTime.MaxValue).ThenBy(x => x.CouncilCode))
        {
            var orderedProjects = p.Projects.OrderBy(x => x.SlotOrder).ThenBy(x => x.Id).ToList();

            // H7: Empty council check
            if (orderedProjects.Count == 0)
            {
                conflicts.Add(new("H7_EMPTY_COUNCIL", p.Id, p.CouncilCode,
                    $"Hội đồng {p.CouncilCode} chưa có nhóm đồ án nào.",
                    $"Gán nhóm đủ điều kiện vào {p.CouncilCode} hoặc gỡ hội đồng rỗng trước khi xuất.",
                    "COUNCIL", p.Id, "BLOCKING"));
            }

            // H5: Member count (3-5), unique users, exact 1 CHAIR + 1 SECRETARY
            var distinctMembers = p.Members.Select(m => m.LecturerUserId).Distinct().Count();
            if (p.Members.Count is < 3 or > 5 || distinctMembers != p.Members.Count)
            {
                conflicts.Add(new("H5_MEMBER_COUNT", p.Id, p.CouncilCode,
                    $"Hội đồng {p.CouncilCode} hiện có {p.Members.Count} thành viên ({distinctMembers} người khác nhau); yêu cầu 3–5 thành viên khác nhau.",
                    "Điều chỉnh danh sách thành viên để đạt 3–5 giảng viên khác nhau.",
                    "COUNCIL", p.Id, "BLOCKING"));
            }

            var chairCount = p.Members.Count(m => string.Equals(m.RoleCode, "CHAIR", StringComparison.OrdinalIgnoreCase));
            var secretaryCount = p.Members.Count(m => string.Equals(m.RoleCode, "SECRETARY", StringComparison.OrdinalIgnoreCase));
            if (chairCount != 1 || secretaryCount != 1)
            {
                conflicts.Add(new("H5_ROLE_STRUCTURE", p.Id, p.CouncilCode,
                    $"Hội đồng {p.CouncilCode} phải có đúng 1 Chủ tịch (hiện {chairCount}) và đúng 1 Thư ký (hiện {secretaryCount}), còn lại là Ủy viên.",
                    "Phân công đúng 1 Chủ tịch (CHAIR) và 1 Thư ký (SECRETARY) cho hội đồng.",
                    "COUNCIL", p.Id, "BLOCKING"));
            }

            // H2: Room validity, plan membership, capacity
            Room? resolvedRoom = null;
            if (p.RoomId.HasValue && orgCtx.RoomsById.TryGetValue(p.RoomId.Value, out var byId))
                resolvedRoom = byId;
            else if (!string.IsNullOrWhiteSpace(p.RoomCode) && orgCtx.RoomsByCode.TryGetValue(p.RoomCode.Trim().ToUpperInvariant(), out var byCode))
                resolvedRoom = byCode;

            var rk = resolvedRoom is not null ? $"ID:{resolvedRoom.Id}" : RoomKey(p.RoomId, p.RoomCode);
            if (resolvedRoom is null)
            {
                if (isExportCheck || p.RoomId.HasValue || !string.IsNullOrWhiteSpace(p.RoomCode))
                {
                    conflicts.Add(new("H2_ROOM_UNRESOLVED", p.Id, p.CouncilCode,
                        $"Hội đồng {p.CouncilCode} chưa gắn phòng hợp lệ từ danh mục phòng chuẩn.",
                        "Chọn phòng ACTIVE thuộc danh sách kế hoạch cho hội đồng.",
                        "ROOM", p.RoomId ?? p.Id, "BLOCKING"));
                }
            }
            else
            {
                if (!string.Equals(resolvedRoom.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    conflicts.Add(new("H2_ROOM_INACTIVE", p.Id, p.CouncilCode,
                        $"Phòng {resolvedRoom.Code} của hội đồng {p.CouncilCode} không ở trạng thái ACTIVE ({resolvedRoom.Status}).",
                        "Đổi sang phòng đang ACTIVE trong kế hoạch.",
                        "ROOM", resolvedRoom.Id, "BLOCKING"));
                }

                if (planRoomIds.Count > 0 && !planRoomIds.Contains(resolvedRoom.Id))
                {
                    conflicts.Add(new("H2_ROOM_NOT_IN_PLAN", p.Id, p.CouncilCode,
                        $"Phòng {resolvedRoom.Code} của hội đồng {p.CouncilCode} không nằm trong danh sách phòng dự kiến của kế hoạch.",
                        "Thêm phòng vào kế hoạch hoặc đổi sang phòng đã chọn trong kế hoạch.",
                        "ROOM", resolvedRoom.Id, "BLOCKING"));
                }

                var maxTeamSize = orderedProjects.Count == 0
                    ? 0
                    : orderedProjects.Max(pr => orgCtx.StudentsByProject.GetValueOrDefault(pr.ProjectId, []).Length);
                var requiredCapacity = p.Members.Count + maxTeamSize;
                if (resolvedRoom.Capacity < requiredCapacity)
                {
                    conflicts.Add(new("H2_ROOM_CAPACITY", p.Id, p.CouncilCode,
                        $"Phòng {resolvedRoom.Code} (sức chứa {resolvedRoom.Capacity}) không đủ chỗ cho hội đồng {p.CouncilCode} (cần ít nhất {requiredCapacity} chỗ: {p.Members.Count} GV + {maxTeamSize} SV).",
                        "Đổi sang phòng có sức chứa lớn hơn.",
                        "ROOM", resolvedRoom.Id, "BLOCKING"));
                }
            }

            // H8: Schedule window & slot order continuity
            if (!p.ScheduledStartAt.HasValue || !p.ScheduledEndAt.HasValue || p.ScheduledStartAt.Value >= p.ScheduledEndAt.Value)
            {
                conflicts.Add(new("H8_MISSING_SCHEDULE", p.Id, p.CouncilCode,
                    $"Hội đồng {p.CouncilCode} chưa có khung giờ bắt đầu/kết thúc hợp lệ.",
                    "Cập nhật khung giờ hợp lệ hoặc chạy Tự động đề xuất.",
                    "COUNCIL", p.Id, "BLOCKING"));
            }
            else
            {
                var pStart = p.ScheduledStartAt.Value;
                var pEnd = p.ScheduledEndAt.Value;

                if (windows.Count > 0 && !IsInsideWorkingWindows(pStart, pEnd, windows))
                {
                    conflicts.Add(new("H8_OUTSIDE_WORKING_WINDOW", p.Id, p.CouncilCode,
                        $"Khung giờ {FormatVn(pStart)}–{FormatVn(pEnd)} (UTC+7) của hội đồng {p.CouncilCode} nằm ngoài ca làm việc hoặc đè giờ nghỉ của kế hoạch.",
                        "Dời hội đồng vào khung giờ làm việc cho phép trong kế hoạch.",
                        "COUNCIL", p.Id, "BLOCKING"));
                }

                // H2: Room overlap (internal + org-wide)
                if (rk is not null)
                {
                    if (orgCtx.ExternalRoomIntervals.TryGetValue(rk, out var extR))
                    {
                        foreach (var er in extR.Where(x => x.Start < pEnd && x.End > pStart))
                        {
                            conflicts.Add(new("H2_ROOM_OVERLAP", p.Id, p.CouncilCode,
                                $"Phòng {resolvedRoom?.Code ?? p.RoomCode} bị trùng lịch với {er.SourceLabel}.",
                                "Đổi phòng khác hoặc dời khung giờ hội đồng.",
                                "ROOM", resolvedRoom?.Id ?? p.Id, "BLOCKING"));
                        }
                    }

                    if (!roomTimeline.TryGetValue(rk, out var rList)) roomTimeline[rk] = rList = [];
                    foreach (var ex in rList.Where(x => x.Start < pEnd && x.End > pStart))
                    {
                        conflicts.Add(new("H2_ROOM_OVERLAP", p.Id, p.CouncilCode,
                            $"Trùng phòng {resolvedRoom?.Code ?? p.RoomCode ?? $"#{p.RoomId}"} giữa {p.CouncilCode} và {ex.CouncilCode}.",
                            $"Đổi phòng khác cho {p.CouncilCode} hoặc dời sau {FormatVn(ex.End)} (UTC+7).",
                            "ROOM", resolvedRoom?.Id ?? p.Id, "BLOCKING"));
                    }
                    rList.Add((p.Id, p.CouncilCode, pStart, pEnd));
                }

                // H1 & H6: Lecturer conflicts (busy blocks + org-wide councils/reviews + same-plan councils + 15-min room switch buffer)
                foreach (var m in p.Members)
                {
                    if (orgCtx.BusyBlocksByLecturer.TryGetValue(m.LecturerUserId, out var blocks))
                    {
                        foreach (var b in blocks.Where(b => b.StartAt < pEnd && b.EndAt > pStart))
                        {
                            conflicts.Add(new("H1_LECTURER_BUSY_BLOCK", p.Id, p.CouncilCode,
                                $"GV #{m.LecturerUserId} đã đăng ký lịch bận ({FormatVn(b.StartAt)}–{FormatVn(b.EndAt)} UTC+7) trùng với hội đồng {p.CouncilCode}.",
                                $"Dời giờ hội đồng {p.CouncilCode} hoặc thay thế GV #{m.LecturerUserId}.",
                                "LECTURER", m.LecturerUserId, "BLOCKING"));
                        }
                    }

                    if (orgCtx.ExternalLecturerIntervals.TryGetValue(m.LecturerUserId, out var extL))
                    {
                        foreach (var el in extL)
                        {
                            if (el.Start < pEnd && el.End > pStart)
                            {
                                conflicts.Add(new("H1_LECTURER_OVERLAP", p.Id, p.CouncilCode,
                                    $"GV #{m.LecturerUserId} bị trùng giờ giữa {p.CouncilCode} và {el.SourceLabel}.",
                                    $"Dời {p.CouncilCode} hoặc thay GV #{m.LecturerUserId}.",
                                    "LECTURER", m.LecturerUserId, "BLOCKING"));
                            }
                            else if (!string.Equals(el.RoomKey, rk, StringComparison.OrdinalIgnoreCase))
                            {
                                var gap = pStart >= el.End ? (pStart - el.End).TotalMinutes : (el.Start - pEnd).TotalMinutes;
                                if (gap < bufferMinutes)
                                {
                                    conflicts.Add(new("H6_ROOM_SWITCH_BUFFER", p.Id, p.CouncilCode,
                                        $"GV #{m.LecturerUserId} đổi phòng giữa {el.SourceLabel} và {p.CouncilCode} nhưng khoảng đệm ({gap:0.#} phút) < {bufferMinutes} phút.",
                                        $"Tăng khoảng cách giữa 2 phiên lên tối thiểu {bufferMinutes} phút hoặc xếp cùng phòng.",
                                        "LECTURER", m.LecturerUserId, "BLOCKING"));
                                }
                            }
                        }
                    }

                    if (!lectTimeline.TryGetValue(m.LecturerUserId, out var lList)) lectTimeline[m.LecturerUserId] = lList = [];
                    foreach (var ex in lList)
                    {
                        if (ex.Start < pEnd && ex.End > pStart)
                        {
                            conflicts.Add(new("H1_LECTURER_OVERLAP", p.Id, p.CouncilCode,
                                $"GV #{m.LecturerUserId} bị trùng giờ giữa {ex.CouncilCode} và {p.CouncilCode}.",
                                $"Dời {p.CouncilCode} sau {FormatVn(ex.End.AddMinutes(bufferMinutes))} (UTC+7) hoặc thay GV #{m.LecturerUserId}.",
                                "LECTURER", m.LecturerUserId, "BLOCKING"));
                        }
                        else if (!string.Equals(ex.RoomKey, rk, StringComparison.OrdinalIgnoreCase))
                        {
                            var gap = pStart >= ex.End ? (pStart - ex.End).TotalMinutes : (ex.Start - pEnd).TotalMinutes;
                            if (gap < bufferMinutes)
                            {
                                conflicts.Add(new("H6_ROOM_SWITCH_BUFFER", p.Id, p.CouncilCode,
                                    $"GV #{m.LecturerUserId} đổi phòng giữa {ex.CouncilCode} và {p.CouncilCode} nhưng khoảng đệm ({gap:0.#} phút) < {bufferMinutes} phút.",
                                    $"Xếp {p.CouncilCode} cùng phòng với {ex.CouncilCode} hoặc tăng khoảng cách tối thiểu {bufferMinutes} phút.",
                                    "LECTURER", m.LecturerUserId, "BLOCKING"));
                            }
                        }
                    }
                    lList.Add((p.Id, p.CouncilCode, pStart, pEnd, rk));
                }

                // Per-project checks: H3 (Students), H4 (D17), H5 (Major coverage), H7 (Eligibility/Duplicate), H8 (Slot order & overflow), H9 (2nd defense)
                var memberDeptIds = p.Members.Select(m => m.DepartmentId).ToHashSet();
                var memberMajorIds = p.Members.Where(m => m.MajorId.HasValue).Select(m => m.MajorId!.Value).ToHashSet();
                var cursor = pStart;

                for (var idx = 0; idx < orderedProjects.Count; idx++)
                {
                    var pr = orderedProjects[idx];
                    projectAssignmentsCount[pr.ProjectId] = projectAssignmentsCount.GetValueOrDefault(pr.ProjectId) + 1;

                    if (pr.SlotOrder != idx + 1)
                    {
                        conflicts.Add(new("H8_SLOT_ORDER_DISCONTINUOUS", p.Id, p.CouncilCode,
                            $"Thứ tự nhóm trong hội đồng {p.CouncilCode} không liên tục từ 1 (đồ án #{pr.ProjectId} có thứ tự {pr.SlotOrder}).",
                            "Sắp xếp lại thứ tự nhóm liên tục từ 1.",
                            "PROJECT", pr.ProjectId, "BLOCKING"));
                    }

                    var slotStart = pr.SlotStartAt ?? cursor;
                    var slotEnd = pr.SlotEndAt ?? slotStart.AddMinutes(minutesPerProject);
                    cursor = slotEnd.AddMinutes(bufferMinutes);

                    if (slotStart < pStart || slotEnd > pEnd)
                    {
                        conflicts.Add(new("H8_SLOT_OVERFLOW", p.Id, p.CouncilCode,
                            $"Ca bảo vệ của đồ án #{pr.ProjectId} ({FormatVn(slotStart)}–{FormatVn(slotEnd)} UTC+7) vượt khung giờ hội đồng {p.CouncilCode}.",
                            $"Kéo dài giờ kết thúc hội đồng {p.CouncilCode} đến ít nhất {FormatVn(slotEnd)} (UTC+7) hoặc chuyển bớt nhóm.",
                            "PROJECT", pr.ProjectId, "BLOCKING"));
                    }

                    if (windows.Count > 0 && !IsInsideWorkingWindows(slotStart, slotEnd, windows))
                    {
                        conflicts.Add(new("H8_OUTSIDE_WORKING_WINDOW", p.Id, p.CouncilCode,
                            $"Ca bảo vệ của đồ án #{pr.ProjectId} nằm ngoài ca làm việc hoặc chạm giờ nghỉ.",
                            "Dời khung giờ hội đồng vào ca làm việc hợp lệ.",
                            "PROJECT", pr.ProjectId, "BLOCKING"));
                    }

                    // H3: Student time conflict (org-wide + same plan)
                    foreach (var sid in orgCtx.StudentsByProject.GetValueOrDefault(pr.ProjectId, []))
                    {
                        if (orgCtx.ExternalStudentIntervals.TryGetValue(sid, out var extS))
                        {
                            foreach (var es in extS.Where(x => x.Start < slotEnd && x.End > slotStart))
                            {
                                conflicts.Add(new("H3_STUDENT_OVERLAP", p.Id, p.CouncilCode,
                                    $"Sinh viên #{sid} của đồ án #{pr.ProjectId} bị trùng lịch bảo vệ với {es.SourceLabel}.",
                                    "Đổi thứ tự nhóm hoặc dời khung giờ hội đồng.",
                                    "STUDENT", sid, "BLOCKING"));
                            }
                        }

                        if (!studentTimeline.TryGetValue(sid, out var sList)) studentTimeline[sid] = sList = [];
                        foreach (var ex in sList.Where(x => x.Start < slotEnd && x.End > slotStart))
                        {
                            conflicts.Add(new("H3_STUDENT_OVERLAP", p.Id, p.CouncilCode,
                                $"Sinh viên #{sid} bị trùng lịch bảo vệ giữa đồ án #{ex.ProjectId} ({ex.CouncilCode}) và đồ án #{pr.ProjectId} ({p.CouncilCode}).",
                                "Đổi ca hoặc thứ tự bảo vệ để sinh viên không trùng giờ.",
                                "STUDENT", sid, "BLOCKING"));
                        }
                        sList.Add((p.Id, p.CouncilCode, pr.ProjectId, slotStart, slotEnd));
                    }

                    // H4: D17 COI (current + former PRIMARY / DISCIPLINE_MENTOR)
                    if (orgCtx.SupervisorsByProject.TryGetValue(pr.ProjectId, out var sups))
                    {
                        foreach (var m in p.Members.Where(m => sups.Contains(m.LecturerUserId)))
                        {
                            conflicts.Add(new("H4_COI_D17", p.Id, p.CouncilCode,
                                $"GV #{m.LecturerUserId} từng hoặc đang hướng dẫn/cố vấn đồ án #{pr.ProjectId} (vi phạm D17).",
                                $"Chuyển đồ án #{pr.ProjectId} sang hội đồng khác hoặc thay GV #{m.LecturerUserId}.",
                                "PROJECT", pr.ProjectId, "BLOCKING"));
                        }
                    }

                    // Candidate eligibility, H5 major coverage, H9 second defense
                    if (candidateByProject.TryGetValue(pr.ProjectId, out var cand))
                    {
                        if (cand.Bucket is "EXCLUDED" or "PENDING")
                        {
                            conflicts.Add(new("H7_PROJECT_NOT_ELIGIBLE", p.Id, p.CouncilCode,
                                $"Đồ án {cand.ProjectCode} không đủ điều kiện bảo vệ ({cand.Bucket}): {cand.Reason}",
                                $"Gỡ đồ án {cand.ProjectCode} khỏi hội đồng {p.CouncilCode} hoặc hoàn tất điều kiện trước.",
                                "PROJECT", pr.ProjectId, "BLOCKING"));
                        }
                        else if (cand.Bucket == "EARLY_DRAFT" && isExportCheck)
                        {
                            conflicts.Add(new("H7_EARLY_DRAFT_BLOCKS_EXPORT", p.Id, p.CouncilCode,
                                $"Đồ án {cand.ProjectCode} đang ở chế độ Nháp sớm (ACTIVE), chặn xuất Excel đề xuất.",
                                $"Chờ đồ án {cand.ProjectCode} hoàn tất FINAL_SUBMISSION hoặc gỡ khỏi lịch trước khi xuất.",
                                "PROJECT", pr.ProjectId, "BLOCKING"));
                        }

                        // H5: Major/Department coverage for IT_ONLY, MKT_ONLY, IT_MKT
                        var missingDepts = cand.DepartmentIds.Where(d => !memberDeptIds.Contains(d)).ToArray();
                        var missingMajors = cand.MajorIds.Length > 0 && memberMajorIds.Count > 0
                            ? cand.MajorIds.Where(mid => !memberMajorIds.Contains(mid)).ToArray()
                            : [];

                        if (missingDepts.Length > 0)
                        {
                            conflicts.Add(new("H5_MAJOR_COVERAGE", p.Id, p.CouncilCode,
                                $"Hội đồng {p.CouncilCode} thiếu giảng viên đại diện Khoa/ngành cho đồ án {cand.ProjectCode} ({cand.ProjectMode}).",
                                "Bổ sung giảng viên đại diện đủ các Khoa/ngành của đồ án vào hội đồng.",
                                "COUNCIL", p.Id, "BLOCKING"));
                        }
                        else if (missingMajors.Length > 0 && cand.ProjectMode == "IT_MKT")
                        {
                            conflicts.Add(new("H5_MAJOR_COVERAGE", p.Id, p.CouncilCode,
                                $"Đồ án liên ngành {cand.ProjectCode} cần giảng viên có chuyên ngành xác minh phủ cả 2 ngành ({string.Join(", ", cand.MajorCodes)}).",
                                "Bổ sung giảng viên có chuyên ngành phù hợp vào hội đồng.",
                                "COUNCIL", p.Id, "BLOCKING"));
                        }

                        // H9: Second defense rules (1-month VN calendar window + first council member count)
                        if (plan.DefenseRound == "SECOND_DEFENSE")
                        {
                            var reg = cand.SecondDefense;
                            if (reg is null || reg.RegistrationStatus != "CONFIRMED"
                                || !reg.FirstDefenseActualDate.HasValue
                                || !reg.FirstCouncilMemberCount.HasValue
                                || string.IsNullOrWhiteSpace(reg.SchoolReferenceCode))
                            {
                                conflicts.Add(new("H9_SECOND_DEFENSE_INCOMPLETE", p.Id, p.CouncilCode,
                                    $"Đồ án {cand.ProjectCode} thiếu căn cứ đợt 2 (đăng ký xác nhận, mốc bảo vệ thực tế lần 1, số thành viên lần 1 hoặc văn bản Trường).",
                                    "Bổ sung đầy đủ hồ sơ đăng ký đợt 2 trước khi kiểm tra/xuất.",
                                    "PROJECT", pr.ProjectId, "BLOCKING"));
                            }
                            else
                            {
                                if (p.Members.Count != reg.FirstCouncilMemberCount.Value)
                                {
                                    conflicts.Add(new("H9_SECOND_DEFENSE_MEMBER_COUNT", p.Id, p.CouncilCode,
                                        $"Hội đồng đợt 2 ({p.CouncilCode}) có {p.Members.Count} thành viên, khác số thành viên lần đầu ({reg.FirstCouncilMemberCount.Value}) của đồ án {cand.ProjectCode}.",
                                        $"Điều chỉnh số thành viên hội đồng {p.CouncilCode} bằng đúng {reg.FirstCouncilMemberCount.Value} người.",
                                        "COUNCIL", p.Id, "BLOCKING"));
                                }

                                var proposedVnDate = DateOnly.FromDateTime(slotStart.AddHours(7));
                                var oneMonthDeadline = reg.FirstDefenseActualDate.Value.AddMonths(1);
                                var effectiveDeadline = reg.SchoolDeadlineDate.HasValue && reg.SchoolDeadlineDate.Value < oneMonthDeadline
                                    ? reg.SchoolDeadlineDate.Value
                                    : oneMonthDeadline;

                                if (proposedVnDate <= reg.FirstDefenseActualDate.Value || proposedVnDate > effectiveDeadline)
                                {
                                    conflicts.Add(new("H9_SECOND_DEFENSE_WINDOW", p.Id, p.CouncilCode,
                                        $"Ngày bảo vệ đợt 2 ({proposedVnDate:yyyy-MM-dd}) của đồ án {cand.ProjectCode} nằm ngoài cửa sổ hợp lệ (sau {reg.FirstDefenseActualDate.Value:yyyy-MM-dd} đến hết {effectiveDeadline:yyyy-MM-dd} theo giờ VN).",
                                        $"Dời lịch hội đồng {p.CouncilCode} vào khoảng từ {reg.FirstDefenseActualDate.Value.AddDays(1):yyyy-MM-dd} đến {effectiveDeadline:yyyy-MM-dd}.",
                                        "PROJECT", pr.ProjectId, "BLOCKING"));
                                }
                            }
                        }
                    }
                    else
                    {
                        conflicts.Add(new("H7_PROJECT_OUT_OF_SCOPE", p.Id, p.CouncilCode,
                            $"Đồ án #{pr.ProjectId} không thuộc phạm vi Khoa Chủ trì/học kỳ của kế hoạch.",
                            $"Gỡ đồ án #{pr.ProjectId} khỏi hội đồng {p.CouncilCode}.",
                            "PROJECT", pr.ProjectId, "BLOCKING"));
                    }
                }
            }
        }

        // H7: Duplicate project in same plan/round
        foreach (var kv in projectAssignmentsCount.Where(x => x.Value > 1))
        {
            conflicts.Add(new("H7_DUPLICATE_PROJECT", 0, "PLAN",
                $"Đồ án #{kv.Key} đang xuất hiện {kv.Value} lần trong cùng đợt bảo vệ.",
                "Giữ lại duy nhất 1 phân công cho đồ án này.",
                "PROJECT", kv.Key, "BLOCKING"));
        }

        // H7: Mandatory coverage check
        var scheduledSet = projectAssignmentsCount.Keys.ToHashSet();
        var coverage = await BuildCoverageAsync(plan, candidates, scheduledSet, ct);
        foreach (var unscheduled in candidates.Where(c => c.Bucket == "MANDATORY" && !scheduledSet.Contains(c.ProjectId)))
        {
            conflicts.Add(new("H7_UNSCHEDULED_MANDATORY_PROJECT", 0, "PLAN",
                $"Nhóm bắt buộc {unscheduled.ProjectCode} chưa được xếp vào hội đồng nào.",
                "Chạy Tự động đề xuất hoặc gán thủ công nhóm này vào một hội đồng hợp lệ.",
                "PROJECT", unscheduled.ProjectId, "BLOCKING"));
        }

        var hasBlocking = conflicts.Any(c => c.Severity == "BLOCKING");
        var overall = hasBlocking ? "HAS_CONFLICTS" : "CONFLICT_FREE";
        var canExport = !hasBlocking && proposals.Count > 0 && coverage.EarlyDraftScheduled == 0;

        return new CouncilPlanValidationResultDto(
            plan.Id,
            overall,
            canExport,
            plan.SourceDataVersion,
            Now,
            coverage,
            conflicts);
    }

    internal static bool IsInsideWorkingWindows(DateTime startUtc, DateTime endUtc, IReadOnlyList<WorkingWindowDto> windows)
    {
        if (windows.Count == 0) return true;
        var startVn = startUtc.AddHours(7);
        var endVn = endUtc.AddHours(7);
        if (startVn.Date != endVn.Date) return false;

        var dateStr = startVn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sTime = TimeOnly.FromDateTime(startVn);
        var eTime = TimeOnly.FromDateTime(endVn);

        foreach (var w in windows)
        {
            if (!string.Equals(w.Date, dateStr, StringComparison.Ordinal)) continue;
            if (!TimeOnly.TryParse(w.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ws)) continue;
            if (!TimeOnly.TryParse(w.EndTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var we)) continue;
            if (sTime < ws || eTime > we) continue;

            if (!string.IsNullOrWhiteSpace(w.BreakStart) && !string.IsNullOrWhiteSpace(w.BreakEnd)
                && TimeOnly.TryParse(w.BreakStart, CultureInfo.InvariantCulture, DateTimeStyles.None, out var bs)
                && TimeOnly.TryParse(w.BreakEnd, CultureInfo.InvariantCulture, DateTimeStyles.None, out var be))
            {
                if (sTime < be && eTime > bs) continue; // overlaps break
            }
            return true;
        }
        return false;
    }
}
