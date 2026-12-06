using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.ProgressReports.DTOs;

namespace AIPMS.Application.Features.ProgressReports.Abstractions;

public interface IProgressReportEvidenceService
{
    Task<ProgressReportEvidenceCandidatesResponse> GetEvidenceAsync(long reportId, CancellationToken ct = default);
    Task<BundleProgressReportEvidenceResultDto> BundleEvidenceAsync(long reportId, BundleProgressReportEvidenceRequest request, CancellationToken ct = default);
    Task<int> AutoAttachPeriodMeetingMinutesOnSubmitAsync(long reportId, long actorId, CancellationToken ct = default) => Task.FromResult(0);
}
