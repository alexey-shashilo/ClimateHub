using ClimateHub.Modules.EngineeringSystems.Domain;
using ClimateHub.Modules.EngineeringSystems.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClimateHub.Modules.EngineeringSystems.Application;

public sealed class AllocatedDispatchRecoveryWorker(
    IServiceScopeFactory scopes, ILogger<AllocatedDispatchRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try { await ReconcileOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Allocated dispatch recovery scan failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task ReconcileOnceAsync(CancellationToken ct = default)
    {
        IReadOnlyCollection<Guid> candidates;
        await using (var scan = scopes.CreateAsyncScope())
            candidates = await scan.ServiceProvider.GetRequiredService<ICommandPlanRepository>()
                .GetRecoverableAllocatedIdsAsync(ct);

        foreach (var id in candidates)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var plans = scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>();
                await using var dispatchLock = await plans.TryAcquireDispatchLockAsync(id, ct);
                if (dispatchLock is null) continue;

                // Reload under the lock: the writer could have finished since the candidate scan.
                var plan = await plans.GetByIdAsync(id, ct);
                if (plan is not { Status: CommandPlanStatus.Allocated, UsesDispatchRecoveryProtocol: true }) continue;

                plan.AbortAllocatedDispatch(EngineeringErrors.AllocatedDispatchInterruptedBeforeSend);
                if (plan.RequiresDispatchReconciliation)
                {
                    await plans.UpdateAsync(plan, ct);
                    logger.LogWarning("Interrupted engineering dispatch {PlanId} requires manual reconciliation; reservations retained", id);
                }
                else
                {
                    await scope.ServiceProvider.GetRequiredService<ResourceManager>().ReleaseAsync(plan, ct);
                    logger.LogInformation("Recovered interrupted engineering dispatch {PlanId} before send", id);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogError(ex, "Allocated dispatch recovery failed for plan {PlanId}", id); }
        }
    }
}
