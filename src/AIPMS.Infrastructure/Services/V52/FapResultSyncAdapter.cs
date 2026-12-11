using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.V52;
using AIPMS.Application.Features.V52.Abstractions;

namespace AIPMS.Infrastructure.Services.V52;

public sealed class FapResultSyncAdapter : IExternalResultSyncAdapter
{
    public Task<ExternalResultDto> GetProjectExternalResultAsync(long projectId, string fapUrl, CancellationToken ct = default)
    {
        var result = new ExternalResultDto(
            ProjectId: projectId,
            Provider: "FAP",
            ConnectionStatus: "NOT_CONNECTED",
            FapPortalUrl: fapUrl,
            LastSyncedAt: null,
            Message: "Điểm chính thức và kết quả tốt nghiệp được Nhà trường công bố trên cổng FAP. AI-PMS sẽ tự động đồng bộ khi kết nối API FAP được kích hoạt.");
        return Task.FromResult(result);
    }
}
