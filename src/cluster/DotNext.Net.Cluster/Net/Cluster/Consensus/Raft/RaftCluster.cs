using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DotNext.Net.Cluster.Consensus.Raft;

using Buffers;
using Collections.Specialized;
using Diagnostics;
using Extensions;
using IO;
using IO.Log;
using Replication;
using Threading;
using Threading.Tasks;

/// <summary>
/// Represents transport-independent implementation of Raft protocol.
/// </summary>
/// <typeparam name="TMember">The type implementing communication details with remote nodes.</typeparam>
public abstract partial class RaftCluster<TMember> : Disposable, IUnresponsiveClusterMemberRemovalSupport, IStandbyModeSupport, IRaftStateMachine<TMember>, IAsyncDisposable
    where TMember : class, IRaftClusterMember, IDisposable
{
    private readonly bool aggressiveStickiness, standbyNode, leaseEnabled;
    private readonly ElectionTimeout electionTimeoutProvider;
    private readonly CancellationTokenSource transitionCancellation;
    private readonly double heartbeatThreshold, clockDriftBound;
    private readonly Random random;
    private readonly AsyncExclusiveLock transitionLock; // used to synchronize state transitions
    private readonly TagList measurementTags;
    private readonly CancellationTokenMultiplexer cancellationTokens;
    private readonly int replicationLag;

    private TaskCompletionSource readinessProbe;
    private RaftState<TMember> state;
    private TaskCompletionSource<TMember> electionEvent;
    private TaskCompletionSource<LeaderState<TMember>> leadershipEvent;
    private InvocationList<Action<RaftCluster<TMember>, TMember?>> leaderChangedHandlers;
    private InvocationList<Action<RaftCluster<TMember>, TMember>> replicationHandlers;
    private volatile int electionTimeout;
    private Timestamp lastUpdated; // volatile

    /// <summary>
    /// Initializes a new cluster manager for the local node.
    /// </summary>
    /// <param name="config">The configuration of the local node.</param>
    protected RaftCluster(IClusterMemberConfiguration config)
        : this(config, default)
    {
    }

    /// <summary>
    /// Initializes a new cluster manager for the local node.
    /// </summary>
    /// <param name="config">The configuration of the local node.</param>
    /// <param name="measurementTags">A tags to be attached to each performance measurement.</param>
    [CLSCompliant(false)]
    protected RaftCluster(IClusterMemberConfiguration config, in TagList measurementTags)
    {
        ArgumentNullException.ThrowIfNull(config);

        electionTimeoutProvider = config.ElectionTimeout;
        replicationLag = config.MaxReplicationLag;
        leaseEnabled = config.IsLeaderLeaseEnabled;
        random = new();
        electionTimeout = electionTimeoutProvider.RandomTimeout(random);
        members = IMemberList.Empty;
        transitionLock = new LockTypes.TransitionLock { MeasurementTags = measurementTags };
        membershipLock = new LockTypes.MembershipLock { MeasurementTags = measurementTags };
        transitionCancellation = new();
        LifecycleToken = transitionCancellation.Token;
        heartbeatThreshold = config.HeartbeatThreshold;
        standbyNode = config.Standby;
        clockDriftBound = config.ClockDriftBound;
        readinessProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        aggressiveStickiness = config.AggressiveLeaderStickiness;
        electionEvent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        leadershipEvent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        state = new UnstartedState(this);
        EndPointComparer = config.EndPointComparer;
        this.measurementTags = measurementTags;
        cancellationTokens = new() { MaximumRetained = Environment.ProcessorCount * 2 };
    }

    /// <summary>
    /// Combines multiple cancellation tokens.
    /// </summary>
    /// <param name="tokens">The tokens to be combined.</param>
    /// <returns>The lifetime of the combined token.</returns>
    protected CancellationTokenMultiplexer.Scope CombineTokens(params ReadOnlySpan<CancellationToken> tokens)
        => cancellationTokens.Combine(tokens);

    /// <summary>
    /// Gets or sets failure detector to be used by the leader node to detect and remove unresponsive followers.
    /// </summary>
    public Func<TimeSpan, TMember, IFailureDetector>? FailureDetectorFactory
    {
        get;
        init;
    }

    /// <inheritdoc/>
    Func<TimeSpan, IRaftClusterMember, IFailureDetector>? IUnresponsiveClusterMemberRemovalSupport.FailureDetectorFactory
    {
        init => FailureDetectorFactory = value;
    }

    /// <summary>
    /// Gets the comparer for <see cref="EndPoint"/> type.
    /// </summary>
    protected IEqualityComparer<EndPoint> EndPointComparer { get; }

    /// <summary>
    /// Gets logger used by this object.
    /// </summary>
    [CLSCompliant(false)]
    protected virtual ILogger Logger => NullLogger.Instance;

    /// <inheritdoc />
    ILogger IRaftStateMachine.Logger => Logger;

    /// <summary>
    /// Gets or initializes the time provider used by the Raft state machine.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="System.TimeProvider.System"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public TimeProvider TimeProvider
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    } = TimeProvider.System;

    /// <inheritdoc />
    void IRaftStateMachine.UpdateLeaderStickiness(Timestamp refreshedAt)
        => Timestamp.VolatileWrite(ref lastUpdated, refreshedAt);

    private bool IsLeaderStickinessActive()
    {
        var timestamp = Timestamp.VolatileRead(in lastUpdated);
        return !timestamp.IsEmpty && timestamp.GetElapsedTime(TimeProvider) < ElectionTimeout;
    }

    /// <inheritdoc />
    ref readonly TagList IRaftStateMachine.MeasurementTags => ref measurementTags;

    // Test seam: counts the runnable background work of this node, see ActivityTracker.
    internal ActivityTracker? Activity { get; init; }

    /// <inheritdoc />
    ActivityTracker? IRaftStateMachine.Activity => Activity;

    /// <summary>
    /// Gets election timeout used by the local member.
    /// </summary>
    public TimeSpan ElectionTimeout => TimeSpan.FromMilliseconds(electionTimeout);

    /// <summary>
    /// Represents a task indicating that the current node is ready to serve requests.
    /// </summary>
    public Task Readiness => Volatile.Read(in readinessProbe).Task;

    private TimeSpan HeartbeatTimeout => TimeSpan.FromMilliseconds(electionTimeoutProvider.LowerValue * heartbeatThreshold);

    private TimeSpan LeaderLeaseDuration => TimeSpan.FromMilliseconds(electionTimeoutProvider.LowerValue / clockDriftBound);

    /// <inheritdoc cref="IRaftCluster.TryGetLeaseToken(out CancellationToken)"/>
    public bool TryGetLeaseToken(out CancellationToken token)
    {
        if (Volatile.Read(in state) is LeaderState<TMember> leader)
            return leader.TryGetLeaseToken(out token);

        token = new(canceled: true);
        return false;
    }

    // Completes when the current leader has settled its lease activation; completed if the node is not a leader.
    internal Task LeaseActivation => Volatile.Read(in state) is LeaderState<TMember> leader ? leader.LeaseActivation : Task.CompletedTask;

    /// <inheritdoc cref="IRaftCluster.LeadershipToken"/>
    public CancellationToken LeadershipToken
        => ConfirmedLeaderState?.Token ?? new(canceled: true);

    /// <inheritdoc cref="IRaftCluster.LeadershipTicket"/>
    public LeadershipTicket? LeadershipTicket
        => ConfirmedLeaderState is { } leaderState ? new(leaderState.Term, leaderState.Stamp) : null;

    /// <inheritdoc cref="IRaftCluster.ConsensusToken"/>
    public CancellationToken ConsensusToken => Volatile.Read(in state) switch
    {
        ConsensusState<TMember> consensusState => consensusState.Token,
        ZombieState zombieState => throw zombieState.CreateException(),
        _ => new(canceled: true),
    };

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private LeaderState<TMember>? ConfirmedLeaderState => Volatile.Read(in state) switch
    {
        LeaderState<TMember> leaderState when AuditTrail.LastCommittedEntryIndex >= leaderState.WriteBarrier => leaderState,
        ZombieState zombieState => throw zombieState.CreateException(),
        _ => null,
    };

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private LeaderState<TMember> LeaderStateOrException
        => Volatile.Read(in state) as LeaderState<TMember> ?? throw new NotLeaderException();

    /// <summary>
    /// Associates audit trail with the current instance.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public required IPersistentState AuditTrail
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Gets token that can be used for all internal asynchronous operations.
    /// </summary>
    protected CancellationToken LifecycleToken { get; } // cached to avoid ObjectDisposedException that may be caused by CTS.Token

    /// <summary>
    /// Gets members of Raft-based cluster.
    /// </summary>
    /// <returns>A collection of cluster member.</returns>
    public IReadOnlyCollection<TMember> Members => members.Values;

    /// <inheritdoc />
    IReadOnlyCollection<IRaftClusterMember> IRaftCluster.Members => Members;

    /// <summary>
    /// An event raised when leader has been changed.
    /// </summary>
    public event Action<RaftCluster<TMember>, TMember?> LeaderChanged
    {
        add => leaderChangedHandlers += value;
        remove => leaderChangedHandlers -= value;
    }

    /// <inheritdoc />
    event Action<ICluster, IClusterMember?> ICluster.LeaderChanged
    {
        add => leaderChangedHandlers += value;
        remove => leaderChangedHandlers -= value;
    }

    /// <summary>
    /// Represents an event raised when the local node completes its replication with another
    /// node.
    /// </summary>
    public event Action<RaftCluster<TMember>, TMember> ReplicationCompleted
    {
        add => replicationHandlers += value;
        remove => replicationHandlers -= value;
    }

    /// <inheritdoc />
    event Action<IReplicationCluster, IClusterMember> IReplicationCluster.ReplicationCompleted
    {
        add => replicationHandlers += value;
        remove => replicationHandlers -= value;
    }

    /// <inheritdoc/>
    IClusterMember? ICluster.Leader => Leader;

    /// <summary>
    /// Gets leader of the cluster.
    /// </summary>
    public TMember? Leader
    {
        get => Volatile.Read(in electionEvent).Task is { IsCompletedSuccessfully: true } task ? task.Result : null;
        private set
        {
            var electionEventCopy = electionEvent;
            bool raiseEventHandlers;

            switch (electionEventCopy.Task.IsCompleted, value is null)
            {
                case (true, true):
                    TaskCompletionSource<TMember> newEvent = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    raiseEventHandlers = ReferenceEquals(Interlocked.CompareExchange(ref electionEvent, newEvent, electionEventCopy), electionEventCopy);
                    break;
                case (false, false):
                    Debug.Assert(value is not null);
                    raiseEventHandlers = electionEventCopy.TrySetResult(value);
                    break;
                case (true, false) when !ReferenceEquals(electionEventCopy.Task.Result, value):
                    Debug.Assert(value is not null);
                    newEvent = new();
                    newEvent.SetResult(value);
                    raiseEventHandlers = ReferenceEquals(Interlocked.CompareExchange(ref electionEvent, newEvent, electionEventCopy), electionEventCopy);
                    break;
                default:
                    raiseEventHandlers = false;
                    break;
            }

            if (raiseEventHandlers)
                leaderChangedHandlers.Invoke(this, value);
        }
    }

    /// <inheritdoc cref="ICluster.WaitForLeaderAsync(TimeSpan, CancellationToken)"/>
    public Task<TMember> WaitForLeaderAsync(TimeSpan timeout, CancellationToken token = default)
        => electionEvent.Task.WaitAsync(timeout, token);

    /// <inheritdoc />
    ValueTask<IClusterMember> ICluster.WaitForLeaderAsync(TimeSpan timeout, CancellationToken token)
        => new(WaitForLeaderAsync(timeout, token).Convert<TMember, IClusterMember>());

    /// <inheritdoc cref="IRaftCluster.WaitForLeadershipAsync(CancellationToken)"/>
    public async Task<CancellationToken> WaitForLeadershipAsync(CancellationToken token = default)
    {
        var leaderState = await Volatile.Read(in leadershipEvent).Task.WaitAsync(token).ConfigureAwait(false);

        // The write barrier is passed, it's safe to inform the API clients about a new leader.
        // If we inform the client before the barrier, we could have duplicate writes, which is not acceptable:
        // We have two nodes A and B. A is a leader. Client performs write to A. Node A replicates the uncommitted
        // write to B, and gets the successful response from it. Now A can mark the write as committed. But it's committed
        // locally. Now election is triggered, and B becomes a new leader. The client didn't receive ACK. The client
        // reads the value from B. On B, its write is not yet committed, but the node is already elected as a leader.
        // Thus, the client performs duplicate write. The client should not see B as a leader while it's not committed no-op
        // log entry as write barrier.
        await AuditTrail.WaitForApplyAsync(leaderState.WriteBarrier, token).ConfigureAwait(false);
        return leaderState.Token;
    }

    /// <inheritdoc cref="IRaftCluster.ConfirmLeadershipAsync"/>
    public ValueTask ConfirmLeadershipAsync(LeadershipTicket ticket, CancellationToken token = default)
        => Volatile.Read(in state) is LeaderState<TMember> leaderState && leaderState.Term == ticket.Term
            ? leaderState.WaitForRoundAsync(ticket.Stamp, token) // the leader is elected once per term, so it's the same state
            : ValueTask.FromException(new NotLeaderException());

    private ValueTask FreezeAsync()
    {
        Debug.Assert(transitionLock.IsLockHeld);

        if (readinessProbe.Task.IsCompletedSuccessfully)
        {
            var newReadinessProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // full fence: disposal sets its flag with a CAS and then reads the probe, so this store must precede the flag read
            Interlocked.Exchange(ref readinessProbe, newReadinessProbe);

            if (IsDisposingOrDisposed)
                TrySetDisposedException(newReadinessProbe);
        }

        // local member is removed, but can be added later, so the state is resumable
        return MoveToStandbyState();
    }

    private ValueTask UnfreezeAsync()
    {
        ValueTask result;

        // ensure that local member has been received
        if (readinessProbe.Task.IsCompleted)
        {
            result = ValueTask.CompletedTask;
        }
        else if (standbyNode)
        {
            readinessProbe.TrySetResult();
            result = new(readinessProbe.Task);
        }
        else
        {
            result = UnfreezeCoreAsync();
        }

        return result;

        async ValueTask UnfreezeCoreAsync()
        {
            var newState = new FollowerState<TMember>(this) { ConsensusReached = true };
            await UpdateStateAsync(newState).ConfigureAwait(false);
            newState.StartServing(ElectionTimeout);
            readinessProbe.TrySetResult();
        }
    }

    /// <summary>
    /// Starts serving local member.
    /// </summary>
    /// <param name="token">The token that can be used to cancel the initialization process.</param>
    /// <returns>The task representing asynchronous execution of the method.</returns>
    /// <seealso cref="StartFollowing"/>
    public virtual async Task StartAsync(CancellationToken token = default)
    {
        // Guard the log before initialization, which is an append barrier, and keep it guarded while the active
        // configuration is scanned. Otherwise a concurrent configuration append can land behind the scan
        // and never be activated.
        var managedLog = activeConfiguration is not null ? AuditTrail as IManagedConfigurationAuditTrail : null;
        var wasManaged = managedLog?.IsConfigurationManaged ?? false;
        if (managedLog is not null)
            managedLog.IsConfigurationManaged = true;

        try
        {
            await AuditTrail.InitializeAsync(token).ConfigureAwait(false);

            // the active configuration is the latest configuration in the log, or the applied one
            if (activeConfiguration is not null)
            {
                await transitionLock.AcquireAsync(token).ConfigureAwait(false);
                try
                {
                    await LoadConfigurationAsync(token).ConfigureAwait(false);
                }
                finally
                {
                    transitionLock.Release();
                }
            }

            // A restarted voter may have acknowledged a leader lease just before the crash. Leader stickiness
            // is not persisted, so the node treats startup as leader activity and refuses to vote for one
            // election timeout, which is not shorter than any lease issued by a leader with the same settings.
            if (leaseEnabled)
                Timestamp.Refresh(ref lastUpdated, TimeProvider);

            InitializeState();
        }
        catch
        {
            // a repeated start must not release the guard of a node that is already running
            if (managedLog is not null)
                managedLog.IsConfigurationManaged = wasManaged;

            throw;
        }
    }
    private void InitializeState()
    {
        if (members.LocalMember is not { } member)
        {
            // Local member is not known. Start in frozen state and wait when the current node will be added to the cluster
            state = new StandbyState<TMember>(this) { ConsensusTimeout = LeaderLeaseDuration };
            Logger.StartedAsFrozen();
        }
        else if (standbyNode)
        {
            // Local member is known, but it's configured as stand-by node
            state = new StandbyState<TMember>(this) { ConsensusTimeout = LeaderLeaseDuration };
            readinessProbe.TrySetResult();
        }
        else if (members.Count is 1)
        {
            // Local member is the only member in the membership list. Start it as a leader
            var newState = new LeaderState<TMember>(this, replicationLag)
            {
                IsLeaseEnabled = leaseEnabled,
                MaxLease = LeaderLeaseDuration,
                Term = AuditTrail.Term,
                FailureDetectorFactory = FailureDetectorFactory,
                WriteBarrier = AuditTrail.LastEntryIndex
            };

            Logger.TransitionToLeaderStateStarted(newState.Term);
            Leader = member;
            leadershipEvent.TrySetResult(newState);
            state = newState;
            
            readinessProbe.TrySetResult();
            Logger.TransitionToLeaderStateCompleted(newState.Term);
        }
        else
        {
            // Local member is known. Turn readiness probe into signaled state and start serving the messages from the cluster
            state = new FollowerState<TMember>(this);
            readinessProbe.TrySetResult();
            Logger.StartedAsFollower(member.EndPoint);
        }
    }

    /// <summary>
    /// Starts Follower timer.
    /// </summary>
    protected void StartFollowing()
    {
        switch (Volatile.Read(in state))
        {
            case FollowerState<TMember> followerState:
                followerState.StartServing(ElectionTimeout);
                break;
            case LeaderState<TMember> leaderState when members is { Count: 1, LocalMember: { } leaderNode }:
                leaderState.StartLeading(leaderNode, HeartbeatTimeout);
                break;
        }
    }

    /// <inheritdoc cref="IStandbyModeSupport.RevertToNormalModeAsync(CancellationToken)"/>
    public async ValueTask<bool> RevertToNormalModeAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (members.LocalMember is not null && Volatile.Read(in state) is StandbyState<TMember> { Resumable: true } standbyState)
        {
            var tokenSource = CombineTokens(token, LifecycleToken);
            var lockTaken = false;
            try
            {
                await transitionLock.AcquireAsync(tokenSource.Token).ConfigureAwait(false);
                lockTaken = true;

                // ensure that we're trying to update the same state
                if (members.LocalMember is not null && ReferenceEquals(state, standbyState))
                {
                    var newState = new FollowerState<TMember>(this)
                    {
                        ConsensusReached = standbyState is { Token.IsCancellationRequested: false }
                    };
                    await UpdateStateAsync(newState).ConfigureAwait(false);
                    newState.StartServing(ElectionTimeout);
                    return true;
                }
            }
            catch (OperationCanceledException e) when (tokenSource.Token == e.CancellationToken)
            {
                throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
            }
            finally
            {
                if (lockTaken)
                    transitionLock.Release();

                await tokenSource.DisposeAsync().ConfigureAwait(false);
            }
        }

        return false;
    }

    /// <inheritdoc cref="IStandbyModeSupport.EnableStandbyModeAsync(CancellationToken)"/>
    public async ValueTask<bool> EnableStandbyModeAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        RaftState<TMember> currentState;
        if ((currentState = Volatile.Read(in state)) is not StandbyState<TMember> and not ZombieState)
        {
            var tokenSource = CombineTokens(token, LifecycleToken);
            var lockTaken = false;
            try
            {
                await transitionLock.AcquireAsync(tokenSource.Token).ConfigureAwait(false);
                lockTaken = true;

                // ensure that we're trying to update the same state
                if (ReferenceEquals(state, currentState))
                {
                    if (currentState is LeaderState<TMember>)
                    {
                        // preserve the invariant that only LeaderState can expose the local leader
                        Leader = null;
                    }

                    await UpdateStateAsync(new StandbyState<TMember>(this) { ConsensusTimeout = LeaderLeaseDuration }).ConfigureAwait(false);
                    return true;
                }
            }
            catch (OperationCanceledException e) when (tokenSource.Token == e.CancellationToken)
            {
                throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
            }
            finally
            {
                if (lockTaken)
                    transitionLock.Release();
                
                await tokenSource.DisposeAsync().ConfigureAwait(false);
            }
        }

        return false;
    }

    /// <inheritdoc cref="IStandbyModeSupport.Standby"/>
    public bool Standby => Volatile.Read(in state) is StandbyState<TMember>;

    private ValueTask UpdateStateAsync(RaftState<TMember> newState)
    {
        Debug.Assert(transitionLock.IsLockHeld);
        
        if (leadershipEvent is { Task.IsCompletedSuccessfully: true } leadershipEventCopy)
        {
            Interlocked.CompareExchange(ref leadershipEvent, new(TaskCreationOptions.RunContinuationsAsynchronously), leadershipEventCopy);
        }

        return Interlocked.Exchange(ref state, newState).DisposeAsync();
    }

    /// <summary>
    /// Stops serving local member.
    /// </summary>
    /// <param name="token">The token that can be used to cancel shutdown process.</param>
    /// <returns>The task representing asynchronous execution of the method.</returns>
    public virtual Task StopAsync(CancellationToken token = default)
    {
        return LifecycleToken.IsCancellationRequested ? Task.CompletedTask : StopAsync();

        async Task StopAsync()
        {
            var lockTaken = false;
            var stopped = false;
            try
            {
                transitionCancellation.Cancel(false);

                await transitionLock.AcquireAsync(token).ConfigureAwait(false);
                lockTaken = true;

                await MoveToStandbyState(resumable: false).ConfigureAwait(false);
                LocalMemberGone();
                stopped = true;
            }
            finally
            {
                if (lockTaken)
                    transitionLock.Release();

                // If the shutdown did not complete, the state may still be active and a repeated StopAsync returns
                // early, so the log stays guarded until the cluster is disposed.
                if (stopped)
                    ReleaseConfigurationGuard();
            }
        }

        void LocalMemberGone()
        {
            if (members.LocalMember is { } localMember)
                OnMemberRemoved(localMember);
        }
    }

    private ValueTask StepDownAsync(long newTerm, bool consensusReached)
        => newTerm > AuditTrail.Term ? UpdateTermAndStepDownAsync(newTerm, consensusReached) : StepDownAsync(consensusReached);

    private async ValueTask UpdateTermAndStepDownAsync(long newTerm, bool consensusReached)
    {
        await AuditTrail.UpdateTermAsync(newTerm, resetLastVote: true, LifecycleToken).ConfigureAwait(false);
        await StepDownAsync(consensusReached).ConfigureAwait(false);
    }

    private async ValueTask StepDownAsync(bool consensusReached)
    {
        Debug.Assert(transitionLock.IsLockHeld);
        
        Logger.DowngradingToFollowerState(AuditTrail.Term);
        switch (state)
        {
            case RefreshableState<TMember> followerOrStandbyState:
                followerOrStandbyState.Refresh();
                break;
            case LeaderState<TMember> or CandidateState<TMember>:
                // the local node must not be reported as a leader after the leader state is gone
                Leader = null;
                var newState = new FollowerState<TMember>(this) { ConsensusReached = consensusReached };
                await UpdateStateAsync(newState).ConfigureAwait(false);
                newState.StartServing(ElectionTimeout);
                break;
        }

        Logger.DowngradedToFollowerState(AuditTrail.Term);
    }

    /// <summary>
    /// Installs the cluster configuration.
    /// </summary>
    /// <param name="senderTerm">Term value provided by the message sender.</param>
    /// <param name="configuration">The configuration to install.</param>
    /// <param name="configurationVersion">The configuration version.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <typeparam name="TConfiguration">The type of the configuration.</typeparam>
    protected async ValueTask<bool> InstallConfigurationAsync<TConfiguration>(long senderTerm, TConfiguration configuration, long configurationVersion,
        CancellationToken token)
        where TConfiguration : IDataTransferObject
    {
        if (senderTerm < AuditTrail.Term || AuditTrail.ConfigurationStorage is not { } configurationStorage)
            return false;

        if (activeConfiguration is null)
            return await configurationStorage.SaveConfigurationAsync(configuration, configurationVersion, token).ConfigureAwait(false);

        // the staged payload is persisted later, so an invalid payload must be rejected now, before the snapshot is installed
        var payload = await ReceiveConfigurationAsync(configuration, token).ConfigureAwait(false);
        await activeConfiguration.ValidateAsync(payload, token).ConfigureAwait(false);
        StageSnapshotConfiguration(senderTerm, payload, configurationVersion);
        return true;
    }

    // The declared length of the configuration is untrusted, so the buffer must grow with the received bytes
    // instead of being sized in advance (see DataTransferObject.ToByteArrayAsync).
    private static async ValueTask<byte[]> ReceiveConfigurationAsync<TConfiguration>(TConfiguration configuration, CancellationToken token)
        where TConfiguration : IDataTransferObject
    {
        if (configuration.TryGetMemory(out var memory))
            return memory.ToArray();

        using var writer = new PoolingBufferWriter<byte>();
        await configuration.WriteToAsync(writer, token).ConfigureAwait(false);

        if (configuration.Length is { } declaredLength && declaredLength != writer.WrittenCount)
            throw new EndOfStreamException();

        return writer.WrittenMemory.ToArray();
    }

    /// <summary>
    /// Handles InstallSnapshot message received from remote cluster member.
    /// </summary>
    /// <typeparam name="TSnapshot">The type of snapshot record.</typeparam>
    /// <param name="sender">The sender of the snapshot message.</param>
    /// <param name="senderTerm">Term value provided by InstallSnapshot message sender.</param>
    /// <param name="snapshot">The snapshot to be installed into local audit trail.</param>
    /// <param name="snapshotIndex">The index of the last log entry included in the snapshot.</param>
    /// <param name="stateVersion">The version of the state machine.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns>
    /// <see cref="HeartbeatResult.Replicated"/> or <see cref="HeartbeatResult.ReplicatedWithLeaderTerm"/> if the snapshot is installed
    /// or is already covered by the committed log; <see cref="HeartbeatResult.UnsupportedVersion"/> if the sender has higher state machine version;
    /// otherwise, <see cref="HeartbeatResult.Rejected"/>.
    /// </returns>
    /// <remarks>
    /// Built-in transports cancel <paramref name="token"/> before surfacing a failure while reading the snapshot
    /// payload. A custom transport should do the same so that a state machine which opts in through
    /// <see cref="StateMachine.IStateMachine.IsSnapshotInstallCancellationSafe"/> can roll back the incomplete transfer
    /// without faulting its <see cref="StateMachine.WriteAheadLog"/>. Local storage failures and failures after
    /// restoration starts must not be converted to cancellation.
    /// </remarks>
    protected async ValueTask<Result<HeartbeatResult>> InstallSnapshotAsync<TSnapshot>(ClusterMemberId sender, long senderTerm, TSnapshot snapshot,
        long snapshotIndex, int stateVersion, CancellationToken token)
        where TSnapshot : IRaftLogEntry
    {
        Result<HeartbeatResult> result;
        var lockTaken = false;
        var tokenSource = CombineTokens(token, LifecycleToken);
        try
        {
            await transitionLock.AcquireAsync(tokenSource.Token).ConfigureAwait(false);
            lockTaken = true;

            result = new() { Term = AuditTrail.Term, Value = HeartbeatResult.Rejected };
            if (snapshot.IsSnapshot && senderTerm >= result.Term)
            {
                // Any snapshot from the current leader refreshes stickiness, even if it is already installed,
                // because the leader counts the response towards its lease quorum.
                Timestamp.Refresh(ref lastUpdated, TimeProvider);
                await StepDownAsync(senderTerm, consensusReached: true).ConfigureAwait(false);
                Leader = TryGetMember(sender);
                
                if (stateVersion > AuditTrail.Version)
                {
                    result = result with { Value = HeartbeatResult.UnsupportedVersion };
                }
                else
                {
                    var committedIndex = AuditTrail.LastCommittedEntryIndex;

                    // A retransmitted snapshot (e.g. the previous acknowledgment was lost) is already covered by
                    // the committed log, which matches the leader's log. Acknowledge it so the leader advances NextIndex.
                    if (snapshotIndex > committedIndex)
                    {
                        try
                        {
                            await AuditTrail.AppendAsync(snapshot, snapshotIndex, tokenSource.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // uncommitted entries may be dropped
                            await RefreshConfigurationAfterFailureAsync(committedIndex + 1L).ConfigureAwait(false);
                            throw;
                        }

                        // the snapshot replaces the log prefix and its configurations
                        if (activeConfiguration is not null)
                        {
                            try
                            {
                                var promoted = await PromoteStagedSnapshotConfigurationAsync(senderTerm, snapshotIndex, LifecycleToken).ConfigureAwait(false);
                                await InstallSnapshotConfigurationAsync(snapshotIndex, committedIndex, LifecycleToken).ConfigureAwait(false);
                                if (promoted)
                                    RemoveStagedSnapshotConfigurations(senderTerm, snapshotIndex);
                            }
                            catch
                            {
                                InvalidateSnapshotConfiguration(snapshotIndex, committedIndex);
                                throw;
                            }

                            Leader = TryGetMember(sender);
                        }
                    }
                    else if (activeConfiguration is not null)
                    {
                        // A retransmission can complete the second half after the snapshot is already durable.
                        try
                        {
                            if (await PromoteStagedSnapshotConfigurationAsync(senderTerm, snapshotIndex, LifecycleToken).ConfigureAwait(false))
                            {
                                await InstallSnapshotConfigurationAsync(snapshotIndex, committedIndex, LifecycleToken).ConfigureAwait(false);
                                RemoveStagedSnapshotConfigurations(senderTerm, snapshotIndex);
                                Leader = TryGetMember(sender);
                            }
                        }
                        catch
                        {
                            InvalidateSnapshotConfiguration(snapshotIndex, committedIndex);
                            throw;
                        }
                    }

                    result = result with
                    {
                        Value = senderTerm == snapshot.Term ? HeartbeatResult.ReplicatedWithLeaderTerm : HeartbeatResult.Replicated
                    };
                }
            }
        }
        catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token)
        {
            throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
        }
        finally
        {
            if (lockTaken)
                transitionLock.Release();

            await tokenSource.DisposeAsync().ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Handles AppendEntries message received from remote cluster member.
    /// </summary>
    /// <typeparam name="TEntry">The actual type of the log entry returned by the supplier.</typeparam>
    /// <param name="sender">The sender of the replica message.</param>
    /// <param name="senderTerm">Term value provided by Heartbeat message sender.</param>
    /// <param name="entries">The stateful function that provides entries to be committed locally.</param>
    /// <param name="prevLogIndex">Index of log entry immediately preceding new ones.</param>
    /// <param name="prevLogTerm">Term of <paramref name="prevLogIndex"/> entry.</param>
    /// <param name="commitIndex">The last entry known to be committed on the sender side.</param>
    /// <param name="stateVersion">The version of the state machine.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns>The processing result.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))] // hot path, avoid allocations
    protected async ValueTask<Result<ReplicationStatus>> AppendEntriesAsync<TEntry>(ClusterMemberId sender, long senderTerm,
        ILogEntryProducer<TEntry> entries, long prevLogIndex, long prevLogTerm, long commitIndex, int stateVersion, CancellationToken token)
        where TEntry : IRaftLogEntry
    {
        Result<ReplicationStatus> result;
        var lockTaken = false;
        var tokenSource = CombineTokens(token, LifecycleToken);
        try
        {
            await transitionLock.AcquireAsync(tokenSource.Token).ConfigureAwait(false);
            lockTaken = true;

            result = new()
            {
                Term = AuditTrail.Term,
                Value = new()
                {
                    Result = HeartbeatResult.Rejected,
                    LastIndex = AuditTrail.LastEntryIndex,
                }
            };
            if (result.Term <= senderTerm)
            {
                Timestamp.Refresh(ref lastUpdated, TimeProvider);
                await StepDownAsync(senderTerm, consensusReached: true).ConfigureAwait(false);
                var senderMember = TryGetMember(sender);
                Leader = senderMember;
                if (stateVersion > AuditTrail.Version)
                {
                    result = result with { Value = result.Value with { Result = HeartbeatResult.UnsupportedVersion } };
                }
                else if (await AuditTrail.ContainsAsync(prevLogIndex, prevLogTerm, tokenSource.Token).ConfigureAwait(false))
                {
                    // The sender's commit index must never exceed the index of the last new entry
                    // delivered in this RPC (e.g. the leader batches entries per RPC while its own
                    // commit index is already further ahead), per the Raft commit rule:
                    var lastIndex = prevLogIndex + entries.RemainingCount;
                    commitIndex = long.Min(commitIndex, lastIndex);

                    var isEmpty = !UseTermDetector(ref entries, senderTerm);
                    bool configurationDetected;

                    // prevent Follower state transition during processing of received log entries
                    using (new RefreshableState<TMember>.TransitionSuppressionScope(state as RefreshableState<TMember>))
                    {
                        /*
                         * AppendAsync is called with skipCommitted=true because HTTP response from the previous
                         * replication might fail but the log entry was committed by the local node.
                         * In this case the leader repeat its replication from the same prevLogIndex which is already committed locally.
                         * skipCommitted=true allows to skip the passed committed entry and append uncommitted entries.
                         * If it is 'false' then the method will throw the exception and the node becomes unavailable in each replication cycle.
                         */
                        try
                        {
                            await AuditTrail.AppendAndCommitAsync(entries, prevLogIndex + 1L, true, commitIndex, tokenSource.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // the log may be partially overwritten
                            await RefreshConfigurationAfterFailureAsync(prevLogIndex + 1L).ConfigureAwait(false);
                            throw;
                        }

                        result = result with
                        {
                            Value = result.Value with
                            {
                                // an empty request whose preceding entry is of the sender's term proves the log holds the leader's entries of its term too
                                Result = IsReplicatedWithExpectedTerm(entries, out configurationDetected) || (isEmpty && prevLogTerm == senderTerm)
                                    ? HeartbeatResult.ReplicatedWithLeaderTerm
                                    : HeartbeatResult.Replicated,
                                LastIndex = lastIndex,
                            }
                        };
                    }

                    // The appended configuration is active before the entries are acknowledged. An overwritten
                    // configuration reverts to the previous one in the log.
                    if (activeConfiguration is { } configuration
                        && (configurationDetected || configuration.IsDirty || configuration.HasEntriesAfter(prevLogIndex)))
                    {
                        // the entries are appended already, so the request cancellation must not leave the configuration stale
                        await UpdateConfigurationAsync(prevLogIndex + 1L, LifecycleToken).ConfigureAwait(false);
                        Leader = senderMember = TryGetMember(sender);
                    }

                    // This node is in sync with the leader and no entries arrived
                    if (isEmpty && senderMember is not null)
                        replicationHandlers.Invoke(this, senderMember);
                }
            }
        }
        catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token)
        {
            throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
        }
        finally
        {
            if (lockTaken)
                transitionLock.Release();

            await tokenSource.DisposeAsync().ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Receives preliminary vote from the potential Candidate in the cluster.
    /// </summary>
    /// <param name="sender">The sender of the replica message.</param>
    /// <param name="nextTerm">Caller's current term + 1.</param>
    /// <param name="lastLogIndex">Index of candidate's last log entry.</param>
    /// <param name="lastLogTerm">Term of candidate's last log entry.</param>
    /// <param name="stateVersion">The version of the state machine.</param>
    /// <param name="token">The token that can be used to cancel asynchronous operation.</param>
    /// <returns>Pre-vote result received from the member.</returns>
    protected async ValueTask<Result<PreVoteResult>> PreVoteAsync(ClusterMemberId sender, long nextTerm, long lastLogIndex, long lastLogTerm, int stateVersion, CancellationToken token)
    {
        Result<PreVoteResult> result;

        // PreVote doesn't cause transition to another Raft state so locking not needed
        var tokenSource = CombineTokens(token, LifecycleToken);
        try
        {
            result = new() { Term = AuditTrail.Term };

            
            if (stateVersion > AuditTrail.Version)
            {
                // reject
            }
            else if (aggressiveStickiness && Volatile.Read(in state) is LeaderState<TMember>)
            {
                // provide leader stickiness
                result = result with { Value = PreVoteResult.RejectedByLeader };
            }
            else if (members.ContainsKey(sender) && !IsLeaderStickinessActive() && result.Term <= nextTerm &&
                     await AuditTrail.IsUpToDateAsync(lastLogIndex, lastLogTerm, tokenSource.Token).ConfigureAwait(false))
            {
                result = result with { Value = PreVoteResult.Accepted };
            }
        }
        catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token)
        {
            throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
        }
        finally
        {
            await tokenSource.DisposeAsync().ConfigureAwait(false);
        }

        return result;
    }

    // pre-vote logic that allow to decide about transition to candidate state
    private async Task<bool> PreVoteAsync(long currentTerm)
    {
        var lastIndex = AuditTrail.LastEntryIndex;
        var lastTerm = await AuditTrail.GetTermAsync(lastIndex, LifecycleToken).ConfigureAwait(false);

        // the pre-vote runs within the counted transition, it's not counted while it waits for the responses
        var requests = Activity is { } activity ? new ActivityTracker.Requests(activity, LifecycleToken) : null;
        var tasks = Array.Empty<Task<Result<PreVoteResult>>>();
        try
        {
            tasks = members.Values
                .Select(member => ActivityTracker.Requests.Start(
                    requests,
                    static args => args.member.PreVoteAsync(args.currentTerm, args.lastIndex, args.lastTerm, args.LifecycleToken),
                    (member, currentTerm, lastIndex, lastTerm, LifecycleToken)))
                .ToArray();

            // the pre-votes are counted over the members the round started with
            var votes = new VotingState(tasks.Length);
            var responses = Task.WhenEach(tasks);

            // analyze responses
            var enumerator = responses.GetAsyncEnumerator();
            await using (enumerator.ConfigureAwait(false))
            {
                while (await ActivityTracker.Requests.WaitAsync(requests, enumerator.MoveNextAsync()).ConfigureAwait(false))
                {
                    var response = enumerator.Current;
                    Debug.Assert(response.IsCompleted);
                    requests?.Observe(response);

                    try
                    {
                        switch (response.GetAwaiter().GetResult().Value)
                        {
                            case PreVoteResult.Accepted:
                                votes.Grant();
                                break;
                            case PreVoteResult.RejectedByFollower:
                                votes.Deny();
                                break;
                            case PreVoteResult.RejectedByLeader:
                                return false;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                    catch (MemberUnavailableException)
                    {
                        votes.Deny();
                    }
                    finally
                    {
                        response.Dispose();
                    }

                    // #146: the remaining responses cannot change the outcome, don't wait for a silent member.
                    // They finish without effect.
                    if (votes.IsDecided)
                        break;
                }
            }

            return votes.IsWon;
        }
        finally
        {
            requests?.Abandon();
            VotingState.IgnoreRemaining(tasks);
        }
    }

    /// <summary>
    /// Votes for the new candidate.
    /// </summary>
    /// <param name="sender">The vote sender.</param>
    /// <param name="senderTerm">Term value provided by sender of the request.</param>
    /// <param name="lastLogIndex">Index of candidate's last log entry.</param>
    /// <param name="lastLogTerm">Term of candidate's last log entry.</param>
    /// <param name="stateVersion">The version of the state machine.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns><see langword="true"/> if local node accepts new leader in the cluster; otherwise, <see langword="false"/>.</returns>
    protected async ValueTask<Result<bool>> VoteAsync(ClusterMemberId sender, long senderTerm, long lastLogIndex, long lastLogTerm, int stateVersion, CancellationToken token)
    {
        var result = new Result<bool> { Term = AuditTrail.Term };

        // provide leader stickiness
        if (result.Term > senderTerm
            || IsLeaderStickinessActive() || !members.ContainsKey(sender))
            goto exit;

        var tokenSource = CombineTokens(token, LifecycleToken);
        var lockTaken = false;
        try
        {
            await transitionLock.AcquireAsync(tokenSource.Token).ConfigureAwait(false);
            lockTaken = true;

            result = result with { Term = AuditTrail.Term };

            RefreshableState<TMember>? refreshable;
            switch (result.Term.CompareTo(senderTerm))
            {
                case < 0:
                    Leader = null;
                    await StepDownAsync(senderTerm, consensusReached: false).ConfigureAwait(false);
                    refreshable = null;
                    break;
                case 0 when state is RefreshableState<TMember> r:
                    refreshable = r;
                    break;
                default:
                    // Local term is greater than candidate's term, or the local node is not Follower
                    goto exit;
            }

            if (stateVersion <= AuditTrail.Version
                && AuditTrail.IsVotedFor(sender) 
                && await AuditTrail.IsUpToDateAsync(lastLogIndex, lastLogTerm, tokenSource.Token).ConfigureAwait(false))
            {
                await AuditTrail.UpdateVotedForAsync(sender, tokenSource.Token).ConfigureAwait(false);
                result = result with { Value = true };

                refreshable?.Refresh();
            }
        }
        catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token)
        {
            throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
        }
        finally
        {
            if (lockTaken)
                transitionLock.Release();

            await tokenSource.DisposeAsync().ConfigureAwait(false);
        }

    exit:
        return result;
    }

    /// <summary>
    /// Revokes leadership of the local node.
    /// </summary>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns><see langword="true"/>, if leadership is revoked successfully; otherwise, <see langword="false"/>.</returns>
    protected async ValueTask<bool> ResignAsync(CancellationToken token)
    {
        if (Volatile.Read(in state) is LeaderState<TMember> leaderState)
        {
            var tokenSource = CombineTokens(token, LifecycleToken);
            var lockTaken = false;
            try
            {
                await transitionLock.AcquireAsync(tokenSource.Token).ConfigureAwait(false);
                lockTaken = true;

                if (ReferenceEquals(state, leaderState))
                {
                    var newState = new FollowerState<TMember>(this);
                    Leader = null;
                    await UpdateStateAsync(newState).ConfigureAwait(false);
                    newState.StartServing(ElectionTimeout);
                    return true;
                }
            }
            catch (OperationCanceledException e) when (tokenSource.Token == e.CancellationToken)
            {
                throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
            }
            finally
            {
                if (lockTaken)
                    transitionLock.Release();

                await tokenSource.DisposeAsync().ConfigureAwait(false);
            }
        }

        return false;
    }

    /// <summary>
    /// Processes <see cref="IRaftClusterMember.SynchronizeAsync(long, CancellationToken)"/>
    /// request.
    /// </summary>
    /// <remarks>
    /// The leader returns a read index only after a majority of the cluster has acknowledged
    /// its term in a replication round that started after the request was received.
    /// The read index is not less than the leader's current-term write barrier, so it covers
    /// every entry committed before the request, including entries inherited from previous terms.
    /// </remarks>
    /// <param name="commitIndex">The index of the last committed log entry on the sender side.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns>
    /// The read index confirmed by the leader;
    /// or <see langword="null"/> if the local node is not a leader or lost its leadership before the confirmation.
    /// </returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    protected async ValueTask<long?> SynchronizeAsync(long commitIndex, CancellationToken token)
    {
        if (Volatile.Read(in state) is not LeaderState<TMember> leaderState)
            return null;

        // The sender's commit index cannot be used to skip the confirmation: a deposed leader
        // must not authorize a read even if its cached commit index matches the sender's one.
        var readIndex = long.Max(AuditTrail.LastCommittedEntryIndex, leaderState.WriteBarrier);
        try
        {
            await leaderState.ForceReplicationAsync(token).ConfigureAwait(false);
        }
        catch (NotLeaderException)
        {
            // the local node lost its leadership, or the quorum is unreachable
            return null;
        }

        return readIndex;
    }

    /// <inheritdoc cref="IRaftCluster.ApplyReadBarrierAsync"/>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask ApplyReadBarrierAsync(ReadBarrierType barrierType, CancellationToken token = default)
    {
        for (long commitIndex; ; token.ThrowIfCancellationRequested())
        {
            if (Volatile.Read(in state) is LeaderState<TMember> leaderState)
            {
                switch (barrierType)
                {
                    case ReadBarrierType.Weak:
                        commitIndex = leaderState.WriteBarrier;

                        // fast path
                        if (commitIndex <= AuditTrail.LastCommittedEntryIndex)
                            return;
                        
                        break;
                    case ReadBarrierType.Strong:
                        commitIndex = AuditTrail.LastEntryIndex;
                        try
                        {
                            await leaderState.ForceReplicationAsync(token).ConfigureAwait(false);
                        }
                        catch (NotLeaderException)
                        {
                            // local node is not a leader, retry
                            continue;
                        }

                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(barrierType));
                }

                var tokenSource = CombineTokens(token, LifecycleToken, leaderState.Token);
                try
                {
                    await AuditTrail.WaitForApplyAsync(commitIndex, tokenSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException e) when (e.CausedBy(tokenSource, LifecycleToken))
                {
                    throw CreateException();
                }
                catch (OperationCanceledException e) when (e.CausedBy(tokenSource, leaderState.Token))
                {
                    // local node is not a leader, retry
                    continue;
                }
                catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token)
                {
                    // user-triggered cancellation
                    throw new OperationCanceledException(e.Message, tokenSource.CancellationOrigin);
                }
                finally
                {
                    await tokenSource.DisposeAsync().ConfigureAwait(false);
                }
            }
            else if (Leader is { } leader)
            {
                if (!leader.IsRemote)
                {
                    // the local node is changing its state, retry asynchronously
                    await Task.Yield();
                    continue;
                }

                if (!(await leader.SynchronizeAsync(AuditTrail.LastCommittedEntryIndex, token).ConfigureAwait(false)).TryGetValue(out commitIndex))
                    continue;

                await AuditTrail.WaitForApplyAsync(commitIndex, token).ConfigureAwait(false);
            }
            else
            {
                throw new QuorumUnreachableException();
            }

            break;
        }
    }

    /// <inheritdoc/>
    async ValueTask<bool> ICluster.ResignAsync(CancellationToken token)
    {
        return await ResignAsync(token).ConfigureAwait(false) ||
            (Leader is { } leader && await leader.ResignAsync(token).ConfigureAwait(false));
    }

    private ValueTask MoveToStandbyState(bool resumable = true)
    {
        Leader = null;

        if (!resumable)
        {
            electionEvent.TrySetException(new QuorumUnreachableException());
            leadershipEvent.TrySetException(new QuorumUnreachableException());
        }
        
        return UpdateStateAsync(new StandbyState<TMember>(this) { ConsensusTimeout = LeaderLeaseDuration, Resumable = resumable });
    }

    private ValueTask MoveToZombieState(Exception innerException)
    {
        Debug.Assert(transitionLock.IsLockHeld);
        
        var newState = new ZombieState(this, innerException);
        Leader = null;
        
        readinessProbe.TrySetException(newState.CreateException());
        electionEvent.TrySetException(newState.CreateException());
        leadershipEvent.TrySetException(newState.CreateException());

        return UpdateStateAsync(newState);
    }

    async Task IRaftStateMachine<TMember>.IncomingHeartbeatTimedOut(IRaftStateMachine.IWeakCallerStateIdentity callerState)
    {
        var lockTaken = false;
        try
        {
            await transitionLock.AcquireAsync(LifecycleToken).ConfigureAwait(false);
            lockTaken = true;

            if (state is StandbyState<TMember> standby && callerState.IsValid(standby))
            {
                if (standby.IsRefreshRequested)
                {
                    standby.Refresh();
                }
                else
                {
                    Leader = null;
                }
            }
        }
        catch (OperationCanceledException) when (lockTaken is false)
        {
            // ignore cancellation of lock acquisition
        }
        catch (ObjectDisposedException) when (lockTaken is false)
        {
            // ignore destroyed lock
        }
        finally
        {
            callerState.Clear();

            if (lockTaken)
                transitionLock.Release();
        }
    }

    /// <inheritdoc />
    async Task IRaftStateMachine<TMember>.MoveToFollowerState(IRaftStateMachine.IWeakCallerStateIdentity callerState, bool randomizeTimeout, long? newTerm)
    {
        var lockTaken = false;
        try
        {
            await transitionLock.AcquireAsync(LifecycleToken).ConfigureAwait(false);
            lockTaken = true;

            if (callerState.IsValid(state))
            {
                if (randomizeTimeout)
                    electionTimeout = electionTimeoutProvider.RandomTimeout(random);

                await (newTerm.HasValue
                    ? StepDownAsync(newTerm.GetValueOrDefault(), consensusReached: false)
                    : StepDownAsync(consensusReached: false)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lockTaken is false)
        {
            // ignore cancellation of lock acquisition
        }
        catch (ObjectDisposedException) when (lockTaken is false)
        {
            // ignore destroyed lock
        }
        catch (Exception e)
        {
            Logger.TransitionToFollowerStateFailed(e);
            await MoveToZombieState(e).ConfigureAwait(false);
        }
        finally
        {
            callerState.Clear();

            if (lockTaken)
                transitionLock.Release();
        }
    }

    /// <inheritdoc />
    async Task IRaftStateMachine<TMember>.MoveToCandidateState(IRaftStateMachine.IWeakCallerStateIdentity callerState)
    {
        const byte lockNotTaken = 1;
        const byte lockTaken = 2;

        var lockState = default(byte);
        try
        {
            var currentTerm = AuditTrail.Term;

            // Perf: avoid expensive pre-vote phase if refresh requested due to concurrency between inbound Vote
            // and transition to Candidate
            var readyForTransition = await IsReadyForTransitionAsync(currentTerm).ConfigureAwait(false);

            lockState = lockNotTaken;
            await transitionLock.AcquireAsync(LifecycleToken).ConfigureAwait(false);
            lockState = lockTaken;

            // the votes must be counted against the latest configuration in the log
            if (activeConfiguration is { IsDirty: true })
            {
                var membersCopy = members;
                try
                {
                    await RefreshConfigurationAsync(LifecycleToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Logger.UnhandledException(e);
                    readyForTransition = false;
                }

                readyForTransition &= ReferenceEquals(membersCopy, members);
            }

            if (state is FollowerState<TMember> { IsExpired: true } followerState && callerState.IsValid(followerState))
            {
                Logger.TransitionToCandidateStateStarted(currentTerm, members.Count);

                if (currentTerm == AuditTrail.Term && !followerState.IsRefreshRequested)
                {
                    Leader = null;
                }
                else
                {
                    // if term changed after lock then assumes that leader will be updated soon, or
                    // handle concurrency with Vote when the current state is Follower and timeout is about to be refreshed
                    readyForTransition = false;
                }

                if (readyForTransition && members.LocalMember?.Id is { } localMemberId)
                {
                    var newState = new CandidateState<TMember>(this)
                    {
                        Term = await AuditTrail.IncrementTermAsync(localMemberId, LifecycleToken).ConfigureAwait(false),
                    };
                    await UpdateStateAsync(newState).ConfigureAwait(false);

                    // vote for self
                    newState.StartVoting(ElectionTimeout);
                    Logger.TransitionToCandidateStateCompleted(currentTerm);
                }
                else
                {
                    // resume follower state
                    followerState.StartServing(ElectionTimeout);
                    Logger.DowngradedToFollowerState(currentTerm);
                }
            }
        }
        catch (OperationCanceledException) when (lockState is lockNotTaken)
        {
            // ignore cancellation of lock acquisition
        }
        catch (ObjectDisposedException) when (lockState is lockNotTaken)
        {
            // ignore destroyed lock
        }
        catch (Exception e)
        {
            Logger.TransitionToCandidateStateFailed(e);
            await MoveToZombieState(e).ConfigureAwait(false);
        }
        finally
        {
            callerState.Clear();

            if (lockState is lockTaken)
                transitionLock.Release();
        }

        Task<bool> IsReadyForTransitionAsync(long currentTerm)
            => Volatile.Read(in state) is FollowerState<TMember> { IsExpired: true, IsRefreshRequested: false } followerState && callerState.IsValid(followerState)
                ? PreVoteAsync(currentTerm)
                : Task.FromResult(false);
    }

    /// <inheritdoc />
    async Task IRaftStateMachine<TMember>.MoveToLeaderState(IRaftStateMachine.IWeakCallerStateIdentity callerState, TMember newLeader, long writeBarrier)
    {
        var lockTaken = false;

        try
        {
            await transitionLock.AcquireAsync(LifecycleToken).ConfigureAwait(false);
            lockTaken = true;

            long currentTerm;
            if (state is CandidateState<TMember> candidateState && callerState.IsValid(candidateState) && candidateState.Term == (currentTerm = AuditTrail.Term))
            {
                Logger.TransitionToLeaderStateStarted(currentTerm);
                var newState = new LeaderState<TMember>(this, replicationLag)
                {
                    MaxLease = LeaderLeaseDuration,
                    Term = currentTerm,
                    FailureDetectorFactory = FailureDetectorFactory,
                    WriteBarrier = writeBarrier,
                    IsLeaseEnabled = leaseEnabled,
                };

                await UpdateStateAsync(newState).ConfigureAwait(false);

                // ensure that the leader is visible to the consumers after no-op entry is added to the log (which acts as a write barrier)
                Leader = newLeader;
                leadershipEvent.TrySetResult(newState);

                newState.StartLeading(newLeader, HeartbeatTimeout);
                Logger.TransitionToLeaderStateCompleted(currentTerm);
            }
        }
        catch (OperationCanceledException) when (lockTaken is false)
        {
            // ignore cancellation of lock acquisition
        }
        catch (ObjectDisposedException) when (lockTaken is false)
        {
            // ignore destroyed lock
        }
        catch (Exception e)
        {
            Logger.TransitionToLeaderStateFailed(e);
            await MoveToStandbyState().ConfigureAwait(false);
        }
        finally
        {
            callerState.Clear();

            if (lockTaken)
                transitionLock.Release();
        }
    }

    /// <inheritdoc />
    async Task IRaftStateMachine<TMember>.UnavailableMemberDetected(IRaftStateMachine.IWeakCallerStateIdentity callerState, TMember member,
        long term, CancellationToken token)
    {
        var lockTaken = false;
        try
        {
            await membershipLock.AcquireAsync(token).ConfigureAwait(false);
            lockTaken = true;

            if (callerState.IsValid(state))
            {
                Logger.UnresponsiveMemberDetected(member.EndPoint);
                await UnavailableMemberDetected(member, term, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!lockTaken)
        {
            // ignore cancellation of lock acquisition
        }
        catch (Exception e) when (e is NotLeaderException || e is OperationCanceledException && token.IsCancellationRequested)
        {
            Logger.UnresponsiveMemberProcessingAbandoned(member.EndPoint, e);
        }
        catch (Exception e)
        {
            Logger.FailedToProcessUnresponsiveMember(member.EndPoint, e);
        }
        finally
        {
            callerState.Clear();

            if (lockTaken)
            {
                try
                {
                    membershipLock.Release();
                }
                catch (ObjectDisposedException) when (IsDisposingOrDisposed)
                {
                    // Notifications can finish after cluster disposal has destroyed the lock.
                }
            }
        }
    }

    /// <summary>
    /// Forces replication.
    /// </summary>
    /// <remarks>
    /// This method waits for responses from all available cluster members, not from the majority of them.
    /// </remarks>
    /// <param name="token">The token that can be used to cancel waiting.</param>
    /// <returns>The task representing asynchronous result.</returns>
    /// <exception cref="NotLeaderException">The local cluster member is not a leader.</exception>
    /// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
    public ValueTask ForceReplicationAsync(CancellationToken token = default)
        => (Volatile.Read(in state) as LeaderState<TMember>)?.ForceReplicationAsync(token) ?? ValueTask.FromException(new NotLeaderException());

    /// <summary>
    /// Appends a new log entry and ensures that it is replicated and committed.
    /// </summary>
    /// <remarks>
    /// Configuration entries are rejected: a membership change must go through
    /// <see cref="AddMemberAsync{TAddress}(TMember, int, Membership.IClusterConfigurationStorage{TAddress}, Func{TMember, TAddress}, CancellationToken)"/>
    /// or <see cref="RemoveMemberAsync{TAddress}(ClusterMemberId, Membership.IClusterConfigurationStorage{TAddress}, Func{TMember, TAddress}, CancellationToken)"/>,
    /// which allow one change at a time and activate it on the leader.
    /// <para>
    /// The term of <paramref name="entry"/> must be the term of the leadership that appends it. A different term,
    /// older or newer, is rejected with <see cref="NotLeaderException"/> and nothing is written, because the entry
    /// claims a leadership that the local node does not hold. The term is checked against the leader state first,
    /// and again against the log's current term while the append lock is held. That second check is serialized with
    /// appends, not with term updates: an entry can land after the local term has advanced, but never after an entry
    /// of a newer term, and the next leader truncates it if it was not replicated. A custom <see cref="IPersistentState"/>
    /// gets a best-effort check before the append. This guard covers proposals only: the append methods of the
    /// audit trail stay unguarded, because followers use them to store entries of older terms.
    /// </para>
    /// <para>
    /// If this method throws after the entry has been appended, for example <see cref="NotLeaderException"/> because
    /// the leadership was lost, or <see cref="OperationCanceledException"/>, the outcome is unknown: the entry may
    /// still be replicated and committed by a leader that has it, or be overwritten. Do not treat it as a failure to
    /// apply the command.
    /// </para>
    /// </remarks>
    /// <typeparam name="TEntry">The type of the log entry.</typeparam>
    /// <param name="entry">The log entry to be added.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <exception cref="ObjectDisposedException">This object has been disposed.</exception>
    /// <exception cref="ArgumentException"><paramref name="entry"/> is a configuration entry (<see cref="IRaftLogEntry.IsConfiguration"/>).</exception>
    /// <exception cref="NotLeaderException">The current node is not a leader, or the term of <paramref name="entry"/> is not the term of the leadership.</exception>
    /// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask ReplicateAsync<TEntry>(TEntry entry, CancellationToken token)
        where TEntry : IRaftLogEntry
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (entry.IsConfiguration)
            throw new ArgumentException(ExceptionMessages.ConfigurationEntryNotReplicable, nameof(entry));

        var leaderState = LeaderStateOrException;

        // The entry must belong to this leadership. The log term is checked under the append lock below.
        if (entry.Term != leaderState.Term)
            throw new NotLeaderException();

        var tokenSource = CombineTokens(token, leaderState.Token);
        try
        {
            long index;
            Activity?.Enter();
            try
            {
                // 1 - append entry to the log
                index = await AuditTrail.AppendInCurrentTermAsync(entry, tokenSource.Token).ConfigureAwait(false);

                // 2 - force replication
                leaderState.ForceReplication();
            }
            finally
            {
                // waiting for the commit depends on the other members, it's not the work of this node
                Activity?.Exit();
            }

            // 3 - wait for commit
            await AuditTrail.WaitForApplyAsync(index, tokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (e.CausedBy(tokenSource, leaderState.Token))
        {
            throw new NotLeaderException(e);
        }
        catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token)
        {
            throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
        }
        finally
        {
            await tokenSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    private TMember? TryGetPeer(EndPoint peer)
    {
        foreach (var member in members.Values)
        {
            if (EndPointComparer.Equals(member.EndPoint, peer))
                return member;
        }

        return null;
    }

    /// <inheritdoc />
    IRaftClusterMember? IPeerMesh<IRaftClusterMember>.TryGetPeer(EndPoint peer) => TryGetPeer(peer);

    /// <inheritdoc />
    IClusterMember? IPeerMesh<IClusterMember>.TryGetPeer(EndPoint peer) => TryGetPeer(peer);

    /// <inheritdoc />
    IReadOnlySet<EndPoint> IPeerMesh.Peers => new HashSet<EndPoint>(members.Values.Select(static m => m.EndPoint), EndPointComparer);

    private void ReleaseConfigurationGuard()
    {
        if (AuditTrail is IManagedConfigurationAuditTrail managedLog)
            managedLog.IsConfigurationManaged = false;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (!LifecycleToken.IsCancellationRequested)
                Logger.StopAsyncWasNotCalled();

            Dispose(Interlocked.Exchange(ref members, IMemberList.Empty).Values);
            transitionCancellation.Dispose();
            membershipLock.Dispose();
            transitionLock.Dispose();
            state.Dispose();
            ReleaseConfigurationGuard();
            TrySetDisposedException(Volatile.Read(in readinessProbe));

            memberAddedHandlers = memberRemovedHandlers = default;
            leaderChangedHandlers = default;
            TrySetDisposedException(electionEvent);
            TrySetDisposedException(leadershipEvent);
            cachedTermDetector = null;
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        Dispose(disposing: true);
    }

    /// <inheritdoc />
    public new ValueTask DisposeAsync() => base.DisposeAsync();

    private sealed class UnstartedState(RaftCluster<TMember> cluster) : RaftState<TMember>(cluster);
    
    private sealed class ZombieState(RaftCluster<TMember> cluster, Exception innerException) : RaftState<TMember>(cluster)
    {
        public new UnreachableException CreateException() => new(innerException.Message, innerException);
    }
}

file static class LockTypes
{
    // The name of this class is correctly reflected in the metrics.
    // Inner class is not a subject of name mangling.
    public sealed class TransitionLock : AsyncExclusiveLock;

    public sealed class MembershipLock : AsyncExclusiveLock;
}