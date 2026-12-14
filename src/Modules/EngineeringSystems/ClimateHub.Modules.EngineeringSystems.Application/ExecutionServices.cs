using ClimateHub.Modules.Commands.Contracts;
using ClimateHub.Modules.Devices.Contracts;
using ClimateHub.Modules.EngineeringSystems.Domain;
using ClimateHub.Modules.EngineeringSystems.Domain.Repositories;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace ClimateHub.Modules.EngineeringSystems.Application;

public class EngineeringDeviceSelector
{
    private readonly IDevicesModule _devicesModule;
    private readonly ICapabilityCatalog _capabilityCatalog;

    public EngineeringDeviceSelector(IDevicesModule devicesModule, ICapabilityCatalog capabilityCatalog)
    {
        _devicesModule = devicesModule; _capabilityCatalog = capabilityCatalog;
    }

    public async Task<DeviceSelectionResult> SelectByBindingAsync(
        EngineeringSystem system, string role, string deviceCapabilityCode,
        CancellationToken ct = default)
    {
        var bindings = system.DeviceBindings
            .Where(b => b.Role == role)
            .OrderBy(b => b.Priority)
            .ToList();

        if (bindings.Count == 0)
            return new DeviceSelectionResult(null, EngineeringErrors.RequiredDeviceNotFound);

        var preferred = bindings.FirstOrDefault(b => b.Enabled);
        if (preferred is null)
            return new DeviceSelectionResult(null, EngineeringErrors.RequiredDeviceNotFound);

        var deviceId = DeviceId.From(preferred.DeviceId);
        var exists = await _devicesModule.DeviceExistsAsync(deviceId, ct);
        if (!exists)
            return new DeviceSelectionResult(null, EngineeringErrors.RequiredDeviceNotFound);

        var hasCap = await _devicesModule.DeviceHasCapabilityAsync(deviceId, deviceCapabilityCode, ct);
        if (!hasCap)
            return new DeviceSelectionResult(null, EngineeringErrors.RequiredDeviceNotFound);

        var def = await _capabilityCatalog.GetDefinitionAsync(deviceCapabilityCode, ct);
        if (def is null || !def.Writable)
            return new DeviceSelectionResult(null, EngineeringErrors.RequiredDeviceNotFound);

        return new DeviceSelectionResult(deviceId, null);
    }

    public async Task<DeviceSelectionResult> SelectByRoleAsync(
        EngineeringSystem system, string role, string deviceCapabilityCode,
        CancellationToken ct = default)
    {
        return await SelectByBindingAsync(system, role, deviceCapabilityCode, ct);
    }

    /// <summary>
    /// Selects a commandable device for the system. Prefers an explicit device binding for the
    /// requested role; when the system has no binding (e.g. a freshly created system that is not
    /// yet bound to hardware), falls back only to a compatible device in the requested room.
    /// </summary>
    public async Task<DeviceSelectionResult> SelectByRoleForRoomAsync(
        EngineeringSystem system, string role, string deviceCapabilityCode,
        RoomId roomId, CancellationToken ct = default)
    {
        var bound = await SelectByBindingAsync(system, role, deviceCapabilityCode, ct);
        if (bound.IsSuccess)
            return bound;
        if (system.DeviceBindings.Any(b => b.Role == role)) return bound;
        if (await _capabilityCatalog.GetDefinitionAsync(deviceCapabilityCode, ct) is not { Writable: true }) return bound;

        var roomDevices = await _devicesModule.GetRoomDevicesAsync(roomId, ct);

        // Prefer a device that looks like it serves the requested role (e.g. a fan/ventilation
        // actuator) so the command reaches an actual actuator rather than a passive sensor.
        var roleKeywords = (role.ToLowerInvariant(), deviceCapabilityCode.ToLowerInvariant()) switch
        {
            (var r, var c) when r.Contains("fan") || c.Contains("fan-speed") => new[] { "fan" },
            (var r, var c) when r.Contains("damper") || c.Contains("damper") => new[] { "damper", "fan" },
            _ => Array.Empty<string>()
        };

        var capableDevices = new List<DeviceBriefDto>();
        foreach (var device in roomDevices)
        {
            if (await _devicesModule.DeviceHasCapabilityAsync(device.Id, deviceCapabilityCode, ct))
                capableDevices.Add(device);
        }
        var namedDevices = capableDevices.Where(d => d.Name is not null &&
            roleKeywords.Any(k => d.Name.Contains(k, StringComparison.OrdinalIgnoreCase))).ToList();
        var candidates = namedDevices.Count > 0 ? namedDevices : capableDevices;

        if (candidates.Count == 1) return new DeviceSelectionResult(candidates[0].Id, null);
        if (candidates.Count > 1) return new DeviceSelectionResult(null, EngineeringErrors.AmbiguousDevice);

        // No room device available; surface the underlying binding failure code.
        return new DeviceSelectionResult(null, bound.FailureCode);
    }
}

public record DeviceSelectionResult(DeviceId? DeviceId, string? FailureCode)
{
    public bool IsSuccess => DeviceId is not null;
}

public class CommandPlanExecutor
{
    private readonly ICommandsModule _commandsModule;
    private readonly ResourceManager _resourceManager;
    private readonly ICommandPlanRepository _planRepo;
    private readonly EngineeringDeviceSelector _deviceSelector;
    private readonly HvacSafeStopPlanner _safeStopPlanner;
    private readonly IServiceScopeFactory _scopeFactory;

    public CommandPlanExecutor(
        ICommandsModule commandsModule,
        ResourceManager resourceManager,
        ICommandPlanRepository planRepo,
        EngineeringDeviceSelector deviceSelector,
        HvacSafeStopPlanner safeStopPlanner,
        IServiceScopeFactory scopeFactory)
    {
        _commandsModule = commandsModule; _resourceManager = resourceManager;
        _planRepo = planRepo;
        _deviceSelector = deviceSelector; _safeStopPlanner = safeStopPlanner;
        _scopeFactory = scopeFactory;
    }

    public async Task<ExecutionResult> ExecuteAsync(CommandPlan plan, RoomId roomId,
        EngineeringSystem system, CancellationToken ct = default)
    {
        var reservation = await _resourceManager.ReserveAsync(plan, ct);
        if (!reservation.Success)
        {
            plan.Fail(reservation.FailureCode ?? EngineeringErrors.InsufficientResource);
            await _planRepo.UpdateAsync(plan, ct);
            return new ExecutionResult(false, reservation.FailureCode);
        }

        plan.Allocate();
        await _planRepo.UpdateAsync(plan, ct);

        var commands = new List<CommandIdDto>();

        foreach (var step in plan.Steps)
        {
            if (!string.IsNullOrEmpty(step.DeviceRole))
            {
                var selection = await _deviceSelector.SelectByRoleAsync(system, step.DeviceRole, step.CapabilityCode, ct);
                if (!selection.IsSuccess)
                {
                    plan.Fail($"{EngineeringErrors.RequiredDeviceNotFound}_{step.DeviceRole}");
                    await _resourceManager.ReleaseAsync(plan, ct);
                    return new ExecutionResult(false, selection.FailureCode);
                }
                step.DeviceId = selection.DeviceId!.Value.Value;
            }

            var commandId = await PrepareStepAsync(plan, step, ct);

            var parJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                speedPct = step.Operation == "control.fan-speed" || step.RequestedValue <= 100 ? step.RequestedValue : Math.Clamp(step.RequestedValue / 300.0 * 100, 0, 100),
                positionPct = step.Operation == "control.damper-position" || step.CapabilityCode.Contains("damper", StringComparison.OrdinalIgnoreCase) ? step.RequestedValue : Math.Clamp(step.RequestedValue / 300.0 * 100, 0, 100),
                levelPct = step.RequestedValue,
                enabled = step.RequestedValue > 0
            });

            var cmdReq = new CreateCommandRequestDto(
                BuildingId: system.BuildingId.ToString(),
                RoomId: roomId.ToString(),
                DeviceId: step.DeviceId?.ToString() ?? string.Empty,
                CapabilityCode: step.CapabilityCode,
                Operation: step.Operation,
                ParametersJson: parJson,
                CreatedBy: "system:engineering-systems",
                CorrelationId: plan.NeedId,
                RequestedCommandId: commandId);

            try
            {
                var cmd = await _commandsModule.CreateAsync(cmdReq, ct);
                commands.Add(cmd.CommandId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                step.Fail(ex.GetType().Name);
                plan.Fail($"COMMAND_CREATION_FAILED_{ex.GetType().Name}");
                await _resourceManager.ReleaseAsync(plan, ct);
                return new ExecutionResult(false, ex.Message);
            }
        }

        await FinishDispatchAsync(plan, ct);
        return new ExecutionResult(true, null, commands);
    }

    public async Task HandleCommandTerminalEventAsync(CommandPlan plan, Guid commandId, string commandStatus, CancellationToken ct = default)
    {
        // A fast device can finish before dispatch of the other steps. Let the outbox retry.
        if (plan.Status == CommandPlanStatus.Allocated)
            throw new InvalidOperationException($"Command plan {plan.Id} is still dispatching commands.");

        if (!plan.ApplyCommandTerminal(commandId, commandStatus)) return;
        // A terminal command result does not prove that a previously published output is off.
        if (plan.IsTerminal && plan.FailureCode != EngineeringErrors.HvacParallelDispatchRequiresReconciliation)
            await _resourceManager.ReleaseAsync(plan, ct);
        else
            await _planRepo.UpdateAsync(plan, ct);
    }

    public async Task<ExecutionResult> ExecuteHvacPlanAsync(CommandPlan plan, RoomId roomId,
        EngineeringSystem system, VentilationCommandPlanDefinition hvacPlan,
        CancellationToken ct = default)
    {
        var supplyCode = system.GetResource("supply_airflow_capacity") is not null
            ? "supply_airflow_capacity" : "airflow_capacity";
        var exhaustCode = system.GetResource("exhaust_airflow_capacity") is not null
            ? "exhaust_airflow_capacity" : "airflow_capacity";

        // The plan is created in Requested state by CommandPlan.Create. Advance it through the
        // valid activation path Requested -> Reserved -> Allocated -> Executing. Calling
        // SetPlanning() here (Planning) would make the later Reserve() an invalid transition.
        var supplyResource = system.GetResource(supplyCode);
        if (supplyResource is null || !supplyResource.CanAllocate(hvacPlan.TotalSupplyAirflow))
        {
            Console.WriteLine($"EXEC-DIAG: airflow capacity insufficient supplyCode={supplyCode} total={hvacPlan.TotalSupplyAirflow} resNull={supplyResource is null}");
            plan.Fail(EngineeringErrors.AirflowCapacityInsufficient);
            await _planRepo.UpdateAsync(plan, ct);
            return new ExecutionResult(false, EngineeringErrors.AirflowCapacityInsufficient);
        }
        supplyResource.Reserve(hvacPlan.TotalSupplyAirflow);
        plan.AddResourceAllocation(supplyCode, hvacPlan.TotalSupplyAirflow);

        var exhaustResource = system.GetResource(exhaustCode);
        if (exhaustResource is not null && supplyCode != exhaustCode)
        {
            if (!exhaustResource.CanAllocate(hvacPlan.TotalExhaustAirflow))
            {
                plan.Fail(EngineeringErrors.AirflowCapacityInsufficient);
                await _resourceManager.ReleaseAsync(plan, ct);
                return new ExecutionResult(false, EngineeringErrors.AirflowCapacityInsufficient);
            }
            exhaustResource.Reserve(hvacPlan.TotalExhaustAirflow);
            plan.AddResourceAllocation(exhaustCode, hvacPlan.TotalExhaustAirflow);
        }

        // Advance the plan through the valid lifecycle: Requested -> Reserved -> Allocated.
        // Without Reserve() the subsequent Allocate() would be an invalid transition and the
        // plan would never reach Executing, so no command would ever be dispatched.
        plan.Reserve();
        plan.Allocate();
        await _planRepo.UpdateAsync(plan, ct);

        var commands = new List<CommandIdDto>();
        var currentParallelGroup = new List<CommandPlanStep>();

        foreach (var step in plan.Steps.OrderBy(s => s.Sequence))
        {
            if (!string.IsNullOrEmpty(step.DeviceRole))
            {
                var selection = await _deviceSelector.SelectByRoleForRoomAsync(system, step.DeviceRole,
                    step.CapabilityCode, roomId, ct);
                if (!selection.IsSuccess)
                {
                    Console.WriteLine($"EXEC-DIAG: device role={step.DeviceRole} cap={step.CapabilityCode} failed={selection.FailureCode} bindings={system.DeviceBindings.Count} required={step.Required}");
                    if (!step.Required)
                    {
                        step.Fail(selection.FailureCode ?? "REQUIRED_SYSTEM_DEVICE_NOT_FOUND");
                        await _planRepo.UpdateAsync(plan, ct);
                        continue;
                    }
                    await ExecuteSafeStopAsync(plan, system, ct);
                    plan.Fail($"{EngineeringErrors.RequiredDeviceNotFound}_{step.DeviceRole}");
                    await _resourceManager.ReleaseAsync(plan, ct);
                    return new ExecutionResult(false, selection.FailureCode);
                }
                step.DeviceId = selection.DeviceId!.Value.Value;
            }

            if (step.ExecutionMode == ExecutionMode.Parallel)
            {
                currentParallelGroup.Add(step);
                continue;
            }

            if (currentParallelGroup.Count > 0)
            {
                var failure = await ExecuteParallelGroupAsync(currentParallelGroup, plan, system, roomId, commands, ct);
                if (failure is not null) return failure;
                currentParallelGroup.Clear();
            }

            var cmdResult = await ExecuteSingleStepAsync(step, plan, system, roomId, ct);
            if (cmdResult is null)
            {
                if (!step.Required)
                {
                    await _planRepo.UpdateAsync(plan, ct);
                    continue;
                }
                await ExecuteSafeStopAsync(plan, system, ct);
                plan.Fail($"STEP_FAILED_AT_SEQUENCE_{step.Sequence}");
                await _resourceManager.ReleaseAsync(plan, ct);
                return new ExecutionResult(false, step.FailureCode);
            }
            commands.Add(cmdResult.Value);
        }

        if (currentParallelGroup.Count > 0)
        {
            var failure = await ExecuteParallelGroupAsync(currentParallelGroup, plan, system, roomId, commands, ct);
            if (failure is not null) return failure;
        }

        await FinishDispatchAsync(plan, ct);
        return new ExecutionResult(plan.Status != CommandPlanStatus.Failed, plan.FailureCode, commands);
    }

    private async Task FinishDispatchAsync(CommandPlan plan, CancellationToken ct)
    {
        plan.StartExecuting();
        plan.FinishExecutionIfReady();
        if (plan.IsTerminal)
            await _resourceManager.ReleaseAsync(plan, ct);
        else
            await _planRepo.UpdateAsync(plan, ct);
    }

    private async Task<Guid> PrepareStepAsync(CommandPlan plan, CommandPlanStep step, CancellationToken ct)
    {
        var commandId = Guid.NewGuid();
        plan.StartStep(step, commandId);
        await _planRepo.UpdateAsync(plan, ct);
        return commandId;
    }

    private async Task<ExecutionResult?> ExecuteParallelGroupAsync(
        List<CommandPlanStep> steps, CommandPlan plan, EngineeringSystem system,
        RoomId roomId, List<CommandIdDto> commands, CancellationToken ct)
    {
        // Executed sequentially on purpose: each step persists the aggregate via the same scoped
        // DbContext, and overlapping SaveChanges/UpdateAsync calls would raise
        // "A second operation was started on this context instance".
        foreach (var step in steps)
        {
            var command = await ExecuteSingleStepAsync(step, plan, system, roomId, ct);
            if (command.HasValue)
                commands.Add(command.Value);
            else if (step.Required)
                return await AbortHvacParallelDispatchAsync(plan, step, commands, ct);
        }
        return null;
    }

    private async Task<ExecutionResult> AbortHvacParallelDispatchAsync(CommandPlan plan, CommandPlanStep failedStep,
        List<CommandIdDto> commands, CancellationToken ct)
    {
        var requiresReconciliation = false;
        foreach (var step in plan.Steps)
        {
            if (step.CommandId is { } id)
            {
                // Include the failing attempt: CreateAsync can throw after committing its command.
                var prevented = await TryPreventQueuedDispatchAsync(new CommandIdDto(id), ct);
                requiresReconciliation |= !prevented;
                if (prevented && !step.IsTerminal) step.Cancel();
            }
            else if (!step.IsTerminal)
            {
                step.Skip();
            }
        }

        var failureCode = requiresReconciliation
            ? EngineeringErrors.HvacParallelDispatchRequiresReconciliation
            : $"STEP_FAILED_AT_SEQUENCE_{failedStep.Sequence}";
        plan.Fail(failureCode);
        if (requiresReconciliation)
            await _planRepo.UpdateAsync(plan, ct);
        else
            await _resourceManager.ReleaseAsync(plan, ct);

        return new ExecutionResult(false, failureCode, commands);
    }

    private async Task<bool> TryPreventQueuedDispatchAsync(CommandIdDto id, CancellationToken ct)
    {
        try
        {
            // A failed Commands transaction can leave tracked changes behind. Inspect committed
            // state and cancel in a fresh scope per command, even when another cancellation fails.
            await using var scope = _scopeFactory.CreateAsyncScope();
            var commands = scope.ServiceProvider.GetRequiredService<ICommandsModule>();
            var status = await commands.GetStatusAsync(id, ct);
            // A missing row after an exception does not prove a failed commit could not land.
            if (status?.Status != "Queued") return false;

            var result = await commands.CancelAsync(id, ct);
            return result.Success && (await commands.GetStatusAsync(id, ct))?.Status == "Cancelled";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Do not queue a compensating setpoint: it can race with a published command/retry.
            Console.WriteLine($"EXEC-DIAG: queue cancellation could not be confirmed command={id} error={ex.GetType().Name}");
            return false;
        }
    }

    private async Task<CommandIdDto?> ExecuteSingleStepAsync(
        CommandPlanStep step, CommandPlan plan, EngineeringSystem system,
        RoomId roomId, CancellationToken ct)
    {
        var commandId = await PrepareStepAsync(plan, step, ct);

        var parJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            speedPct = step.RequestedValue,
            positionPct = step.RequestedValue,
            outputPct = step.RequestedValue,
            enabled = step.RequestedValue > 0
        });

        var cmdReq = new CreateCommandRequestDto(
                BuildingId: system.BuildingId.ToString(),
                RoomId: roomId.ToString(),
                DeviceId: step.DeviceId?.ToString() ?? string.Empty,
                CapabilityCode: step.CapabilityCode,
                Operation: step.Operation,
                ParametersJson: parJson,
                CreatedBy: "system:engineering-systems:hvac",
                CorrelationId: plan.NeedId,
                RequestedCommandId: commandId);

        try
        {
            var cmd = await _commandsModule.CreateAsync(cmdReq, ct);
            return cmd.CommandId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"EXEC-DIAG: command create failed step={step.CapabilityCode} op={step.Operation} dev={step.DeviceId} ex={ex.GetType().Name}:{ex.Message}");
            step.Fail(ex.GetType().Name);
            return null;
        }
    }

    private async Task ExecuteSafeStopAsync(CommandPlan plan, EngineeringSystem system, CancellationToken ct)
    {
        var stopSteps = _safeStopPlanner.PlanSafeStop(plan, system);
        foreach (var stopStep in stopSteps)
        {
            var selection = await _deviceSelector.SelectByRoleAsync(system, stopStep.DeviceRole!,
                stopStep.CapabilityCode, ct);
            if (!selection.IsSuccess) continue;

            var parJson = System.Text.Json.JsonSerializer.Serialize(new { speedPct = 0, positionPct = 15, outputPct = 0, enabled = false });
            var cmdReq = new CreateCommandRequestDto(
                BuildingId: system.BuildingId.ToString(),
                RoomId: null,
                DeviceId: selection.DeviceId!.Value.ToString()!,
                CapabilityCode: stopStep.CapabilityCode,
                Operation: stopStep.Operation,
                ParametersJson: parJson,
                CreatedBy: "system:engineering-systems:hvac-safe-stop",
                CorrelationId: null);

            try { await _commandsModule.CreateAsync(cmdReq, ct); }
            catch { }
        }
    }
}

public record ExecutionResult(bool Success, string? FailureCode, List<CommandIdDto>? CommandIds = null);
