using AIPMS.Api.Filters;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Common.Models;
using System.Diagnostics;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.AcademicKnowledge;
using AIPMS.Application.Features.AcademicKnowledge.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AIPMS.Api.Controllers;

[ApiController]
[Route("api/v1/academic")]
[Authorize]
[EnableRateLimiting("ai-assistant")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AcademicKnowledgeController(IAcademicKnowledgeService service, ILogger<AcademicKnowledgeController> logger, IRequestContext requestContext) : ControllerBase
{
    [HttpGet("/api/v1/projects/{projectId:long}/ai/workflow-assistance")]
    [AiFeatureGate(AiFeatureArea.WorkflowAssistance)]
    [ProducesResponseType<WorkflowAssistanceDto>(200)]
    public Task<WorkflowAssistanceDto> WorkflowAssistance(long projectId, [FromQuery] string mode,
        [FromQuery] long? meetingId, [FromServices] IWorkflowAssistanceService assistance, CancellationToken ct) =>
        assistance.GetAsync(projectId, mode, meetingId, ct);

    [HttpPost("/api/v1/projects/{projectId:long}/ai/setup/apply")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<ApplyProjectSetupResultDto>(200)]
    public Task<ApplyProjectSetupResultDto> ApplyProjectSetup(long projectId, [FromBody] ApplyProjectSetupRequest request,
        [FromServices] IAiSetupService setup, CancellationToken ct) =>
        setup.ApplyProjectSetupAsync(projectId, request, ct);

    [HttpPost("ai/rubric-setup/apply")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<ApplyRubricSetupResultDto>(200)]
    public Task<ApplyRubricSetupResultDto> ApplyRubricSetup([FromBody] ApplyRubricSetupRequest request,
        [FromServices] IAiSetupService setup, CancellationToken ct) =>
        setup.ApplyRubricSetupAsync(request, ct);

    [HttpPost("ai/review-gate-setup/apply")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<ApplyReviewGateSetupResultDto>(200)]
    public Task<ApplyReviewGateSetupResultDto> ApplyReviewGateSetup([FromBody] ApplyReviewGateSetupRequest request,
        [FromServices] IAiSetupService setup, CancellationToken ct) =>
        setup.ApplyReviewGateSetupAsync(request, ct);

    [HttpPost("ai/topic-batch-setup/apply")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<ApplyTopicBatchSetupResultDto>(200)]
    public Task<ApplyTopicBatchSetupResultDto> ApplyTopicBatchSetup([FromBody] ApplyTopicBatchSetupRequest request,
        [FromServices] IAiSetupService setup, CancellationToken ct) =>
        setup.ApplyTopicBatchSetupAsync(request, ct);

    [HttpPost("ai/cold-template-setup/apply")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<ApplyColdTemplateSetupResultDto>(200)]
    public Task<ApplyColdTemplateSetupResultDto> ApplyColdTemplateSetup([FromBody] ApplyColdTemplateSetupRequest request,
        [FromServices] IAiSetupService setup, CancellationToken ct) =>
        setup.ApplyColdTemplateSetupAsync(request, ct);

    [HttpPost("ai/milestone-template-setup/apply")]
    [Authorize(Roles = AppRoles.DepartmentStaff)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<ApplyMilestoneTemplateSetupResultDto>(200)]
    public Task<ApplyMilestoneTemplateSetupResultDto> ApplyMilestoneTemplateSetup([FromBody] ApplyMilestoneTemplateSetupRequest request,
        [FromServices] IAiSetupService setup, CancellationToken ct) =>
        setup.ApplyMilestoneTemplateSetupAsync(request, ct);

    [HttpGet("assistant/review-rubrics")]
    [AiFeatureGate(AiFeatureArea.DeliverableReview)]
    public Task<IReadOnlyList<AssistantRubricOption>> ReviewRubrics([FromQuery] long projectId, CancellationToken ct) => service.ReviewRubricsAsync(projectId, ct);
    [HttpPost("/api/v1/projects/{projectId:long}/ai/deliverables/{deliverableVersionId:long}/review")]
    [AiFeatureGate(AiFeatureArea.DeliverableReview)]
    public Task<DeliverableReviewResponseDto> ReviewDeliverable(long projectId, long deliverableVersionId, DeliverableReviewRequest request,
        [FromServices] IDeliverableReviewService reviews, CancellationToken ct) => reviews.ReviewAsync(projectId, deliverableVersionId, request, ct);

    [HttpGet("/api/v1/projects/{projectId:long}/ai/deliverables/{deliverableVersionId:long}/review-options")]
    [AiFeatureGate(AiFeatureArea.DeliverableReview)]
    public Task<DeliverableReviewOptions> ReviewOptions(long projectId, long deliverableVersionId,
        [FromServices] IDeliverableReviewService reviews, CancellationToken ct) => reviews.OptionsAsync(projectId, deliverableVersionId, ct);

    [HttpGet("/api/v1/projects/{projectId:long}/ai/deliverable-reviews")]
    [AiFeatureGate(AiFeatureArea.DeliverableReview)]
    public Task<PagedResult<DeliverableReviewResponseDto>> ReviewHistory(long projectId,
        [FromServices] IDeliverableReviewService reviews, CancellationToken ct, long? deliverableVersionId = null, int page = 1, int pageSize = 20) =>
        reviews.ListAsync(projectId, deliverableVersionId, page, pageSize, ct);

    [HttpGet("/api/v1/projects/{projectId:long}/ai/deliverable-reviews/{runId:long}")]
    [AiFeatureGate(AiFeatureArea.DeliverableReview)]
    public Task<DeliverableReviewResponseDto> ReviewRun(long projectId, long runId,
        [FromServices] IDeliverableReviewService reviews, CancellationToken ct) => reviews.GetAsync(projectId, runId, ct);
    [HttpPost("assistant/ask")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<AcademicAssistantResponseDto>(200)]
    public Task<AcademicAssistantResponseDto> Ask(AcademicAssistantAskRequest request, CancellationToken ct) => service.AskAsync(request, ct);

    [HttpPost("assistant/ask-with-files")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(UploadPolicies.MultipartTransportCeiling)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadPolicies.MultipartTransportCeiling)]
    [ProducesResponseType<AcademicAssistantResponseDto>(200)]
    public async Task<AcademicAssistantResponseDto> AskWithFiles([FromForm] AssistantFilesForm input, CancellationToken ct)
    {
        if (input.Files.Count > UploadPolicies.AcademicAssistantMaxFiles || input.Files.Sum(f => f.Length) > UploadPolicies.AcademicAssistantTotalLimit || input.Files.Any(f => f.Length is 0 or > UploadPolicies.AcademicAssistantFileLimit))
            throw new ArgumentException("Tối đa 4 tệp, mỗi tệp 10 MB và tổng 20 MB.");
        var files = new List<AssistantUpload>();
        foreach (var file in input.Files)
        {
            using var stream = new MemoryStream();
            await file.CopyToAsync(stream, ct);
            files.Add(new(file.FileName, stream.ToArray()));
        }
        return await service.AskWithFilesAsync(input.ToRequest(), files, ct);
    }

    [HttpPost("assistant/conversations")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<AssistantConversationDto> CreateConversation(CreateAssistantConversationRequest request, CancellationToken ct) => service.CreateConversationAsync(request, ct);

    [HttpGet("assistant/conversations")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<IReadOnlyList<AssistantConversationDto>> Conversations([FromQuery] long? projectId, [FromQuery] long? beforeId, [FromQuery] string? search, CancellationToken ct) => service.ConversationsAsync(projectId, beforeId, ct, search);

    [HttpGet("assistant/conversations/{id:long}")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<AssistantConversationDetailDto> Conversation(long id, [FromQuery] long? beforeTurnId, CancellationToken ct) => service.ConversationAsync(id, beforeTurnId, ct);

    [HttpPatch("assistant/conversations/{id:long}")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<AssistantConversationDto>(200)]
    public Task<AssistantConversationDto> UpdateConversation(long id, [FromBody] UpdateAssistantConversationRequest request, CancellationToken ct) => service.UpdateConversationAsync(id, request, ct);

    [HttpGet("assistant/conversations/{id:long}/download")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public async Task<IActionResult> DownloadConversation(long id, [FromQuery] string format = "md", CancellationToken ct = default)
    {
        var file = await service.ExportConversationAsync(id, format, ct);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpDelete("assistant/conversations/{id:long}")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public async Task<IActionResult> DeleteConversation(long id, CancellationToken ct) { await service.DeleteConversationAsync(id, ct); return NoContent(); }

    [HttpPost("assistant/runs/{id:long}/feedback")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<AssistantFeedbackDto>(200)]
    public Task<AssistantFeedbackDto> SubmitFeedback(long id, [FromBody] SubmitAssistantFeedbackRequest request, CancellationToken ct) => service.SubmitFeedbackAsync(id, request, ct);

    [HttpGet("assistant/projects")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [ProducesResponseType<IReadOnlyList<AssistantProjectOptionDto>>(200)]
    public Task<IReadOnlyList<AssistantProjectOptionDto>> AccessibleProjects(CancellationToken ct) => service.AccessibleProjectsAsync(ct);

    [HttpGet("assistant/runs/{id:long}/citations/{index:int}")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public async Task<KnowledgeCitationDto> Citation(long id, int index, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return await service.CitationAsync(id, index, ct);
    }

    [HttpPost("assistant/stream")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [Consumes("multipart/form-data")]
    [Produces("application/x-ndjson")]
    [RequestSizeLimit(UploadPolicies.MultipartTransportCeiling)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadPolicies.MultipartTransportCeiling)]
    public async Task Stream([FromForm] AssistantFilesForm input, CancellationToken ct)
    {
        if (input.Files.Count > UploadPolicies.AcademicAssistantMaxFiles || input.Files.Sum(f => f.Length) > UploadPolicies.AcademicAssistantTotalLimit || input.Files.Any(f => f.Length is 0 or > UploadPolicies.AcademicAssistantFileLimit))
            throw new ArgumentException("Tối đa 4 tệp, mỗi tệp 10 MB và tổng 20 MB.");
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        // Audit uses this after the response begins, so allocate its header before streaming.
        _ = requestContext.CorrelationId;
        var lastPreviewAt = 0L;
        var statusEmitted = false;
        async Task WriteFrame(AssistantStreamEvent item)
        {
            if (!Response.HasStarted) Response.ContentType = "application/x-ndjson; charset=utf-8";
            await Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(item, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) + "\n", ct);
            await Response.Body.FlushAsync(ct);
        }
        async Task Emit(AssistantStreamEvent item)
        {
            // E2E-51: Defer the initial status frame until the service passes auth/scope/rate-limit checks
            // and begins streaming, so 401/403/429/503 errors still produce proper HTTP status codes.
            if (!statusEmitted && item.Type != "error")
            {
                statusEmitted = true;
                if (item.Type != "status")
                    await WriteFrame(new("status", "Đang kiểm tra dữ liệu và quyền truy cập…"));
            }
            // Provider deltas can arrive once per token. Flushing each one through
            // the tunnel creates backpressure and delays the completed response;
            // the final event still contains the complete answer.
            if (item.Type == "preview")
            {
                var now = Stopwatch.GetTimestamp();
                if (lastPreviewAt != 0 && Stopwatch.GetElapsedTime(lastPreviewAt, now) < TimeSpan.FromMilliseconds(100)) return;
                lastPreviewAt = now;
            }
            await WriteFrame(item);
        }
        try
        {
            // E2E-51: Buffer files before emitting the first NDJSON line so auth/rate-limit/availability errors return proper 401/403/429/503 status codes.
            var files = new List<AssistantUpload>();
            foreach (var file in input.Files)
            {
                using var buffer = new MemoryStream(); await file.CopyToAsync(buffer, ct);
                files.Add(new(file.FileName, buffer.ToArray()));
            }
            var result = await service.AskStreamingAsync(input.ToRequest(), files, Emit, ct);
            await Emit(new("completed", Response: result));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (Response.HasStarted)
        {
            logger.LogWarning("Assistant stream could not complete: {FailureType}; {FailureLocation}", ex.GetType().Name, ex.StackTrace);
            await Emit(new("error", "Chưa lưu được câu trả lời. Mở lại lịch sử để kiểm tra trước khi gửi lại."));
        }
    }

    [HttpGet("assistant/runs/{id:long}/download")]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public async Task<IActionResult> Download(long id, [FromQuery] string format = "md", CancellationToken ct = default)
    {
        var file = await service.ExportAsync(id, format, ct);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpGet("knowledge-documents")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<PagedResult<KnowledgeDocumentDto>> List([FromQuery] long? departmentId, [FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) => service.ListAsync(departmentId, status, page, pageSize, ct);

    [HttpPost("knowledge-documents")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public async Task<ActionResult<KnowledgeDocumentDto>> Create(CreateKnowledgeDocumentRequest request, CancellationToken ct) => CreatedAtAction(nameof(List), await service.CreateAsync(request, ct));

    [HttpPost("knowledge-documents/{id:long}/versions")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<KnowledgeVersionDto> AddVersion(long id, CreateKnowledgeVersionRequest request, CancellationToken ct) => service.AddVersionAsync(id, request, ct);

    [HttpPost("knowledge-documents/{id:long}/publish")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<KnowledgeVersionDto> Publish(long id, CancellationToken ct) => service.PublishAsync(id, ct);

    [HttpPost("knowledge-documents/{id:long}/retire")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<KnowledgeDocumentDto> Retire(long id, CancellationToken ct) => service.RetireAsync(id, ct);

    [HttpGet("knowledge-documents/{id:long}/history")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<IReadOnlyList<KnowledgeVersionDto>> History(long id, CancellationToken ct) => service.HistoryAsync(id, ct);

    [HttpPost("knowledge-documents/{id:long}/reindex")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    public Task<KnowledgeVersionDto> Reindex(long id, CancellationToken ct) => service.ReindexAsync(id, ct);

    [HttpPost("knowledge-documents/extract-preview")]
    [Authorize(Policy = AuthorizationPolicies.AcademicManagement)]
    [AiFeatureGate(AiFeatureArea.Knowledge)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(UploadPolicies.MultipartTransportCeiling)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadPolicies.MultipartTransportCeiling)]
    [ProducesResponseType<KnowledgeExtractPreviewDto>(200)]
    public async Task<KnowledgeExtractPreviewDto> ExtractKnowledgePreview([FromForm] KnowledgeExtractPreviewForm input, CancellationToken ct)
    {
        AssistantUpload? upload = null;
        if (input.File is not null)
        {
            if (input.File.Length is 0 or > UploadPolicies.AcademicAssistantFileLimit)
                throw new ArgumentException("Tệp trích xuất tối đa 10 MB và không được rỗng.");
            using var ms = new MemoryStream();
            await input.File.CopyToAsync(ms, ct);
            upload = new AssistantUpload(input.File.FileName, ms.ToArray());
        }
        return await service.ExtractKnowledgePreviewAsync(upload, input.DepartmentDocumentId, ct);
    }
}

public sealed class KnowledgeExtractPreviewForm
{
    public IFormFile? File { get; set; }
    public long? DepartmentDocumentId { get; set; }
}

public sealed class AssistantFilesForm
{
    public string Query { get; set; } = "";
    public string Scope { get; set; } = "ACADEMIC";
    public long? ProjectId { get; set; }
    public long? ConversationId { get; set; }
    public int? ExpectedRevision { get; set; }
    public string? PageContext { get; set; }
    public string? DraftKind { get; set; }
    public string? ToolMode { get; set; }
    public long? RubricId { get; set; }
    public long? ProjectPeriodId { get; set; }
    public List<IFormFile> Files { get; set; } = [];
    public AcademicAssistantAskRequest ToRequest() => new(Query, Scope, ProjectId, ConversationId, ExpectedRevision, PageContext, DraftKind, ToolMode, RubricId, ProjectPeriodId);
}
