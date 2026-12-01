namespace DotNext.Net.Cluster.Consensus.Raft;

using IO.Log;
using Membership;
using Replication;

/// <summary>
/// Represents cluster of nodes coordinated using Raft consensus protocol.
/// </summary>
public interface IRaftCluster : IReplicationCluster<IRaftLogEntry>, IPeerMesh<IRaftClusterMember>
{
    /// <summary>
    /// Represents metrics attribute containing the address of the local node.
    /// </summary>
    protected const string LocalAddressMeterAttributeName = "dotnext.raft.server.address";

    /// <summary>
    /// Gets election timeout used by local cluster member.
    /// </summary>
    TimeSpan ElectionTimeout { get; }

    /// <summary>
    /// Gets a set of visible cluster members.
    /// </summary>
    IReadOnlyCollection<IRaftClusterMember> Members { get; }

    /// <summary>
    /// Defines persistent state for the Raft-based cluster.
    /// </summary>
    new IPersistentState AuditTrail { get; }

    /// <summary>
    /// Tries to get the lease that can be used to perform the read with linearizability guarantees.
    /// </summary>
    /// <remarks>
    /// The lease is valid while the returned token is not canceled. A newly elected leader returns a canceled token
    /// until a majority of the cluster has confirmed its term and the local state machine has applied the write barrier
    /// of the current term. Each call checks the lease deadline against
    /// the monotonic clock and cancels an expired lease, even if its timer has not fired yet.
    /// A token obtained earlier is canceled when the lease timer fires, a later call observes the expiration,
    /// or leadership is lost and the leader state is destroyed. Call this method again after the read and discard
    /// the result if the new token is canceled.
    /// See <see cref="IClusterMemberConfiguration.IsLeaderLeaseEnabled"/> for the supported clock model.
    /// </remarks>
    /// <param name="token">The token representing lease.</param>
    /// <returns><see langword="true"/> if the current node is leader; otherwise, <see langword="false"/>.</returns>
    bool TryGetLeaseToken(out CancellationToken token);

    /// <summary>
    /// Gets the token that can be used to track leader state.
    /// </summary>
    /// <remarks>
    /// The token moves to canceled state if the current node downgrades to the follower state.
    /// </remarks>
    CancellationToken LeadershipToken { get; }

    /// <summary>
    /// Gets a ticket that can be passed to <see cref="ConfirmLeadershipAsync(LeadershipTicket, CancellationToken)"/>
    /// to confirm that the local node was still the leader when the ticket was captured.
    /// </summary>
    /// <remarks>
    /// Capture a fresh ticket for each operation that requires fresh leadership confirmation; do not cache or reuse
    /// a ticket across operations.
    /// </remarks>
    /// <value>
    /// The ticket of the current leadership if the local node is the leader and its write barrier is committed;
    /// otherwise, <see langword="null"/>.
    /// </value>
    LeadershipTicket? LeadershipTicket { get; }

    /// <summary>
    /// Gets a token that remains non-canceled while the local node is a part of the majority of the cluster and
    /// has communication with the leader.
    /// </summary>
    /// <remarks>
    /// The token moves to canceled state if the current node upgrades to the candidate state or loses connection with the leader.
    /// </remarks>
    CancellationToken ConsensusToken { get; }

    /// <summary>
    /// Represents a task indicating that the current node is ready to serve requests.
    /// </summary>
    Task Readiness { get; }

    /// <inheritdoc/>
    IAuditTrail<IRaftLogEntry> IReplicationCluster<IRaftLogEntry>.AuditTrail => AuditTrail;

    /// <summary>
    /// Ensures linearizable read from underlying state machine.
    /// </summary>
    /// <param name="barrierType">Read barrier type. It has effect only when this instance is a leader.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns>The task representing asynchronous result.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="barrierType"/> is invalid.</exception>
    /// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
    /// <exception cref="QuorumUnreachableException">The quorum is not visible to the local node.</exception>
    ValueTask ApplyReadBarrierAsync(ReadBarrierType barrierType, CancellationToken token = default);

    /// <summary>
    /// Waits until the local node is elected as the leader.
    /// </summary>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns>The leadership token.</returns>
    /// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
    /// <exception cref="ObjectDisposedException">The local node is disposed.</exception>
    /// <exception cref="QuorumUnreachableException">The local node is stopped and never can be elected as leader.</exception>
    /// <seealso cref="LeadershipToken"/>
    Task<CancellationToken> WaitForLeadershipAsync(CancellationToken token = default);

    /// <summary>
    /// Waits for a heartbeat round started after <paramref name="ticket"/> was captured to confirm that the local node
    /// was still the leader in the specified term when <paramref name="ticket"/> was captured.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="IReplicationCluster.ForceReplicationAsync(CancellationToken)"/>, this method doesn't start a replication round.
    /// Confirmation is relative to when <paramref name="ticket"/> was captured, not when this method is called:
    /// only a round that starts after <paramref name="ticket"/> was captured counts, and it completes only if a majority
    /// of the cluster members confirm the leadership of the local node in <see cref="LeadershipTicket.Term"/>.
    /// If such a round has already completed before this method is called and the local node is still in the leader state
    /// for <see cref="LeadershipTicket.Term"/>, this method completes immediately; otherwise, it waits for an in-progress
    /// qualifying round, the next scheduled heartbeat round, or a round started by another caller.
    /// <para>
    /// When the returned task completes, no other node could have been elected as a leader in a term greater than
    /// <see cref="LeadershipTicket.Term"/> in <paramref name="ticket"/> before <paramref name="ticket"/> was captured
    /// (up to the start of the confirming round). Reusing a cached ticket across operations (for example, after a network
    /// partition before the local node observes a higher term) can succeed immediately without a fresh quorum check.
    /// Capture a fresh ticket from <see cref="LeadershipTicket"/> for each operation that requires fresh confirmation.
    /// </para>
    /// <para>
    /// Many concurrent callers share the same heartbeat round, so they produce no extra network traffic.
    /// The trade-off is latency, which can reach one heartbeat period plus the duration of one replication round.
    /// </para>
    /// <para>
    /// Unlike <see cref="ApplyReadBarrierAsync(ReadBarrierType, CancellationToken)"/>, the request is never
    /// forwarded to the leader. It fails if the local node is not the leader.
    /// </para>
    /// </remarks>
    /// <param name="ticket">The state previously captured with <see cref="LeadershipTicket"/> for the operation being confirmed.</param>
    /// <param name="token">The token that can be used to cancel the operation.</param>
    /// <returns>The task representing asynchronous result.</returns>
    /// <exception cref="NotLeaderException">
    /// The local node is not the leader, or its leadership was obtained in a different term,
    /// or it lost its leadership while waiting.
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
    /// <exception cref="ObjectDisposedException">The local node is disposed.</exception>
    /// <seealso cref="LeadershipTicket"/>
    ValueTask ConfirmLeadershipAsync(LeadershipTicket ticket, CancellationToken token = default);

    /// <summary>
    /// Associates the configuration storage with the WAL.
    /// </summary>
    /// <param name="auditTrail">The WAL implementation.</param>
    /// <param name="configurationStorage">The configuration storage.</param>
    protected static void SetConfigurationStorage(IPersistentState auditTrail, IClusterConfigurationStorage configurationStorage)
        => auditTrail.ConfigurationStorage = configurationStorage;
}