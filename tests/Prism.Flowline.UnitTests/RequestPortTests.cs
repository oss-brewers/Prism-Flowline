using System.Security.Claims;
using System.Text.Json;
using Prism.Flowline.Abstractions;
using Prism.Flowline.Api;
using Prism.Flowline.Core;
using Prism.Flowline.Persistence;
using FluentAssertions;
using Microsoft.Agents.AI.Workflows;
using Xunit;

namespace Prism.Flowline.UnitTests;

/// <summary>
/// A request an Agent Framework request port raises parks the instance with no process holding it,
/// and an answer given on any replica resumes the run from the checkpoint that holds the request.
/// Before, the instance parked in <see cref="InstanceStatus.AwaitingInput"/> and nothing in the
/// library could answer it.
/// </summary>
public class RequestPortTests
{
    private readonly RunHarness _stores = new();
    private readonly Invocations _counts = new();

    private static readonly ClaimsPrincipal Alice = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user:alice")], "test"));

    private static JsonElement Answer(string text) => JsonSerializer.SerializeToElement(new { text });

    [Fact]
    public async Task A_request_parks_the_instance_awaiting_input__with_no_lease__and_records_it()
    {
        var definition = new AskWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1", "the budget");

        RunOutcome outcome = await _stores.NewReplica(definition).RunAsync("i1");
        WorkflowInstance parked = (await _stores.Instances.GetAsync("i1", default))!;
        ExternalRequestRecord request = (await _stores.Requests.ListForInstanceAsync("i1", default)).Single();

        outcome.Status.Should().Be(InstanceStatus.AwaitingInput);
        parked.Status.Should().Be(InstanceStatus.AwaitingInput);
        parked.LeaseOwner.Should().BeNull("no replica holds a parked instance");
        parked.LatestCheckpointId.Should().NotBeNull("the checkpoint that holds the request is where the answer resumes");
        request.State.Should().Be(ExternalRequestState.Pending);
        request.PortId.Should().Be(AskWorkflow.Port);
        JsonDocument.Parse(request.RequestJson!).RootElement.GetProperty("text").GetString().Should().Be("Which account for the budget?");
        request.ResponseType.Should().StartWith(typeof(AskWorkflow.Reply).FullName!);
    }

    [Fact]
    public async Task The_request_is_announced_with_its_data__and_the_park_is_the_last_event()
    {
        var definition = new AskWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1", "the budget");

        await _stores.NewReplica(definition).RunAsync("i1");
        IReadOnlyList<EventEnvelope> events = await _stores.EventsAsync("i1");
        string requestId = (await _stores.Requests.ListForInstanceAsync("i1", default)).Single().RequestId;

        EventEnvelope pending = events.Single(e => e.EventType == WorkflowEventTypes.RequestPending);
        using JsonDocument announced = JsonDocument.Parse(pending.PayloadJson);
        announced.RootElement.GetProperty("requestId").GetString().Should().Be(requestId);
        announced.RootElement.GetProperty("portId").GetString().Should().Be(AskWorkflow.Port);
        announced.RootElement.GetProperty("data").GetProperty("text").GetString().Should().Be("Which account for the budget?");

        events[^1].EventType.Should().Be(WorkflowEventTypes.WorkflowWaiting);
        using JsonDocument waiting = JsonDocument.Parse(events[^1].PayloadJson);
        waiting.RootElement.GetProperty("status").GetString().Should().Be("AwaitingInput");
        waiting.RootElement.GetProperty("requests").EnumerateArray().Select(r => r.GetString()).Should().Equal(requestId);
    }

    [Fact]
    public async Task An_answer_on_another_replica__resumes_the_run_from_the_checkpoint_that_holds_the_request()
    {
        var definition = new AskWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1", "the budget");
        await _stores.NewReplica(definition).RunAsync("i1");
        string requestId = (await _stores.Requests.ListForInstanceAsync("i1", default)).Single().RequestId;
        RunHarness.Replica other = _stores.NewReplica(definition);

        ControlResult answered = await other.Control.RespondAsync("i1", requestId, Answer("cost centre 7"), Alice, default);
        RunOutcome done = await other.RunAsync("i1");
        IReadOnlyList<EventEnvelope> events = await _stores.EventsAsync("i1");

        answered.Kind.Should().Be(ControlResultKind.Accepted);
        answered.Instance!.Status.Should().Be(InstanceStatus.Dispatchable, "the answer wakes the instance for any replica");
        done.Status.Should().Be(InstanceStatus.Completed);
        (await _stores.Instances.GetAsync("i1", default))!.ResultJson.Should().Contain("cost centre 7");
        _counts.Of("start").Should().Be(1, "the superstep before the request is not repeated");
        _counts.Of("finish").Should().Be(1);
        events.Select(e => e.Sequence).Should().Equal(Enumerable.Range(1, events.Count).Select(i => (long)i),
            "an answer written by another replica takes the next sequence, not one already used");
        events.Select(e => e.EventType).Should().ContainInOrder(
            WorkflowEventTypes.RequestPending, WorkflowEventTypes.WorkflowWaiting, WorkflowEventTypes.RequestAnswered,
            WorkflowEventTypes.WorkflowStarted, WorkflowEventTypes.WorkflowTerminated);
        events.Count(e => e.EventType == WorkflowEventTypes.RequestPending).Should().Be(1, "a request raised again on resume is not announced twice");
        (await _stores.Requests.GetAsync("i1", requestId, default))!.AnsweredBy.Should().Be("user:alice");
    }

    [Fact]
    public async Task A_second_answer__changes_nothing()
    {
        var definition = new AskWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");
        RunHarness.Replica replica = _stores.NewReplica(definition);
        await replica.RunAsync("i1");
        string requestId = (await _stores.Requests.ListForInstanceAsync("i1", default)).Single().RequestId;

        await replica.Control.RespondAsync("i1", requestId, Answer("first"), Alice, default);
        long before = await _stores.Events.MaxSequenceAsync("i1", default);
        ControlResult second = await replica.Control.RespondAsync("i1", requestId, Answer("second"), Alice, default);
        await replica.RunAsync("i1");

        second.Kind.Should().Be(ControlResultKind.AlreadyAnswered);
        (await _stores.Events.QueryAsync(new EventQuery("i1", before, before + 1), default)).Items
            .Should().NotContain(e => e.EventType == WorkflowEventTypes.RequestAnswered, "a refused answer writes nothing");
        (await _stores.Instances.GetAsync("i1", default))!.ResultJson.Should().Contain("first").And.NotContain("second");
    }

    [Fact]
    public async Task An_answer_accepted_before_the_run_parked__still_wakes_the_instance()
    {
        // The answer lands between the request being recorded and the run parking: it finds the
        // instance Running and cannot wake it. The run must notice once it has parked.
        var early = new AnswersOnRecord(new InMemoryExternalRequestStore());
        var stores = new RunHarness(early);
        var definition = new AskWorkflow(_counts);
        await stores.SeedAsync(definition, "i1");
        RunHarness.Replica replica = stores.NewReplica(definition);
        early.Answer = record => replica.Control.RespondAsync(record.InstanceId, record.RequestId, Answer("quick"), Alice, default);

        RunOutcome first = await replica.RunAsync("i1");
        WorkflowInstance woken = (await stores.Instances.GetAsync("i1", default))!;
        RunOutcome done = await replica.RunAsync("i1");

        first.Status.Should().Be(InstanceStatus.AwaitingInput);
        woken.Status.Should().Be(InstanceStatus.Dispatchable, "the run that parked found the answer and woke itself");
        done.Status.Should().Be(InstanceStatus.Completed);
        (await stores.Instances.GetAsync("i1", default))!.ResultJson.Should().Contain("quick");
    }

    [Fact]
    public async Task An_answer_to_an_unknown_request_or_instance__is_not_found()
    {
        var definition = new AskWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");
        RunHarness.Replica replica = _stores.NewReplica(definition);
        await replica.RunAsync("i1");

        (await replica.Control.RespondAsync("i1", "no-such-request", Answer("x"), Alice, default)).Kind.Should().Be(ControlResultKind.NotFound);
        (await replica.Control.RespondAsync("no-such-instance", "r", Answer("x"), Alice, default)).Kind.Should().Be(ControlResultKind.NotFound);
    }

    [Fact]
    public async Task Cancelling_drops_the_pending_request__and_an_answer_after_it_is_refused()
    {
        var definition = new AskWorkflow(_counts);
        await _stores.SeedAsync(definition, "i1");
        RunHarness.Replica replica = _stores.NewReplica(definition);
        await replica.RunAsync("i1");
        string requestId = (await _stores.Requests.ListForInstanceAsync("i1", default)).Single().RequestId;

        await replica.Control.CancelAsync("i1", "no longer needed", Alice, default);
        ControlResult late = await replica.Control.RespondAsync("i1", requestId, Answer("late"), Alice, default);

        (await _stores.Requests.GetAsync("i1", requestId, default))!.State.Should().Be(ExternalRequestState.Cancelled);
        late.Kind.Should().Be(ControlResultKind.AlreadyTerminal);
        _counts.Of("finish").Should().Be(0);
    }

    /// <summary>start → the request port <c>ask</c> → finish, whose result is the answer.</summary>
    private sealed class AskWorkflow(Invocations counts) : IWorkflowDefinition<SampleContext, SampleResult>
    {
        public const string Port = "ask";

        public string Name => "ask";
        public string Version => "1.0.0";

        public ValueTask<Workflow> BuildAsync(WorkflowBuildContext context, CancellationToken cancellationToken)
        {
            ExecutorBinding start = context.Node(new Start("start", counts));
            ExecutorBinding ask = context.RawNode(RequestPort.Create<Question, Reply>(Port));
            ExecutorBinding finish = context.Node(new Finish("finish", counts));
            return new ValueTask<Workflow>(new WorkflowBuilder(start).AddEdge(start, ask).AddEdge(ask, finish).WithOutputFrom(finish).Build());
        }

        public sealed record Question(string Text);

        public sealed record Reply(string Text);

        private sealed class Start(string id, Invocations counts) : HostExecutor<SampleContext, Question>(id)
        {
            protected override ValueTask<Question> ExecuteCoreAsync(SampleContext input, IWorkflowContext context, CancellationToken cancellationToken)
            {
                counts.Add(Id);
                return ValueTask.FromResult(new Question($"Which account for {input.Value}?"));
            }
        }

        private sealed class Finish(string id, Invocations counts) : HostExecutor<Reply, SampleResult>(id)
        {
            protected override ValueTask<SampleResult> ExecuteCoreAsync(Reply input, IWorkflowContext context, CancellationToken cancellationToken)
            {
                counts.Add(Id);
                return ValueTask.FromResult(new SampleResult(input.Text));
            }
        }
    }

    /// <summary>Answers each request the moment the runner records it, before the run can park.</summary>
    private sealed class AnswersOnRecord(IExternalRequestStore inner) : IExternalRequestStore
    {
        public Func<ExternalRequestRecord, Task>? Answer { get; set; }

        public async ValueTask<ExternalRequestRecord> AddAsync(ExternalRequestRecord request, CancellationToken cancellationToken)
        {
            ExternalRequestRecord stored = await inner.AddAsync(request, cancellationToken);
            if (Answer is { } answer)
            {
                await answer(stored);
            }

            return stored;
        }

        public ValueTask<ExternalRequestRecord?> GetAsync(string instanceId, string requestId, CancellationToken cancellationToken)
            => inner.GetAsync(instanceId, requestId, cancellationToken);

        public ValueTask<IReadOnlyList<ExternalRequestRecord>> ListForInstanceAsync(string instanceId, CancellationToken cancellationToken)
            => inner.ListForInstanceAsync(instanceId, cancellationToken);

        public ValueTask<bool> TryAnswerAsync(
            string instanceId, string requestId, string responseJson, string answeredBy, DateTimeOffset answeredAt, CancellationToken cancellationToken)
            => inner.TryAnswerAsync(instanceId, requestId, responseJson, answeredBy, answeredAt, cancellationToken);

        public ValueTask CancelForInstanceAsync(string instanceId, CancellationToken cancellationToken)
            => inner.CancelForInstanceAsync(instanceId, cancellationToken);
    }
}
