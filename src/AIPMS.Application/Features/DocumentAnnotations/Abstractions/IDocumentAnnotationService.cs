using System.Threading;
using System.Threading.Tasks;

namespace AIPMS.Application.Features.DocumentAnnotations.Abstractions;

public interface IDocumentAnnotationService
{
    Task<DocumentAnnotationListDto> ListAsync(
        long projectId,
        string targetType,
        long targetId,
        int fileVersion,
        string? visibility = null,
        string? status = null,
        CancellationToken ct = default);

    Task<DocumentAnnotationDto> CreateAsync(
        long projectId,
        CreateDocumentAnnotationRequest request,
        CancellationToken ct = default);

    Task<PublishAnnotationBatchResultDto> PublishBatchAsync(
        long projectId,
        PublishAnnotationBatchRequest request,
        CancellationToken ct = default);

    Task<DocumentAnnotationDto> UpdateAsync(
        long projectId,
        long annotationId,
        UpdateDocumentAnnotationRequest request,
        CancellationToken ct = default);

    Task DeleteAsync(
        long projectId,
        long annotationId,
        CancellationToken ct = default);

    Task<DocumentAnnotationReplyDto> AddReplyAsync(
        long projectId,
        long annotationId,
        AddAnnotationReplyRequest request,
        CancellationToken ct = default);

    Task<ConvertAnnotationToTaskResultDto> ConvertToTaskAsync(
        long projectId,
        long annotationId,
        ConvertAnnotationToTaskRequest request,
        CancellationToken ct = default);

    Task<RevisionChecklistDto> GetRevisionChecklistAsync(
        long projectId,
        string targetType,
        long targetId,
        int previousVersion,
        CancellationToken ct = default);

    Task<DocumentAnnotationSummaryDto> GetSummaryAsync(
        long projectId,
        string? targetType = null,
        IReadOnlyList<long>? targetIds = null,
        bool includeItems = false,
        CancellationToken ct = default);
}
