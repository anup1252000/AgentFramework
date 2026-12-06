using MassTransit;

namespace EngineeringPlatform.Api.Workflow;

public sealed class EngineeringWorkflowStateMachine : MassTransitStateMachine<EngineeringWorkflowState>
{
    public State Analysing { get; private set; } = null!;
    public State Architecting { get; private set; } = null!;
    public State Planning { get; private set; } = null!;
    public State CreatingWorkItems { get; private set; } = null!;
    public State Developing { get; private set; } = null!;
    public State Reviewing { get; private set; } = null!;
    public State Testing { get; private set; } = null!;
    public State AwaitingApproval { get; private set; } = null!;
    public State Reporting { get; private set; } = null!;
    public State Completed { get; private set; } = null!;
    public State Failed { get; private set; } = null!;

    public Event<StartEngineeringWorkflow> Started { get; private set; } = null!;
    public Event<AnalystCompleted> AnalystDone { get; private set; } = null!;
    public Event<ArchitectCompleted> ArchitectDone { get; private set; } = null!;
    public Event<BacklogCompleted> BacklogDone { get; private set; } = null!;
    public Event<WorkItemsCreated> WorkItemsDone { get; private set; } = null!;
    public Event<DevelopmentCompleted> DevelopmentDone { get; private set; } = null!;
    public Event<CodeReviewPassed> ReviewPassed { get; private set; } = null!;
    public Event<CodeReviewFailed> ReviewFailed { get; private set; } = null!;
    public Event<TestsPassed> TestPassed { get; private set; } = null!;
    public Event<TestsFailed> TestFailed { get; private set; } = null!;
    public Event<ApprovalGranted> Approved { get; private set; } = null!;
    public Event<ApprovalRejected> Rejected { get; private set; } = null!;
    public Event<WorkflowCompleted> ReportDone { get; private set; } = null!;
    public Event<WorkflowFailed> StageFailed { get; private set; } = null!;

    public EngineeringWorkflowStateMachine()
    {
        InstanceState(x => x.CurrentState);
        Event(() => Started, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => AnalystDone, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => ArchitectDone, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => BacklogDone, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => WorkItemsDone, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => DevelopmentDone, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => ReviewPassed, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => ReviewFailed, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => TestPassed, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => TestFailed, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => Approved, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => Rejected, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => ReportDone, e => e.CorrelateById(x => x.Message.CorrelationId));
        Event(() => StageFailed, e => e.CorrelateById(x => x.Message.CorrelationId));

        Initially(When(Started)
            .Then(x =>
            {
                if (x.Message.MaxReviewRetries < 0 || x.Message.MaxTestRetries < 0)
                    throw new ArgumentOutOfRangeException(nameof(x.Message), "Retry limits must be non-negative.");
                x.Saga.MaxReviewRetries = x.Message.MaxReviewRetries;
                x.Saga.MaxTestRetries = x.Message.MaxTestRetries;
            })
            .TransitionTo(Analysing)
            .Publish(x => new StartAnalystCommand(x.Saga.CorrelationId, x.Saga.Attempt)));

        During(Analysing, When(AnalystDone, x => x.Message.Attempt == x.Saga.Attempt)
            .TransitionTo(Architecting).Publish(x => new RunArchitectCommand(x.Saga.CorrelationId, x.Saga.Attempt)));
        During(Architecting, When(ArchitectDone, x => x.Message.Attempt == x.Saga.Attempt)
            .TransitionTo(Planning).Publish(x => new RunAgileMasterCommand(x.Saga.CorrelationId, x.Saga.Attempt)));
        During(Planning, When(BacklogDone, x => x.Message.Attempt == x.Saga.Attempt)
            .TransitionTo(CreatingWorkItems).Publish(x => new CreateWorkItemsCommand(x.Saga.CorrelationId, x.Saga.Attempt)));
        During(CreatingWorkItems, When(WorkItemsDone, x => x.Message.Attempt == x.Saga.Attempt)
            .TransitionTo(Developing).Publish(x => new RunDeveloperCommand(x.Saga.CorrelationId, x.Saga.Attempt)));
        During(Developing, When(DevelopmentDone, x => x.Message.Attempt == x.Saga.Attempt)
            .TransitionTo(Reviewing).Publish(x => new RunCodeReviewCommand(x.Saga.CorrelationId, x.Saga.Attempt)));
        During(Reviewing,
            When(ReviewPassed, x => x.Message.Attempt == x.Saga.Attempt)
                .TransitionTo(Testing).Publish(x => new RunTestArchitectCommand(x.Saga.CorrelationId, x.Saga.Attempt)),
            When(ReviewFailed, x => x.Message.Attempt == x.Saga.Attempt)
                .IfElse(x => x.Saga.ReviewRetries < x.Saga.MaxReviewRetries,
                    retry => retry.Then(x => { x.Saga.ReviewRetries++; x.Saga.Attempt++; })
                        .TransitionTo(Developing).Publish(x => new RunDeveloperCommand(x.Saga.CorrelationId, x.Saga.Attempt, x.Message.Findings)),
                    exhausted => exhausted.Then(x => x.Saga.FailureReason = x.Message.Findings)
                        .TransitionTo(Failed).Publish(x => new WorkflowFailed(x.Saga.CorrelationId, x.Saga.Attempt, x.Message.Findings))));
        During(Testing,
            When(TestPassed, x => x.Message.Attempt == x.Saga.Attempt)
                .TransitionTo(AwaitingApproval),
            When(TestFailed, x => x.Message.Attempt == x.Saga.Attempt)
                .IfElse(x => x.Saga.TestRetries < x.Saga.MaxTestRetries,
                    retry => retry.Then(x => { x.Saga.TestRetries++; x.Saga.Attempt++; })
                        .TransitionTo(Developing).Publish(x => new RunDeveloperCommand(x.Saga.CorrelationId, x.Saga.Attempt, x.Message.Defects)),
                    exhausted => exhausted.Then(x => x.Saga.FailureReason = x.Message.Defects)
                        .TransitionTo(Failed).Publish(x => new WorkflowFailed(x.Saga.CorrelationId, x.Saga.Attempt, x.Message.Defects))));
        During(AwaitingApproval,
            When(Approved, x => x.Message.Attempt == x.Saga.Attempt)
                .TransitionTo(Reporting).Publish(x => new GenerateDeliveryReportCommand(x.Saga.CorrelationId, x.Saga.Attempt)),
            When(Rejected, x => x.Message.Attempt == x.Saga.Attempt)
                .Then(x => x.Saga.FailureReason = x.Message.Reason ?? $"Human approval rejected by {x.Message.RejectedBy}.")
                .TransitionTo(Failed).Publish(x => new WorkflowFailed(x.Saga.CorrelationId, x.Saga.Attempt, x.Saga.FailureReason!)));
        During(Reporting, When(ReportDone, x => x.Message.Attempt == x.Saga.Attempt).TransitionTo(Completed));
        DuringAny(When(StageFailed, x => x.Message.Attempt == x.Saga.Attempt
                && x.Saga.CurrentState != "Completed"
                && x.Saga.CurrentState != "Failed")
            .Then(x => x.Saga.FailureReason = x.Message.Reason)
            .TransitionTo(Failed));
    }
}
