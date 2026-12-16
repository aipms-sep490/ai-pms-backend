using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.Files.Abstractions;
using AIPMS.Application.Features.ReviewGates;
using AIPMS.Application.Features.ReviewGates.Abstractions;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Domain.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;
using AIPMS.Application.Features.Deliverables.Models;
using AIPMS.Application.Features.Deliverables.DTOs;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace AIPMS.Api.Controllers;

[ApiController, Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReviewGatesController(
    IReviewGateService service,
    IOfficePdfConverter? pdfConverter = null) : ControllerBase
{
    [HttpGet("api/v1/academic/gate-templates")]
    public async Task<ActionResult<IReadOnlyList<ReviewGateTemplateDto>>> Templates(CancellationToken ct) => Ok(await service.Templates(ct));
    [HttpGet("api/v1/academic/gate-templates/{id:long}")]
    public async Task<ActionResult<ReviewGateTemplateDto>> Template(long id, CancellationToken ct) => (await service.Template(id, ct)) is { } row ? Ok(row) : NotFound();
    [HttpGet("api/v1/academic/gate-templates/{id:long}/workbook")]
    public async Task<IActionResult> TemplateWorkbook(long id, CancellationToken ct) => File(
        await service.ExportTemplateWorkbook(id, ct),
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"gate-template-{id}.xlsx");
    [HttpPost("api/v1/academic/gate-templates/{id:long}/workbook/preview")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 6 * 1024 * 1024)]
    public async Task<ActionResult<GateWorkbookPreview>> PreviewTemplateWorkbook(long id, IFormFile file, CancellationToken ct)
    {
        if (file is null || file.Length is 0 or > 5 * 1024 * 1024
            || !file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Choose an XLSX workbook up to 5 MiB.");
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        return Ok(await service.PreviewTemplateWorkbook(id, buffer.ToArray(), ct));
    }
    [HttpPost("api/v1/academic/gate-templates")]
    public async Task<ActionResult<ReviewGateTemplateDto>> CreateTemplate(SaveReviewGateTemplateRequest request, CancellationToken ct) => Ok(await service.SaveTemplate(request, null, ct));
    [HttpPut("api/v1/academic/gate-templates/{id:long}")]
    public async Task<ActionResult<ReviewGateTemplateDto>> UpdateTemplate(long id, SaveReviewGateTemplateRequest request, CancellationToken ct) => Ok(await service.SaveTemplate(request, id, ct));
    [HttpPost("api/v1/academic/gate-templates/{id:long}/publish")]
    public async Task<ActionResult<ReviewGateTemplateDto>> PublishTemplate(long id, PublishReviewGateTemplateRequest? request, CancellationToken ct) => Ok(await service.PublishTemplate(id, request, ct));
    [HttpDelete("api/v1/academic/gate-templates/{id:long}")]
    public async Task<IActionResult> DeleteTemplate(long id, CancellationToken ct) { await service.DeleteTemplate(id, ct); return NoContent(); }
    [HttpGet("api/v1/projects/{projectId:long}/review-gates/timeline")]
    public async Task<ActionResult<StudentReviewTimelineDto>> Timeline(long projectId, CancellationToken ct) => Ok(await service.Timeline(projectId, ct));
    [HttpGet("api/v1/projects/{projectId:long}/review-gates")]
    public async Task<ActionResult<StudentReviewTimelineDto>> ProjectReviewGates(long projectId, CancellationToken ct) => Ok(await service.Timeline(projectId, ct));
    [HttpGet("api/v1/students/me/review-gates/timeline")]
    public async Task<ActionResult<StudentReviewTimelineDto>> MyTimeline(CancellationToken ct) => Ok(await service.MyTimeline(ct));
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/evidence")]
    [Consumes("application/json")]
    public async Task<ActionResult<StudentReviewTimelineDto>> SubmitEvidence(long projectId, string gateCode, SubmitReviewGateEvidenceRequest request, CancellationToken ct) => Ok(await service.SubmitEvidence(projectId, gateCode, request, ct));
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/evidence/file")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(UploadPolicies.MultipartArchiveCeiling)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadPolicies.MultipartArchiveCeiling)]
    public async Task<ActionResult<StudentReviewTimelineDto>> SubmitEvidenceFile(long projectId, string gateCode, [FromForm] ReviewGateFileForm request, CancellationToken ct)
    {
        await using var stream = request.File.OpenReadStream();
        return Ok(await service.SubmitEvidenceFile(projectId, gateCode,
            new(request.RequirementId, request.Notes, request.ExpectedVersion, request.ConcurrencyToken),
            new(request.File.FileName, request.File.ContentType, request.File.Length, stream), ct));
    }
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/submit-for-review")]
    public async Task<ActionResult<StudentReviewTimelineDto>> SubmitForReview(long projectId, string gateCode, SubmitReviewGateForReviewRequest request, CancellationToken ct)
    {
        var headerKey = Request.Headers["Idempotency-Key"].FirstOrDefault();
        var merged = string.IsNullOrWhiteSpace(headerKey) ? request : request with { IdempotencyKey = headerKey.Trim() };
        return Ok(await service.SubmitForReview(projectId, gateCode, merged, ct));
    }
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/feedback")]
    public async Task<ActionResult<SupervisorFeedbackDto>> AddFeedback(long projectId, string gateCode, AddReviewGateFeedbackRequest request, CancellationToken ct) => Ok(await service.AddFeedback(projectId, gateCode, request, ct));
    [HttpGet("api/v1/reviewers/me/gate-assignments")]
    public async Task<ActionResult<PagedResult<AssignedReviewItemDto>>> AssignedReviews([FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) => Ok(await service.AssignedReviews(page, pageSize, ct));
    [HttpGet("api/v1/review-gates/my-assigned-reviews")]
    public async Task<ActionResult<PagedResult<AssignedReviewItemDto>>> MyAssignedReviews([FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) => Ok(await service.AssignedReviews(page, pageSize, ct));
    [HttpPost("api/v1/review-gates/assignments/{assignmentId:long}/evidence/{requirementId:long}/verify")]
    public async Task<ActionResult<AssignedReviewItemDto>> VerifyEvidence(long assignmentId, string requirementId, VerifyReviewGateEvidenceRequest request, CancellationToken ct) => Ok(await service.VerifyEvidence(assignmentId, request with { RequirementId = requirementId }, ct));
    [HttpPost("api/v1/review-gates/assignments/{assignmentId:long}/decision")]
    public async Task<ActionResult<AssignedReviewItemDto>> Decide(long assignmentId, SubmitReviewGateDecisionRequest request, CancellationToken ct) => Ok(await service.Decide(assignmentId, request, ct));
    [HttpPost("api/v1/review-gates/assignments")]
    public async Task<ActionResult<AssignedReviewItemDto>> Assign(CreateReviewGateAssignmentRequest request, CancellationToken ct) => Ok(await service.Assign(request, ct));
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/panel-assignments")]
    public async Task<ActionResult<AssignGatePanelResultDto>> AssignPanel(long projectId, AssignGatePanelRequest request, CancellationToken ct) => Ok(await service.AssignPanel(projectId, request, ct));
    [HttpPost("api/v1/review-gates/assignments/{assignmentId:long}/revoke")]
    public async Task<ActionResult<AssignedReviewItemDto>> Revoke(long assignmentId, RevokeReviewGateAssignmentRequest request, CancellationToken ct) => Ok(await service.Revoke(assignmentId, request, ct));
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/decision")]
    public async Task<ActionResult<ProjectReviewMatrixRowDto>> UpdateDecision(long projectId, string gateCode, UpdateReviewGateDecisionRequest request, CancellationToken ct) => Ok(await service.UpdateDecision(projectId, gateCode, request, ct));
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/override")]
    public async Task<ActionResult<OverrideReviewGateDto>> OverrideDecision(long projectId, string gateCode, OverrideReviewGateRequest request, CancellationToken ct) => Ok(await service.OverrideDecision(projectId, gateCode, request, ct));
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/reopen")]
    public async Task<ActionResult<StudentReviewTimelineDto>> ReopenGate(long projectId, string gateCode, ReopenReviewGateRequest request, CancellationToken ct) => Ok(await service.ReopenGate(projectId, gateCode, request, ct));
    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/assignments")]
    public async Task<ActionResult<IReadOnlyList<GateAssignmentSummaryDto>>> GateAssignments(long projectId, string gateCode, CancellationToken ct) => Ok(await service.GateAssignments(projectId, gateCode, ct));
    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/reviewer-candidates")]
    public async Task<ActionResult<PagedResult<GateReviewerCandidateDto>>> ReviewerCandidates(
        long projectId, string gateCode, [FromQuery] long? majorId = null, [FromQuery] string? search = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Ok(await service.ReviewerCandidates(projectId, gateCode, majorId, search, page, pageSize, ct));
    [HttpGet("api/v1/users/me/capabilities")]
    public Task<ReviewGateUserCapabilitiesDto> OverrideCapability([FromQuery] long projectId, CancellationToken ct) => service.OverrideCapability(projectId, ct);
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/scopes/{scope}")]
    public async Task<ActionResult<ProjectReviewMatrixRowDto>> UpdateScope(long projectId, string scope, UpdateReviewGateScopeRequest request, CancellationToken ct) => Ok(await service.UpdateScope(projectId, scope, request, ct));
    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/round-scope-decisions")]
    public async Task<ActionResult<GateRoundConsensusDto>> GetRoundScopeConsensus(long projectId, string gateCode, [FromQuery] int? roundNumber, CancellationToken ct) =>
        Ok(await service.GetRoundScopeConsensus(projectId, gateCode, roundNumber, ct));
    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/round-scope-decisions")]
    public async Task<ActionResult<GateRoundConsensusDto>> RecordRoundScopeDecision(long projectId, string gateCode, RecordRoundScopeDecisionRequest request, CancellationToken ct) =>
        Ok(await service.RecordRoundScopeDecision(projectId, gateCode, request, ct));
    [HttpPost("api/v1/departments/sla/sweep")]
    public async Task<ActionResult<SlaSweepResultDto>> SweepSlaNotifications(CancellationToken ct) =>
        Ok(await service.SweepSlaNotifications(ct));
    [HttpGet("api/v1/departments/review-gates/matrix")]
    public async Task<ActionResult<IReadOnlyList<ProjectReviewMatrixRowDto>>> Matrix([FromQuery] string? mode, CancellationToken ct) => Ok(await service.Matrix(mode, null, ct));
    [HttpGet("api/v1/departments/{departmentId:long}/review-gates/matrix")]
    public async Task<ActionResult<IReadOnlyList<ProjectReviewMatrixRowDto>>> DepartmentMatrix(long departmentId, [FromQuery] string? mode, CancellationToken ct) => Ok(await service.Matrix(mode, departmentId, ct));
    [HttpGet("api/v1/projects/{projectId:long}/defense-readiness")]
    public async Task<ActionResult<DefenseReadinessDto>> DefenseReadiness(long projectId, CancellationToken ct) => Ok(await service.DefenseReadiness(projectId, ct));
    [HttpGet("api/v1/projects/{projectKey}/defense-readiness")]
    public async Task<ActionResult<DefenseReadinessDto>> DefenseReadinessByKey(string projectKey, CancellationToken ct) => Ok(await service.DefenseReadinessByKey(projectKey, ct));
    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/requirements/{requirementId:long}/evidence/{version:int}/download")]
    public async Task<IActionResult> DownloadEvidence(long projectId, string gateCode, long requirementId, int version, CancellationToken ct)
    {
        var file = await service.DownloadEvidence(projectId, gateCode, requirementId, version, ct);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "no-store";
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpPost("api/v1/projects/{projectId:long}/review-gates/{gateCode}/requirements/{requirementId:long}/evidence/{version:int}/preview-token")]
    public async Task<ActionResult<AIPMS.Application.Abstractions.Security.SignedPreviewTokenDto>> IssueEvidencePreviewToken(
        long projectId, string gateCode, long requirementId, int version, CancellationToken ct) =>
        Ok(await service.IssueEvidencePreviewToken(projectId, gateCode, requirementId, version, ct));

    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/requirements/{requirementId:long}/evidence/{version:int}/stream")]
    public async Task<IActionResult> StreamEvidence(
        long projectId, string gateCode, long requirementId, int version, [FromQuery] string token, CancellationToken ct)
    {
        var file = await service.StreamEvidence(projectId, gateCode, requirementId, version, token, ct);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "no-store";
        Response.Headers.ContentDisposition = BuildContentDisposition("inline", file.FileName);
        return File(file.Content, file.ContentType, enableRangeProcessing: true);
    }

    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/requirements/{requirementId:long}/evidence/{version:int}/stream-pdf")]
    [ProducesResponseType(typeof(FileStreamResult), 200)]
    [ProducesResponseType<ProblemDetails>(422)]
    public async Task<IActionResult> StreamEvidencePdf(
        long projectId, string gateCode, long requirementId, int version, [FromQuery] string token, CancellationToken ct)
    {
        var file = await service.StreamEvidence(projectId, gateCode, requirementId, version, token, ct);
        var fileName = string.IsNullOrWhiteSpace(file.FileName) ? "document" : file.FileName;
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var isPdf = ext == ".pdf" || string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase);
        var baseName = Path.GetFileNameWithoutExtension(fileName);

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "no-store";
        Response.Headers.ContentDisposition = BuildContentDisposition("inline", $"{(string.IsNullOrWhiteSpace(baseName) ? "document" : baseName)}.pdf");

        if (isPdf)
            return File(file.Content, "application/pdf", enableRangeProcessing: true);

        await using (file.Content)
        {
            if (!OfficePdfFormats.IsConvertibleOfficeFile(fileName))
                throw new DomainException("Định dạng tệp minh chứng không hỗ trợ chuyển đổi sang PDF trực tuyến.", WorkflowErrorCodes.StreamPdfUnsupported);
            if (pdfConverter is null || !pdfConverter.IsEnabled)
                throw new ServiceUnavailableException("Office PDF preview service is not configured.", "OFFICE_PDF_PREVIEW_DISABLED");

            using var buffer = new MemoryStream();
            await file.Content.CopyToAsync(buffer, ct);
            var pdfBytes = await pdfConverter.ConvertToPdfAsync(fileName, buffer.ToArray(), ct);
            return File(pdfBytes, "application/pdf", enableRangeProcessing: true);
        }
    }

    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/requirements/{requirementId:long}/evidence/{version:int}/safe-preview")]
    public async Task<ActionResult<OfficePreviewDto>> SafePreviewEvidence(
        long projectId, string gateCode, long requirementId, int version, CancellationToken ct) =>
        Ok(await service.SafePreviewEvidence(projectId, gateCode, requirementId, version, ct));

    [HttpGet("api/v1/projects/{projectId:long}/review-gates/{gateCode}/evidence/archive")]
    public async Task EvidenceArchive(long projectId, string gateCode, CancellationToken ct)
    {
        var manifest = await service.ArchiveManifest(projectId, gateCode, ct);
        var fileName = $"{SafeZipName(manifest.ProjectCode)}_{SafeZipName(manifest.GateCode)}_Evidence_{DateTime.UtcNow:yyyyMMdd}.zip";
        Response.ContentType = "application/zip";
        Response.Headers.ContentDisposition = BuildContentDisposition("attachment", fileName);
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "no-store";
        // ZipArchive writes its central directory synchronously on dispose; file payloads are copied asynchronously.
        var bodyControl = HttpContext.Features.Get<IHttpBodyControlFeature>();
        if (bodyControl is not null) bodyControl.AllowSynchronousIO = true;
        using var archive = new ZipArchive(Response.Body, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var item in manifest.Entries)
        {
            var folder = $"{SafeZipName(item.RequirementCode)}_{SafeZipName(item.RequirementTitle)}_{item.RequirementId}";
            var entryName = item.IsLink ? "lien-ket-minh-chung.txt"
                : $"v{item.Version}_{SafeZipName(item.ArtifactName)}";
            var entry = archive.CreateEntry($"{folder}/{entryName}", CompressionLevel.Fastest);
            await using var destination = entry.Open();
            if (item.IsLink)
            {
                var link = Encoding.UTF8.GetBytes(item.LinkUrl! + "\n");
                await destination.WriteAsync(link, ct);
            }
            else
            {
                var file = await service.DownloadEvidence(projectId, gateCode, item.RequirementId, item.Version, ct);
                await using (file.Content) await file.Content.CopyToAsync(destination, ct);
            }
        }
    }

    private static string SafeZipName(string value)
    {
        var clean = new string(value.Take(100).Select(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());
        return string.IsNullOrWhiteSpace(clean) || clean is "." or ".." ? "evidence" : clean;
    }

    private static string BuildContentDisposition(string dispositionType, string? fileName)
    {
        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "document" : fileName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "document";
        var header = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(dispositionType);
        header.SetHttpFileName(safeName);
        return header.ToString();
    }
}

public sealed class ReviewGateFileForm
{
    [Required] public IFormFile File { get; init; } = null!;
    [Required] public string RequirementId { get; init; } = "";
    public string? Notes { get; init; }
    public int ExpectedVersion { get; init; }
    public string? ConcurrencyToken { get; init; }
}
