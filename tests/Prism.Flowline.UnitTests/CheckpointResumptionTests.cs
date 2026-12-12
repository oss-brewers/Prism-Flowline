using System.Security.Claims;
using System.Text.Json;
using Prism.Flowline.Abstractions;
using Prism.Flowline.Core;
using FluentAssertions;
using Microsoft.Agents.AI.Workflows;
using Xunit;

namespace Prism.Flowline.UnitTests;

/// <summary>
/// The runner records the checkpoint the engine commits after each superstep on the instance, and a
/// later claim resumes from it: after an approval, after a retry, and after the replica that held the
/// instance stopped mid-run. Before, the pointer was declared and never written, and every one of
/// those continuations ran the graph again from its input.
/// </summary>
public class CheckpointResumptionTests
{
    private readonly RunHarness _stores = new();
    private readonly Invocations _counts = new();

    private static ClaimsPrincipal Approver(string id)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Role, "approvers")], "test"));

    [Fact]
    public async Task Each_completed_superstep_records_its_checkpoint_on_the_instance()
    {
        var definition = new ThreeStepWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");

        await _stores.NewReplica(definition).RunAsync("i1");
        WorkflowInstance done = (await _stores.Instances.GetAsync("i1", default))!;

        done.Status.Should().Be(InstanceStatus.Completed);
        done.LatestCheckpointId.Should().NotBeNullOrEmpty();
        _stores.Checkpoints.Describe("i1").Select(c => c.CheckpointId).Should().Contain(done.LatestCheckpointId!,
            "the instance points at a checkpoint the store holds");
    }

    [Fact]
    public async Task A_checkpoint_is_on_the_instance_as_soon_as_the_engine_commits_it__before_the_next_superstep_runs()
    {
        var definition = new ObservingWorkflow(_stores);
        await _stores.SeedAsync(definition, "i1");

        await _stores.NewReplica(definition).RunAsync("i1");

        definition.SeenBySecond.Should().NotBeNull(
            "a replica that dies while the second superstep runs must leave the first superstep's checkpoint behind, whether or not its run loop had caught up");
    }

    [Fact]
    public async Task A_node_before_a_gate_runs_once_across_the_approval()
    {
        var definition = new GateAfterStepWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");
        RunHarness.Replica first = _stores.NewReplica(definition);

        RunOutcome parked = await first.RunAsync("i1");
        ApprovalRequest approval = (await _stores.Approvals.ListForInstanceAsync("i1", default)).Single();
        await first.Approvals.ApplyDecisionAsync(approval.ApprovalId,
            new ApprovalDecisionInput { Decision = ApprovalOutcomeKind.Approve }, Approver("alice"), default);
        RunOutcome done = await _stores.NewReplica(definition).RunAsync("i1");

        parked.Status.Should().Be(InstanceStatus.AwaitingApproval);
        done.Status.Should().Be(InstanceStatus.Completed);
        _counts.Of("prepare").Should().Be(1, "the resume starts at the checkpoint before the gate, not at the input");
        _counts.Of("guarded").Should().Be(1);
    }

    [Fact]
    public async Task A_retry_resumes_from_the_last_checkpoint_rather_than_the_input()
    {
        var definition = new FlakyWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");

        RunOutcome failed = await _stores.NewReplica(definition).RunAsync("i1");
        RunOutcome done = await _stores.NewReplica(definition).RunAsync("i1");

        failed.Status.Should().Be(InstanceStatus.RetryScheduled);
        done.Status.Should().Be(InstanceStatus.Completed);
        _counts.Of("prepare").Should().Be(1, "the superstep that completed before the failure is not repeated");
        _counts.Of("flaky").Should().Be(2, "the superstep that failed runs again");
    }

    [Fact]
    public async Task A_run_whose_replica_stopped_mid_run_resumes_from_the_last_recorded_checkpoint()
    {
        var definition = new ThreeStepWorkflow(_counts, stopAt: "middle");
        await _stores.SeedAsync(definition, "i1");
        using var lost = new CancellationTokenSource();
        definition.Stopping = lost;

        Func<Task> dying = () => _stores.NewReplica(definition).RunAsync("i1", lost.Token);
        await dying.Should().ThrowAsync<OperationCanceledException>("the replica stops in the middle superstep");
        WorkflowInstance orphan = (await _stores.Instances.GetAsync("i1", default))!;
        definition.Stopping = null;
        RunOutcome done = await _stores.NewReplica(definition).RunAsync("i1");

        orphan.Status.Should().Be(InstanceStatus.Running);
        orphan.LatestCheckpointId.Should().NotBeNull("the first superstep's checkpoint was recorded before the replica stopped");
        done.Status.Should().Be(InstanceStatus.Completed);
        _counts.Of("first").Should().Be(1);
        _counts.Of("middle").Should().Be(2, "the superstep the replica stopped in runs again");
        _counts.Of("last").Should().Be(1);
    }

    [Fact]
    public async Task A_run_told_to_stop__stops_its_engine__so_the_node_it_stopped_in_goes_no_further()
    {
        var definition = new ThreeStepWorkflow(_counts, stopAt: "middle");
        await _stores.SeedAsync(definition, "i1");
        using var lost = new CancellationTokenSource();
        definition.Stopping = lost;

        Func<Task> dying = () => _stores.NewReplica(definition).RunAsync("i1", lost.Token);
        await dying.Should().ThrowAsync<OperationCanceledException>();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (_counts.Of("middle:stopped") == 0)
        {
            await Task.Delay(10, patience.Token);
        }

        _counts.Of("middle:stopped").Should().Be(1, "the engine's own run is cancelled, not only the watching of it");
        _counts.Of("last").Should().Be(0);
    }

    [Fact]
    public async Task A_resumed_run_says_so_on_its_stream()
    {
        var definition = new FlakyWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");

        await _stores.NewReplica(definition).RunAsync("i1");
        await _stores.NewReplica(definition).RunAsync("i1");

        bool[] resumed = [.. (await _stores.EventsAsync("i1"))
            .Where(e => e.EventType == WorkflowEventTypes.WorkflowStarted)
            .Select(e => JsonDocument.Parse(e.PayloadJson).RootElement.GetProperty("resumed").GetBoolean())];

        resumed.Should().Equal(false, true);
    }

    [Fact]
    public async Task A_parked_run_says_so_last__with_the_checkpoint_it_will_resume_from()
    {
        var definition = new GateAfterStepWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");

        await _stores.NewReplica(definition).RunAsync("i1");
        IReadOnlyList<EventEnvelope> events = await _stores.EventsAsync("i1");
        WorkflowInstance parked = (await _stores.Instances.GetAsync("i1", default))!;

        EventEnvelope waiting = events[^1];
        waiting.EventType.Should().Be(WorkflowEventTypes.WorkflowWaiting);
        using JsonDocument payload = JsonDocument.Parse(waiting.PayloadJson);
        payload.RootElement.GetProperty("status").GetString().Should().Be("AwaitingApproval");
        payload.RootElement.GetProperty("reason").GetString().Should().Be("approval");
        payload.RootElement.GetProperty("checkpointId").GetString().Should().Be(parked.LatestCheckpointId);
        parked.LeaseOwner.Should().BeNull();
    }

    private sealed class ThreeStepWorkflow(Invocations counts, string? stopAt = null) : IWorkflowDefinition<SampleContext, SampleResult>
    {
        public string Name => "three-steps";
        public string Version => "1.0.0";
        public CancellationTokenSource? Stopping { get; set; }

        public ValueTask<Workflow> BuildAsync(WorkflowBuildContext context, CancellationToken cancellationToken)
        {
            ExecutorBinding first = context.Node(new CountedStep("first", counts));
            ExecutorBinding middle = context.Node(new Stoppable("middle", counts, () => stopAt == "middle" ? Stopping : null));
            ExecutorBinding last = context.Node(new Finish("last", counts));
            return new ValueTask<Workflow>(new WorkflowBuilder(first).AddEdge(first, middle).AddEdge(middle, last).WithOutputFrom(last).Build());
        }

        // Stops its replica as it runs, the way a lost lease or a dying process stops a run.
        private sealed class Stoppable(string id, Invocations counts, Func<CancellationTokenSource?> stopping)
            : HostExecutor<SampleContext, SampleContext>(id)
        {
            protected override async ValueTask<SampleContext> ExecuteCoreAsync(
                SampleContext input, IWorkflowContext context, CancellationToken cancellationToken)
            {
                counts.Add(Id);
                if (stopping() is { } source)
                {
                    await source.CancelAsync();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        counts.Add(Id + ":stopped");
                        throw;
                    }
                }

                return input;
            }
        }
    }

    private sealed class ObservingWorkflow(RunHarness stores) : IWorkflowDefinition<SampleContext, SampleResult>
    {
        public string Name => "observing";
        public string Version => "1.0.0";
        public string? SeenBySecond { get; private set; }

        public ValueTask<Workflow> BuildAsync(WorkflowBuildContext context, CancellationToken cancellationToken)
        {
            ExecutorBinding first = context.Node(new CountedStep("first", new Invocations()));
            ExecutorBinding second = context.Node(new Look("second", this, stores));
            return new ValueTask<Workflow>(new WorkflowBuilder(first).AddEdge(first, second).WithOutputFrom(second).Build());
        }

        private sealed class Look(string id, ObservingWorkflow owner, RunHarness stores) : HostExecutor<SampleContext, SampleResult>(id)
        {
            protected override async ValueTask<SampleResult> ExecuteCoreAsync(SampleContext input, IWorkflowContext context, CancellationToken cancellationToken)
            {
                owner.SeenBySecond = (await stores.Instances.GetAsync("i1", cancellationToken))!.LatestCheckpointId;
                return new SampleResult(input.Value);
            }
        }
    }

    private sealed class GateAfterStepWorkflow(Invocations counts) : IWorkflowDefinition<SampleContext, SampleResult>
    {
        public string Name => "gate-after-step";
        public string Version => "1.0.0";

        public ValueTask<Workflow> BuildAsync(WorkflowBuildContext context, CancellationToken cancellationToken)
        {
            ExecutorBinding prepare = context.Node(new CountedStep("prepare", counts));
            ExecutorBinding guarded = context.Node(new Finish("guarded", counts), gate => gate
                .Mode(ExecutionMode.RequireApproval)
                .AssignTo("group:approvers"));
            return new ValueTask<Workflow>(new WorkflowBuilder(prepare).AddEdge(prepare, guarded).WithOutputFrom(guarded).Build());
        }
    }

    private sealed class FlakyWorkflow(Invocations counts) : IWorkflowDefinition<SampleContext, SampleResult>
    {
        public string Name => "flaky";
        public string Version => "1.0.0";

        public FailureDisposition Classify(WorkflowFailure failure) => FailureDisposition.Retry;

        public ValueTask<Workflow> BuildAsync(WorkflowBuildContext context, CancellationToken cancellationToken)
        {
            ExecutorBinding prepare = context.Node(new CountedStep("prepare", counts));
            ExecutorBinding flaky = context.Node(new FailsOnce("flaky", counts));
            return new ValueTask<Workflow>(new WorkflowBuilder(prepare).AddEdge(prepare, flaky).WithOutputFrom(flaky).Build());
        }

        private sealed class FailsOnce(string id, Invocations counts) : HostExecutor<SampleContext, SampleResult>(id)
        {
            protected override ValueTask<SampleResult> ExecuteCoreAsync(
                SampleContext input, IWorkflowContext context, CancellationToken cancellationToken)
                => counts.Add(Id) == 1
                    ? throw new TimeoutException("the first attempt times out")
                    : ValueTask.FromResult(new SampleResult(input.Value));
        }
    }

    private sealed class Finish(string id, Invocations counts) : HostExecutor<SampleContext, SampleResult>(id)
    {
        protected override ValueTask<SampleResult> ExecuteCoreAsync(
            SampleContext input, IWorkflowContext context, CancellationToken cancellationToken)
        {
            counts.Add(Id);
            return ValueTask.FromResult(new SampleResult(input.Value));
        }
    }
}
