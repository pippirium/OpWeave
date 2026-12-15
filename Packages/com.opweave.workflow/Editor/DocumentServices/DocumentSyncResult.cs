#nullable enable

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// What a <see cref="DocumentSyncWorkflow"/> open or save operation
    /// did — the lane-neutral outcome the Graph Toolkit
    /// <c>GraphJsonSyncOutcome</c> maps one-to-one (T-W5.3-26).
    /// </summary>
    internal enum DocumentSyncOutcome
    {
        /// <summary>Nothing diverged (or nothing is linked); no prompt was shown and nothing was applied.</summary>
        NoAction = 0,

        /// <summary>The prompt was shown and the human chose Cancel; nothing was applied.</summary>
        Cancelled = 1,

        /// <summary>"Reload from JSON" was applied: the lane was rebuilt from the on-disk document and the sync baseline moved to it.</summary>
        Reloaded = 2,

        /// <summary>"Overwrite JSON" was applied: the lane's JSON form was written over the file and the sync baseline moved to it.</summary>
        Overwritten = 3,

        /// <summary>A save wrote the JSON without a conflict — or reconciled an already-applied output without writing; the sync baseline moved to it.</summary>
        Saved = 4,

        /// <summary>
        /// The write was refused — a conflict nobody resolved, an unparseable
        /// target, a refused export or an I/O failure. The file is untouched.
        /// </summary>
        Refused = 5,

        /// <summary>"Reload from JSON" was chosen but there is no parseable document to reload (the file is missing or invalid).</summary>
        ReloadFailed = 6,

        /// <summary>
        /// The lane records a JSON path but no usable baseline document,
        /// so the SG-17 overwrite check cannot run — fail closed.
        /// </summary>
        BaselineUnavailable = 7,

        /// <summary>
        /// An applied action moved the lane's sync baseline but cannot
        /// yet prove it durable in the lane's own persisted state:
        /// on a publish the write's intent record stands as the
        /// pending-persist state the next entry's recovery reconciles
        /// (SPEC §H7 item 3). Reported instead of <see cref="Saved"/> —
        /// the baseline moved in memory only.
        /// </summary>
        PersistPending = 8,

        /// <summary>
        /// The explicit arbitrary-path import applied (T-W5.3-22): the
        /// selected file's document was validated and rebuilt into the
        /// lane as a one-shot copy — the link and sync baseline were
        /// left untouched.
        /// </summary>
        Imported = 9,

        /// <summary>
        /// The explicit arbitrary-path export published (T-W5.3-22): the
        /// output was written at the human-selected path — a create-only
        /// write, an idempotent re-run or a confirmed revision-bound
        /// overwrite — with the link and sync baseline untouched.
        /// </summary>
        Exported = 10,
    }

    /// <summary>
    /// The result of a <see cref="DocumentSyncWorkflow"/> open or save
    /// operation — the lane-neutral counterpart of the Graph Toolkit
    /// <c>GraphJsonSyncResult</c> (T-W5.3-26).
    /// </summary>
    internal sealed class DocumentSyncResult
    {
        internal DocumentSyncResult(
            DocumentSyncCheck check,
            DocumentSyncOutcome outcome,
            bool promptShown,
            DocumentSyncChoice choice,
            DocumentSaveStatus? saveStatus)
        {
            Check = check;
            Outcome = outcome;
            PromptShown = promptShown;
            Choice = choice;
            SaveStatus = saveStatus;
        }

        internal DocumentSyncCheck Check { get; }

        internal DocumentSyncOutcome Outcome { get; }

        internal bool PromptShown { get; }

        internal DocumentSyncChoice Choice { get; }

        /// <summary>The <see cref="WorkflowDocumentFile"/> save status behind the outcome when a write was attempted.</summary>
        internal DocumentSaveStatus? SaveStatus { get; }
    }
}
