# Fork divergence from upstream

This fork (`damianh/dotNext`, default branch `fork`) tracks [dotnet/dotNext](https://github.com/dotnet/dotNext)
`master` but carries Raft/WAL correctness and durability fixes that upstream does not have (see
[RAFT-REVIEW.md](RAFT-REVIEW.md)). This document records **where the fork intentionally behaves differently from
upstream** and logs every upstream sync. Keep it up to date whenever a fork change diverges from upstream or an
upstream sync is merged.

## Behavioural differences

### Write-ahead log durability
* **Appends are always durable before they are acknowledged.** The fork persists appended pages and the checkpoint
  before an append completes (fork #45). Upstream 6.8.0 has a lazy flusher, and its `WriteAheadLog.Options.FlushOnCommit`
  option (default `true`) decides whether the flusher runs on every commit.
* **`WriteAheadLog.Options.FlushOnCommit` does not exist in the fork.** It would be redundant, because durability no
  longer depends on flushing at commit time. Upstream code that sets this property will not compile against the fork.
* **Dispose does not flush.** Upstream 6.8.0 does a final foreground flush in `DisposeAsync`, so its commit index
  survives a restart without an explicit flush. The fork keeps its own disposal contract (#38/#40): disposal fails
  pending flush callers with `ObjectDisposedException`, waits only for the flush pass that is already running, and
  then releases resources. Call `FlushAsync` before disposing if the commit and applied indices must survive a restart.
  Appended entries are durable either way, and a commit index that is lost is learned again from the leader.
* **Concurrent single-entry appends are group-committed** (#125). Upstream gives every `AppendAsync` its own persist
  cycle. In the fork, entries whose payload is in memory or can be formatted into a buffer (`BinaryLogEntry`,
  `IBufferedLogEntry`, and the leader's proposals from `ReplicateAsync`) are queued, and one committer writes everything
  queued when its cycle starts and persists it with one cycle. Each append still completes only after that cycle is
  durable. Visible differences: such an append observes its cancellation token only while it is queued (once its batch
  starts it completes with the batch), and if the shared cycle fails every append in the batch fails with the same
  exception and the WAL is faulted. Streamed entries, snapshots, `ILogEntryProducer` batches, overwrites and
  configuration entries keep their own cycle. The buffer of an entry that formats itself (from `Options.Allocator` or
  supplied by the entry) is released on the thread pool, possibly after the append completes.
  See [WAL group commit (#125)](RAFT-REVIEW.md#wal-group-commit-125).
* **New WAL pages are created atomically, and unreferenced empty pages are tolerated** (#148). A page file is sized
  under `<page>.<random>.tmp` in `data/` or `metadata/`, flushed, and renamed into place without replacement, then
  the directory is flushed. On open, stale page temporary files are deleted, and so is an empty page that lies
  entirely beyond the durable write position (data) or the last durable record (metadata); such pages were left by
  a crash in older builds. An empty page that durable state refers to still fails closed. Metadata page files are
  now validated too: a length other than 4 KiB (or an unreferenced 0) throws `InvalidDataException`. See
  [Zero-length WAL pages after a crash (#148)](RAFT-REVIEW.md#zero-length-wal-pages-after-a-crash-148).

### Replication
* **An accepted empty heartbeat counts toward commitment on the leader even if the follower returns `Replicated`** (#125).
  Upstream 6.12.0 (dotnet/dotNext#309) updated followers to answer an empty `AppendEntries` with
  `ReplicatedWithLeaderTerm` when its preceding entry has the sender's term, and the fork adopts that follower behaviour
  too. The fork's leader also retains its #125 check so an older follower returning `Replicated` on such a round still
  counts toward commitment instead of waiting for the slowest member. Side effect: an unresponsive member is detected at
  the start of the next round rather than by the empty round itself, as for rounds that carry entries.

### Checkpoint on-disk format
| Version | Origin | Layout | Fork support |
|---|---|---|---|
| 0 | upstream ≤ 6.7 | 8 bytes (commit index) | Read, then upgraded one-way |
| 1 | upstream 6.8.x | 20 bytes (version, commit index, last index) | Read, then upgraded one-way |
| 2 | fork | 192 KiB: three checksummed 64 KiB generational slots (commit index, last index, write position, snapshot index, generation) plus the `checkpoint.format`, `checkpoint.pending` and `checkpoint.prepared` sidecars and the `overwrite` journal | Native |

* The fork's format was first numbered `1` and was renumbered to `2` during the 6.8.1 sync, because upstream's new
  format also claimed version `1`. The fork has no deployments, so no stores that used the old number exist.
* A store written by upstream 6.8.x can be opened by the fork when its last index is at least its commit index.
  Its last index is trusted as durable, because upstream writes it only after the pages have been flushed. The first
  durable update upgrades the store to version 2, and upstream cannot read it after that.
* Version 0 migration assumes the same metadata page size that upstream 6.8.1 uses when it opens legacy stores:
  4 KiB. Version 0 stores written on hosts whose OS page size was larger than 4 KiB are not supported
  migration inputs, matching upstream 6.8.1.
* Upstream keeps no metadata record at a snapshot boundary (for example after snapshot catch-up), so for version 0 and
  1 stores whose last index is covered by the restored snapshot, the fork rebuilds the boundary record even if the
  metadata page already exists. Stale legacy boundary slots are ignored; the rebuilt boundary is placed after the
  highest existing data page so obsolete data is not overwritten during migration. Version 2 stores still require it
  and are rejected without it.
* Checkpoints with unknown versions, with a length that does not match their version, with negative indices, or with
  an upstream version-1 last index below its commit index are rejected with `IntegrityException`.

### WAL internals kept from the fork (upstream versions were rejected)
* **Cleaner:** snapshot boundary metadata is kept valid by `WriteSnapshotBoundary` (fork #41). Upstream's
  `lastWrittenIndex` guard is not used.
* **Applier:** monotonic applied index (fork #42), which covers upstream's equivalent change.
* **Flusher:** the fork's flusher keeps its failure-propagation behaviour (#38 and #40). Upstream's
  `FlushState`/`UnflushedIndex` rework is not used.

### WAL lock order
* **Reads, commits and appends do not wait in line behind callers they cannot delay** (#126). Upstream's WAL lock
  manager grants its locks strictly in queue order, so a log read (the applier, or the leader reading the entries of a
  replication round or heartbeat) and a commit wait for every queued append and its persist cycle. In the fork a
  caller passes a queued caller when holding its own lock cannot block that caller: reads and commits pass queued
  appends, and an append passes queued reads and commits. Callers of one kind keep their order, nothing passes the
  overwrite upgrade, and the flusher passes nobody, so its pass still follows the appends queued before it. The
  durability and ordering of the log do not change. See
  [Lock fairness for compatible waiters](RAFT-REVIEW.md#lock-fairness-for-compatible-waiters-126).
* **The snapshot cleanup does not hold up reads or the flusher** (#128). Upstream's cleanup takes a read barrier that
  waits until no reader holds the WAL read lock, and every later read and flush pass queues behind it. The leader holds
  that lock for a whole AppendEntries or InstallSnapshot RPC, so one slow follower stalls replication to the others,
  the applier and the flusher. In the fork the barrier waits only for the readers registered before the cleanup was
  requested, the only ones that can still reach the pages it removes; later reads and flush passes go ahead of it.
  Upstream's flusher skips a newer snapshot's cleanup while the previous one runs, so its pages wait for a later
  snapshot; the fork's flusher (which waited for the previous cleanup before #128) now records the newest snapshot
  and one cleanup removes the pages up to it, without the flusher waiting. See
  [Cleanup barrier fairness](RAFT-REVIEW.md#cleanup-barrier-fairness-128).

### Leader leases
* **Lease validity is checked against the monotonic clock.** `TryGetLeaseToken` compares the time provider's
  timestamp with the lease deadline and cancels an expired lease, even if its timer callback has not run yet (#20).
  Upstream relies only on the timer, so a delayed callback extends the lease.
* **Lease-enabled nodes refuse to vote for one election timeout after start** (#20). This keeps a restarted voter from
  helping elect a new leader while a lease it acknowledged before the crash is still valid. The first election after
  a cold start can take up to one election timeout longer than upstream. Nodes with leases disabled behave as upstream.
  See [Leader lease timing model](RAFT-REVIEW.md#leader-lease-timing-model).
* **A new leader's lease starts inactive** (#21). `TryGetLeaseToken` returns `true` with a canceled token until a
  majority has confirmed the leader's term and the local state machine has applied the current-term write barrier.
  Upstream issues a usable lease as soon as the node becomes leader.

### Leader visibility after step-down
* **A leader that steps down stops reporting itself as leader straight away** (#65). When a leader steps down
  (higher term in a response or request, or resignation), the fork clears `Leader` before the state changes. Upstream
  keeps the local node as `Leader` until the node hears from the new leader or starts an election. In that window:
  * `Leader` (including `ICluster.Leader` and `IMessageBus.Leader`) returns `null`, and `LeaderChanged` fires with
    `null`. The sequence becomes old leader → `null` → new leader, where upstream goes from old leader straight to
    new leader.
  * `WaitForLeaderAsync` waits for the next leader. Upstream completes it with the stale local node.
  * The HTTP leader router returns 503 (Service Unavailable). Upstream handles the request locally on a node that is
    no longer leader.
  * `ApplyReadBarrierAsync` throws `QuorumUnreachableException` straight away. Before this fix it could spin
    synchronously on the calling thread until `Leader` changed or the token was canceled. A read barrier that runs
    while the local node is `Leader` but not yet in the leader state now yields and retries; it no longer spins.

### Cluster membership (#49, #52)
The TCP/UDP and HTTP hosts use the latest configuration entry in the log as the active configuration, as in Raft
(Ongaro's thesis, §4.1). Upstream adopts a configuration only after it is applied, which can elect two leaders in one
term (#49). See [Membership change semantics](RAFT-REVIEW.md#membership-change-semantics).
* **`Members` changes when a configuration entry is appended**, committed or not, on the leader and on followers.
  `MemberAdded` and `MemberRemoved` fire then. If the entry is later overwritten, the previous configuration in the log
  becomes active again and the events fire in reverse. Upstream changes `Members` when the entry is applied.
* **Restart rebuilds the configuration** from `IClusterConfigurationStorage` plus the configuration entries after it in
  the log. Installing a snapshot activates the configuration shipped with it.
* **`IClusterConfigurationStorage` holds the applied configuration only.** It is still written when a configuration
  entry is applied and still raises `ConfigurationChanged`, but the hosts no longer watch it: the polling loops that
  adopted a configuration on apply are removed.
* **`AddMemberAsync`/`RemoveMemberAsync`** (and the hosts' add and remove APIs) build a change only after the latest
  configuration in the leader's log and the leader's current-term no-op are committed and applied, then return once
  the change is committed and applied by the leader. Upstream waits for the leader's whole log to be applied first.
* **A failed or cancelled append or snapshot install rebuilds the active configuration at once** from the surviving log,
  so a partially overwritten configuration is never left active. Removing the last configured member is rejected
  (`RemoveMemberAsync` returns `false`), because an empty configuration cannot be committed.
* **A snapshot's configuration is persisted only after the snapshot is installed.** With the log-derived configuration,
  `InstallConfigurationAsync` stages the configuration in memory, and it reaches the storage after the snapshot append
  succeeds. A failed or aborted snapshot transfer therefore cannot advance the stored baseline past the log.
  Staged configurations are matched to a snapshot by sender term and the highest staged version not above the snapshot
  index, so overlapping snapshot requests cannot take each other's configuration. If the snapshot is durable but its
  configuration was not persisted (crash or storage failure), the leader's retransmission completes that second half
  and the node withholds the acknowledgment until it does. There is no atomic snapshot-plus-configuration write.
* **A leader that removes itself** keeps leading without counting itself until the removal is committed, then steps
  down to standby before `RemoveMemberAsync` returns.
* **A removed node may never learn of its removal** if it misses the entry. It keeps its old configuration; members
  reject its vote requests.
* **Warm-up (`CatchUpAsync`) needs an actual acknowledgment** (#52). A rejected or unsupported-version response no
  longer catches a new member up when the leader's commit index is 0.
* **A configuration entry enters a running leader's log only through the membership API** (#48). `ReplicateAsync`
  rejects configuration entries, and the public `ClusterConfigurationExtensions.AppendAsync` rejects the log of a
  started cluster that derives its configuration from the log. Upstream accepts both, and the leader then counts over a
  different member set than its followers. See
  [Configuration append paths](RAFT-REVIEW.md#configuration-append-paths).
* **Leadership loss while processing an unresponsive member is logged at Debug** (#51). Upstream reports
  `NotLeaderException` and leadership-token cancellation through `FailedToProcessUnresponsiveMember` at Warning.
  The fork uses event 74047 for these expected outcomes; genuine failures keep the Warning event.
* A `RaftCluster<TMember>` subclass that does not call `UseLogConfiguration` keeps the apply-time behaviour.
* **A cancelled snapshot install no longer faults the WAL** (#73) when the state machine opts in through
  `IStateMachine.IsSnapshotInstallCancellationSafe`; `SimpleStateMachine` does. Upstream faults the WAL on any
  exception from `IStateMachine.ApplyAsync` of a snapshot, including cancellation. `SimpleStateMachine` restores under
  its lifetime token instead of the request token. TCP and HTTP payload-source failures are converted to request
  cancellation (#90), so a partial transfer rolls back and can be retransmitted. Local storage failures and arbitrary
  non-cancellation failures stay fail-closed (#113); custom transports must provide the same cancellation signal. See
  [Snapshot install cancellation](RAFT-REVIEW.md#snapshot-install-cancellation-73).
* **A failed background snapshot no longer poisons `SimpleStateMachine`** (#75). Upstream keeps the faulted or cancelled
  `BeginSnapshottingAsync` task, so every later apply and snapshot install rethrows it and the WAL fails closed until it
  is reopened. The fork drops the failed attempt, keeps the previous snapshot, reports the failure through
  `SimpleStateMachine.OnSnapshotFailed`, and lets the next persist point start a new attempt. A failure of the final
  publish step (`writer.Commit()`) and cancellation by disposal are unchanged. A failure to roll back a snapshot that an
  incoming snapshot supersedes is dropped and reported the same way (#81), because nothing was published. See
  [Failed background snapshot](RAFT-REVIEW.md#failed-background-snapshot-75).
### Term and vote publication (#24)

`WriteAheadLog` no longer updates its in-memory term or vote before the `state`
record is durable. A failed or cancelled write leaves the published term and
vote unchanged, so a term is never acknowledged in an RPC reply before it
survives a restart. The persisted format is unchanged. See the "Supported
storage and crash model" section of `src\cluster\README.md`.

The directory is fsynced whenever the `state` file is opened, including
immediately after its first creation (#82), so a failed barrier is retried on
reopen. On filesystems and devices that honour directory fsync, this prevents a
first-boot term and vote from vanishing from the directory on power loss; macOS
power-loss durability remains unsupported as documented in
`src\cluster\README.md`.

### Applied cluster configuration durability (#106)

`PersistentClusterConfigurationStorage` is not merely a cache after log-derived
configuration (#68): it is the committed baseline on restart and after snapshot
installation. Once compaction removes the corresponding configuration entries,
the file is the only durable copy.

Both first creation and replacement now write a same-directory temporary file
and publish it atomically through `DurableFile.Publish`. This flushes the file
before publication and the directory afterward on Windows, Linux, macOS and
FreeBSD. Reopening an existing file repeats the directory barrier, so a failed
publication barrier can be retried. The same instance also completes a pending
post-rename publication barrier before its next load or save. Temporary files use the
`<configuration-file>.*.tmp` pattern and stale matches are removed on reopen.

An existing file shorter than its 8-byte version header now throws
`IntegrityException` on load or save, names the damaged file, and gives recovery
guidance. It is never treated as version zero or overwritten. The persisted
format is unchanged.

### Candidate voting supervision (#26)

An unexpected failure of the candidate's voting task (reading the last log term, a voter exception other than
`MemberUnavailableException`, or the leader no-op append) is logged as Error 74048 `VotingFailed`, and the node
returns to follower with a randomized election timeout. Upstream ends the task silently and the node stays a
candidate with no election in progress. Failures during disposal are unchanged (Debug 74034). See
[Failure signals and operator actions](RAFT-REVIEW.md#failure-signals-and-operator-actions-26).

### Majority-decided elections (#146)

The pre-vote and vote rounds stop as soon as their outcome is known: the candidate proceeds once the accepted
pre-votes, or becomes leader once the granted votes (including its own), form a majority of the configuration the
round started with (`(count >>> 1) + 1`, the same majority as commit and quorum checks), and gives up once the
remaining members can no longer form one. A pre-vote rejected by a leader ends the round. Upstream waits for every
member's response, so a member that holds its connection open without answering keeps the round open until its
request times out; over TCP, with `RequestTimeout` at or above the election timeout, the majority never elects a
leader. Responses that arrive after the decision are ignored: outstanding vote requests are cancelled with the
candidate state, and outstanding pre-votes finish on their own. A higher term in a response read before the decision
is handled as before; a later one reaches the leader through replication. See
[Majority-decided elections](RAFT-REVIEW.md#majority-decided-elections-146).

### Leader local read failure attribution (#115)

When the leader fails to read its own log (or load the configuration) before sending a replication request to a
peer, the failure is logged as Error 74049 `LocalLogReadFailed` with the peer endpoint, and the peer's failure
detector is not consulted for that round. Upstream logs it as EventId 0 and counts it against the peer, so a healthy
peer is reported as Warning 74037 and removed by the default implementation. Request and transport failures are
unchanged. The leader is not stepped down for this; it steps down only on quorum loss. See
[Failure signals and operator actions](RAFT-REVIEW.md#failure-signals-and-operator-actions-26).

### Direct I/O page checks
* On Linux, `LinuxDirectPageManager.IsAllowed` checks `pageSize % sectorSize == 0`. Upstream 6.8.1 has the operands
  inverted (`sectorSize % pageSize`), which does not match the constructor's own validation. The fork fixed this.
* The metadata page size is a constant 4 KiB, as in upstream 6.8.1 (portable to ARM64 hosts with 16 KiB pages).

### Delegate function-pointer equality
* In the non-JIT function-pointer delegate fallback, open and closed delegate targets are not equal unless
  their runtime types match. Upstream 6.8.1 compares the base target to any derived target by pointer
  alone, which is asymmetric with the closed-delegate target comparison.

## API differences
| API | Upstream | Fork |
|---|---|---|
| `WriteAheadLog` diagnostics: meter `DotNext.IO.WriteAheadLog` histograms `persist-phase-duration`, `lock-wait-duration`, `lock-hold-duration`, and EventSource `DotNext-IO-WriteAheadLog` (keyword `0x1`) | absent | **added**, opt-in: nothing is measured unless a listener subscribes; no behaviour change. See [Durable-write latency investigation](RAFT-REVIEW.md#durable-write-latency-investigation-123) (#123) |
| `QueuedSynchronizer<TContext>.CanOvertake(TContext, TContext)` (protected virtual) | absent | **added**: lets a derived synchronizer grant a caller ahead of suspended callers it cannot delay; the default keeps the strict queue order (#126) |
| `WriteAheadLog.Options.FlushOnCommit` | present (6.8.0+; `[Obsolete]` in 6.11.0+) | **removed** |
| `WriteAheadLog.Options.FlushInterval` | `[Obsolete]` in 6.11.0+ (returns `TimeSpan.Zero`) | **kept**: controls background checkpointing of the commit index (#38/#40) |
| `DotNext.IO.Log.ILogCompactionSupport` | removed in 6.8.0 (breaking change in a minor release) | removed too (follows upstream) |
| `IAuditTrail<TEntry>.AppendAndCommitAsync` | removed in 6.11.0 (breaking change in a minor release) | **kept**: `WriteAheadLog` uses it to preserve matching uncommitted entries on out-of-order `AppendEntries` (Raft §5.3) and to overlap commit with append |
| `RaftCluster<TMember>.UseLogConfiguration` (protected) | absent | **added**: enables the log-derived active configuration (#49) |
| `IClusterConfigurationStorage<TAddress>.ReadConfigurationAsync` | absent | **added** (required interface member: implementations must decode configuration log entries; a breaking change for custom storages) |
| `RaftCluster<TMember>.ReplicateAsync` | accepts any entry | **throws `ArgumentException`** for an entry with `IsConfiguration == true` (#48) |
| `RaftCluster<TMember>.ReplicateAsync` (term) | appends an entry of any term | **throws `NotLeaderException`** when the entry's `Term` is not the term of the appending leader (and of the log, checked under the append lock), before anything is written (#50). Raw `IAuditTrail` appends stay unguarded. See [Leader proposal term safety](RAFT-REVIEW.md#leader-proposal-term-safety-50) |
| `ClusterConfigurationExtensions.AppendAsync(IPersistentState, IClusterConfiguration<TAddress>, CancellationToken)` | appends to any log | **throws `InvalidOperationException`** on the WAL or `ConsensusOnlyState` of a started cluster that uses `UseLogConfiguration` (#48) |
| `IStateMachine.IsSnapshotInstallCancellationSafe` | absent | **added** (default interface member, default `false`; `SimpleStateMachine` returns `true`): opts in to a snapshot `ApplyAsync` cancellation leaving the WAL usable (#73) |
| `SimpleStateMachine.OnSnapshotFailed(Exception)` (protected virtual) | absent | **added** (default: no-op): reports a failed background snapshot that was dropped instead of poisoning the state machine (#75) |
| `WriteAheadLog` constructor, existing `state` file of 1 to 36 bytes | zeroes the record: the node silently restarts at term 0 with no vote | **throws `IntegrityException`** naming the file; length 0 is still initialized and 37 or more is unchanged (#83) |
| `PersistentClusterConfigurationStorage`, existing file shorter than 8 bytes | may allocate a negative buffer on load or read an incomplete version on save | **throws `IntegrityException`** without changing the file (#106) |
| `WriteAheadLog` constructor, existing data or metadata page file with an unexpected length | not validated: an empty or short page is extended when it is next opened for writing | **throws `InvalidDataException`** unless the page is empty and no durable state refers to it, in which case it is deleted; metadata pages must be 4 KiB. Before #148 the fork also rejected an unreferenced empty data page left by a crash, and did not validate metadata pages |

## Fork-only fixes
All of these are described in [RAFT-REVIEW.md](RAFT-REVIEW.md). Pull requests are in `damianh/dotNext`:
#1 (implementation review), #28 (deterministic failure tests), #29 (majority regression), #31 (quorum loss detection),
#33 (incoming snapshot rollback), #34 (invalidate leadership), #35 (consume metadata terminators), #36 (reject
unsupported WAL chunk sizes), #37 (lock upgrade deadlocks), #38 (complete flush target), #39 (test hangs/flakes),
#40 (flusher failure), #41 (snapshot flush alignment), #42 (applied index regression), #43 (restore no-op snapshot
before replay), #44 (leadership test flake), #45 (acknowledged log durability), #46 (membership lock), #47 (stale
configuration barriers), #59 (leader lease timing), #66 (read barrier spin after leader step-down), #68 (log-derived active configuration),
#69 (configuration append boundary), #70 (follower term signal reset per request), #50 (leader proposal term safety),
#51 (unavailable-member leadership-loss logging), #73 (cancelled snapshot install), #75 (failed background snapshot), #24 (term/vote published after durable),
#106 (durable applied cluster configuration baseline), #26 (candidate voting supervision), #115 (leader local read
failure attribution), #126 (WAL lock fairness for compatible waiters), #128 (WAL cleanup barrier fairness), #146
(majority-decided elections), #148 (atomic WAL page creation).

## Removed projects
The fork keeps only the projects needed by the Raft stack. These upstream projects were removed along with their tests and
benchmarks: `DotNext.Metaprogramming`, `DotNext.MaintenanceServices`, and the `CommandLineAMI`, `HyParViewPeer` and
`RandomAccessCacheBenchmark` examples. HyParView and the other non-Raft features of `DotNext.Net.Cluster` and
`DotNext.AspNetCore.Cluster` are still included. When an upstream sync modifies a removed project, keep it deleted: resolve
modify/delete conflicts with `git rm`.

## Packaging
The Raft stack is configured for publication to nuget.org under the `DamianH.` prefix: `DamianH.DotNext`, `DamianH.DotNext.IO`,
`DamianH.DotNext.Threading`, `DamianH.DotNext.Unsafe`, `DamianH.DotNext.Net.Cluster` and
`DamianH.DotNext.AspNetCore.Cluster`. Package IDs and package metadata differ; assembly names, namespaces and the strong-name key
are the same as upstream, so these packages can't be used together with upstream `DotNext.*` packages. Pushing a tag
`vMAJOR.MINOR.PATCH` with an optional SemVer prerelease (for example `v6.9.0-fork.1`) runs
[publish-nuget.yml](.github/workflows/publish-nuget.yml), which packs
the six projects with that version and pushes them using the `NUGET_ORG_API_KEY` secret. Tag only commits on `fork`
that passed CI. Numeric version components and numeric prerelease identifiers must not have leading zeroes.
Build metadata (`+build.1`) is not supported because NuGet drops it from package filenames and package identity.

## Upstream sync log

### Selective Raft & foundation cherry-picks from 6.9.0 → 6.15.0 (upstream `a015eff6f`)
Targeted series of Raft, WAL, transport, and Raft-affecting foundation fixes pulled from upstream 6.9.0..6.15.0 onto
`fork` (not a full merge of non-Raft features or version bumps).

**Adopted as-is**
* Core (`DotNext`): `SeqLock` and `Atomic<T>` `out`-parameter aliasing fix (`d9f57485f`); synchronous `ValueTask` wait
  stray thread-interruption fix (`7dca2f18b`) and `BlockingOperations` cancellation race fix (`f5387f31e`);
  `Task.YieldToThreadPool()` and `SpawningAsyncTaskMethodBuilder` skipping ambient `SynchronizationContext` in Release
  builds (`5fedd7d2c`, `dd527ae1f`).
* Threading (`DotNext.Threading`): `AsyncAutoResetEvent` lost-wakeup fix and `AsyncTrigger.SpinWaitAsync` non-empty
  queue fix (dotnet/dotNext#304); `CancellationTokenMultiplexer` timeout-registration removal and origin stabilization
  (`d0e97e357`); `ManualResetCompletionSource` asynchronous `OnCompleted` scheduling on completed sources, double
  subscription guard, and suppressed `ExecutionContext` flow handling (`cab2e5d0a`, `458904ce9`, `44ee94928`).
* IO (`DotNext.IO`): `RandomAccess.ReadExactly`/`ReadExactlyAsync` (`859419411`); `FileWriter`/`IAsyncBinaryWriter`
  fixes (`35a02581a`); `FileBufferingWriter` fixes (`6387364cf`); `StreamSegment` fixes (`b65af5e7f`); 64 KiB upfront
  allocation cap for untrusted length-prefixed reads (`5072146a9`), rented-buffer cleanup on reader failure, and
  `PipeReader` canceled-read preservation (`0f45f3165`).
* Cluster (`DotNext.Net.Cluster`): `TcpServer` TLS handshake timeout double-return fix (dotnet/dotNext#307) and removal
  of `async void` in `TcpServer` and `GenericServer` (`85df2aa84`); moving `CancelPendingRequestsAsync` from
  `RaftCluster.StopAsync` into `LeaderState.DisposeAsyncCore` after `Cancel()` (dotnet/dotNext#305).

**Adapted for the fork**
* `BufferWriterSlim`, `PoolingBufferWriter`, `PoolingArrayBufferWriter`, and `InlineBufferWriter` empty-writer detach
  leak fixes (`ccda76bb8`, `f69a5ff8f`) applied directly without upstream's `MemoryOwner.Ownership` layout refactor.
* `QueuedSynchronizer<TContext>.IsFair` (`ccaf19960`) reconciled with the fork's `CanOvertake` (#126) so `IsFair = true`
  (default) preserves WAL lock overtaking while `IsFair = false` supports `SingleProducerMultipleConsumersCoordinator`.
* `WriteAheadLog.Page.cs` (`AnonymousPageBase.Populate`) uses `RandomAccess.ReadExactly` (`4fce6af5c`) without
  upstream's zero-length silent clear, preserving #148's fail-closed empty-page validation.
* `SimpleStateMachine.DisposeAsync` rolls back and disposes completed unpublished snapshots (dotnet/dotNext#313) while
  keeping the fork's #75/#81 failure-reporting rules.
* `ProtocolStream.TryReadFrameData` removed (`29e1ee866`, dotnet/dotNext#308) while retaining the fork's
  `Server.LogEntryProducer.CopyFromAsync` `EnsurePayloadLength` check; follower empty `AppendEntries` answers
  `ReplicatedWithLeaderTerm` when `prevLogTerm == senderTerm` (dotnet/dotNext#309) alongside leader #125, keeping
  `AuditTrail.AppendAndCommitAsync`.
* `IRaftCluster.LeadershipTicket`, `ConfirmLeadershipAsync`, and the `ForceReplicationAsync` `ObjectDisposedException`
  race fix (`0262410bd`) adopted with `LeadershipTicket` gated on committed `WriteBarrier` (matching `LeadershipToken`),
  while preserving #21's `TryGetLeaseToken` contract and `ActivityTracker` hooks.
* All new asynchronous unit tests were given `TestTimeouts` attributes.

**Superseded by the fork's design**
* Removal of `IAuditTrail<TEntry>.AppendAndCommitAsync`: rejected because the fork's `WriteAheadLog` uses it to pass
  `preserveMatching: true` (Raft §5.3 conflict resolution) and to run parallel commit + append.
* WAL flusher rework and `[Obsolete]` on `FlushInterval`/`FlushOnCommit`: superseded by #45, #125, #38, and #40.
* Zeroing truncated `< 37`-byte `state` files and `0`-byte WAL pages (`4fce6af5c`): rejected in favour of #83 and #148.
* `PersistentClusterConfigurationStorage` partial fix (dotnet/dotNext#315): already covered by #106 (`DurableFile.Publish`).
* Routing `TryGetLeaseToken` through `ConfirmedLeaderState` (`692ad2d09`): rejected in favour of #21.

### 6.8.1 → 6.9.0 (upstream `f3d1be1b5`, 41 commits)
Merge base `34ebb0cdb` (Patch 6.8.1). Upstream changed nothing in the WAL, the checkpoint format, `QueuedSynchronizer`
or Raft replication, so no fork behaviour changed and "Behavioural differences" is unchanged.

**Adopted as-is**
* Core: `ReferenceCounted<T>`, `SkipNulls` for nullable value types, `Flatten` for `Optional<T>`, `Infer` delegate
  type inference, static string interpolation extensions, the `SpanOwner` stack allocation threshold fix, and the
  reflection and AOT test changes.
* Threading: `CancellationTokenMultiplexer` fix (dotnet/dotNext#302). Disposing a pooled source now unregisters its
  linked tokens. The fork had no fix of its own, and the WAL, `RaftCluster` and the transports use this type.
  Also adopted: `AsyncEventHub.EventGroup` collection builder, and internal cleanup of `RandomAccessCache`,
  `ArrayDataReference` and the linked cancellation token sources.
* IO: `FileReader` and `FileWriter` default to a buffer of `Environment.SystemPageSize` instead of 4 KiB. On 4 KiB-page
  hosts this changes nothing. On hosts with larger pages it affects the snapshot writer of `SimpleStateMachine`, but
  not the WAL's pages or checkpoint.
* Cluster: the custom-transport client uses the configured `RequestTimeout` (dotnet/dotNext#301). It used to use a
  fixed 30 s. The fork had no fix of its own.
* `Bench` solution configuration removed from `DotNext.slnx`. The fork's `DotNext.Benchmarks.DurableWrite` project was
  kept in the flattened solution.
* AI agent skills (`ai/plugins`, `.agents`, `.claude-plugin`), `AGENTS.md`, docs and the version bump to 6.9.0.

**Adapted for the fork**
* `AGENTS.md` gains a fork note, and its "Pull Requests" rule now names `fork` instead of `develop`: PRs target `fork`, and Raft/WAL changes must follow this file.
* Upstream's new asynchronous tests (`AsyncEnumerableTests`, `ReferenceCountedTests`) were given `TestTimeouts`
  timeouts, as the fork's convention requires (#130).

**Superseded by the fork's design**
* None.

### 6.7.1 → 6.8.1 (upstream `34ebb0cdb`, 69 commits)
Merge base `d46d29859` (Release 6.7.1).

**Adopted as-is**
* Core: `Atomic<T>` field reads, `AdvancedHelpers`/`Span.ReadOnly`/`DelegateHelpers` performance and AOT work,
  `SparseBufferWriter` fix, `UserDataStorage`, `AppContextExtensions`.
* IO: `UnbufferedFileStream` flush via function pointers. `ILogCompactionSupport` was removed.
* HTTP transport (dotnet/dotNext#299): tolerant parsing of the state version, last index and command ID headers,
  for rolling upgrades.
  `X-Raft-State-Version` and `X-Raft-Last-Index` fall back only when absent; malformed present values are protocol
  errors.
* `RaftClusterMember.ResignAsync` and `GetMetadataAsync` became public, and `TryGetMetadata()` was added.
* A removed member can rejoin the cluster (`FreezeAsync`, resumable standby, readiness probe reset). It is merged
  with the fork's membership lock (#46).
* RequestVote §5.4.1 up-to-date check (dotnet/dotNext#298). It is identical to the fork's logic, and upstream's
  version was kept.
* Constant 4 KiB metadata pages, plus `IsAllowed` direct-I/O guards (with the Linux fix above).
* AOT test expansion, dependency bumps and the version bump to 6.8.1.

**Superseded by the fork's design**
* Upstream checkpoint version 1: the fork's format became version 2, and upstream v1 is read as a legacy migration
  input.
* `FlushOnCommit` and the flusher rework: dropped.
* Flush on dispose: rejected, because it conflicts with the fork's disposal contract (see above).
* Cleaner `lastWrittenIndex`: the fork's snapshot-boundary handling was kept.
