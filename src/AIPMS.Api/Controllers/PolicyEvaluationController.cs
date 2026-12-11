using AIPMS.Application.Features.Evaluations.Abstractions;
using AIPMS.Application.Features.Evaluations.DTOs;
using AIPMS.Application.Features.Results.DTOs;
using AIPMS.Application.Features.Semesters.DTOs;
using AIPMS.Application.Features.Semesters.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController, Authorize]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(409)]
[ProducesResponseType<ProblemDetails>(422)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PolicyEvaluationController(IPeriodPolicyService policies, IEvaluationSchemeService schemes) : ControllerBase
{
    [HttpGet("api/v1/project-periods/{id:long}/policy-versions")]
    public Task<IReadOnlyList<PeriodPolicyDto>> PolicyHistory(long id, CancellationToken ct) => policies.HistoryAsync(id, ct);
    [HttpGet("api/v1/project-periods/{id:long}/effective-policy")]
    public Task<PeriodPolicyDto> Effective(long id, [FromQuery] DateTimeOffset? asOf, CancellationToken ct) => policies.GetAsync(id, asOf, ct);
    [HttpPut("api/v1/project-periods/{id:long}/policy")]
    public Task<PeriodPolicyDto> Policy(long id, UpdatePeriodPolicyRequest input, CancellationToken ct) => policies.PutAsync(id, input, ct);

    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpGet("api/v1/evaluation-schemes")]
    public Task<IReadOnlyList<EvaluationSchemeDto>> Schemes([FromQuery] long projectId, CancellationToken ct) => schemes.ListAsync(projectId, ct);
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpGet("api/v1/evaluation-schemes/{id:long}")]
    public Task<EvaluationSchemeDto> Scheme(long id, CancellationToken ct) => schemes.GetAsync(id, ct);
    /// <remarks>Omitted policy defaults to DEMO/DECIMAL_V2. Official publication requires explicit approval provenance. PUBLISHED freezes the scheme; it does not grant academic approval.</remarks>
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPost("api/v1/evaluation-schemes")]
    public async Task<ActionResult<EvaluationSchemeDto>> Create(SaveEvaluationSchemeRequest input, CancellationToken ct)
    { var row = await schemes.SaveAsync(null, input, ct); return CreatedAtAction(nameof(Scheme), new { id = row.Id }, row); }
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPost("api/v1/evaluation-schemes/bulk-apply")]
    public Task<BulkApplyEvaluationSchemeResultDto> BulkApply(BulkApplyEvaluationSchemeRequest input, CancellationToken ct) =>
        schemes.BulkApplyByTrackAsync(input, ct);
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPut("api/v1/evaluation-schemes/{id:long}")]
    public Task<EvaluationSchemeDto> Update(long id, SaveEvaluationSchemeRequest input, CancellationToken ct) => schemes.SaveAsync(id, input, ct);
    /// <summary>Updates a draft component within the actor's frozen department scope; target changes require the lead department scheme workflow.</summary>
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPut("api/v1/evaluation-schemes/{id:long}/components/{componentId:long}")]
    public Task<EvaluationSchemeDto> UpdateComponent(long id, long componentId, UpdateSchemeComponentRequest input, CancellationToken ct) =>
        schemes.UpdateComponentAsync(id, componentId, input, ct);
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpDelete("api/v1/evaluation-schemes/{id:long}")]
    public async Task<IActionResult> Delete(long id, [FromQuery] string concurrencyToken, CancellationToken ct)
    { await schemes.DeleteAsync(id, concurrencyToken, ct); return NoContent(); }
    /// <summary>Locks the scheme and its calculation/approval metadata. Demo schemes remain ineligible for official result publication.</summary>
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPost("api/v1/evaluation-schemes/{id:long}/publish")]
    public Task<EvaluationSchemeDto> Publish(long id, SchemeTokenRequest input, CancellationToken ct) => schemes.PublishAsync(id, input.ConcurrencyToken, ct);
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPost("api/v1/evaluation-schemes/{id:long}/versions")]
    public Task<EvaluationSchemeDto> Version(long id, SchemeTokenRequest input, CancellationToken ct) => schemes.VersionAsync(id, input.ConcurrencyToken, ct);
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpGet("api/v1/projects/{projectId:long}/students/{studentId:long}/result/preview")]
    public Task<ProjectResultPreviewDto> PreviewStudent(long projectId, long studentId, CancellationToken ct) => schemes.PreviewAsync(projectId, studentId, ct);
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPost("api/v1/projects/{projectId:long}/students/{studentId:long}/result")]
    public Task<StudentResultDto> PublishStudent(long projectId, long studentId, PublishProjectResultRequest input, CancellationToken ct) =>
        schemes.PublishStudentAsync(projectId, studentId, input.ConfirmationToken, ct);
    /// <summary>Returns an authorized published result with historical typed breakdown. Students only read their own result; private audit snapshots are redacted.</summary>
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpGet("api/v1/projects/{projectId:long}/students/{studentId:long}/result")]
    public Task<StudentResultDto> Student(long projectId, long studentId, CancellationToken ct) => schemes.GetStudentAsync(projectId, studentId, ct);
    /// <summary>Lists all published individual student results for a project (accessible to Lead/Participating Staff, Admin, and active Primary Supervisor after PUBLISHED).</summary>
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpGet("api/v1/projects/{projectId:long}/student-results")]
    public Task<IReadOnlyList<StudentResultDto>> PublishedStudents(long projectId, CancellationToken ct) => schemes.ListPublishedStudentsAsync(projectId, ct);
    /// <summary>Atomically publishes ProjectResult and all StudentResults for the project in one transaction.</summary>
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPost("api/v1/projects/{projectId:long}/results/publish-batch")]
    public Task<BatchPublishResultDto> PublishBatch(long projectId, BatchPublishResultRequest input, CancellationToken ct) =>
        schemes.PublishBatchAsync(projectId, input.ConfirmationToken, ct);
    /// <summary>Explicitly records a student defense absence (DEFENSE_ABSENT -> 0.00 defense score) without blocking teammates.</summary>
    [AIPMS.Api.Filters.V5Decommissioned]
    [HttpPost("api/v1/projects/{projectId:long}/students/{studentId:long}/defense-absence")]
    public Task<StudentDefenseAbsenceDto> RecordDefenseAbsence(long projectId, long studentId, RecordDefenseAbsenceRequest input, CancellationToken ct) =>
        schemes.RecordDefenseAbsenceAsync(projectId, studentId, input, ct);
}
