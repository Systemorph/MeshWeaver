namespace MeshWeaver.Messaging;

/// <summary>
/// The decisions of the disposal stall detector that are pure functions of what it measured, public
/// only so the test project can pin them without an assembly-wide <c>InternalsVisibleTo</c>
/// (applications never call this).
/// </summary>
public static class DisposalStallRules
{
    /// <summary>
    /// Whether a drain that is executing counts as teardown PROGRESS for the no-progress window
    /// (#6156): a drain body is in flight, NO turn is on the block (a turn on the block is judged by
    /// its own age), and a drain began since the detector's last look. The same drain in flight across
    /// the whole window, with nothing completing, is NOT progress — that is a stuck pump, and the
    /// verdicts must still fire for it.
    /// </summary>
    /// <param name="drainsInFlight">Drain bodies executing at this instant.</param>
    /// <param name="currentTurn">The message type on the block, or null when none.</param>
    /// <param name="drainsStartedNow">Drains begun, ever, now.</param>
    /// <param name="drainsStartedAtLastLook">The same counter at the previous verdict (or at Dispose()).</param>
    public static bool InFlightDrainIsProgress(
        int drainsInFlight, string? currentTurn, long drainsStartedNow, long drainsStartedAtLastLook)
        => drainsInFlight > 0
           && currentTurn is null
           && drainsStartedAtLastLook >= 0
           && drainsStartedNow > drainsStartedAtLastLook;

    /// <summary>
    /// How many stall budgets of one teardown a hub may be reported as queued behind a moving lane before
    /// the pump verdict (Error 7316) fires anyway (#8709): 7 budgets of 8 s, about a minute. A FIFO lane
    /// that keeps finishing drains reaches a queued one in seconds; one still unstarted after this is
    /// lost or starved, not queued.
    /// </summary>
    public const int MaxQueuedBudgets = 7;

    /// <summary>
    /// Whether a pump whose drain the disposal lane ACCEPTED and has not started is merely QUEUED
    /// behind other hubs' drains (#8709): nothing of this hub's is running, a drain of it is waiting
    /// on the lane, and the lane finished other drains since the detector's last look. The lane is
    /// FIFO, so a lane that keeps finishing drains reaches this one; a mass teardown of thousands of
    /// <c>sync/*</c> hubs keeps a 64-thread lane full for longer than the stall budget without any
    /// of them being blocked. A lane that finished NOTHING in the window — every slot held by a
    /// blocking turn, or no thread behind the queue — is not this, and the pump verdict still fires.
    /// </summary>
    /// <param name="drainsInFlight">This pump's drain bodies executing at this instant.</param>
    /// <param name="drainsAwaitingScheduler">This pump's drains the scheduler accepted and has not started.</param>
    /// <param name="laneDrainsCompletedNow">Drains the lane has finished, ever, now (<c>-1</c> when not counted).</param>
    /// <param name="laneDrainsCompletedAtLastLook">The same counter at the previous verdict (or at Dispose()).</param>
    public static bool QueuedBehindAMovingLane(
        int drainsInFlight, long drainsAwaitingScheduler, long laneDrainsCompletedNow,
        long laneDrainsCompletedAtLastLook)
        => drainsInFlight == 0
           && drainsAwaitingScheduler > 0
           && laneDrainsCompletedAtLastLook >= 0
           && laneDrainsCompletedNow > laneDrainsCompletedAtLastLook;
}
