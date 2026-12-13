# Changelog

All notable changes to the `OssBrewers.Prism.Flowline` and `OssBrewers.Prism.Flowline.Testing` packages are
recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the packages use
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## 1.1.1 - Unreleased

Fixes found by CI after 1.1.0 was published. No API changes.

### Fixed

- **Stopping a disposed dispatcher threw.** `DispatcherService.StopAsync` threw `ObjectDisposedException` when the
  host had already disposed the service, as a minimal-hosting app does when it returns. It now skips the cancel
  in that case, since disposal has already cancelled the runs, and `Dispose` runs only once.
- **DSL schema validation could pass a broken document.** JsonSchema.Net 7 gives wrong results when several
  threads evaluate one schema object at once, and the validator shared one. Evaluation is now serialised.
- **Building `Prism.Flowline.Testing` did not produce its package.** Only `Prism.Flowline` packed on build; the
  Testing project now does too. The published packages were not affected, because the workflows pack both
  projects explicitly.
- **Flaky tests.** The chaos tests failed at random because of the dispatcher bug above.
  `Claims_and_dispatches_a_pending_instance` read the lease back after the run could already have released it,
  and now checks the instance as it was handed to the runner. The approval-expiry tests swept inside their
  one-millisecond window on a warm host and found nothing due; they now sweep once the window has passed.

## 1.1.0 - 2026-12-13

Everything an embedding host needs to run Flowline beneath it as its durable workflow host. All changes are
additive: a 1.0.0 host keeps working unchanged.

### Added

- **Request ports.** A request the engine raises is stored in the new `IExternalRequestStore`, which has in-memory
  and SQL Server implementations. Each request is announced once as `request.pending`, with its data. The instance
  then parks in `AwaitingInput` and holds no lease.
- **Answering a request.** `IInstanceControl.RespondAsync`, and its endpoint
  `POST /instances/{id}/requests/{requestId}/response`, store the answer, write `request.answered` and wake the
  instance. The next claim, on any replica, resumes from the checkpoint that holds the request and delivers the
  answer. The first answer wins. An answer that arrives before the run has parked still wakes it.
- **`workflow.waiting`** is written when a run parks.
- **`NotificationPolicy.LogAgentUpdates`** stores `agent.update` events with sequences and their typed contents.
- **Interactive starts.** `StartInstanceRequest.ClaimImmediately` and `DispatcherService.TryClaimAsync` claim one
  instance at once on the replica that starts it, without waiting for the next poll.
- **`AddBackgroundServices(select)`** switches individual background services off, for a host that runs its own
  dispatch.
- **`ExternalRequestStoreContract`** in `OssBrewers.Prism.Flowline.Testing`: the rules a request store must keep,
  runnable against any implementation.
- **Package icon and release notes** for both packages.

### Changed

- **Resumption from the last checkpoint.** The checkpoint store records each checkpoint on the instance as the
  engine commits it. An approval, an answer, a retry or a lost lease now resumes from that checkpoint instead of
  replaying the graph from its input.
- **`custom.*` events** carry the event's own properties.
- Writers outside the run take their event sequence after the ones already stored.
- Both packages name OSS Brewers as their author.

### Fixed

- **A superstep could run twice.** A replica that died after the engine had committed a superstep's checkpoint,
  but before the run loop reached that superstep, left the previous checkpoint recorded. The next claim then ran
  the superstep again.
- **A stopped run kept going.** After a lost lease, an operator's cancel or a shutdown, the token stopped only the
  watch on the engine. The graph went on running on the replica that had been told to stop while another replica
  took the instance over. The engine's run is now cancelled, and the stopped run writes no outcome.
- **Streaming runs were not always disposed.** A streaming run is now disposed whether it completed, parked or
  stopped.

## 1.0.0 - 2026-11-25

First release on nuget.org, as `OssBrewers.Prism.Flowline`, on .NET 10 and Microsoft Agent Framework 1.28.0.

- A durable workflow host built on Agent Framework workflows: versioned registration, checkpointed execution with
  resume, and lease-based dispatch across replicas.
- Retry and dead-stop classification driven by the workflow itself.
- Human approval gates set by configuration.
- Middleware pipelines for each run and each executor.
- Sequenced event history with SSE streaming.
- HTTP API and LLM executors.
- Storage and transport behind interfaces, with in-memory implementations included.
- Run-time workflow sources, engine events and framework executors, for embedding Flowline in a host platform.
- Workflows authored in C# or as JSON documents, through a DSL validated against a published JSON Schema.
- The store contract package, `OssBrewers.Prism.Flowline.Testing`.

