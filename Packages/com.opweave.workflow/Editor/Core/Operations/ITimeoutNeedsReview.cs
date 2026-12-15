#nullable enable

namespace OpWeave.Core.Operations
{
    /// <summary>
    /// First-party implementation seam for the narrow cases where a timed-out
    /// Waiting step must fail closed as NeedsReview instead of entering the
    /// ordinary retry/re-execution table. It is internal to Core and the
    /// first-party Operations assembly; it is not an external Operation
    /// contract and does not change the public SPEC §C2 lifecycle.
    /// </summary>
    internal interface ITimeoutNeedsReview
    {
        /// <summary>
        /// Returns true when the current Waiting resume token cannot prove a
        /// timeout outcome and the expired attempt must be journaled as
        /// OW-RUN-004-caused NeedsReview. Human retry_step/abort handling is
        /// unchanged.
        /// </summary>
        bool RequiresNeedsReviewOnTimeout(StepContext ctx);
    }
}
