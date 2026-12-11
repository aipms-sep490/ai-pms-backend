using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.V52.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AIPMS.Api.Services;

public sealed class EduNextReminderWorker(
    IServiceScopeFactory scopes,
    IConfiguration config,
    TimeProvider clock,
    ILogger<EduNextReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var enabled = config.GetValue("EduNextReminder:Enabled", true);
        if (!enabled) return;

        var intervalSeconds = Math.Clamp(config.GetValue("EduNextReminder:IntervalSeconds", 3600), 60, 86400);
        var batchSize = Math.Clamp(config.GetValue("EduNextReminder:BatchSize", 100), 1, 200);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(batchSize, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "EduNext submission reminder sweep failed; retrying at next interval.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task SweepAsync(int batchSize, CancellationToken ct)
    {
        long cursor = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<long> ids;

            await using (var scope = scopes.CreateAsyncScope())
            {
                ids = await scope.ServiceProvider.GetRequiredService<IEduNextReminderService>()
                    .GetPendingProjectIdsAsync(cursor, batchSize, ct);
            }

            if (ids.Count == 0) return;

            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IEduNextReminderService>()
                        .ProcessProjectAsync(id, clock.GetUtcNow().UtcDateTime, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "EduNext submission reminder failed for project {ProjectId}.", id);
                }
            }

            cursor = ids[^1];
        }
    }
}
