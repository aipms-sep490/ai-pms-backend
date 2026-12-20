using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.Models;
using AIPMS.Application.Features.Evaluations.Services;
using AIPMS.Application.Features.PeerEvaluations;
using AIPMS.Application.Features.PeerEvaluations.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class PeerEvaluationService(AipmsDbContext db, IEvaluationDraftRepository transactions,
    ICurrentUser current, IAuditTrail audit, TimeProvider clock, IOptions<PeerEvaluationSettings> settings) : IPeerEvaluationService
{
    private long Actor => current.IsAuthenticated && current.UserId.HasValue ? current.UserId.Value : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private sealed record Access(EvaluationProject Project, bool Student, bool IsLeader, long? PrimaryId, long? MentorMajorId, bool Lead, long? StaffDepartment);
    private static ValidationException Invalid(string message) => new(new Dictionary<string, string[]> { ["peerEvaluation"] = [message] });
    private static void Paging(int page, int size)
    { if (page is < 1 or > 100000 || size is < 1 or > 100) throw Invalid("page 1..100000 and pageSize 1..100 required."); }
    private static void Token(Guid expected, string? value)
    { if (!Guid.TryParse(value, out var parsed) || parsed != expected) throw new ConflictException("Reload the changed peer version.", WorkflowErrorCodes.StaleConcurrencyToken); }

    private async Task<Access> Scope(long projectId, CancellationToken ct)
    {
        if (!settings.Value.Enabled) throw new NotFoundException("PeerEvaluationFeature", projectId, WorkflowErrorCodes.FeatureDisabled);
        var actor = await transactions.GetActorAsync(Actor, ct) ?? throw new ForbiddenException();
        var project = await transactions.GetProjectAsync(projectId, ct) ?? throw new NotFoundException("Project", projectId);

        var studentRow = await db.TeamMembers.AsNoTracking()
            .Where(m => m.Team.Project != null && m.Team.Project.Id == projectId
                && m.UserId == Actor && m.LeftAt == null && m.User.Status == "ACTIVE"
                && m.User.UserRoleUsers.Any(r => r.Role.Code == "STUDENT"))
            .Select(m => new { m.IsLeader })
            .SingleOrDefaultAsync(ct);

        var primary = actor.IsLecturer ? await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.AssignedAt <= Now
                && a.IsPrimary && a.AssignmentType == "PRIMARY" && a.SupervisorProfile.UserId == Actor)
            .Select(a => (long?)a.Id).SingleOrDefaultAsync(ct) : null;

        var mentorMajor = actor.IsLecturer ? await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.AssignedAt <= Now
                && !a.IsPrimary && (a.AssignmentType == "DISCIPLINE_MENTOR" || a.AssignmentType == "MENTOR")
                && a.SupervisorProfile.UserId == Actor && a.MajorId != null)
            .Select(a => a.MajorId).FirstOrDefaultAsync(ct) : null;

        var staff = AcademicAuthority.HasScope(actor, project);
        if (studentRow is null && !primary.HasValue && !mentorMajor.HasValue && !staff)
            throw new ForbiddenException("Peer evaluations require membership, supervisor/mentor assignment or frozen department scope.");
        if (!project.ActiveScope || project.ScopeProvenance != "FROZEN_REGISTRATION_SNAPSHOT")
            throw new ConflictException("Peer evaluations require frozen academic scope.", "ACADEMIC_SCOPE_UNKNOWN");
        return new(project, studentRow is not null, studentRow?.IsLeader ?? false, primary, mentorMajor, AcademicAuthority.IsLead(actor, project), staff ? actor.DepartmentId : null);
    }

    private static bool Writable(Access access) => access.Project.Status is "ACTIVE" or "FINAL_SUBMISSION";
    private static void Manage(Access access)
    {
        if (!access.PrimaryId.HasValue) throw new ForbiddenException("Only the current Primary supervisor may manage peer rounds.");
        if (!Writable(access)) throw new ConflictException("The project is read-only.", "PEER_PROJECT_READ_ONLY");
    }

    private async Task<PeerRound> Find(long projectId, long roundId, CancellationToken ct) =>
        await db.Set<PeerRound>().Include(r => r.Members).SingleOrDefaultAsync(r => r.ProjectId == projectId && r.Id == roundId, ct)
            ?? throw new NotFoundException("PeerRound", roundId);

    private async Task<string[]> Reasons(PeerRound round, Access access, CancellationToken ct)
    {
        var reasons = new List<string>();
        if (!Writable(access)) reasons.Add("PEER_PROJECT_READ_ONLY");
        if (round.Status != "OPEN" || Now < round.OpensAt || Now >= round.ClosesAt) reasons.Add("PEER_ROUND_NOT_OPEN");

        // Anti-deadlock valve #2: ignore waived members (e.g. withdrawn students) when checking active roster
        var roster = await WorkingAgreementGuard.Roster(db, round.ProjectId, ct);
        var activeCaptured = round.Members.Where(m => !m.IsWaived)
            .Select(m => new WorkingAgreementGuard.RosterMember(m.UserId, m.TeamMemberId, m.MembershipJoinedAt, m.MembershipGeneration))
            .OrderBy(m => m.UserId).ToArray();
        if (!activeCaptured.SequenceEqual(roster)) reasons.Add("PEER_ROSTER_CHANGED");
        return reasons.ToArray();
    }

    private async Task SendGuard(PeerRound round, Access access, CancellationToken ct)
    {
        if (!access.Student || !round.Members.Any(m => m.UserId == Actor && !m.IsWaived)) throw new ForbiddenException();
        var reasons = await Reasons(round, access, ct);
        if (reasons.Length > 0) throw new ConflictException(string.Join(", ", reasons), reasons[0]);
    }

    private PeerRoundDto Map(PeerRound row, Access access, string[] reasons)
    {
        var members = access.Student || access.PrimaryId.HasValue || access.Lead ? row.Members
            : access.MentorMajorId.HasValue ? row.Members.Where(m => m.MajorId == access.MentorMajorId.Value)
            : row.Members.Where(m => m.DepartmentId == access.StaffDepartment);
        var roster = members.OrderBy(m => m.UserId).Select(m => new PeerRosterMember(m.UserId, m.MajorId, m.FullName, m.IsWaived)).ToArray();
        var displayStatus = row.Status == "OPEN"
            ? (Now < row.OpensAt ? "SCHEDULED" : Now >= row.ClosesAt ? "EXPIRED" : "OPEN")
            : row.Status;
        return new(row.Id, row.ProjectId, row.Title, displayStatus,
            Utc(row.OpensAt), Utc(row.ClosesAt), row.ClosedAt is DateTime closed ? Utc(closed) : null,
            row.ConcurrencyToken.ToString("N"), roster.Count(r => !r.IsWaived), (access.PrimaryId.HasValue || access.Lead) && Writable(access),
            access.Student && row.Members.Any(m => m.UserId == Actor && !m.IsWaived) && reasons.Length == 0,
            reasons, roster, row.TriggerStage, row.VotingMode, row.OverrideCloseReason);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static PeerEvaluationDto Map(PeerSubmission row, IEnumerable<PeerSubmissionItem>? items = null) => new(
        row.Id, row.RoundId, row.AuthorId, row.Status, row.ConcurrencyToken.ToString("N"),
        Utc(row.UpdatedAt), row.SubmittedAt is DateTime at ? Utc(at) : null,
        (items ?? row.Items).OrderBy(i => i.TargetUserId).Select(i => new PeerRatingInput(
            i.TargetUserId, i.Rating, i.Comment, i.AllocationPoints, i.IsChampionVote,
            i.ScheduleScore, i.QualityScore, i.CollabScore)).ToArray());

    private Task Audit(string action, string type, long id, long projectId, CancellationToken ct) => audit.RecordAsync(new(Actor, action,
        type, id, new Dictionary<string, object?> { ["projectId"] = projectId }), ct);

    public Task<PeerRoundDto> Create(long projectId, CreatePeerRoundRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        Manage(access);
        var opensAt = new DateTime(input.OpensAt.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var closesAt = new DateTime(input.ClosesAt.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 200 || opensAt >= closesAt
            || closesAt <= Now || closesAt - opensAt > TimeSpan.FromDays(90))
            throw Invalid("Title <=200 and a future closing time within a window of at most 90 days required.");
        if (await db.Set<PeerRound>().AnyAsync(r => r.ProjectId == projectId && r.Status == "OPEN", ct))
            throw new ConflictException("Close the existing round explicitly before opening another.", "PEER_ROUND_EXISTS");

        var row = await BuildAndPersistRoundAsync(projectId, input.Title.Trim(), opensAt, closesAt, access.PrimaryId!.Value, "MANUAL", "LEGACY_RATING", ct);
        return Map(row, access, await Reasons(row, access, ct));
    }, ct);

    public Task<PeerRoundDto> OpenMilestone4Round(long projectId, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        if (!access.PrimaryId.HasValue && !access.IsLeader && !access.Lead)
            throw new ForbiddenException("Only Primary Supervisor, Team Leader, or Lead Department Staff can open Milestone 4 Box Voting.");
        if (!Writable(access))
            throw new ConflictException("The project is read-only.", "PEER_PROJECT_READ_ONLY");

        var g3Passed = await db.ProjectGateInstances.AsNoTracking()
            .AnyAsync(g => g.ProjectId == projectId && (g.Code == "G3" || g.Code == "R3" || g.Sequence == 3) && g.Status == "PASSED", ct);
        if (!g3Passed)
            throw new ConflictException("Chặng 3 phải ở trạng thái Đạt (PASSED) trước khi mở Đánh giá chéo (Champion Box Voting).", WorkflowErrorCodes.Gate3NotPassed);

        var existingM4 = await db.Set<PeerRound>().Include(r => r.Members)
            .Where(r => r.ProjectId == projectId && r.TriggerStage == "MILESTONE_4")
            .OrderByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
        if (existingM4 is not null)
            return Map(existingM4, access, existingM4.Status == "OPEN" ? await Reasons(existingM4, access, ct) : ["PEER_ROUND_NOT_OPEN"]);

        if (await db.Set<PeerRound>().AnyAsync(r => r.ProjectId == projectId && r.Status == "OPEN", ct))
            throw new ConflictException("Close the existing open peer round before opening Milestone 4 Champion Box Voting.", "PEER_ROUND_EXISTS");

        var primaryAssignmentId = access.PrimaryId ?? await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY")
            .Select(a => a.Id)
            .FirstOrDefaultAsync(ct);
        if (primaryAssignmentId == 0)
            throw new ConflictException("An active Primary supervisor assignment is required.", WorkflowErrorCodes.PrimarySupervisorRequired);

        var now = Now;
        var row = await BuildAndPersistRoundAsync(projectId, "Đánh giá chéo Mốc 4 (Champion Box Voting)", now, now.AddDays(14), primaryAssignmentId, "MILESTONE_4", "BOX_CONSTANT_SUM_100", ct);
        return Map(row, access, row.Status == "OPEN" ? await Reasons(row, access, ct) : ["PEER_ROUND_NOT_OPEN"]);
    }, ct);

    private async Task<PeerRound> BuildAndPersistRoundAsync(
        long projectId, string title, DateTime opensAt, DateTime closesAt, long primaryAssignmentId, string triggerStage, string votingMode, CancellationToken ct)
    {
        var roster = await WorkingAgreementGuard.Roster(db, projectId, ct);
        var snapshot = await db.Set<ProjectRegistrationSnapshot>().Where(s => s.ProjectId == projectId)
            .OrderByDescending(s => s.Id).Select(s => s.SnapshotJson).FirstAsync(ct);
        var frozen = ProjectAcademicScopeReader.ParseEvidence(snapshot)!;

        var rosterIds = roster.Select(r => r.UserId).ToArray();
        var userFallback = await db.Users.AsNoTracking()
            .Where(u => rosterIds.Contains(u.Id))
            .Select(u => new { u.Id, u.MajorId, u.DepartmentId, u.FullName })
            .ToDictionaryAsync(u => u.Id, ct);

        var roundMembers = new List<PeerRoundMember>(roster.Length);
        foreach (var r in roster)
        {
            var frozenMember = frozen.Members.FirstOrDefault(m => m.UserId == r.UserId);
            long majorId;
            long deptId;
            string fullName;
            if (frozenMember is not null && frozen.MajorDepartmentIds is not null && frozen.MajorDepartmentIds.TryGetValue(frozenMember.MajorId, out var fDept))
            {
                majorId = frozenMember.MajorId;
                deptId = fDept;
                fullName = frozenMember.FullName;
            }
            else if (userFallback.TryGetValue(r.UserId, out var u) && u.MajorId.HasValue && u.DepartmentId.HasValue)
            {
                majorId = u.MajorId.Value;
                deptId = u.DepartmentId.Value;
                fullName = u.FullName;
            }
            else
            {
                throw new ConflictException("Current students require verified frozen major targets.", "PEER_ROSTER_PROVENANCE_UNKNOWN");
            }

            roundMembers.Add(new PeerRoundMember
            {
                UserId = r.UserId,
                MajorId = majorId,
                DepartmentId = deptId,
                FullName = fullName,
                TeamMemberId = r.TeamMemberId,
                MembershipJoinedAt = r.JoinedAt,
                MembershipGeneration = r.MembershipGeneration,
                IsWaived = false
            });
        }

        // Anti-deadlock valve #1: < 2 active students => automatically EXEMPT (never blocks final submission)
        var isExempt = roster.Length < 2;
        var now = Now;
        var row = new PeerRound
        {
            ProjectId = projectId,
            Title = title,
            Status = isExempt ? "EXEMPT" : "OPEN",
            OpensAt = opensAt,
            ClosesAt = closesAt,
            ClosedAt = isExempt ? now : null,
            TriggerStage = triggerStage,
            VotingMode = votingMode,
            CreatedAt = now,
            CreatedBy = Actor,
            PrimaryAssignmentId = primaryAssignmentId,
            Members = roundMembers
        };
        db.Add(row);
        await db.SaveChangesAsync(ct);
        await Audit(isExempt ? "PEER_ROUND_EXEMPT" : "PEER_ROUND_CREATED", "PEER_ROUND", row.Id, projectId, ct);
        return row;
    }

    public Task<PeerRoundDto> Close(long projectId, long roundId, PeerTokenRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        Manage(access);
        var row = await Find(projectId, roundId, ct);
        Token(row.ConcurrencyToken, input.ConcurrencyToken);
        if (row.Status == "OPEN")
        {
            row.Status = "CLOSED";
            row.ClosedAt = Now;
            row.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            await Audit("PEER_ROUND_CLOSED", "PEER_ROUND", row.Id, projectId, ct);
        }
        return Map(row, access, await Reasons(row, access, ct));
    }, ct);

    public Task<PeerRoundDto> OverrideClose(long projectId, long roundId, OverrideClosePeerRoundRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        if (!access.PrimaryId.HasValue && !access.Lead)
            throw new ForbiddenException("Only Primary Supervisor or Lead Department Staff can override-close a peer round.");
        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length < 10)
            throw Invalid("An override reason of at least 10 characters is required.");

        var row = await Find(projectId, roundId, ct);
        Token(row.ConcurrencyToken, input.ConcurrencyToken);
        if (row.Status == "OPEN")
        {
            row.Status = "CLOSED_BY_OVERRIDE";
            row.ClosedAt = Now;
            row.OverrideCloseReason = input.Reason.Trim();
            row.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(new(Actor, "PEER_ROUND_OVERRIDE_CLOSED", "PEER_ROUND", row.Id,
                new Dictionary<string, object?> { ["projectId"] = projectId, ["reason"] = row.OverrideCloseReason }), ct);
        }
        return Map(row, access, ["PEER_ROUND_NOT_OPEN"]);
    }, ct);

    public async Task<PagedResult<PeerRoundDto>> Rounds(long projectId, int page, int pageSize, CancellationToken ct)
    {
        Paging(page, pageSize);
        var access = await Scope(projectId, ct);
        var query = db.Set<PeerRound>().AsNoTracking().Include(r => r.Members).Where(r => r.ProjectId == projectId);
        if (!access.PrimaryId.HasValue && !access.Lead)
            query = access.Student ? query.Where(r => r.Members.Any(m => m.UserId == Actor))
                : access.MentorMajorId.HasValue ? query.Where(r => r.Members.Any(m => m.MajorId == access.MentorMajorId.Value))
                : query.Where(r => r.Members.Any(m => m.DepartmentId == access.StaffDepartment));
        var count = await query.LongCountAsync(ct);
        var rows = await query.OrderByDescending(r => r.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        var ids = rows.Select(r => r.Id).ToArray();
        var submitted = await db.Set<PeerSubmission>().Where(s => ids.Contains(s.RoundId) && s.AuthorId == Actor && s.Status == "SUBMITTED")
            .Select(s => s.RoundId).ToArrayAsync(ct);
        var items = new List<PeerRoundDto>();
        foreach (var row in rows)
        {
            var reasons = row.Status == "OPEN" ? await Reasons(row, access, ct) : ["PEER_ROUND_NOT_OPEN"];
            if (submitted.Contains(row.Id)) reasons = [.. reasons, "PEER_SUBMITTED"];
            items.Add(Map(row, access, reasons));
        }
        return new(items, page, pageSize, count);
    }

    public async Task<MyPeerEvaluationDto> Mine(long projectId, long? roundId, CancellationToken ct)
    {
        var access = await Scope(projectId, ct);
        if (!access.Student) throw new ForbiddenException();

        PeerRound? round = null;
        if (roundId.HasValue)
        {
            round = await Find(projectId, roundId.Value, ct);
        }
        else
        {
            round = await db.Set<PeerRound>().Include(r => r.Members)
                .Where(r => r.ProjectId == projectId)
                .OrderByDescending(r => r.Status == "OPEN")
                .ThenByDescending(r => r.Id)
                .FirstOrDefaultAsync(ct);
        }

        if (round is null) return new(null, "NO_OPEN_ROUND", null);
        if (round.Status == "EXEMPT") return new(round.Id, "EXEMPT", null);
        if (!round.Members.Any(m => m.UserId == Actor)) throw new ForbiddenException();

        var row = await db.Set<PeerSubmission>().Include(s => s.Items)
            .SingleOrDefaultAsync(s => s.RoundId == round.Id && s.AuthorId == Actor, ct);
        return new(round.Id, row?.Status ?? (round.Status == "OPEN" ? "NOT_STARTED" : round.Status), row is null ? null : Map(row));
    }

    public Task<PeerEvaluationDto> Save(long projectId, long roundId, SavePeerEvaluationRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        var round = await Find(projectId, roundId, ct);
        await SendGuard(round, access, ct);

        if (input.Items is null || input.Items.Count > 99 || input.Items.Any(i => i is null || i.Rating is < 1 or > 5 || i.Comment?.Length > 2000)
            || input.Items.Select(i => i.TargetUserId).Distinct().Count() != input.Items.Count)
            throw Invalid("Distinct targets, ratings 1..5, comments <=2000 required.");
        if (input.Items.Any(i => i.TargetUserId == Actor))
            throw new AIPMS.Domain.Exceptions.DomainException("Self-evaluation is forbidden.", WorkflowErrorCodes.SelfEvaluationForbidden);
        if (input.Items.Any(i => !round.Members.Any(m => m.UserId == i.TargetUserId && !m.IsWaived)))
            throw new ForbiddenException("Rate only other active members of this round's roster.");

        // Validate 3-axis scores (1..5) if supplied
        if (input.Items.Any(i => (i.ScheduleScore.HasValue && i.ScheduleScore is < 1 or > 5)
            || (i.QualityScore.HasValue && i.QualityScore is < 1 or > 5)
            || (i.CollabScore.HasValue && i.CollabScore is < 1 or > 5)))
            throw Invalid("Schedule, quality, and collaboration scores must be between 1 and 5.");

        var row = await db.Set<PeerSubmission>().Include(s => s.Items).SingleOrDefaultAsync(s => s.RoundId == roundId && s.AuthorId == Actor, ct);
        if (row is null)
        {
            if (input.ConcurrencyToken is not null) throw new ConflictException("No draft matches this token.", WorkflowErrorCodes.StaleConcurrencyToken);
            row = new() { RoundId = roundId, AuthorId = Actor };
            db.Add(row);
        }
        else
        {
            Token(row.ConcurrencyToken, input.ConcurrencyToken);
            if (row.Status != "DRAFT") throw new ConflictException("Submitted peer evidence is immutable.", "PEER_SUBMITTED");
        }

        // Champion Box Voting validation (BOX_CONSTANT_SUM_100 — enforced unconditionally on Box Voting rounds)
        var activeCount = round.Members.Count(m => !m.IsWaived);
        var peerCount = Math.Max(1, activeCount - 1);
        var requiresBoxVoting = string.Equals(round.VotingMode, "BOX_CONSTANT_SUM_100", StringComparison.OrdinalIgnoreCase);
        var usesBoxVoting = requiresBoxVoting || input.Items.Any(i => i.AllocationPoints.HasValue || i.IsChampionVote);
        if (usesBoxVoting && input.Items.Count > 0)
        {
            if (input.Items.Any(i => !i.AllocationPoints.HasValue || i.AllocationPoints.Value < 0 || i.AllocationPoints.Value > 100))
                throw new AIPMS.Domain.Exceptions.DomainException("Each member allocation must be between 0 and 100 points.", WorkflowErrorCodes.BoxVotingSumInvalid);

            if (input.Items.Count == peerCount)
            {
                var totalPoints = input.Items.Sum(i => i.AllocationPoints!.Value);
                var championVotes = input.Items.Count(i => i.IsChampionVote);
                if (peerCount == 1)
                {
                    if (championVotes > 1)
                        throw new AIPMS.Domain.Exceptions.DomainException(
                            $"Champion Box Voting allows at most 1 Champion vote (actual: {championVotes}).",
                            WorkflowErrorCodes.BoxVotingSumInvalid);
                }
                else if (totalPoints != 100 || championVotes != 1)
                {
                    throw new AIPMS.Domain.Exceptions.DomainException(
                        $"Champion Box Voting requires total allocation = 100 (actual: {totalPoints}) and exactly 1 Champion vote (actual: {championVotes}).",
                        WorkflowErrorCodes.BoxVotingSumInvalid);
                }
            }

            // Exact integer check for < 70 / (N - 1) without floor rounding drift
            if (input.Items.Any(i => i.AllocationPoints!.Value * peerCount < 70 && (string.IsNullOrWhiteSpace(i.Comment) || i.Comment.Trim().Length < 30)))
                throw new AIPMS.Domain.Exceptions.DomainException(
                    $"Allocations below {Math.Round(70.0 / peerCount, 1)} points require an objective explanation of at least 30 characters.",
                    WorkflowErrorCodes.LowRatingCommentRequired);
        }
        else if (!requiresBoxVoting && input.Items.Any(i => i.Rating <= 2 && (string.IsNullOrWhiteSpace(i.Comment) || i.Comment.Trim().Length < 30)))
        {
            throw new AIPMS.Domain.Exceptions.DomainException(
                "Peer ratings below 50% (<= 2/5) require an objective explanation of at least 30 characters.",
                WorkflowErrorCodes.LowRatingCommentRequired);
        }

        if (row.Id != 0)
        {
            db.RemoveRange(row.Items);
            row.Items.Clear();
            await db.SaveChangesAsync(ct);
        }

        row.Items = input.Items.Select(i => new PeerSubmissionItem
        {
            TargetUserId = i.TargetUserId,
            Rating = i.Rating,
            Comment = i.Comment?.Trim(),
            AllocationPoints = i.AllocationPoints,
            IsChampionVote = i.IsChampionVote,
            ScheduleScore = i.ScheduleScore,
            QualityScore = i.QualityScore,
            CollabScore = i.CollabScore
        }).ToArray();

        row.UpdatedAt = Now;
        row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await Audit("PEER_DRAFT_SAVED", "PEER_SUBMISSION", row.Id, projectId, ct);
        return Map(row);
    }, ct);

    public Task<PeerEvaluationDto> Submit(long projectId, long roundId, PeerTokenRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        if (!access.Student) throw new ForbiddenException();
        var round = await Find(projectId, roundId, ct);
        var row = await db.Set<PeerSubmission>().Include(s => s.Items).SingleOrDefaultAsync(s => s.RoundId == roundId && s.AuthorId == Actor, ct)
            ?? throw new NotFoundException("PeerDraft", roundId);
        Token(row.ConcurrencyToken, input.ConcurrencyToken);
        if (row.Status == "SUBMITTED") return Map(row);
        await SendGuard(round, access, ct);

        var expectedTargets = round.Members.Where(m => !m.IsWaived && m.UserId != Actor).Select(m => m.UserId).Order().ToArray();
        if (!row.Items.Select(i => i.TargetUserId).Order().SequenceEqual(expectedTargets))
            throw new ConflictException("Complete every other active roster member before submission.", "PEER_INCOMPLETE");

        if (string.Equals(round.VotingMode, "BOX_CONSTANT_SUM_100", StringComparison.OrdinalIgnoreCase))
        {
            if (row.Items.Any(i => !i.AllocationPoints.HasValue || i.AllocationPoints.Value < 0 || i.AllocationPoints.Value > 100))
                throw new AIPMS.Domain.Exceptions.DomainException(
                    "Champion Box Voting requires allocation points (0..100) for every peer.",
                    WorkflowErrorCodes.BoxVotingSumInvalid);

            var submitPeerCount = Math.Max(1, expectedTargets.Length);
            var totalPoints = row.Items.Sum(i => i.AllocationPoints!.Value);
            var championVotes = row.Items.Count(i => i.IsChampionVote);
            if (submitPeerCount == 1)
            {
                if (championVotes > 1)
                    throw new AIPMS.Domain.Exceptions.DomainException(
                        $"Champion Box Voting allows at most 1 Champion vote.",
                        WorkflowErrorCodes.BoxVotingSumInvalid);
            }
            else if (totalPoints != 100 || championVotes != 1)
            {
                throw new AIPMS.Domain.Exceptions.DomainException(
                    $"Champion Box Voting requires total allocation = 100 and exactly 1 Champion vote.",
                    WorkflowErrorCodes.BoxVotingSumInvalid);
            }

            if (row.Items.Any(i => i.AllocationPoints!.Value * submitPeerCount < 70 && (string.IsNullOrWhiteSpace(i.Comment) || i.Comment.Trim().Length < 30)))
                throw new AIPMS.Domain.Exceptions.DomainException(
                    $"Allocations below {Math.Round(70.0 / submitPeerCount, 1)} points require an objective explanation of at least 30 characters.",
                    WorkflowErrorCodes.LowRatingCommentRequired);
        }

        row.Status = "SUBMITTED";
        row.SubmittedAt = Now;
        row.UpdatedAt = Now;
        row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await Audit("PEER_SUBMITTED", "PEER_SUBMISSION", row.Id, projectId, ct);

        // Auto-close round once 100% of active (non-waived) members have submitted
        var activeMemberIds = round.Members.Where(m => !m.IsWaived).Select(m => m.UserId).ToArray();
        var submittedCount = await db.Set<PeerSubmission>().AsNoTracking()
            .CountAsync(s => s.RoundId == roundId && s.Status == "SUBMITTED" && activeMemberIds.Contains(s.AuthorId), ct);
        if (submittedCount >= activeMemberIds.Length && round.Status == "OPEN")
        {
            round.Status = "CLOSED";
            round.ClosedAt = Now;
            round.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            await Audit("PEER_ROUND_AUTO_CLOSED", "PEER_ROUND", round.Id, projectId, ct);
        }

        return Map(row);
    }, ct);

    public async Task<PagedResult<PeerEvaluationDto>> Review(long projectId, long roundId, int page, int pageSize, CancellationToken ct)
    {
        Paging(page, pageSize);
        var access = await Scope(projectId, ct);
        if (!access.PrimaryId.HasValue && !access.MentorMajorId.HasValue && !access.StaffDepartment.HasValue)
            throw new ForbiddenException();
        var round = await Find(projectId, roundId, ct);
        var broad = access.PrimaryId.HasValue || access.Lead;
        var targets = round.Members.Where(m => broad
                || (access.MentorMajorId.HasValue && m.MajorId == access.MentorMajorId.Value)
                || (access.StaffDepartment.HasValue && m.DepartmentId == access.StaffDepartment.Value))
            .Select(m => m.UserId).ToArray();
        var query = db.Set<PeerSubmission>().AsNoTracking().Where(s => s.RoundId == roundId && s.Status == "SUBMITTED"
            && s.Items.Any(i => targets.Contains(i.TargetUserId)));
        var count = await query.LongCountAsync(ct);
        var rows = await query.Include(s => s.Items.Where(i => targets.Contains(i.TargetUserId)))
            .OrderBy(s => s.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        return new(rows.Select(r => Map(r, r.Items.Where(i => targets.Contains(i.TargetUserId)))).ToArray(), page, pageSize, count);
    }

    public async Task<BoxVotingSummaryDto> Summary(long projectId, long roundId, CancellationToken ct)
    {
        var access = await Scope(projectId, ct);
        // Spec V5-POL-04: Preserve student anonymity — only Primary Supervisor, Mentor (scoped), and Department Staff can view summary details.
        if (!access.PrimaryId.HasValue && !access.MentorMajorId.HasValue && !access.StaffDepartment.HasValue)
            throw new ForbiddenException("Peer voting summary is restricted to supervisors, mentors, and department staff.", WorkflowErrorCodes.ScopeAccessDenied);

        var round = await Find(projectId, roundId, ct);
        var submissions = await db.Set<PeerSubmission>().AsNoTracking()
            .Include(s => s.Items)
            .Where(s => s.RoundId == roundId && s.Status == "SUBMITTED")
            .ToListAsync(ct);

        var activeMembers = round.Members.Where(m => !m.IsWaived).ToList();
        var submittedAuthorIds = submissions.Select(s => s.AuthorId).ToHashSet();

        // Scope filtering for Mentor MKT (sees only own MajorId) & Participating Staff (sees own DepartmentId)
        var broad = access.PrimaryId.HasValue || access.Lead;
        var visibleMembers = round.Members.Where(m => broad
                || (access.MentorMajorId.HasValue && m.MajorId == access.MentorMajorId.Value)
                || (access.StaffDepartment.HasValue && m.DepartmentId == access.StaffDepartment.Value))
            .OrderBy(m => m.UserId).ToList();

        var pendingVoterNames = (broad ? activeMembers : visibleMembers.Where(m => !m.IsWaived))
            .Where(m => !submittedAuthorIds.Contains(m.UserId))
            .Select(m => m.FullName).ToArray();

        var majorCodes = await db.Majors.AsNoTracking()
            .Where(m => visibleMembers.Select(x => x.MajorId).Distinct().Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.Code, ct);

        // System metrics per student (tasks, evidence, weekly reports, meeting attendance)
        var memberIds = visibleMembers.Select(m => m.UserId).ToArray();
        var taskAssignments = await db.TaskAssignees.AsNoTracking()
            .Where(ta => memberIds.Contains(ta.UserId) && ta.Task.Milestone.ProjectId == projectId && ta.Task.DeletedAt == null)
            .Select(ta => new { ta.UserId, ta.Task.Status })
            .ToListAsync(ct);

        var evidenceCounts = await db.ProjectEvidence.AsNoTracking()
            .Where(e => e.ProjectId == projectId && memberIds.Contains(e.SubmittedBy))
            .GroupBy(e => e.SubmittedBy)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, ct);

        var reportCounts = await db.ProgressReports.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.Status == "SUBMITTED" && memberIds.Contains(r.SubmittedBy))
            .GroupBy(r => r.SubmittedBy)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, ct);

        var meetingParts = await db.MeetingParticipants.AsNoTracking()
            .Where(mp => mp.Meeting.ProjectId == projectId && memberIds.Contains(mp.UserId))
            .Select(mp => new { mp.UserId, mp.AttendanceStatus })
            .ToListAsync(ct);

        var allItems = submissions.SelectMany(s => s.Items).ToList();
        var memberSummaries = new List<BoxVotingMemberSummaryDto>();
        var maxChampVotes = 0;

        foreach (var m in visibleMembers)
        {
            var myTasks = taskAssignments.Where(t => t.UserId == m.UserId).ToList();
            var tasksTotal = myTasks.Count;
            var tasksDone = myTasks.Count(t => t.Status == "DONE");
            var evCount = evidenceCounts.GetValueOrDefault(m.UserId);
            var repCount = reportCounts.GetValueOrDefault(m.UserId);
            var myMeetings = meetingParts.Where(mp => mp.UserId == m.UserId).ToList();
            var attPct = myMeetings.Count == 0 ? 100m : Math.Round(100m * myMeetings.Count(mp => mp.AttendanceStatus == "PRESENT") / myMeetings.Count, 1);

            var received = allItems.Where(i => i.TargetUserId == m.UserId).ToList();
            var avgAlloc = received.Any(i => i.AllocationPoints.HasValue)
                ? Math.Round((decimal)received.Where(i => i.AllocationPoints.HasValue).Average(i => i.AllocationPoints!.Value), 2)
                : 0m;
            var champVotes = received.Count(i => i.IsChampionVote);
            if (champVotes > maxChampVotes) maxChampVotes = champVotes;

            var avgSched = received.Any(i => i.ScheduleScore.HasValue) ? Math.Round((decimal)received.Where(i => i.ScheduleScore.HasValue).Average(i => i.ScheduleScore!.Value), 2) : 0m;
            var avgQual = received.Any(i => i.QualityScore.HasValue) ? Math.Round((decimal)received.Where(i => i.QualityScore.HasValue).Average(i => i.QualityScore!.Value), 2) : 0m;
            var avgCollab = received.Any(i => i.CollabScore.HasValue) ? Math.Round((decimal)received.Where(i => i.CollabScore.HasValue).Average(i => i.CollabScore!.Value), 2) : 0m;

            var flags = new List<string>();
            if (received.Count > 0 && tasksTotal > 0)
            {
                var taskRate = (decimal)tasksDone / tasksTotal;
                var expectedEven = 100m / Math.Max(1, activeMembers.Count - 1);
                if (taskRate >= 0.75m && avgAlloc > 0 && avgAlloc < expectedEven * 0.7m)
                    flags.Add("HIGH_SYSTEM_LOW_PEER");
                if (taskRate <= 0.3m && avgAlloc > expectedEven * 1.25m)
                    flags.Add("LOW_SYSTEM_HIGH_PEER");
            }

            memberSummaries.Add(new BoxVotingMemberSummaryDto(
                m.UserId,
                m.FullName,
                majorCodes.GetValueOrDefault(m.MajorId, $"M#{m.MajorId}"),
                m.IsWaived,
                new BoxVotingSystemMetricsDto(tasksDone, tasksTotal, evCount, repCount, attPct),
                new BoxVotingMemberStatsDto(avgAlloc, champVotes, avgSched, avgQual, avgCollab, flags)));
        }

        var championIds = maxChampVotes > 0
            ? memberSummaries.Where(x => x.BoxVoting.ChampionVotesReceived == maxChampVotes).Select(x => x.UserId).ToArray()
            : Array.Empty<long>();

        return new BoxVotingSummaryDto(
            round.Id, projectId, round.TriggerStage, round.VotingMode, round.Status,
            submittedAuthorIds.Count, activeMembers.Count, pendingVoterNames, championIds, memberSummaries);
    }
}
