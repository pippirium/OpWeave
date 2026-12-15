#nullable enable

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Model;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The adapter interface an editor lane implements so
    /// <see cref="DocumentSyncWorkflow"/> can drive the SPEC §H7 item 3 /
    /// §0.6 SG-17 sync orchestration for it (T-W5.3-26). The surface
    /// supplies only lane-owned facts and effects: the recorded link and
    /// sync baseline, the lane's current export as a document producer, a
    /// rebuild of the lane from a document, the durable persist of the
    /// baseline with its proven/unproven result, the stable identity key
    /// the intent record and decision bookkeeping key on, the
    /// sibling/default path, a display path and the lane's diagnostic
    /// vocabulary. Every method runs on the
    /// editor's main thread; the workflow sequences them — the surface
    /// never schedules, prompts or synchronizes on its own.
    /// </summary>
    internal interface DocumentSyncSurface
    {
        /// <summary>
        /// The recorded link the intent validates against — the lane's
        /// <c>.opweave.json</c> path of record (Graph Toolkit:
        /// <c>OpWeaveGraph.jsonPath</c>). Empty while the lane has never
        /// been synced to a JSON file. Read live at each use: a baseline
        /// move during the same entry must not leak into a decision made
        /// for the path recorded before it.
        /// </summary>
        string LinkedPath { get; }

        /// <summary>
        /// The recorded sync baseline's GUI-owned projection hash — the
        /// stored hash when the lane persisted one, else the projection
        /// of <see cref="BaselineDocument"/>; null when no baseline exists
        /// at all (SPEC §H7 item 3).
        /// </summary>
        string? BaselineOwnedHash { get; }

        /// <summary>
        /// The document the lane was last synced to, including the
        /// non-GUI-owned members the save must merge and reproduce —
        /// null when no usable baseline exists (the SG-17 check then
        /// fails closed, never guesses).
        /// </summary>
        WorkflowDocument? BaselineDocument { get; }

        /// <summary>
        /// The lane's current export — the §H7 document producer the
        /// merged output is built from: the lane's owned content over
        /// <paramref name="nonOwnedSource"/>'s non-owned members. A
        /// failing result is the UnemittableDocument conflict only a
        /// human overwrite resolves (SPEC §0.6 SG-17).
        /// </summary>
        Result<WorkflowDocument> Export(WorkflowDocument nonOwnedSource);

        /// <summary>
        /// Rebuilds the lane's editable form from
        /// <paramref name="document"/> — the one mutation a "reload from
        /// JSON" choice or an explicit import applies.
        /// </summary>
        void RebuildFromDocument(WorkflowDocument document);

        /// <summary>
        /// Records <paramref name="displayPath"/> and
        /// <paramref name="document"/> as the lane's last synced state in
        /// memory (SPEC §H7.3): the stored hashes are the document's
        /// <c>CanonicalWorkflow</c> hash, the GUI-owned projection hash
        /// and the SHA-256 of the exact bytes the file held
        /// (<paramref name="syncedBytesHash"/>; when null the hash of the
        /// canonical write stands in — the byte-exact idempotency signal
        /// only fires when real bytes were recorded), and the document
        /// itself so the SG-17 baseline — including the non-GUI-owned
        /// members — survives a session.
        /// </summary>
        void RecordBaseline(
            string displayPath, WorkflowDocument document, string? syncedBytesHash);

        /// <summary>
        /// Makes the in-memory baseline durable in the lane's own
        /// persisted state and proves it — a false return keeps the
        /// publish's intent record as the pending-persist state (SPEC
        /// §H7 item 3): the next entry's recovery finishes the persist.
        /// </summary>
        bool PersistBaseline();

        /// <summary>
        /// The stable identity key the intent record is keyed and
        /// validated against and the decision bookkeeping binds to —
        /// 32 lowercase hex characters (the graph asset GUID for the
        /// Graph Toolkit lane); null when the lane has none, in which
        /// case publishes run untracked.
        /// </summary>
        string? IdentityKey { get; }

        /// <summary>
        /// The record's second validation path and the adopted target a
        /// first link writes — the sibling <c>.opweave.json</c> of the
        /// lane's backing asset for the Graph Toolkit lane; null when
        /// the lane has no backing path.
        /// </summary>
        string? SiblingPath { get; }

        /// <summary>
        /// The path a first write's
        /// <see cref="WorkflowDocumentSeed"/> derives the document
        /// identity from (the backing asset's own path for the Graph
        /// Toolkit lane); null when the lane has none — the seed rule
        /// then cannot produce an identity.
        /// </summary>
        string? DefaultSeedPath { get; }

        /// <summary>
        /// The path the lane displays for a write: the recorded link
        /// when non-empty, else <paramref name="siblingPath"/>, else the
        /// lane's own default display target.
        /// </summary>
        string DisplayPath(string recordedPath, string? siblingPath);

        /// <summary>
        /// The lane's noun for user-facing diagnostics — the subject the
        /// workflow's refusal messages name, possessive where the
        /// message reads "the X's …" ("graph" for the Graph Toolkit
        /// lane, so a held record reads "the graph's pending JSON sync
        /// intent record"). Non-empty.
        /// </summary>
        string LaneNoun { get; }

        /// <summary>
        /// The lane's own backing-asset kind for user-facing
        /// diagnostics — the asset the explicit export refuses as a
        /// target (".opweavegraph asset" for the Graph Toolkit lane).
        /// Non-empty.
        /// </summary>
        string BackingAssetKind { get; }

        /// <summary>
        /// The lane's explicit-save action for user-facing
        /// diagnostics — the command the linked-target refusal points
        /// at ("OpWeave &gt; Save Graph JSON" for the Graph Toolkit
        /// lane). Non-empty.
        /// </summary>
        string SaveActionText { get; }
    }

    /// <summary>
    /// One lane's session plumbing for <see cref="DocumentSyncWorkflow"/>:
    /// the surface plus the per-lane state and test-only seams the lane
    /// owns and passes in (T-W5.3-26). The workflow holds no mutable
    /// static state: the remembered §H7.3 decisions and the warned intent
    /// records live here so each lane resets only its own — and the
    /// probes the tests arm ride the lane exactly where the Graph
    /// Toolkit lane's static seams used to be consulted.
    /// </summary>
    internal sealed class DocumentSyncLane
    {
        internal DocumentSyncLane(
            DocumentSyncSurface surface,
            DocumentDecisionMemory remembered,
            ISet<string> warnedIntents,
            Action<string>? reportWarning)
        {
            Surface = surface ?? throw new ArgumentNullException(nameof(surface));
            Remembered = remembered ??
                throw new ArgumentNullException(nameof(remembered));
            WarnedIntents = warnedIntents ??
                throw new ArgumentNullException(nameof(warnedIntents));
            ReportWarning = reportWarning;
        }

        /// <summary>The lane's facts and effects.</summary>
        internal DocumentSyncSurface Surface { get; }

        /// <summary>
        /// The lane's remembered §H7.3 decisions, keyed by "resolved P |
        /// presented revision R | output | baseline B": the session memory
        /// a prompt-less (automatic) attempt consults; retired per path
        /// whenever an applied action moves that path's sync state.
        /// </summary>
        internal DocumentDecisionMemory Remembered { get; }

        /// <summary>
        /// Intent records already reported this session, keyed by record
        /// identity — the record path and its content hash: an invalid or
        /// unreadable record is reported once and never acted upon, but a
        /// DIFFERENT invalid record at the same path is a new problem
        /// worth its own report.
        /// </summary>
        internal ISet<string> WarnedIntents { get; }

        /// <summary>
        /// The lane's warning sink for the one-per-record invalid intent
        /// report; null emits nothing.
        /// </summary>
        internal Action<string>? ReportWarning { get; }

        /// <summary>
        /// Test-only probe for the create-only race points (SPEC §0.6
        /// SG-17): invoked after a locked evaluation found the target
        /// absent and immediately before the create-only publication runs.
        /// </summary>
        internal Action<string>? AbsenceProbe { get; set; }

        /// <summary>
        /// Test-only probe for the publish gap: forwarded to
        /// <see cref="WorkflowDocumentFile.PublishCreate"/>'s beforeMove
        /// seam on a create; invoked immediately before
        /// <see cref="WorkflowDocumentFile.PublishReplace"/>'s own
        /// re-read on a bound replace.
        /// </summary>
        internal Action<string>? PublishProbe { get; set; }

        /// <summary>
        /// Test-only fault injection for the restart recovery gate:
        /// invoked inside the publish protocol after the output bytes
        /// are published and before the baseline persist runs.
        /// </summary>
        internal Action<string>? PublishPersistFault { get; set; }

        /// <summary>
        /// Test-only probe for the intent re-read under the path lock
        /// (intent-reread-under-lock): invoked inside the recovery while
        /// the target path's exclusion is held, after each re-read and
        /// revalidation of the intent record.
        /// </summary>
        internal Action<string>? IntentRecordProbe { get; set; }
    }
}
