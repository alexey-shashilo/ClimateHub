using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClimateHub.Modules.Commands.Infrastructure;

public class CommandTimeoutOptions
{
    public const string SectionName = "CommandTimeout";

    public TimeSpan ExecutionTimeout { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan QueuedTimeout { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromSeconds(30);
    public int InitialDelayMs { get; set; } = 10000;
}

public class CommandTimeoutWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<CommandTimeoutOptions> _options;
    private readonly ILogger<CommandTimeoutWorker> _logger;

    public CommandTimeoutWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<CommandTimeoutOptions> options,
        ILogger<CommandTimeoutWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("CommandTimeoutWorker started");
        await Task.Delay(_options.Value.InitialDelayMs, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var cmdRepo = scope.ServiceProvider.GetRequiredService<ICommandRepository>();
                var opts = _options.Value;

                var staleness = DateTimeOffset.UtcNow.Add(-opts.ExecutionTimeout);
                var staleCommands = await cmdRepo.GetStaleAsync(staleness, stoppingToken);

                var queuedCutoff = DateTimeOffset.UtcNow.Add(-opts.QueuedTimeout);
                var stuckQueued = await cmdRepo.GetStuckQueuedAsync(queuedCutoff, stoppingToken);
                foreach (var candidate in staleCommands.Concat(stuckQueued))
                {
                    try
                    {
                        using var commandScope = _scopeFactory.CreateScope();
                        var db = commandScope.ServiceProvider.GetRequiredService<CommandsDbContext>();
                        await using var tx = await db.Database.BeginTransactionAsync(stoppingToken);
                        var cmd = await db.Commands.SingleOrDefaultAsync(c => c.Id == candidate.Id, stoppingToken);
                        if (cmd is null || cmd.Version != candidate.Version) continue;
                        cmd.Timeout();
                        await db.SaveChangesAsync(stoppingToken);
                        await CommandTerminalEvents.EnqueueAsync(commandScope.ServiceProvider, tx, cmd, stoppingToken);
                        await tx.CommitAsync(stoppingToken);
                        _logger.LogInformation("Command {Id} timed out", cmd.Id);
                    }
                    catch (DbUpdateConcurrencyException) { }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Failed to timeout command {Id}", candidate.Id);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CommandTimeoutWorker error");
            }

            await Task.Delay(_options.Value.ScanInterval, stoppingToken);
        }
    }
}
