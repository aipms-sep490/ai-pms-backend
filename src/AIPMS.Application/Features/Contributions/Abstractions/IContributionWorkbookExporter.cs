using AIPMS.Application.Features.Contributions.DTOs;

namespace AIPMS.Application.Features.Contributions.Abstractions;

public interface IContributionWorkbookExporter
{
    byte[] Export(long projectId, ContributionSummaryDto summary, bool isSnapshot);
}
