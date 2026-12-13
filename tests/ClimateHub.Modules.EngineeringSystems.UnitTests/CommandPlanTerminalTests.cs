using ClimateHub.Modules.EngineeringSystems.Domain;

namespace ClimateHub.Modules.EngineeringSystems.UnitTests;

public class CommandPlanTerminalTests
{
    [Theory]
    [InlineData("Succeeded", true)]
    [InlineData("TimedOut", false)]
    public void RequiredFailure_WaitsForInFlightStepsAndDistinguishesUnconfirmedOutcome(string otherStatus, bool confirmed)
    {
        var first = new CommandPlanStep("fan", "set", 10);
        var second = new CommandPlanStep("fan", "set", 10);
        var plan = CommandPlan.Create(EngineeringSystemId.New(), "ventilation", "fan", 10, null, null,
            [first, second]);
        plan.Reserve();
        plan.Allocate();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        plan.StartStep(first, firstId);
        plan.StartStep(second, secondId);
        plan.StartExecuting();

        Assert.True(plan.ApplyCommandTerminal(firstId, "Failed"));
        Assert.False(plan.IsTerminal);
        Assert.False(plan.HasConfirmedDeviceFailure());

        Assert.True(plan.ApplyCommandTerminal(secondId, otherStatus));
        Assert.Equal(CommandPlanStatus.Failed, plan.Status);
        Assert.Equal(confirmed, plan.HasConfirmedDeviceFailure());
    }

    [Fact]
    public void OptionalFailure_WaitsForRequiredResultAndFinishesPartiallySucceeded()
    {
        var optional = new CommandPlanStep("fan", "set", 10, required: false);
        var required = new CommandPlanStep("fan", "set", 10);
        var plan = CommandPlan.Create(EngineeringSystemId.New(), "ventilation", "fan", 10, null, null,
            [optional, required]);
        plan.Reserve();
        plan.Allocate();
        var optionalCommand = Guid.NewGuid();
        var requiredCommand = Guid.NewGuid();
        plan.StartStep(optional, optionalCommand);
        plan.StartStep(required, requiredCommand);
        plan.StartExecuting();

        Assert.True(plan.ApplyCommandTerminal(optionalCommand, "TimedOut"));
        Assert.Equal(CommandPlanStatus.Executing, plan.Status);
        Assert.False(plan.ApplyCommandTerminal(optionalCommand, "Succeeded"));
        Assert.Equal(CommandPlanStepStatus.Failed, optional.Status);

        Assert.True(plan.ApplyCommandTerminal(requiredCommand, "Succeeded"));
        Assert.Equal(CommandPlanStatus.PartiallySucceeded, plan.Status);
    }
}
