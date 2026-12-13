using ClimateHub.Modules.Commands.Contracts;
using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Domain.Repositories;
using NeedsDomain = ClimateHub.Modules.Needs.Domain;
using NeedsDomainRepos = ClimateHub.Modules.Needs.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClimateHub.Modules.Needs.Infrastructure;

public class CommandTerminalEventHandlers
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CommandTerminalEventHandlers> _logger;

    public CommandTerminalEventHandlers(IServiceScopeFactory scopeFactory, ILogger<CommandTerminalEventHandlers> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task HandleCommandTerminalEventAsync(CommandId commandId, string terminalStatus,
        string? needId = null, Guid? buildingId = null, CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var needRepo = scope.ServiceProvider.GetRequiredService<NeedsDomainRepos.INeedRepository>();
            var evalService = scope.ServiceProvider.GetRequiredService<NeedEvaluationService>();

            var status = Enum.Parse<CommandStatus>(terminalStatus, ignoreCase: true);

            // Find the need that owns this command. Prefer the explicit NeedId carried by the
            // command's correlation; fall back to scanning active needs by ActiveCommandId.
            NeedsDomain.Need? need = null;
            if (Guid.TryParse(needId, out var needGuid))
            {
                need = await needRepo.GetByIdAsync(NeedsDomain.NeedId.From(needGuid), ct);
            }

            if (need is null)
            {
                var activeNeeds = await needRepo.GetActiveAsync(ct);
                var match = activeNeeds.FirstOrDefault(n => n.ActiveCommandId == new NeedsDomain.CommandId(commandId.Value));
                if (match is null)
                {
                    _logger.LogDebug("No active need found for command {CommandId}", commandId);
                    return;
                }
                need = await needRepo.GetByIdAsync(match.Id, ct);
            }

            if (need is null)
            {
                _logger.LogDebug("No active need found for command {CommandId}", commandId);
                return;
            }

            // Correlation identifies the Need, not ownership of an individual command.
            // Never bind a step of a Climate plan as a direct Need command.
            if (!NeedEvaluationService.IsClimateLinked(need.SelectedEngineeringSystemId, need.ActiveCommandPlanId)
                && need.ActiveCommandId != new NeedsDomain.CommandId(commandId.Value))
                return;

            var trigger = status switch
            {
                CommandStatus.Succeeded => NeedsDomain.NeedEvaluationTrigger.CommandSucceeded,
                CommandStatus.Failed => NeedsDomain.NeedEvaluationTrigger.CommandFailed,
                CommandStatus.TimedOut => NeedsDomain.NeedEvaluationTrigger.CommandTimedOut,
                CommandStatus.Cancelled => NeedsDomain.NeedEvaluationTrigger.CommandCancelled,
                CommandStatus.Rejected => NeedsDomain.NeedEvaluationTrigger.CommandRejected,
                _ => NeedsDomain.NeedEvaluationTrigger.PeriodicReconciliation
            };

            await evalService.HandleCommandTerminalEventAsync(need.Id, new NeedsDomain.CommandId(commandId.Value),
                status.ToString(), trigger, ct: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to handle command terminal event for {CommandId}", commandId);
        }
    }
}
