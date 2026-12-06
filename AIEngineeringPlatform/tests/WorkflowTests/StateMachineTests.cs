using EngineeringPlatform.Api.Workflow;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EngineeringPlatform.WorkflowTests;

public sealed class StateMachineTests
{
    [Fact]
    public async Task Sequential_stages_complete_after_review_and_test_rework()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        var id = Guid.NewGuid();
        await StartThroughDevelopment(harness, id, 1, 1);

        await harness.Bus.Publish(new CodeReviewFailed(id, 0, "review finding"));
        Assert.True(await harness.Published.Any<RunDeveloperCommand>(x => x.Context != null && x.Context.Message.Attempt == 1));
        await harness.Bus.Publish(new DevelopmentCompleted(id, 1));
        Assert.True(await harness.Published.Any<RunCodeReviewCommand>(x => x.Context != null && x.Context.Message.Attempt == 1));
        await harness.Bus.Publish(new CodeReviewPassed(id, 1));
        Assert.True(await harness.Published.Any<RunTestArchitectCommand>(x => x.Context != null && x.Context.Message.Attempt == 1));
        await harness.Bus.Publish(new TestsFailed(id, 1, "test defect"));
        Assert.True(await harness.Published.Any<RunDeveloperCommand>(x => x.Context != null && x.Context.Message.Attempt == 2));
        await harness.Bus.Publish(new DevelopmentCompleted(id, 2));
        Assert.True(await harness.Published.Any<RunCodeReviewCommand>(x => x.Context != null && x.Context.Message.Attempt == 2));
        await harness.Bus.Publish(new CodeReviewPassed(id, 2));
        Assert.True(await harness.Published.Any<RunTestArchitectCommand>(x => x.Context != null && x.Context.Message.Attempt == 2));
        await harness.Bus.Publish(new TestsPassed(id, 2));
        var saga = harness.GetSagaStateMachineHarness<EngineeringWorkflowStateMachine, EngineeringWorkflowState>();
        Assert.NotNull(await saga.Exists(id, x => x.AwaitingApproval));
        Assert.False(await harness.Published.Any<GenerateDeliveryReportCommand>());

        await harness.Bus.Publish(new ApprovalGranted(id, 2, "release-manager@example.com", null));
        Assert.NotNull(await saga.Exists(id, x => x.Reporting));
        Assert.True(await harness.Published.Any<GenerateDeliveryReportCommand>(x => x.Context != null && x.Context.Message.Attempt == 2));
        await harness.Bus.Publish(new WorkflowCompleted(id, 2));
        Assert.NotNull(await saga.Exists(id, x => x.Completed));
    }

    [Fact]
    public async Task Approval_rejection_fails_the_workflow_without_reporting()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        var id = Guid.NewGuid();
        await StartThroughDevelopment(harness, id, 0, 0);
        await harness.Bus.Publish(new CodeReviewPassed(id, 0));
        Assert.True(await harness.Published.Any<RunTestArchitectCommand>());
        await harness.Bus.Publish(new TestsPassed(id, 0));
        var saga = harness.GetSagaStateMachineHarness<EngineeringWorkflowStateMachine, EngineeringWorkflowState>();
        Assert.NotNull(await saga.Exists(id, x => x.AwaitingApproval));

        await harness.Bus.Publish(new ApprovalRejected(id, 0, "security-reviewer@example.com", "Unresolved security finding"));
        Assert.NotNull(await saga.Exists(id, x => x.Failed));
        Assert.True(await harness.Published.Any<WorkflowFailed>(x => x.Context != null && x.Context.Message.Reason == "Unresolved security finding"));
        Assert.False(await harness.Published.Any<GenerateDeliveryReportCommand>());
    }

    [Fact]
    public async Task Review_retry_limit_fails_workflow()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        var id = Guid.NewGuid();
        await StartThroughDevelopment(harness, id, 0, 0);
        await harness.Bus.Publish(new CodeReviewFailed(id, 0, "unresolved"));
        Assert.True(await harness.Published.Any<WorkflowFailed>(x => x.Context != null && x.Context.Message.Reason == "unresolved"));
        var saga = harness.GetSagaStateMachineHarness<EngineeringWorkflowStateMachine, EngineeringWorkflowState>();
        Assert.NotNull(await saga.Exists(id, x => x.Failed));
    }

    [Fact]
    public async Task Test_retry_limit_fails_workflow()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        var id = Guid.NewGuid();
        await StartThroughDevelopment(harness, id, 0, 0);
        await harness.Bus.Publish(new CodeReviewPassed(id, 0));
        Assert.True(await harness.Published.Any<RunTestArchitectCommand>());
        await harness.Bus.Publish(new TestsFailed(id, 0, "failed test"));
        Assert.True(await harness.Published.Any<WorkflowFailed>(x => x.Context != null && x.Context.Message.Reason == "failed test"));
        var saga = harness.GetSagaStateMachineHarness<EngineeringWorkflowStateMachine, EngineeringWorkflowState>();
        Assert.NotNull(await saga.Exists(id, x => x.Failed));
    }

    [Fact]
    public async Task Duplicate_or_stale_events_do_not_create_duplicate_work()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        var id = Guid.NewGuid();
        await StartThroughDevelopment(harness, id, 1, 1);

        await harness.Bus.Publish(new CodeReviewPassed(id, 99));
        await harness.Bus.Publish(new CodeReviewPassed(id, 0));
        Assert.True(await harness.Published.Any<RunTestArchitectCommand>(x => x.Context != null && x.Context.Message.Attempt == 0));
        Assert.False(await harness.Published.Any<RunTestArchitectCommand>(x => x.Context != null && x.Context.Message.Attempt == 99));
    }

    [Fact]
    public async Task Worker_failure_transitions_the_active_workflow_to_failed()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        var id = Guid.NewGuid();
        await StartThroughDevelopment(harness, id, 1, 1);

        await harness.Bus.Publish(new WorkflowFailed(id, 0, "adapter unavailable"));

        var saga = harness.GetSagaStateMachineHarness<EngineeringWorkflowStateMachine, EngineeringWorkflowState>();
        var failed = await saga.Exists(id, x => x.Failed);
        Assert.NotNull(failed);
    }

    [Fact]
    public async Task Negative_retry_limits_are_rejected()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        await harness.Bus.Publish(new StartEngineeringWorkflow(Guid.NewGuid(), -1, 0));
        Assert.False(await harness.Published.Any<StartAnalystCommand>());
    }

    [Fact]
    public async Task Review_failure_after_one_retry_exhausts_the_limit()
    {
        await using var provider = CreateProvider();
        var harness = await provider.StartTestHarness();
        var id = Guid.NewGuid();
        await StartThroughDevelopment(harness, id, 1, 0);
        await harness.Bus.Publish(new CodeReviewFailed(id, 0, "first"));
        Assert.True(await harness.Published.Any<RunDeveloperCommand>(x => x.Context != null && x.Context.Message.Attempt == 1));
        await harness.Bus.Publish(new DevelopmentCompleted(id, 1));
        Assert.True(await harness.Published.Any<RunCodeReviewCommand>(x => x.Context != null && x.Context.Message.Attempt == 1));
        await harness.Bus.Publish(new CodeReviewFailed(id, 1, "second"));
        Assert.True(await harness.Published.Any<WorkflowFailed>(x => x.Context != null && x.Context.Message.Reason == "second"));
        var saga = harness.GetSagaStateMachineHarness<EngineeringWorkflowStateMachine, EngineeringWorkflowState>();
        Assert.NotNull(await saga.Exists(id, x => x.Failed));
    }

    private static ServiceProvider CreateProvider() => new ServiceCollection()
        .AddMassTransitTestHarness(x => x.AddSagaStateMachine<EngineeringWorkflowStateMachine, EngineeringWorkflowState>())
        .BuildServiceProvider(true);

    private static async Task StartThroughDevelopment(ITestHarness harness, Guid id, int reviewRetries, int testRetries)
    {
        await harness.Bus.Publish(new StartEngineeringWorkflow(id, reviewRetries, testRetries));
        Assert.True(await harness.Published.Any<StartAnalystCommand>());
        await harness.Bus.Publish(new AnalystCompleted(id, 0));
        Assert.True(await harness.Published.Any<RunArchitectCommand>());
        await harness.Bus.Publish(new ArchitectCompleted(id, 0));
        Assert.True(await harness.Published.Any<RunAgileMasterCommand>());
        await harness.Bus.Publish(new BacklogCompleted(id, 0));
        Assert.True(await harness.Published.Any<CreateWorkItemsCommand>());
        await harness.Bus.Publish(new WorkItemsCreated(id, 0));
        Assert.True(await harness.Published.Any<RunDeveloperCommand>());
        await harness.Bus.Publish(new DevelopmentCompleted(id, 0));
        Assert.True(await harness.Published.Any<RunCodeReviewCommand>());
    }
}
