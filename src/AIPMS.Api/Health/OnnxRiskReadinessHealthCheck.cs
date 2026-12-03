using AIPMS.Application.Abstractions.AI;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AIPMS.Api.Health;

/// <summary>
/// Reports readiness of the optional local ONNX Supervised ML Progress Risk model on /health/ready.
/// Never leaks raw local filesystem paths in health responses.
/// </summary>
public sealed class OnnxRiskReadinessHealthCheck(
    IConfiguration configuration,
    IMlProgressRiskPredictor? predictor = null) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var enabled = bool.TryParse(configuration["AiAssistant:ProgressRiskMlEnabled"], out var flag) && flag;
        if (!enabled)
            return Task.FromResult(HealthCheckResult.Healthy("disabled"));

        if (predictor is { IsAvailable: true })
            return Task.FromResult(HealthCheckResult.Healthy("ok"));

        var required = bool.TryParse(configuration["HealthChecks:RequireOnnxRisk"], out var req) && req;
        var reason = predictor is null ? "predictor_unregistered" : "model_unavailable";
        return Task.FromResult(required
            ? HealthCheckResult.Unhealthy(reason)
            : HealthCheckResult.Degraded(reason));
    }
}
