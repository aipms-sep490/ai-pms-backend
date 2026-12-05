using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Evaluations.Services;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class IndividualProcessScoringService(
    AipmsDbContext db,
    IEvaluationDraftRepository transactions,
    ICurrentUser current,
    IAuditTrail audit,
    TimeProvider clock,
    Microsoft.Extensions.Options.IOptions<AIPMS.Application.Common.Options.ExecutionConcurrencySettings>? concurrencyOptions = null) : IIndividualProcessScoringService
{
    private long Actor => current.IsAuthenticated && current.UserId.HasValue
        ? current.UserId.Value
        : throw new UnauthorizedException();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private async Task<IReadOnlyList<GateProcessWeightInput>> LoadGateWeightsAsync(long projectId, CancellationToken ct)
    {
        var governanceJson = await db.Set<EvaluationScheme>().AsNoTracking()
            .Where(s => s.ProjectId == projectId && s.Status == "PUBLISHED")
            .Select(s => s.GovernanceJson)
            .FirstOrDefaultAsync(ct)
            ?? await db.Set<EvaluationScheme>().AsNoTracking()
                .Where(s => s.ProjectId == projectId)
                .OrderByDescending(s => s.Version)
                .Select(s => s.GovernanceJson)
                .FirstOrDefaultAsync(ct);

        if (!string.IsNullOrWhiteSpace(governanceJson))
        {
            var policy = JsonSerializer.Deserialize<SchemePolicyInput>(governanceJson);
            return VersionedResultCalculator.EffectiveGateWeights(policy);
        }
        return VersionedResultCalculator.DefaultIndividualGateWeights;
    }

    public Task<ProjectIndividualProcessScoresDto> GetProjectScoresAsync(long projectId, CancellationToken ct) =>
        transactions.InTransactionAsync(async () =>
        {
            var actor = await transactions.GetActorAsync(Actor, ct) ?? throw new ForbiddenException();
            var project = await db.Projects.AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Id, p.TeamId, p.Status })
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);

            var evalProject = await transactions.GetProjectAsync(projectId, ct);
            var isPrimary = await db.SupervisorAssignments.AsNoTracking().AnyAsync(a =>
                a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY"
                && a.SupervisorProfile.UserId == Actor, ct);
            var mentorMajors = await db.SupervisorAssignments.AsNoTracking()
                .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.AssignmentType == "DISCIPLINE_MENTOR"
                    && a.MajorId != null && a.SupervisorProfile.UserId == Actor)
                .Select(a => a.MajorId!.Value)
                .Distinct()
                .ToArrayAsync(ct);
            var isStaffOrAdmin = actor.IsAdmin || (evalProject is not null && AcademicAuthority.HasScope(actor, evalProject));
            var now = Now;
            var isEvaluator = await db.Set<EvaluationAssignment>().AsNoTracking().AnyAsync(a =>
                a.ProjectId == projectId && a.EvaluatorId == Actor && a.Status == "ACTIVE"
                && (a.ValidFrom == null || a.ValidFrom <= now)
                && (a.ValidUntil == null || a.ValidUntil >= now), ct)
                || await db.Set<DefenseCommitteeMember>().AsNoTracking().AnyAsync(m =>
                    m.UserId == Actor && db.Set<DefenseCommittee>().Any(c =>
                        c.Id == m.CommitteeId && c.ProjectId == projectId && c.Status == "CONFIRMED"), ct);
            var isStudentMember = await db.TeamMembers.AsNoTracking().AnyAsync(m =>
                m.TeamId == project.TeamId && m.UserId == Actor && m.LeftAt == null, ct);

            string viewerRole;
            bool canEdit = false;
            bool finalizedOnly = false;
            long? filterStudentId = null;
            HashSet<long>? filterMajors = null;

            if (isPrimary)
            {
                viewerRole = "PRIMARY_SUPERVISOR";
                canEdit = project.Status is "ACTIVE" or "FINAL_SUBMISSION";
            }
            else if (mentorMajors.Length > 0)
            {
                viewerRole = "DISCIPLINE_MENTOR";
                canEdit = project.Status is "ACTIVE" or "FINAL_SUBMISSION";
                filterMajors = mentorMajors.ToHashSet();
            }
            else if (isStaffOrAdmin)
            {
                viewerRole = actor.IsAdmin ? "ADMIN" : "DEPARTMENT_STAFF";
            }
            else if (isEvaluator)
            {
                viewerRole = "COUNCIL_EVALUATOR";
                finalizedOnly = true;
            }
            else if (isStudentMember)
            {
                var published = await db.Set<StudentResult>().AsNoTracking()
                    .AnyAsync(r => r.ProjectId == projectId && r.StudentId == Actor, ct);
                if (!published)
                    throw new ForbiddenException("Individual process scores are hidden until results are published.", "RESULT_NOT_PUBLISHED");
                viewerRole = "STUDENT";
                finalizedOnly = true;
                filterStudentId = Actor;
            }
            else
            {
                throw new ForbiddenException("You are not authorized to view individual process scores for this project.");
            }

            var weights = await LoadGateWeightsAsync(projectId, ct);
            var members = await db.TeamMembers.AsNoTracking()
                .Where(m => m.TeamId == project.TeamId && m.LeftAt == null)
                .Select(m => new { m.UserId, m.User.FullName, m.User.MajorId })
                .OrderBy(m => m.UserId)
                .ToListAsync(ct);

            if (filterStudentId.HasValue)
                members = members.Where(m => m.UserId == filterStudentId.Value).ToList();
            if (filterMajors is not null)
                members = members.Where(m => m.MajorId.HasValue && filterMajors.Contains(m.MajorId.Value)).ToList();

            var gateRows = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => g.ProjectId == projectId)
                .OrderBy(g => g.Sequence)
                .Select(g => new { g.Id, g.Sequence, g.Code, g.Status })
                .ToArrayAsync(ct);
            var gateMap = gateRows.ToDictionary(g => g.Id, g => g.Sequence);
            var gateStatuses = gateRows
                .Where(g => g.Sequence is >= 1 and <= 3)
                .Select(g => new IndividualProcessGateStatusDto(g.Id, g.Sequence, g.Code, g.Status))
                .ToArray();

            var scores = await db.Set<GateIndividualProcessScore>().AsNoTracking()
                .Where(s => s.ProjectId == projectId)
                .ToListAsync(ct);

            var studentDtos = new List<StudentIndividualProcessSummaryDto>(members.Count);
            foreach (var member in members)
            {
                var memberScores = scores.Where(s => s.StudentId == member.UserId)
                    .Where(s => !finalizedOnly || s.Status == "FINALIZED")
                    .OrderBy(s => gateMap.GetValueOrDefault(s.GateInstanceId))
                    .Select(s => Map(s, gateMap.GetValueOrDefault(s.GateInstanceId), hideInternalNotes: finalizedOnly && viewerRole == "STUDENT"))
                    .ToArray();

                var finalizedByGate = memberScores
                    .Where(s => s.Status == "FINALIZED" && s.Score.HasValue)
                    .ToDictionary(s => s.GateNumber, s => s.Score!.Value);

                var complete = weights.All(w => finalizedByGate.ContainsKey(w.GateNumber));
                decimal? cumulative = complete
                    ? decimal.Round(weights.Sum(w => finalizedByGate[w.GateNumber] * w.WeightPercent / 100m), 2, MidpointRounding.AwayFromZero)
                    : null;

                studentDtos.Add(new(member.UserId, member.FullName, member.MajorId, cumulative, complete, memberScores));
            }

            return new ProjectIndividualProcessScoresDto(projectId, viewerRole, canEdit, weights, studentDtos, gateStatuses);
        }, ct);

    public Task<GateIndividualProcessScoreItemDto> SaveDraftAsync(
        long projectId, long gateInstanceId, long studentId, UpsertIndividualProcessScoreRequest input, CancellationToken ct) =>
        transactions.InTransactionAsync(async () =>
        {
            await transactions.LockProjectAsync(projectId, ct);
            var (assignmentId, gateNumber, gateWeight) = await ValidatePrimaryWriteContextAsync(projectId, gateInstanceId, studentId, ct);
            if (input.Score is < 0 or > 10 || decimal.Round(input.Score, 2) != input.Score)
                throw new ValidationException(new Dictionary<string, string[]> { ["score"] = ["Score must be between 0.00 and 10.00 with at most 2 decimal places."] });
            if (input.Comments?.Length > 2000 || input.MentorReferenceNotes?.Length > 2000)
                throw new ValidationException(new Dictionary<string, string[]> { ["comments"] = ["Comments and mentorReferenceNotes must be <= 2000 characters."] });

            var existing = await db.Set<GateIndividualProcessScore>()
                .SingleOrDefaultAsync(s => s.GateInstanceId == gateInstanceId && s.StudentId == studentId, ct);
            var now = Now;
            if (existing is null)
            {
                existing = new GateIndividualProcessScore
                {
                    ProjectId = projectId,
                    GateInstanceId = gateInstanceId,
                    StudentId = studentId,
                    SupervisorAssignmentId = assignmentId,
                    Score = input.Score,
                    GateWeightPercent = gateWeight,
                    MentorReferenceNotes = string.IsNullOrWhiteSpace(input.MentorReferenceNotes) ? null : input.MentorReferenceNotes.Trim(),
                    Comments = string.IsNullOrWhiteSpace(input.Comments) ? null : input.Comments.Trim(),
                    Status = "DRAFT",
                    ConcurrencyToken = Guid.NewGuid(),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.Add(existing);
            }
            else
            {
                if (existing.Status == "FINALIZED")
                    throw new ConflictException("Finalized individual process scores are immutable.", WorkflowErrorCodes.ImmutableVersion);
                if (concurrencyOptions?.Value.RequireTokens == true && string.IsNullOrWhiteSpace(input.ConcurrencyToken))
                    throw new ConflictException("A current concurrencyToken is required. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);
                if (!string.IsNullOrWhiteSpace(input.ConcurrencyToken)
                    && (!Guid.TryParse(input.ConcurrencyToken, out var parsed) || parsed != existing.ConcurrencyToken))
                    throw new ConflictException("Individual process score has changed. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);
                existing.SupervisorAssignmentId = assignmentId;
                existing.Score = input.Score;
                existing.GateWeightPercent = gateWeight;
                if (input.Comments is not null)
                    existing.Comments = string.IsNullOrWhiteSpace(input.Comments) ? null : input.Comments.Trim();
                // TK-W2-09: Protect Mentor-authored advisory notes from accidental overwrite by Primary Supervisor.
                if (existing.MentorNoteUpdatedBy is null && existing.MentorReferenceNotes is null && input.MentorReferenceNotes is not null)
                    existing.MentorReferenceNotes = string.IsNullOrWhiteSpace(input.MentorReferenceNotes) ? null : input.MentorReferenceNotes.Trim();
                existing.UpdatedAt = now;
                existing.ConcurrencyToken = Guid.NewGuid();
            }

            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(new(Actor, "GATE_INDIVIDUAL_PROCESS_SCORE_SAVED", "GATE_INDIVIDUAL_PROCESS_SCORE", existing.Id,
                new Dictionary<string, object?> { ["projectId"] = projectId, ["gateNumber"] = gateNumber, ["studentId"] = studentId, ["score"] = existing.Score }), ct);
            return Map(existing, gateNumber, false);
        }, ct);

    public Task<GateIndividualProcessScoreItemDto> FinalizeAsync(
        long projectId, long gateInstanceId, long studentId, FinalizeIndividualProcessScoreRequest input, CancellationToken ct) =>
        transactions.InTransactionAsync(async () =>
        {
            await transactions.LockProjectAsync(projectId, ct);
            var (assignmentId, gateNumber, _) = await ValidatePrimaryWriteContextAsync(projectId, gateInstanceId, studentId, ct);
            var existing = await db.Set<GateIndividualProcessScore>()
                .SingleOrDefaultAsync(s => s.GateInstanceId == gateInstanceId && s.StudentId == studentId, ct)
                ?? throw new NotFoundException("GateIndividualProcessScore", $"{gateInstanceId}:{studentId}");

            if (existing.Status == "FINALIZED")
                throw new ConflictException("Individual process score is already finalized.", WorkflowErrorCodes.ImmutableVersion);
            if (!existing.Score.HasValue)
                throw new AIPMS.Domain.Exceptions.DomainException(
                    "Cannot finalize individual process score before entering a numeric score (0.00–10.00).",
                    "INDIVIDUAL_PROCESS_SCORE_REQUIRED");
            if (!Guid.TryParse(input.ConcurrencyToken, out var parsed) || parsed != existing.ConcurrencyToken)
                throw new ConflictException("Individual process score has changed. Reload before finalizing.", WorkflowErrorCodes.StaleConcurrencyToken);

            var now = Now;
            existing.SupervisorAssignmentId = assignmentId;
            existing.Status = "FINALIZED";
            existing.FinalizedAt = now;
            existing.UpdatedAt = now;
            existing.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);

            await audit.RecordAsync(new(Actor, "GATE_INDIVIDUAL_PROCESS_SCORE_FINALIZED", "GATE_INDIVIDUAL_PROCESS_SCORE", existing.Id,
                new Dictionary<string, object?> { ["projectId"] = projectId, ["gateNumber"] = gateNumber, ["studentId"] = studentId, ["score"] = existing.Score }), ct);
            return Map(existing, gateNumber, false);
        }, ct);

    public Task<GateIndividualProcessScoreItemDto> SaveMentorReferenceNoteAsync(
        long projectId, long gateInstanceId, long studentId, UpsertMentorReferenceNoteRequest input, CancellationToken ct) =>
        transactions.InTransactionAsync(async () =>
        {
            await transactions.LockProjectAsync(projectId, ct);
            if (string.IsNullOrWhiteSpace(input.MentorReferenceNotes) || input.MentorReferenceNotes.Trim().Length > 2000)
                throw new ValidationException(new Dictionary<string, string[]> { ["mentorReferenceNotes"] = ["Reference notes must be 1..2000 characters."] });

            var project = await db.Projects.AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Id, p.TeamId, p.Status })
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);
            if (project.Status is not ("ACTIVE" or "FINAL_SUBMISSION"))
                throw new ConflictException("Project is not open for gate process scoring.", WorkflowErrorCodes.ProjectNotActive);

            var student = await db.TeamMembers.AsNoTracking()
                .Where(m => m.TeamId == project.TeamId && m.UserId == studentId && m.LeftAt == null)
                .Select(m => new { m.UserId, m.User.MajorId })
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Student", studentId);

            var mentorMajors = await db.SupervisorAssignments.AsNoTracking()
                .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.AssignmentType == "DISCIPLINE_MENTOR"
                    && a.MajorId != null && a.SupervisorProfile.UserId == Actor)
                .Select(a => a.MajorId!.Value)
                .ToArrayAsync(ct);
            if (mentorMajors.Length == 0)
                throw new ForbiddenException("Only an active discipline mentor can submit advisory reference notes.");
            if (!student.MajorId.HasValue || !mentorMajors.Contains(student.MajorId.Value))
                throw new ForbiddenException("Mentor cannot access students outside their assigned major scope.", WorkflowErrorCodes.ScopeAccessDenied);

            var gate = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => g.Id == gateInstanceId && g.ProjectId == projectId)
                .Select(g => new { g.Id, g.Sequence })
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("ProjectGateInstance", gateInstanceId);

            var existing = await db.Set<GateIndividualProcessScore>()
                .SingleOrDefaultAsync(s => s.GateInstanceId == gateInstanceId && s.StudentId == studentId, ct);
            var now = Now;
            if (existing is null)
            {
                // TK-W2-09: Allow Discipline Mentor to submit advisory notes independently before Primary creates draft score.
                var weights = await LoadGateWeightsAsync(projectId, ct);
                var gateWeight = weights.FirstOrDefault(w => w.GateNumber == gate.Sequence)?.WeightPercent
                    ?? throw new ConflictException($"Gate G{gate.Sequence} is not configured in the individual process gate weights.");
                existing = new GateIndividualProcessScore
                {
                    ProjectId = projectId,
                    GateInstanceId = gateInstanceId,
                    StudentId = studentId,
                    SupervisorAssignmentId = null,
                    Score = null,
                    GateWeightPercent = gateWeight,
                    MentorReferenceNotes = input.MentorReferenceNotes.Trim(),
                    MentorNoteUpdatedBy = Actor,
                    MentorNoteUpdatedAt = now,
                    Comments = null,
                    Status = "DRAFT",
                    ConcurrencyToken = Guid.NewGuid(),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.Add(existing);
            }
            else
            {
                if (existing.Status == "FINALIZED")
                    throw new ConflictException("Cannot add mentor reference notes after the primary supervisor has finalized this gate score.", WorkflowErrorCodes.ImmutableVersion);
                if (concurrencyOptions?.Value.RequireTokens == true && string.IsNullOrWhiteSpace(input.ConcurrencyToken))
                    throw new ConflictException("A current concurrencyToken is required. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);
                if (!string.IsNullOrWhiteSpace(input.ConcurrencyToken)
                    && (!Guid.TryParse(input.ConcurrencyToken, out var parsed) || parsed != existing.ConcurrencyToken))
                    throw new ConflictException("Individual process score has changed. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);

                existing.MentorReferenceNotes = input.MentorReferenceNotes.Trim();
                existing.MentorNoteUpdatedBy = Actor;
                existing.MentorNoteUpdatedAt = now;
                existing.UpdatedAt = now;
                existing.ConcurrencyToken = Guid.NewGuid();
            }
            await db.SaveChangesAsync(ct);

            var primarySupervisorUserId = await db.SupervisorAssignments.AsNoTracking()
                .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY")
                .Select(a => (long?)a.SupervisorProfile.UserId)
                .FirstOrDefaultAsync(ct);
            if (primarySupervisorUserId.HasValue && primarySupervisorUserId.Value != Actor)
            {
                var studentName = await db.Users.AsNoTracking()
                    .Where(u => u.Id == studentId)
                    .Select(u => u.FullName)
                    .FirstOrDefaultAsync(ct) ?? $"SV #{studentId}";
                db.Notifications.Add(new AIPMS.Infrastructure.Persistence.Generated.Models.Notification
                {
                    CreatedBy = Actor,
                    NotificationType = "MENTOR_REFERENCE_NOTE_SAVED",
                    Title = $"Mentor đã cập nhật nhận xét tham khảo G{gate.Sequence}",
                    Content = $"Mentor chuyên ngành đã ghi nhận xét tham khảo cho {studentName} tại cổng G{gate.Sequence} (20% POL-03).",
                    RelatedEntityType = "PROJECT",
                    RelatedEntityId = projectId,
                    CreatedAt = now,
                    UpdatedAt = now,
                    NotificationRecipients =
                    [
                        new AIPMS.Infrastructure.Persistence.Generated.Models.NotificationRecipient
                        {
                            UserId = primarySupervisorUserId.Value,
                            CreatedAt = now,
                            UpdatedAt = now
                        }
                    ]
                });
                await db.SaveChangesAsync(ct);
            }

            await audit.RecordAsync(new(Actor, "GATE_INDIVIDUAL_PROCESS_MENTOR_NOTE_SAVED", "GATE_INDIVIDUAL_PROCESS_SCORE", existing.Id,
                new Dictionary<string, object?> { ["projectId"] = projectId, ["gateNumber"] = gate.Sequence, ["studentId"] = studentId }), ct);
            return Map(existing, gate.Sequence, false);
        }, ct);

    private async Task<(long AssignmentId, int GateNumber, decimal GateWeight)> ValidatePrimaryWriteContextAsync(
        long projectId, long gateInstanceId, long studentId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Id, p.TeamId, p.Status })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);

        var primaryAssignmentId = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY"
                && a.SupervisorProfile.UserId == Actor)
            .Select(a => (long?)a.Id)
            .SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException("Only the active Primary Supervisor can record or finalize 20% individual process scores (POL-03).", "PRIMARY_SUPERVISOR_REQUIRED");

        if (project.Status is not ("ACTIVE" or "FINAL_SUBMISSION"))
            throw new ConflictException("Individual process scoring requires an ACTIVE or FINAL_SUBMISSION project.", WorkflowErrorCodes.ProjectNotActive);

        var isMember = await db.TeamMembers.AsNoTracking().AnyAsync(m =>
            m.TeamId == project.TeamId && m.UserId == studentId && m.LeftAt == null, ct);
        if (!isMember) throw new NotFoundException("Student", studentId);

        var gate = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => g.Id == gateInstanceId && g.ProjectId == projectId)
            .Select(g => new { g.Id, g.Code, g.Sequence, g.Status })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("ProjectGateInstance", gateInstanceId);

        if (!string.Equals(gate.Status, "PASSED", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException(
                $"Cổng {gate.Code} hiện ở trạng thái {gate.Status}. Cổng cần đạt (PASSED) mới mở chấm điểm quá trình.",
                WorkflowErrorCodes.GateNotPassed);
        }

        var weights = await LoadGateWeightsAsync(projectId, ct);
        var gateWeight = weights.FirstOrDefault(w => w.GateNumber == gate.Sequence)?.WeightPercent
            ?? throw new ConflictException($"Gate G{gate.Sequence} is not configured in the individual process gate weights.");

        return (primaryAssignmentId, gate.Sequence, gateWeight);
    }

    public Task<IReadOnlyList<GateIndividualProcessScoreItemDto>> BatchSaveDraftAsync(
        long projectId, long gateInstanceId, BatchUpsertIndividualProcessScoresRequest input, CancellationToken ct) =>
        transactions.InTransactionAsync<IReadOnlyList<GateIndividualProcessScoreItemDto>>(async () =>
        {
            if (input?.Items is null || input.Items.Count is < 1 or > 50)
                throw new ValidationException(new Dictionary<string, string[]> { ["items"] = ["Provide between 1 and 50 student score entries."] });
            if (input.Items.Select(x => x.StudentId).Distinct().Count() != input.Items.Count)
                throw new ValidationException(new Dictionary<string, string[]> { ["items"] = ["Duplicate studentId entries are not allowed in batch save."] });

            await transactions.LockProjectAsync(projectId, ct);
            var (assignmentId, gateNumber, gateWeight, activeMemberIds) = await ValidatePrimaryGateContextAsync(projectId, gateInstanceId, ct);
            var studentIds = input.Items.Select(x => x.StudentId).ToArray();
            var missingStudents = studentIds.Where(id => !activeMemberIds.Contains(id)).ToArray();
            if (missingStudents.Length > 0)
                throw new NotFoundException("Student", missingStudents[0]);

            foreach (var item in input.Items)
            {
                if (item.Score is < 0 or > 10 || decimal.Round(item.Score, 2) != item.Score)
                    throw new ValidationException(new Dictionary<string, string[]> { ["score"] = [$"Score for student #{item.StudentId} must be between 0.00 and 10.00 with at most 2 decimal places."] });
                if (item.Comments?.Length > 2000 || item.MentorReferenceNotes?.Length > 2000)
                    throw new ValidationException(new Dictionary<string, string[]> { ["comments"] = ["Comments and mentorReferenceNotes must be <= 2000 characters."] });
            }

            var existingMap = (await db.Set<GateIndividualProcessScore>()
                .Where(s => s.GateInstanceId == gateInstanceId && studentIds.Contains(s.StudentId))
                .ToListAsync(ct))
                .ToDictionary(s => s.StudentId);

            var now = Now;
            var savedRows = new List<GateIndividualProcessScore>(input.Items.Count);
            foreach (var item in input.Items)
            {
                if (!existingMap.TryGetValue(item.StudentId, out var existing))
                {
                    existing = new GateIndividualProcessScore
                    {
                        ProjectId = projectId,
                        GateInstanceId = gateInstanceId,
                        StudentId = item.StudentId,
                        SupervisorAssignmentId = assignmentId,
                        Score = item.Score,
                        GateWeightPercent = gateWeight,
                        MentorReferenceNotes = string.IsNullOrWhiteSpace(item.MentorReferenceNotes) ? null : item.MentorReferenceNotes.Trim(),
                        Comments = string.IsNullOrWhiteSpace(item.Comments) ? null : item.Comments.Trim(),
                        Status = "DRAFT",
                        ConcurrencyToken = Guid.NewGuid(),
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    db.Add(existing);
                }
                else
                {
                    if (existing.Status == "FINALIZED")
                        throw new ConflictException($"Individual process score for student #{item.StudentId} is already finalized.", WorkflowErrorCodes.ImmutableVersion);
                    if (concurrencyOptions?.Value.RequireTokens == true && string.IsNullOrWhiteSpace(item.ConcurrencyToken))
                        throw new ConflictException("A current concurrencyToken is required. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);
                    if (!string.IsNullOrWhiteSpace(item.ConcurrencyToken)
                        && (!Guid.TryParse(item.ConcurrencyToken, out var parsed) || parsed != existing.ConcurrencyToken))
                        throw new ConflictException($"Individual process score for student #{item.StudentId} has changed. Reload before retrying.", WorkflowErrorCodes.StaleConcurrencyToken);

                    existing.SupervisorAssignmentId = assignmentId;
                    existing.Score = item.Score;
                    existing.GateWeightPercent = gateWeight;
                    if (item.Comments is not null)
                        existing.Comments = string.IsNullOrWhiteSpace(item.Comments) ? null : item.Comments.Trim();
                    if (existing.MentorNoteUpdatedBy is null && existing.MentorReferenceNotes is null && item.MentorReferenceNotes is not null)
                        existing.MentorReferenceNotes = string.IsNullOrWhiteSpace(item.MentorReferenceNotes) ? null : item.MentorReferenceNotes.Trim();
                    existing.UpdatedAt = now;
                    existing.ConcurrencyToken = Guid.NewGuid();
                }
                savedRows.Add(existing);
            }

            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(new(Actor, "GATE_INDIVIDUAL_PROCESS_SCORES_BATCH_SAVED", "PROJECT", projectId,
                new Dictionary<string, object?> { ["gateInstanceId"] = gateInstanceId, ["gateNumber"] = gateNumber, ["count"] = savedRows.Count, ["studentIds"] = studentIds }), ct);
            return savedRows.Select(r => Map(r, gateNumber, false)).ToArray();
        }, ct);

    public Task<IReadOnlyList<GateIndividualProcessScoreItemDto>> BatchFinalizeAsync(
        long projectId, long gateInstanceId, BatchFinalizeIndividualProcessScoresRequest input, CancellationToken ct) =>
        transactions.InTransactionAsync<IReadOnlyList<GateIndividualProcessScoreItemDto>>(async () =>
        {
            await transactions.LockProjectAsync(projectId, ct);
            var (assignmentId, gateNumber, _, activeMemberIds) = await ValidatePrimaryGateContextAsync(projectId, gateInstanceId, ct);

            var targetStudentIds = input?.StudentIds is { Count: > 0 }
                ? input.StudentIds.Distinct().ToArray()
                : activeMemberIds.ToArray();
            var invalid = targetStudentIds.Where(id => !activeMemberIds.Contains(id)).ToArray();
            if (invalid.Length > 0)
                throw new NotFoundException("Student", invalid[0]);

            var rows = await db.Set<GateIndividualProcessScore>()
                .Where(s => s.GateInstanceId == gateInstanceId && targetStudentIds.Contains(s.StudentId) && s.Status != "FINALIZED")
                .ToListAsync(ct);

            var draftMap = rows.ToDictionary(r => r.StudentId);
            var alreadyFinalizedIds = (await db.Set<GateIndividualProcessScore>().AsNoTracking()
                .Where(s => s.GateInstanceId == gateInstanceId && targetStudentIds.Contains(s.StudentId) && s.Status == "FINALIZED")
                .Select(s => s.StudentId)
                .ToListAsync(ct)).ToHashSet();

            var unfinalizedTargets = targetStudentIds.Where(id => !alreadyFinalizedIds.Contains(id)).ToArray();
            if (unfinalizedTargets.Length == 0)
                throw new ConflictException("All selected student scores for this gate are already finalized.", WorkflowErrorCodes.ImmutableVersion);

            foreach (var sid in unfinalizedTargets)
            {
                if (!draftMap.TryGetValue(sid, out var draft) || !draft.Score.HasValue)
                    throw new AIPMS.Domain.Exceptions.DomainException(
                        $"Cannot batch-finalize before entering a numeric score (0.00–10.00) for student #{sid}.",
                        "INDIVIDUAL_PROCESS_SCORE_REQUIRED");
            }

            var now = Now;
            var finalized = new List<GateIndividualProcessScore>(unfinalizedTargets.Length);
            foreach (var sid in unfinalizedTargets)
            {
                var row = draftMap[sid];
                row.SupervisorAssignmentId = assignmentId;
                row.Status = "FINALIZED";
                row.FinalizedAt = now;
                row.UpdatedAt = now;
                row.ConcurrencyToken = Guid.NewGuid();
                finalized.Add(row);
            }

            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(new(Actor, "GATE_INDIVIDUAL_PROCESS_SCORES_BATCH_FINALIZED", "PROJECT", projectId,
                new Dictionary<string, object?> { ["gateInstanceId"] = gateInstanceId, ["gateNumber"] = gateNumber, ["count"] = finalized.Count, ["studentIds"] = unfinalizedTargets }), ct);
            return finalized.Select(r => Map(r, gateNumber, false)).ToArray();
        }, ct);

    public Task<GateIndividualProcessScoreItemDto> ReopenAsync(
        long projectId, long gateInstanceId, long studentId, ReopenIndividualProcessScoreRequest input, CancellationToken ct) =>
        transactions.InTransactionAsync(async () =>
        {
            var reason = input.Reason?.Trim() ?? string.Empty;
            if (reason.Length < 10 || reason.Length > 1000)
                throw new ValidationException(new Dictionary<string, string[]> { ["reason"] = ["Reopening a finalized individual process score requires a reason between 10 and 1000 characters."] });

            var actor = await transactions.GetActorAsync(Actor, ct) ?? throw new ForbiddenException();
            var scope = await ProjectAcademicScopeReader.ReadAsync(db, projectId, ct, requireFrozenScope: false);
            if (actor.IsAdmin && !actor.IsStaff)
                throw new ForbiddenException("Platform administrators without DEPARTMENT_STAFF role cannot reopen academic process scores.", WorkflowErrorCodes.AdminNotAcademicAuthority);
            if (!actor.IsStaff || actor.DepartmentId != scope.LeadDepartmentId)
                throw new ForbiddenException("Only lead department staff can reopen a finalized individual process score.", WorkflowErrorCodes.ScopeAccessDenied);

            await transactions.LockProjectAsync(projectId, ct);

            var hasResult = await db.Set<ProjectResult>().AsNoTracking().AnyAsync(r => r.ProjectId == projectId, ct)
                || await db.Set<StudentResult>().AsNoTracking().AnyAsync(r => r.ProjectId == projectId, ct);
            if (hasResult)
                throw new ConflictException(
                    "Không thể mở khóa điểm quá trình 20% khi đồ án đã có kết quả tổng hợp hoặc đã công bố điểm.",
                    WorkflowErrorCodes.ResultAlreadyExists);

            var gate = await db.ProjectGateInstances.AsNoTracking()
                .Where(g => g.Id == gateInstanceId && g.ProjectId == projectId)
                .Select(g => new { g.Id, g.Sequence, g.Code })
                .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("ProjectGateInstance", gateInstanceId);

            var existing = await db.Set<GateIndividualProcessScore>()
                .SingleOrDefaultAsync(s => s.ProjectId == projectId && s.GateInstanceId == gateInstanceId && s.StudentId == studentId, ct)
                ?? throw new NotFoundException("GateIndividualProcessScore", $"{gateInstanceId}:{studentId}");

            if (existing.Status != "FINALIZED")
                throw new ConflictException("Only FINALIZED individual process scores can be reopened.");
            if (!Guid.TryParse(input.ConcurrencyToken, out var parsed) || parsed != existing.ConcurrencyToken)
                throw new ConflictException("Individual process score has changed. Reload before reopening.", WorkflowErrorCodes.StaleConcurrencyToken);

            var now = Now;
            var previousScore = existing.Score;
            existing.Status = "DRAFT";
            existing.FinalizedAt = null;
            existing.UpdatedAt = now;
            existing.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);

            await audit.RecordAsync(new(Actor, "GATE_INDIVIDUAL_PROCESS_SCORE_REOPENED", "GATE_INDIVIDUAL_PROCESS_SCORE", existing.Id,
                new Dictionary<string, object?> { ["projectId"] = projectId, ["gateNumber"] = gate.Sequence, ["studentId"] = studentId, ["previousScore"] = previousScore, ["reason"] = reason }), ct);

            var primaryIds = await V4WorkflowNotificationHelper.GetActiveSupervisorAndMentorIdsAsync(db, projectId, primaryOnly: true, ct);
            var projInfo = await db.Projects.AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => new { p.Code, p.Title })
                .FirstOrDefaultAsync(ct);
            var studentInfo = await db.Users.AsNoTracking()
                .Where(u => u.Id == studentId)
                .Select(u => new { u.FullName, u.StudentCode })
                .FirstOrDefaultAsync(ct);
            var actorName = await db.Users.AsNoTracking()
                .Where(u => u.Id == Actor)
                .Select(u => u.FullName)
                .FirstOrDefaultAsync(ct);
            var studentLabel = studentInfo is null
                ? $"Sinh viên #{studentId}"
                : string.IsNullOrWhiteSpace(studentInfo.StudentCode)
                    ? studentInfo.FullName
                    : $"{studentInfo.FullName} ({studentInfo.StudentCode})";
            var projectFull = NotificationDetailFormatter.FormatProject(projInfo?.Code, projInfo?.Title);
            var reopenTitle = NotificationDetailFormatter.Truncate(
                $"Mở khóa điểm quá trình {gate.Code} để chỉnh sửa{(string.IsNullOrWhiteSpace(projInfo?.Code) ? "" : $" ({projInfo.Code})")}");
            var reopenContent = NotificationDetailFormatter.BuildBody(
                $"Khoa chủ trì đã mở khóa điểm quá trình 20% tại cổng {gate.Code} để GVHD Chính cập nhật lại trước khi chốt điểm.",
                [
                    ("Đồ án", projectFull),
                    ("Cổng kiểm duyệt", gate.Code),
                    ("Sinh viên", studentLabel),
                    ("Người thực hiện", actorName),
                    ("Thời điểm mở khóa", $"{NotificationDetailFormatter.FormatVnDateTime(now)} (Việt Nam, UTC+7)"),
                    ("Lý do", reason)
                ]);
            await V4WorkflowNotificationHelper.EmitAsync(
                db, Actor, "GATE_INDIVIDUAL_PROCESS_SCORE_REOPENED",
                reopenTitle,
                reopenContent,
                "PROJECT", projectId, primaryIds, now, enqueueEmail: true, ct);

            return Map(existing, gate.Sequence, false);
        }, ct);

    private async Task<(long AssignmentId, int GateNumber, decimal GateWeight, HashSet<long> ActiveMemberIds)> ValidatePrimaryGateContextAsync(
        long projectId, long gateInstanceId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Id, p.TeamId, p.Status })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Project", projectId);

        var primaryAssignmentId = await db.SupervisorAssignments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.EndedAt == null && a.IsPrimary && a.AssignmentType == "PRIMARY"
                && a.SupervisorProfile.UserId == Actor)
            .Select(a => (long?)a.Id)
            .SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException("Only the active Primary Supervisor can record or finalize 20% individual process scores (POL-03).", "PRIMARY_SUPERVISOR_REQUIRED");

        if (project.Status is not ("ACTIVE" or "FINAL_SUBMISSION"))
            throw new ConflictException("Individual process scoring requires an ACTIVE or FINAL_SUBMISSION project.", WorkflowErrorCodes.ProjectNotActive);

        var gate = await db.ProjectGateInstances.AsNoTracking()
            .Where(g => g.Id == gateInstanceId && g.ProjectId == projectId)
            .Select(g => new { g.Id, g.Code, g.Sequence, g.Status })
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("ProjectGateInstance", gateInstanceId);

        if (!string.Equals(gate.Status, "PASSED", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException($"Cổng {gate.Code} hiện ở trạng thái {gate.Status}. Cổng cần đạt (PASSED) mới mở chấm điểm quá trình.", WorkflowErrorCodes.GateNotPassed);

        var weights = await LoadGateWeightsAsync(projectId, ct);
        var gateWeight = weights.FirstOrDefault(w => w.GateNumber == gate.Sequence)?.WeightPercent
            ?? throw new ConflictException($"Gate G{gate.Sequence} is not configured in the individual process gate weights.");

        var activeMembers = (await db.TeamMembers.AsNoTracking()
            .Where(m => m.TeamId == project.TeamId && m.LeftAt == null)
            .Select(m => m.UserId)
            .ToListAsync(ct)).ToHashSet();

        return (primaryAssignmentId, gate.Sequence, gateWeight, activeMembers);
    }

    private static GateIndividualProcessScoreItemDto Map(GateIndividualProcessScore row, int gateNumber, bool hideInternalNotes) =>
        new(row.Id, row.GateInstanceId, gateNumber, row.StudentId, row.SupervisorAssignmentId,
            row.Score, row.GateWeightPercent,
            hideInternalNotes ? null : row.MentorReferenceNotes,
            row.Comments, row.Status, row.ConcurrencyToken.ToString("N"),
            DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc),
            row.FinalizedAt.HasValue ? DateTime.SpecifyKind(row.FinalizedAt.Value, DateTimeKind.Utc) : null);
}
