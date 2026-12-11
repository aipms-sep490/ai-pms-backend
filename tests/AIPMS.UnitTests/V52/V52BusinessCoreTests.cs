using AIPMS.Application.Common.Exceptions;
using AIPMS.Infrastructure.Services.Projects;
using AIPMS.Infrastructure.Services.V52;

namespace AIPMS.UnitTests.V52;

public sealed class V52BusinessCoreTests
{
    [Fact]
    public async Task FapResultSyncAdapter_ReturnsNotConnectedWithConfiguredUrl()
    {
        var adapter = new FapResultSyncAdapter();
        var dto = await adapter.GetProjectExternalResultAsync(42, "https://fap.fpt.edu.vn");
        Assert.Equal(42, dto.ProjectId);
        Assert.Equal("FAP", dto.Provider);
        Assert.Equal("NOT_CONNECTED", dto.ConnectionStatus);
        Assert.Equal("https://fap.fpt.edu.vn", dto.FapPortalUrl);
        Assert.Null(dto.LastSyncedAt);
    }

    [Fact]
    public void DeliverableReviewAnalyzer_UsesNeutralV52Labels_NeverPassOrReady()
    {
        var criteria = new[]
        {
            new ReviewCriterionSource(1, null, "Kiến trúc", "Sơ đồ hệ thống"),
            new ReviewCriterionSource(2, null, "Kiểm thử", "Kịch bản kiểm thử")
        };

        var fallback = DeliverableReviewAnalyzer.Fallback(criteria, "Báo cáo mô tả phần kiến trúc.");
        Assert.DoesNotContain(fallback.Criteria, c => c.Status is "PASS" or "READY" or "PARTIAL" or "MISSING");
        Assert.Equal("NEEDS_REVIEW", fallback.Criteria[0].Status);
        Assert.Equal("NOT_FOUND", fallback.Criteria[1].Status);
    }

    [Fact]
    public void WorkflowErrorCodes_ContainsAllV52ErrorCodes()
    {
        Assert.Equal("FEATURE_DECOMMISSIONED_V5", WorkflowErrorCodes.FeatureDecommissionedV5);
        Assert.Equal("MAJOR_QUOTA_FULL", WorkflowErrorCodes.MajorQuotaFull);
        Assert.Equal("PEER_VOTING_REQUIRED", WorkflowErrorCodes.PeerVotingRequired);
        Assert.Equal("MENTOR_MKT_REVIEW_REQUIRED", WorkflowErrorCodes.MentorMktReviewRequired);
        Assert.Equal("DEFENSE_NOT_ELIGIBLE", WorkflowErrorCodes.DefenseNotEligible);
        Assert.Equal("BOX_VOTING_SUM_INVALID", WorkflowErrorCodes.BoxVotingSumInvalid);
        Assert.Equal("LOW_RATING_COMMENT_REQUIRED", WorkflowErrorCodes.LowRatingCommentRequired);
    }
}
