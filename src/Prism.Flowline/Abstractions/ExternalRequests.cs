namespace Prism.Flowline.Abstractions;

/// <summary>Where a request a workflow sent out through a request port stands.</summary>
public enum ExternalRequestState
{
    /// <summary>Asked, and not yet answered. The instance waits in <see cref="InstanceStatus.AwaitingInput"/>.</summary>
    Pending,

    /// <summary>Answered. The answer is held until the run that asked takes it.</summary>
    Answered,

    /// <summary>Dropped with its instance: cancelled, or ended for waiting too long. An answer is refused.</summary>
    Cancelled
}

/// <summary>
/// A question an Agent Framework request port asked on behalf of a run, and the answer it was given.
/// </summary>
/// <remarks>
/// Recorded by the runner the first time the engine raises the request, keyed by instance and request
/// id. The engine raises a request again whenever the run resumes from a checkpoint that still holds
/// it; the record is what lets the runner tell a question it has already asked, and possibly had
/// answered, from a new one. An answer is held here rather than handed to a process, so a reply
/// accepted on one replica is delivered by whichever replica claims the instance next.
/// </remarks>
public sealed record ExternalRequestRecord
{
    public required string InstanceId { get; init; }
    public required string RequestId { get; init; }
    public required string TenantId { get; init; }

    /// <summary>The request port that asked.</summary>
    public required string PortId { get; init; }

    /// <summary>The request's data as JSON, as the port sent it.</summary>
    public string? RequestJson { get; init; }

    /// <summary>
    /// The type the port expects its answer as, assembly-qualified as the engine names it. The answer
    /// is bound to this type when the run takes it.
    /// </summary>
    public string? ResponseType { get; init; }

    public required ExternalRequestState State { get; init; }

    /// <summary>The answer as JSON, once one was accepted.</summary>
    public string? ResponseJson { get; init; }

    /// <summary>Who gave the answer, as the control service resolved the caller.</summary>
    public string? AnsweredBy { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? AnsweredAt { get; init; }
}
