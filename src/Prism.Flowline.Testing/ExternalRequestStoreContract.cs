using Prism.Flowline.Abstractions;
using Prism.Flowline.Core;

namespace Prism.Flowline.Testing;

/// <summary>What every <see cref="IExternalRequestStore"/> must do, whatever it is built on.</summary>
/// <remarks>
/// A request is raised again by the engine every time its run resumes from a checkpoint that holds it,
/// and it is answered by people or systems that do not coordinate with each other. So the rules are a
/// raise that never overwrites, an answer that wins exactly once, and nothing that answers a request
/// its instance has dropped.
/// </remarks>
public sealed class ExternalRequestStoreContract
{
    private readonly Func<StoreContractContext, ValueTask<IExternalRequestStore>> _create;

    public ExternalRequestStoreContract(Func<StoreContractContext, ValueTask<IExternalRequestStore>> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        _create = create;
        Cases = ContractCases.Discover(this);
    }

    /// <summary>Every case, by name, for a runner that would rather enumerate than list.</summary>
    public IReadOnlyList<ContractCase> Cases { get; }

    public Task Add_and_get_round_trip() => Run(nameof(Add_and_get_round_trip), async (ctx, store) =>
    {
        ExternalRequestRecord written = Request(ctx) with
        {
            RequestJson = """{"question":"Which budget?"}""",
            ResponseType = "System.Text.Json.JsonElement, System.Text.Json"
        };

        ExternalRequestRecord stored = await store.AddAsync(written, default);
        ExternalRequestRecord read = await GetAsync(store, written);

        Expect.Equal(written.RequestId, stored.RequestId, "the first raise returns the record it stored");
        Expect.Equal(written.TenantId, read.TenantId, "the tenant reads back as written");
        Expect.Equal(written.PortId, read.PortId, "the port reads back as written");
        Expect.Json(written.RequestJson, read.RequestJson, "the request reads back as written");
        Expect.Equal(written.ResponseType, read.ResponseType, "the response type reads back as written");
        Expect.Equal(ExternalRequestState.Pending, read.State, "a new request is pending");
        Expect.Equal(written.CreatedAt, read.CreatedAt, "CreatedAt reads back as written");
        Expect.Null(read.ResponseJson, "a new request has no answer");
    });

    public Task A_second_raise_keeps_the_first_record() => Run(nameof(A_second_raise_keeps_the_first_record), async (ctx, store) =>
    {
        ExternalRequestRecord first = Request(ctx);
        await store.AddAsync(first, default);
        await store.TryAnswerAsync(first.InstanceId, first.RequestId, """{"answer":"yes"}""", "user:alice", ctx.Clock.GetUtcNow(), default);

        ExternalRequestRecord again = await store.AddAsync(first with { PortId = "other", RequestJson = """{"x":1}""" }, default);

        Expect.Equal(ExternalRequestState.Answered, again.State, "a raise of a known request returns the stored record, answer included");
        Expect.Equal(first.PortId, again.PortId, "a raise of a known request does not overwrite it");
        Expect.Json("""{"answer":"yes"}""", (await GetAsync(store, first)).ResponseJson, "the answer survives a second raise");
    });

    public Task Get_of_an_unknown_request_is_null() => Run(nameof(Get_of_an_unknown_request_is_null), async (ctx, store)
        => Expect.Null(await store.GetAsync(ctx.NewId("inst"), ctx.NewId("req"), default), "an unknown request reads as null"));

    public Task The_same_request_id_under_two_instances_is_two_requests() => Run(nameof(The_same_request_id_under_two_instances_is_two_requests), async (ctx, store) =>
    {
        string requestId = ctx.NewId("req");
        ExternalRequestRecord first = Request(ctx, requestId: requestId);
        ExternalRequestRecord second = Request(ctx, requestId: requestId);
        await store.AddAsync(first, default);
        await store.AddAsync(second, default);

        await store.TryAnswerAsync(first.InstanceId, requestId, "1", "user:alice", ctx.Clock.GetUtcNow(), default);

        Expect.Equal(ExternalRequestState.Answered, (await GetAsync(store, first)).State, "the request answered is answered");
        Expect.Equal(ExternalRequestState.Pending, (await GetAsync(store, second)).State, "another instance's request of the same id is untouched");
    });

    public Task List_for_instance_is_ordered_by_creation() => Run(nameof(List_for_instance_is_ordered_by_creation), async (ctx, store) =>
    {
        string instance = ctx.NewId("inst");
        DateTimeOffset now = ctx.Clock.GetUtcNow();
        ExternalRequestRecord later = Request(ctx, instance) with { CreatedAt = now.AddMinutes(2) };
        ExternalRequestRecord earlier = Request(ctx, instance) with { CreatedAt = now.AddMinutes(1) };
        await store.AddAsync(later, default);
        await store.AddAsync(earlier, default);
        await store.AddAsync(Request(ctx), default);

        IReadOnlyList<ExternalRequestRecord> list = await store.ListForInstanceAsync(instance, default);

        Expect.Sequence([earlier.RequestId, later.RequestId], list.Select(r => r.RequestId),
            "an instance's requests list oldest first, and only that instance's");
    });

    public Task An_answer_is_recorded_with_who_and_when() => Run(nameof(An_answer_is_recorded_with_who_and_when), async (ctx, store) =>
    {
        ExternalRequestRecord request = Request(ctx);
        await store.AddAsync(request, default);
        DateTimeOffset at = ctx.Clock.GetUtcNow().AddMinutes(5);

        bool accepted = await store.TryAnswerAsync(request.InstanceId, request.RequestId, """{"answer":"yes"}""", "user:alice", at, default);
        ExternalRequestRecord read = await GetAsync(store, request);

        Expect.That(accepted, "an answer to a pending request is accepted");
        Expect.Equal(ExternalRequestState.Answered, read.State, "an answered request is Answered");
        Expect.Json("""{"answer":"yes"}""", read.ResponseJson, "the answer reads back as written");
        Expect.Equal("user:alice", read.AnsweredBy, "who answered reads back as written");
        Expect.Equal<DateTimeOffset?>(at, read.AnsweredAt, "when it was answered reads back as written");
    });

    public Task A_second_answer_changes_nothing() => Run(nameof(A_second_answer_changes_nothing), async (ctx, store) =>
    {
        ExternalRequestRecord request = Request(ctx);
        await store.AddAsync(request, default);
        await store.TryAnswerAsync(request.InstanceId, request.RequestId, "\"first\"", "user:alice", ctx.Clock.GetUtcNow(), default);

        bool second = await store.TryAnswerAsync(request.InstanceId, request.RequestId, "\"second\"", "user:bob", ctx.Clock.GetUtcNow(), default);
        ExternalRequestRecord read = await GetAsync(store, request);

        Expect.That(!second, "a second answer is refused");
        Expect.Json("\"first\"", read.ResponseJson, "the first answer stands");
        Expect.Equal("user:alice", read.AnsweredBy, "the first answerer stands");
    });

    public Task Concurrent_answers_have_exactly_one_winner() => Run(nameof(Concurrent_answers_have_exactly_one_winner), async (ctx, store) =>
    {
        ExternalRequestRecord request = Request(ctx);
        await store.AddAsync(request, default);

        Contention.Outcome<bool>[] outcomes = await Contention.RaceAsync(8, async i =>
            await store.TryAnswerAsync(request.InstanceId, request.RequestId, $"\"answer-{i}\"", $"user:{i}", ctx.Clock.GetUtcNow(), default));

        Contention.NoneThrew(outcomes, "concurrent answers do not throw");
        Contention.Outcome<bool> winner = outcomes.Single(o => o.Result);
        Expect.Equal(1, outcomes.Count(o => o.Result), "exactly one of several concurrent answers is accepted");
        Expect.Json($"\"answer-{winner.Contender}\"", (await GetAsync(store, request)).ResponseJson, "the stored answer is the winner's");
    });

    public Task An_answer_to_an_unknown_request_is_refused() => Run(nameof(An_answer_to_an_unknown_request_is_refused), async (ctx, store)
        => Expect.That(!await store.TryAnswerAsync(ctx.NewId("inst"), ctx.NewId("req"), "1", "user:alice", ctx.Clock.GetUtcNow(), default),
            "an answer to a request that was never raised is refused"));

    public Task Cancel_for_instance_drops_only_its_pending_requests() => Run(nameof(Cancel_for_instance_drops_only_its_pending_requests), async (ctx, store) =>
    {
        string instance = ctx.NewId("inst");
        ExternalRequestRecord pending = Request(ctx, instance);
        ExternalRequestRecord answered = Request(ctx, instance);
        ExternalRequestRecord elsewhere = Request(ctx);
        await store.AddAsync(pending, default);
        await store.AddAsync(answered, default);
        await store.AddAsync(elsewhere, default);
        await store.TryAnswerAsync(instance, answered.RequestId, "1", "user:alice", ctx.Clock.GetUtcNow(), default);

        await store.CancelForInstanceAsync(instance, default);

        Expect.Equal(ExternalRequestState.Cancelled, (await GetAsync(store, pending)).State, "a pending request of the instance is cancelled");
        Expect.Equal(ExternalRequestState.Answered, (await GetAsync(store, answered)).State, "an answered request keeps its answer");
        Expect.Equal(ExternalRequestState.Pending, (await GetAsync(store, elsewhere)).State, "another instance's request is untouched");
        Expect.That(!await store.TryAnswerAsync(instance, pending.RequestId, "1", "user:alice", ctx.Clock.GetUtcNow(), default),
            "a cancelled request cannot be answered");
    });

    public Task Large_non_ascii_payloads_round_trip() => Run(nameof(Large_non_ascii_payloads_round_trip), async (ctx, store) =>
    {
        ExternalRequestRecord request = Request(ctx) with { PortId = Samples.NonAscii, RequestJson = Samples.LargeJson("request") };
        await store.AddAsync(request, default);
        string answer = Samples.LargeJson("answer");
        await store.TryAnswerAsync(request.InstanceId, request.RequestId, answer, Samples.NonAscii, ctx.Clock.GetUtcNow(), default);

        ExternalRequestRecord read = await GetAsync(store, request);

        Expect.Equal(Samples.NonAscii, read.PortId, "a non-ASCII port reads back unchanged");
        Expect.Json(request.RequestJson, read.RequestJson, "a large, non-ASCII request reads back unchanged");
        Expect.Json(answer, read.ResponseJson, "a large, non-ASCII answer reads back unchanged");
        Expect.Equal(Samples.NonAscii, read.AnsweredBy, "a non-ASCII answerer reads back unchanged");
    });

    private Task Run(string name, Func<StoreContractContext, IExternalRequestStore, Task> body)
        => ContractRunner.RunAsync(name, _create, body);

    private static ExternalRequestRecord Request(StoreContractContext ctx, string? instanceId = null, string? requestId = null) => new()
    {
        InstanceId = instanceId ?? ctx.NewId("inst"),
        RequestId = requestId ?? ctx.NewId("req"),
        TenantId = ctx.Tenant,
        PortId = "ask",
        State = ExternalRequestState.Pending,
        CreatedAt = ctx.Clock.GetUtcNow()
    };

    private static async Task<ExternalRequestRecord> GetAsync(IExternalRequestStore store, ExternalRequestRecord request)
        => Expect.NotNull(await store.GetAsync(request.InstanceId, request.RequestId, default),
            $"request '{request.RequestId}' of '{request.InstanceId}' can be read back");
}
