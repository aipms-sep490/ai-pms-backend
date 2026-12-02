using System.Globalization;
using System.IO.Compression;
using System.Text;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.AI;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Contributions.Abstractions;
using AIPMS.Application.Features.Contributions.DTOs;
using AIPMS.Application.Features.Dashboards.Abstractions;
using AIPMS.Application.Features.Dashboards.DTOs;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.WorkflowContext.Abstractions;
using AIPMS.Application.Features.WorkflowContext.DTOs;
using AIPMS.Domain.Exceptions;
using MediatR;

namespace AIPMS.Application.Features.Dashboards.Queries;

public sealed record GetStudentDashboardQuery(long? SemesterId = null) : IRequest<StudentDashboardDto>;
public sealed record GetSupervisorDashboardQuery(long? SemesterId = null, string? Status = null,
    string? Search = null, int Page = 1, int PageSize = 20) : IRequest<SupervisorDashboardDto>;
public sealed record GetDepartmentDashboardQuery(long? SemesterId = null, long? MajorId = null,
    string? Status = null, string? Search = null, int Page = 1, int PageSize = 20,
    string? RiskLevel = null, long? SupervisorId = null) : IRequest<PortfolioDashboardDto>;
public sealed record GetAdminDashboardQuery(long? SemesterId = null, long? DepartmentId = null, long? MajorId = null,
    string? Status = null, string? Search = null, int Page = 1, int PageSize = 20,
    string? RiskLevel = null, long? SupervisorId = null) : IRequest<PortfolioDashboardDto>;
public sealed record ExportPortfolioDashboardQuery(long? SemesterId = null, long? DepartmentId = null, long? MajorId = null,
    string? Status = null, string? Search = null, string? Format = "csv",
    string? RiskLevel = null, long? SupervisorId = null) : IRequest<DashboardCsvExport>;

internal static class DashboardMapping
{
    public static long Actor(ICurrentUser user, string role)
    {
        if (!user.IsAuthenticated || user.UserId is null) throw new UnauthorizedException();
        if (!user.Roles.Contains(role)) throw new ForbiddenException("This dashboard requires the appropriate role.");
        return user.UserId.Value;
    }

    public static ProjectProgressAnalysisDto AnalyzeWithHealthPulse(DashboardProjectFacts project,
        IProgressAnalysisService analysis, DateTime now, CancellationToken ct)
    {
        var result = analysis.Analyze(project.Facts, now, ct);
        if (project.HealthPulse is not { } pulse) return result;
        return result with
        {
            DataStatus = AIPMS.Application.Features.Projects.Abstractions.HealthPulseMapping.ToDataStatus(pulse.Status),
            RiskLevel = AIPMS.Application.Features.Projects.Abstractions.HealthPulseMapping.ToRiskLevel(pulse.Status),
            HealthPulseStatus = pulse.Status,
            HealthPulseSignals = pulse.Signals,
            Summary = pulse.Summary
        };
    }

    public static DashboardProjectDto StudentProject(DashboardProjectFacts project, IProgressAnalysisService analysis,
        DateTime now, CancellationToken ct)
    {
        var baseAnalysis = analysis.Analyze(project.Facts, now, ct) with
        {
            HealthPulseStatus = null,
            HealthPulseSignals = null
        };
        return new(project.Id, project.Code, project.Title, project.Status,
            project.TeamId, project.SemesterId, project.PendingProgressReviews, baseAnalysis);
    }

    public static DashboardProjectDto Project(DashboardProjectFacts project, IProgressAnalysisService analysis,
        DateTime now, CancellationToken ct) => new(project.Id, project.Code, project.Title, project.Status,
        project.TeamId, project.SemesterId, project.PendingProgressReviews, AnalyzeWithHealthPulse(project, analysis, now, ct));

    private static DashboardProjectDto PortfolioProject(DashboardProjectFacts project, ProjectProgressAnalysisDto result,
        DateTime now, CancellationToken ct) => new(project.Id, project.Code, project.Title, project.Status,
        project.TeamId, project.SemesterId, project.PendingProgressReviews, result,
        project.LeadDepartmentId ?? project.Majors?.OrderBy(m => m.DepartmentId).Select(m => (long?)m.DepartmentId).FirstOrDefault(),
        project.LeadDepartmentName ?? project.Majors?.OrderBy(m => m.DepartmentId).Select(m => m.DepartmentName).FirstOrDefault(),
        project.Majors?.Select(m => new DashboardMajorDto(m.Id, m.Code, m.Name)).ToArray(),
        project.Supervisor is null ? null : new DashboardSupervisorDto(project.Supervisor.UserId, project.Supervisor.Name));

    public static (DashboardProjectFacts Project, ProjectProgressAnalysisDto Analysis)[] FilterAnalyzed(
        (DashboardProjectFacts Project, ProjectProgressAnalysisDto Analysis)[] analyzed,
        DashboardPortfolioFilter filter)
    {
        IEnumerable<(DashboardProjectFacts Project, ProjectProgressAnalysisDto Analysis)> query = analyzed;
        if (!string.IsNullOrWhiteSpace(filter.RiskLevel))
        {
            var wanted = filter.RiskLevel.Trim().ToUpperInvariant();
            query = query.Where(x => string.Equals(x.Analysis.RiskLevel, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Analysis.HealthPulseStatus, wanted, StringComparison.OrdinalIgnoreCase));
        }
        if (filter.SupervisorId.HasValue)
        {
            var supId = filter.SupervisorId.Value;
            query = supId <= 0
                ? query.Where(x => x.Project.Supervisor is null)
                : query.Where(x => x.Project.Supervisor?.UserId == supId);
        }
        return query.ToArray();
    }

    public static PortfolioDashboardDto Portfolio(PortfolioDashboardFacts facts, IProgressAnalysisService analysis,
        DateTimeOffset now, DashboardPortfolioFilter filter, CancellationToken ct)
    {
        var allAnalyzed = facts.Projects
            .Select(project => (Project: project, Analysis: AnalyzeWithHealthPulse(project, analysis, now.UtcDateTime, ct)))
            .ToArray();
        var filtered = FilterAnalyzed(allAnalyzed, filter);
        var states = filtered.GroupBy(x => x.Project.Status).OrderBy(g => g.Key)
            .Select(g => new DashboardStatusCountDto(g.Key, checked((int)g.LongCount()))).ToArray();
        var risks = allAnalyzed.GroupBy(x => x.Analysis.RiskLevel).OrderBy(g => g.Key)
            .Select(g => new DashboardStatusCountDto(g.Key, checked((int)g.LongCount()))).ToArray();
        var majors = filtered.SelectMany(x => x.Project.Majors ?? [])
            .GroupBy(m => new { m.Id, m.Code, m.Name }).OrderBy(g => g.Key.Code)
            .Select(g => new DashboardMajorSummaryDto(g.Key.Id, g.Key.Code, g.Key.Name,
                g.Select(m => m.ProjectId).Distinct().LongCount())).ToArray();
        var supervisors = allAnalyzed.Select(x => x.Project).GroupBy(p => p.Supervisor)
            .OrderBy(g => g.Key?.Name ?? "")
            .Select(g => new DashboardSupervisorSummaryDto(g.Key?.UserId, g.Key?.Name, g.LongCount(),
                g.Sum(x => x.Facts.Tasks.Count(t => t.DueAt < now.UtcDateTime && t.Status is "TODO" or "IN_PROGRESS" or "BLOCKED" or "IN_REVIEW")),
                g.Sum(x => x.PendingProgressReviews))).ToArray();
        var page = filtered
            .OrderByDescending(x => x.Project.CreatedAt)
            .ThenByDescending(x => x.Project.Id)
            .Skip((filter.Page - 1) * filter.PageSize).Take(filter.PageSize)
            .Select(x => PortfolioProject(x.Project, x.Analysis, now.UtcDateTime, ct)).ToArray();
        return new PortfolioDashboardDto(now, facts.DepartmentId,
            new(filtered.Length, states, majors, supervisors, risks),
            new(page, filter.Page, filter.PageSize, filtered.Length));
    }
}

internal static class DashboardCsvWriter
{
    public static byte[] Write(IEnumerable<(DashboardProjectFacts Project, ProjectProgressAnalysisDto Analysis)> rows, DateTime now)
    {
        var builder = new StringBuilder();
        AppendRow(builder, "projectId", "code", "title", "status", "semesterId", "majorCodes", "supervisor", "riskLevel", "riskScore", "progressPercentage", "totalTasks", "doneTasks",
            "blockedTasks", "overdueTasks", "generatedAtUtc");
        foreach (var (project, analysis) in rows.OrderByDescending(x => x.Project.CreatedAt).ThenByDescending(x => x.Project.Id))
        {
            AppendRow(builder, project.Id.ToString(CultureInfo.InvariantCulture), project.Code, project.Title, project.Status,
                project.SemesterId.ToString(CultureInfo.InvariantCulture),
                string.Join(";", (project.Majors ?? []).Select(m => m.Code)), project.Supervisor?.Name ?? "",
                analysis.RiskLevel, analysis.RiskScore?.ToString(CultureInfo.InvariantCulture) ?? "",
                analysis.ProgressSummary.ProgressPercentage.ToString(CultureInfo.InvariantCulture),
                analysis.ProgressSummary.TotalTasks.ToString(CultureInfo.InvariantCulture),
                analysis.ProgressSummary.DoneTasks.ToString(CultureInfo.InvariantCulture),
                analysis.ProgressSummary.BlockedTasks.ToString(CultureInfo.InvariantCulture),
                analysis.ProgressSummary.OverdueTasks.ToString(CultureInfo.InvariantCulture),
                now.ToString("O", CultureInfo.InvariantCulture));
        }
        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(builder.ToString())).ToArray();
    }

    private static void AppendRow(StringBuilder builder, params string[] values)
    {
        // RFC 4180 specifies CRLF row endings; keep exports identical on every host OS.
        builder.Append(string.Join(",", values.Select(Escape))).Append("\r\n");
    }

    private static string Escape(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
}

internal static class DashboardSpreadsheetWriter
{
    public static byte[] Write(IEnumerable<(DashboardProjectFacts Project, ProjectProgressAnalysisDto Analysis)> rows, DateTime? now = null)
    {
        var generatedAt = (now ?? DateTime.UtcNow).ToString("O", CultureInfo.InvariantCulture);
        var values = rows
            .OrderByDescending(x => x.Project.CreatedAt)
            .ThenByDescending(x => x.Project.Id)
            .Select(x => new[]
            {
                x.Project.Id.ToString(CultureInfo.InvariantCulture),
                x.Project.Code,
                x.Project.Title,
                x.Project.Status,
                x.Project.SemesterId.ToString(CultureInfo.InvariantCulture),
                string.Join(";", (x.Project.Majors ?? []).Select(m => m.Code)),
                x.Project.Supervisor?.Name ?? "",
                x.Analysis.RiskLevel,
                x.Analysis.RiskScore?.ToString(CultureInfo.InvariantCulture) ?? "",
                x.Analysis.ProgressSummary.ProgressPercentage.ToString(CultureInfo.InvariantCulture),
                x.Analysis.ProgressSummary.TotalTasks.ToString(CultureInfo.InvariantCulture),
                x.Analysis.ProgressSummary.DoneTasks.ToString(CultureInfo.InvariantCulture),
                x.Analysis.ProgressSummary.BlockedTasks.ToString(CultureInfo.InvariantCulture),
                x.Analysis.ProgressSummary.OverdueTasks.ToString(CultureInfo.InvariantCulture),
                generatedAt
            }).ToArray();
        var headers = new[] { "projectId", "code", "title", "status", "semesterId", "majorCodes", "supervisor", "riskLevel", "riskScore", "progressPercentage", "totalTasks", "doneTasks", "blockedTasks", "overdueTasks", "generatedAtUtc" };
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            Add(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Add(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Add(zip, "xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Add(zip, "xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Portfolio\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            var sheet = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            AddRow(sheet, 1, headers);
            for (var i = 0; i < values.Length; i++) AddRow(sheet, i + 2, values[i]);
            sheet.Append("</sheetData></worksheet>");
            Add(zip, "xl/worksheets/sheet1.xml", sheet.ToString());
        }
        return output.ToArray();
    }

    private static void AddRow(StringBuilder sheet, int row, IReadOnlyList<string> cells)
    {
        sheet.Append($"<row r=\"{row}\">");
        for (var i = 0; i < cells.Count; i++)
        {
            var column = (char)('A' + i);
            sheet.Append($"<c r=\"{column}{row}\" t=\"inlineStr\"><is><t>{System.Security.SecurityElement.Escape(cells[i])}</t></is></c>");
        }
        sheet.Append("</row>");
    }
    private static void Add(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}

public sealed class GetStudentDashboardQueryHandler(IDashboardRepository repository, ICurrentUser currentUser,
    IWorkflowContextReader workflow, IContributionRepository contributions, IProgressAnalysisService analysis,
    TimeProvider clock) : IRequestHandler<GetStudentDashboardQuery, StudentDashboardDto>
{
    public Task<StudentDashboardDto> Handle(GetStudentDashboardQuery request, CancellationToken ct)
    {
        var actor = DashboardMapping.Actor(currentUser, AppRoles.Student);
        return repository.InReadTransactionAsync(async token =>
        {
            await repository.RequireRoleAsync(actor, AppRoles.Student, token);
            var now = clock.GetUtcNow();
            var context = await workflow.GetCurrentAsync(actor, currentUser.Roles, request.SemesterId, token);
            var facts = await repository.GetStudentAsync(actor, context.CurrentTeam?.ProjectId, now.UtcDateTime, token);
            IReadOnlyList<WorkflowActionDto> actions = context.CurrentTeam is null ? context.Actions
                : facts.Project is null
                    ? (await workflow.GetTeamActionsAsync(actor, currentUser.Roles, context.CurrentTeam.Id, token)).Actions
                    : (await workflow.GetProjectActionsAsync(actor, currentUser.Roles, facts.Project.Id, token)).Actions;
            ContributionSummaryDto? contribution = null;
            if (facts.Project is not null)
            {
                try { contribution = await contributions.GetSummaryAsync(facts.Project.Id, false, token); }
                catch (NotFoundException) when (facts.Project.Status == "ARCHIVED")
                {
                    // Legacy archives may have no frozen snapshot; never substitute live evidence.
                }
            }
            return new StudentDashboardDto(now, context, actions,
                facts.Project is null ? null : DashboardMapping.StudentProject(facts.Project, analysis, now.UtcDateTime, token),
                facts.UnreadNotifications, facts.AssignedOpenTasks, facts.AssignedOverdueTasks,
                facts.TaskDeadlines, facts.MilestoneDeadlines,
                contribution?.Members.SingleOrDefault(m => m.UserId == actor), contribution?.DataStatus ?? "UNAVAILABLE");
        }, ct);
    }
}

public sealed class GetSupervisorDashboardQueryHandler(IDashboardRepository repository, ICurrentUser currentUser,
    IProgressAnalysisService analysis, TimeProvider clock)
    : IRequestHandler<GetSupervisorDashboardQuery, SupervisorDashboardDto>
{
    public Task<SupervisorDashboardDto> Handle(GetSupervisorDashboardQuery request, CancellationToken ct)
    {
        var actor = DashboardMapping.Actor(currentUser, AppRoles.Lecturer);
        return repository.InReadTransactionAsync(async token =>
        {
            await repository.RequireRoleAsync(actor, AppRoles.Lecturer, token);
            var now = clock.GetUtcNow();
            var facts = await repository.GetSupervisorAsync(actor,
                new(request.SemesterId, request.Status, request.Search?.Trim(), request.Page, request.PageSize), now.UtcDateTime, token);
            return new SupervisorDashboardDto(now, facts.Workload, facts.ProjectStates, facts.PendingProgressReviews,
                facts.OverdueTasks, new(facts.Projects.Select(p => DashboardMapping.Project(p, analysis, now.UtcDateTime, token)).ToArray(),
                    request.Page, request.PageSize, facts.TotalProjects));
        }, ct);
    }
}

public sealed class GetDepartmentDashboardQueryHandler(IDashboardRepository repository, ICurrentUser currentUser,
    IProgressAnalysisService analysis, TimeProvider clock)
    : IRequestHandler<GetDepartmentDashboardQuery, PortfolioDashboardDto>
{
    public Task<PortfolioDashboardDto> Handle(GetDepartmentDashboardQuery request, CancellationToken ct)
    {
        var actor = DashboardMapping.Actor(currentUser, AppRoles.DepartmentStaff);
        return repository.InReadTransactionAsync(async token =>
        {
            await repository.RequireRoleAsync(actor, AppRoles.DepartmentStaff, token);
            var now = clock.GetUtcNow();
            var filter = new DashboardPortfolioFilter(request.SemesterId, null, request.MajorId,
                request.Status, request.Search?.Trim(), request.Page, request.PageSize,
                request.RiskLevel?.Trim(), request.SupervisorId);
            var facts = await repository.GetPortfolioAsync(actor, false, filter, now.UtcDateTime, token);
            return DashboardMapping.Portfolio(facts, analysis, now, filter, token);
        }, ct);
    }
}

public sealed class GetAdminDashboardQueryHandler : IRequestHandler<GetAdminDashboardQuery, PortfolioDashboardDto>
{
    private readonly ICurrentUser _currentUser;

    public GetAdminDashboardQueryHandler(
        IDashboardRepository repository,
        ICurrentUser currentUser,
        IProgressAnalysisService analysis,
        TimeProvider clock)
    {
        _ = (repository, analysis, clock);
        _currentUser = currentUser;
    }

    public Task<PortfolioDashboardDto> Handle(GetAdminDashboardQuery request, CancellationToken ct)
    {
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is null)
            throw new UnauthorizedException();
        var isAdmin = _currentUser.Roles.Contains(AppRoles.Admin);
        throw new ForbiddenException(
            isAdmin
                ? "Platform administrators cannot access academic project portfolios. Use /api/v1/dashboards/department as DEPARTMENT_STAFF."
                : "This dashboard endpoint is disabled.",
            isAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : null);
    }
}

public sealed class ExportPortfolioDashboardQueryHandler(IDashboardRepository repository, ICurrentUser currentUser,
    IProgressAnalysisService analysis, IAuditTrail audit, TimeProvider clock)
    : IRequestHandler<ExportPortfolioDashboardQuery, DashboardCsvExport>
{
    public Task<DashboardCsvExport> Handle(ExportPortfolioDashboardQuery request, CancellationToken ct)
    {
        var actor = currentUser.UserId ?? throw new UnauthorizedException();
        var isStaff = currentUser.Roles.Contains(AppRoles.DepartmentStaff);
        if (!isStaff)
        {
            var isAdmin = currentUser.Roles.Contains(AppRoles.Admin);
            throw new ForbiddenException(
                isAdmin
                    ? "Platform administrators without DEPARTMENT_STAFF role cannot export academic project portfolios."
                    : "Only department staff can export dashboard data.",
                isAdmin ? WorkflowErrorCodes.AdminNotAcademicAuthority : null);
        }
        if (request.DepartmentId.HasValue)
            throw new ForbiddenException("Department staff can only export portfolio data for their assigned department.");
        return repository.InReadTransactionAsync(async token =>
        {
            await repository.RequireRoleAsync(actor, AppRoles.DepartmentStaff, token);
            var format = (request.Format ?? "csv").Trim().ToLowerInvariant();
            if (format is not ("csv" or "xlsx" or "pdf"))
                throw new DomainException("Export format must be csv, xlsx or pdf.");
            var filter = new DashboardPortfolioFilter(request.SemesterId, null,
                request.MajorId, request.Status, request.Search?.Trim(), 1, 10000,
                request.RiskLevel?.Trim(), request.SupervisorId);
            var now = clock.GetUtcNow();
            var facts = await repository.GetPortfolioAsync(actor, false, filter, now.UtcDateTime, token);
            if (facts.Projects.Count > 10000)
                throw new DomainException("The export exceeds the bounded 10000-row limit.");
            var analyzed = DashboardMapping.FilterAnalyzed(
                facts.Projects.Select(p => (Project: p, Analysis: DashboardMapping.AnalyzeWithHealthPulse(p, analysis, now.UtcDateTime, token))).ToArray(),
                filter);
            var (content, extension, contentType) = format switch
            {
                "xlsx" => (DashboardSpreadsheetWriter.Write(analyzed, now.UtcDateTime), "xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
                "pdf" => (DashboardPdfWriter.Write(analyzed), "pdf", "application/pdf"),
                _ => (DashboardCsvWriter.Write(analyzed, now.UtcDateTime), "csv", "text/csv; charset=utf-8")
            };
            await audit.RecordAsync(new AuditEntry(actor, "DASHBOARD_EXPORTED", "DASHBOARD", null,
                new Dictionary<string, object?>
                {
                    ["role"] = AppRoles.DepartmentStaff,
                    ["format"] = format, ["rowCount"] = analyzed.Length, ["result"] = "SUCCEEDED",
                    ["semesterId"] = filter.SemesterId, ["departmentId"] = facts.DepartmentId,
                    ["majorId"] = filter.MajorId, ["status"] = filter.Status, ["search"] = filter.Search,
                    ["riskLevel"] = filter.RiskLevel, ["supervisorId"] = filter.SupervisorId
                }), token);
            return new DashboardCsvExport(content, $"dashboard-department-{now:yyyyMMddHHmmss}.{extension}", contentType);
        }, ct);
    }
}
