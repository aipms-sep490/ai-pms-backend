using System.Text.Json;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AiAssistant.Abstractions;
using AIPMS.Application.Features.Topics.Abstractions;
using AIPMS.Application.Features.Topics.DTOs;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AIPMS.Infrastructure.Services.Topics;

internal sealed class TopicSimilarityReviewService(AipmsDbContext db, ICurrentUser currentUser,
    IAiTextGenerationProvider provider, IConfiguration configuration, IAuditTrail audit, TimeProvider clock,
    ILogger<TopicSimilarityReviewService>? logger = null,
    IEmbeddingProvider? embeddingProvider = null,
    IHybridTextRetriever? hybridRetriever = null)
    : ITopicSimilarityReviewService
{
    private static readonly string[] ComparableProjectStatuses =
        ["SUBMITTED", "UNDER_REVIEW", "APPROVED", "ACTIVE", "FINAL_SUBMISSION", "COMPLETED", "ARCHIVED"];

    public async Task<TopicAiSimilarityResultDto> CheckAsync(TopicAiSimilarityRequest input, CancellationToken ct)
    {
        var scope = await Authorize(input, ct);
        var repository = new TopicRepository(db);
        // Compare against real submitted/active/completed projects (current + prior semesters) and prior-semester published topics only;
        // exclude unclaimed published topics in the student's current semester.
        var deterministic = await repository.CheckSimilarityAsync(scope.OrganizationId, scope.DepartmentId,
            input.Title, input.Keywords, input.Domain, 3, scope.TopicId, scope.ProjectId, ct,
            excludeTopicSemesterId: scope.SemesterId);
        var priorPeriods = await db.ProjectPeriods.AsNoTracking()
            .Where(p => p.AcademicSemester.OrganizationId == scope.OrganizationId
                && p.PeriodType == "REGISTRATION"
                && p.AcademicSemesterId != scope.SemesterId)
            .OrderByDescending(p => p.StartAt).ThenByDescending(p => p.Id)
            .Select(p => new { p.Id, p.AcademicSemesterId }).Take(3).ToArrayAsync(ct);
        var priorPeriodIds = priorPeriods.Select(p => p.Id).ToArray();
        var semesterIds = new[] { scope.SemesterId }
            .Concat(priorPeriods.Select(p => p.AcademicSemesterId))
            .Distinct()
            .Take(3)
            .ToArray();
        if (priorPeriodIds.Length == 0)
        {
            var fallbackPriorSemesters = await db.AcademicSemesters.AsNoTracking()
                .Where(s => s.OrganizationId == scope.OrganizationId && s.Id != scope.SemesterId)
                .OrderByDescending(s => s.StartDate).ThenByDescending(s => s.Id)
                .Select(s => s.Id).Take(2).ToArrayAsync(ct);
            semesterIds = [scope.SemesterId, .. fallbackPriorSemesters];
            if (fallbackPriorSemesters.Length > 0)
            {
                priorPeriodIds = await db.ProjectPeriods.AsNoTracking()
                    .Where(p => fallbackPriorSemesters.Contains(p.AcademicSemesterId))
                    .Select(p => p.Id).ToArrayAsync(ct);
            }
        }
        var topics = db.Set<ProjectTopic>().AsNoTracking().Where(t => t.Status == "PUBLISHED"
            && priorPeriodIds.Contains(t.ProjectPeriodId)
            && t.Period.AcademicSemesterId != scope.SemesterId
            && t.LeadDepartmentId == scope.DepartmentId
            && (!scope.TopicId.HasValue || t.Id != scope.TopicId.Value));
        var projects = db.Projects.AsNoTracking().Where(p => p.Team.AcademicSemester.OrganizationId == scope.OrganizationId
            && semesterIds.Contains(p.Team.AcademicSemesterId)
            && ComparableProjectStatuses.Contains(p.Status)
            && (!scope.ProjectId.HasValue || p.Id != scope.ProjectId.Value)
            && (p.ProjectMajors.Any(pm => pm.Major.DepartmentId == scope.DepartmentId)
                || db.Set<ProjectRegistrationSnapshot>().Any(s => s.ProjectId == p.Id && s.LeadDepartmentId == scope.DepartmentId))
            && (p.TopicId == null || !topics.Any(t => t.Id == p.TopicId)));
        var total = await topics.CountAsync(ct) + await projects.CountAsync(ct);
        var catalogue = await topics.OrderByDescending(t => t.Id).Take(80).Select(t => new
        {
            t.Id, t.Title, SemesterCode = t.Period.AcademicSemester.Code,
            t.ProblemStatement, t.Objectives, t.ExpectedOutput, t.Domain, t.KeywordsJson
        }).ToArrayAsync(ct);
        // Only catalogue text is public. Other teams' project descriptions must never enter the provider prompt.
        var metadata = await projects.OrderByDescending(p => p.Id).Take(80).Select(p => new
        {
            p.Id, p.Title, SemesterCode = p.Team.AcademicSemester.Code,
            Domain = p.ProjectTags.Where(t => t.Tag.TagType == "DOMAIN").Select(t => t.Tag.Name).FirstOrDefault(),
            Keywords = p.ProjectTags.Where(t => t.Tag.TagType == "KEYWORD").Select(t => t.Tag.Name).ToArray()
        }).ToArrayAsync(ct);
        var candidates = catalogue.Select(t => new TopicSimilarityCandidate(t.Id, "TOPIC", t.Title, t.SemesterCode,
            t.ProblemStatement, t.Objectives, t.ExpectedOutput, t.Domain, Keywords(t.KeywordsJson)))
            .Concat(metadata.Select(p => new TopicSimilarityCandidate(p.Id, "PROJECT", p.Title, p.SemesterCode,
                null, null, null, p.Domain, p.Keywords))).ToArray();
        var truncated = total > candidates.Length;
        var analysis = await TopicSimilarityAnalyzer.Analyze(provider, configuration, input, candidates, truncated, ct, logger, embeddingProvider, hybridRetriever);
        // Model latency must not permit a former leader or a changed academic scope to receive the result.
        if (await Authorize(input, ct) != scope)
            throw new ConflictException("Phạm vi nhóm đã thay đổi. Hãy tải lại và kiểm tra đề tài lần nữa.");
        var catalogueIds = catalogue.Select(t => t.Id).ToArray();
        if (await topics.CountAsync(t => catalogueIds.Contains(t.Id), ct) != catalogueIds.Length)
            throw new ConflictException("Danh mục đề tài đã thay đổi. Hãy kiểm tra lại để dùng nguồn hiện hành.");
        await audit.RecordAsync(new AuditEntry(scope.ActorId, "TOPIC_AI_SIMILARITY_CHECKED", "TEAM", input.TeamId,
            new Dictionary<string, object?> { ["candidateCount"] = total, ["reviewedCount"] = analysis.ReviewedCount,
                ["generationStatus"] = analysis.Status, ["modelVersion"] = analysis.Model }), ct);
        return new(deterministic.ExactMatch, deterministic.Similar, analysis.Status, analysis.Matches,
            analysis.Summary, analysis.Limitation, candidates.Length, analysis.ReviewedCount,
            truncated || candidates.Length > 12, clock.GetUtcNow().UtcDateTime, analysis.Model);
    }

    private async Task<ReviewScope> Authorize(TopicAiSimilarityRequest input, CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is not long userId) throw new UnauthorizedException();
        var repository = new TopicRepository(db);
        var actor = await repository.GetActorAsync(userId, currentUser.Roles, ct);
        var hasStudentClaim = currentUser.Roles.Contains("STUDENT", StringComparer.OrdinalIgnoreCase);
        var hasLecturerClaim = currentUser.Roles.Contains("LECTURER", StringComparer.OrdinalIgnoreCase);
        var hasStaffClaim = currentUser.Roles.Contains("DEPARTMENT_STAFF", StringComparer.OrdinalIgnoreCase);

        var isEligibleStudent = hasStudentClaim && actor is { IsStudent: true, HasEligibleStudentProfile: true };
        var isEligibleLecturerOrStaff = (hasLecturerClaim && actor is { IsLecturer: true }) || (hasStaffClaim && actor is { IsStaff: true });

        if (actor is null || actor.OrganizationId is not long orgId || actor.DepartmentId is not long actorDepartmentId || (!isEligibleStudent && !isEligibleLecturerOrStaff))
            throw new ForbiddenException("Chỉ sinh viên có hồ sơ học vụ hợp lệ, giảng viên hoặc cán bộ bộ môn được kiểm tra đề tài.");

        // REM-02: Allow LECTURER / DEPARTMENT_STAFF to check topic similarity for catalogue topics without an existing teamId.
        if (input.TeamId <= 0)
        {
            if (!isEligibleLecturerOrStaff)
                throw new ForbiddenException("Sinh viên cần tạo nhóm đồ án với tư cách trưởng nhóm trước khi kiểm tra trùng lặp đề tài.");
            var activeSemesterId = await db.AcademicSemesters.AsNoTracking()
                .Where(s => s.OrganizationId == orgId && s.Status == "ACTIVE")
                .OrderByDescending(s => s.StartDate)
                .Select(s => (long?)s.Id)
                .FirstOrDefaultAsync(ct)
                ?? await db.AcademicSemesters.AsNoTracking()
                    .Where(s => s.OrganizationId == orgId)
                    .OrderByDescending(s => s.StartDate)
                    .Select(s => (long?)s.Id)
                    .FirstOrDefaultAsync(ct)
                ?? throw new ConflictException("Không tìm thấy học kỳ hợp lệ để đối chiếu đề tài.");
            if (!await repository.IsActiveDepartmentAsync(actorDepartmentId, orgId, ct))
                throw new ForbiddenException("Phạm vi khoa của tài khoản không còn hợp lệ.");
            return new(userId, orgId, actorDepartmentId, activeSemesterId, null, null, null);
        }

        var team = await db.Teams.AsNoTracking().Where(t => t.Id == input.TeamId
            && t.AcademicSemester.OrganizationId == orgId
            && (!isEligibleStudent || isEligibleLecturerOrStaff || t.TeamMembers.Any(m => m.UserId == userId && m.IsLeader && m.LeftAt == null)))
            .Select(t => new { t.Id, t.AcademicSemesterId }).SingleOrDefaultAsync(ct);
        if (team is null)
            throw new ForbiddenException("Chỉ trưởng nhóm hiện tại, giảng viên hoặc cán bộ bộ môn trong phạm vi trường được kiểm tra đề tài của nhóm này.");
        long? projectId = null;
        long? topicId = null;
        if (input.ProjectId.HasValue)
        {
            var project = await db.Projects.AsNoTracking()
                .Where(p => p.Id == input.ProjectId.Value && p.TeamId == input.TeamId)
                .Select(p => new { p.Id, p.TopicId }).SingleOrDefaultAsync(ct);
            if (project is null)
                throw new ForbiddenException("Chỉ trưởng nhóm hiện tại được kiểm tra đề tài trong phạm vi nhóm của mình.");
            projectId = project.Id;
            topicId = project.TopicId;
        }
        else
        {
            var latestProject = await db.Projects.AsNoTracking()
                .Where(p => p.TeamId == input.TeamId && p.Status != "REJECTED")
                .OrderByDescending(p => p.Id)
                .Select(p => new { p.Id, p.TopicId }).FirstOrDefaultAsync(ct);
            projectId = latestProject?.Id;
            topicId = latestProject?.TopicId;
        }
        var configuration = await db.Set<TeamAcademicConfiguration>().AsNoTracking()
            .Where(s => s.TeamId == input.TeamId).Select(s => new { s.LeadDepartmentId, s.ConcurrencyToken }).SingleOrDefaultAsync(ct);
        var departmentId = configuration?.LeadDepartmentId ?? actorDepartmentId;
        if (!await repository.IsActiveDepartmentAsync(departmentId, orgId, ct))
            throw new ForbiddenException("Phạm vi khoa chủ trì của nhóm không còn hợp lệ.");
        return new(userId, orgId, departmentId, team.AcademicSemesterId, projectId, topicId, configuration?.ConcurrencyToken);
    }

    private static string[] Keywords(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed record ReviewScope(long ActorId, long OrganizationId, long DepartmentId, long SemesterId,
        long? ProjectId, long? TopicId, Guid? ScopeVersion);
}
