#nullable enable

// T-W5.3-24 — the check now also carries the on-disk text it was
// computed against (when the read produced one) and, once enriched for
// presentation, the bounded baseline-relative semantic diffs a conflict
// dialog shows (DocumentConflictDiff.cs). Both are presentation
// payloads: every consent stays bound to PresentedRevision and nothing
// in this type writes, merges or consumes an intent.

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Model;

namespace OpWeave.DocumentServices
{
    /// <summary>The relation between a recorded sync baseline and the
    /// <c>.opweave.json</c> file on disk (SPEC §H7.3).</summary>
    internal enum DocumentSyncState
    {
        /// <summary>No JSON path is recorded; there is nothing to compare.</summary>
        Unlinked = 0,

        /// <summary>The file's GUI-owned projection (canonical workflow + layout) equals the stored sync projection.</summary>
        InSync = 1,

        /// <summary>The file parses but its GUI-owned projection differs from the stored sync projection — an out-of-band change.</summary>
        ExternalModification = 2,

        /// <summary>The file the document was synced to no longer exists — an out-of-band delete.</summary>
        Missing = 3,

        /// <summary>The file does not parse as a workflow document, so no hash can be compared; treated as a divergence.</summary>
        InvalidJson = 4,

        /// <summary>The file could not be read; <see cref="DocumentSyncCheck.ErrorMessage"/> carries the exception message.</summary>
        IoError = 5,

        /// <summary>
        /// Not a disk divergence: the caller's own document production
        /// refused to re-emit carried content whose references no longer
        /// resolve uniquely — only an explicit human overwrite drops the
        /// affected items (SPEC §0.6 SG-17).
        /// <see cref="DocumentSyncCheck.Diagnostics"/> carries the
        /// producer's reasons.
        /// </summary>
        UnemittableDocument = 6,
    }

    /// <summary>The result of comparing the on-disk JSON with the stored sync state.</summary>
    /// <remarks>
    /// <see cref="Document"/> carries the parsed on-disk document whenever
    /// it was read — the payload a "reload from JSON" choice imports and
    /// the conflicting document a save-time refusal names.
    /// <see cref="PresentedRevision"/> is the disk revision the presented
    /// conflict is bound to — lowercase-hex SHA-256 of the file's exact
    /// bytes, or <c>absent</c> when the file is missing: a human's Reload
    /// or Overwrite applies to exactly this revision, and a file that
    /// changed since invalidates the decision and prompts anew (SPEC §0.6
    /// SG-17).
    /// <see cref="DiskText"/> carries the exact observed text so a
    /// presentation can diff it against the recorded baseline without
    /// re-reading a file that may already have changed, and
    /// <see cref="ConflictDiff"/> carries the bounded diffs attached when
    /// the check is handed to a prompt (T-W5.3-24) — neither is a
    /// consent channel.
    /// </remarks>
    internal sealed class DocumentSyncCheck
    {
        internal DocumentSyncCheck(
            DocumentSyncState state,
            WorkflowDocument? document,
            IReadOnlyList<Diagnostic>? diagnostics,
            string? errorMessage,
            string? presentedRevision = null,
            string? diskText = null,
            DocumentConflictDiff? conflictDiff = null)
        {
            State = state;
            Document = document;
            Diagnostics = diagnostics ?? Array.Empty<Diagnostic>();
            ErrorMessage = errorMessage;
            PresentedRevision = presentedRevision;
            DiskText = diskText;
            ConflictDiff = conflictDiff;
        }

        internal DocumentSyncState State { get; }

        internal WorkflowDocument? Document { get; }

        internal IReadOnlyList<Diagnostic> Diagnostics { get; }

        internal string? ErrorMessage { get; }

        /// <summary>The on-disk revision this check presents — the consent R an explicit choice is bound to.</summary>
        internal string? PresentedRevision { get; }

        /// <summary>The exact text the read observed (null when the file was absent or unreadable) — the disk side of the baseline→disk diff a conflict prompt can show without re-reading the file.</summary>
        internal string? DiskText { get; }

        /// <summary>The bounded semantic diffs attached when the check is handed to a presentation (T-W5.3-24); null for a check that was never enriched or could not be diffed.</summary>
        internal DocumentConflictDiff? ConflictDiff { get; }

        /// <summary>
        /// A copy of this check with <paramref name="diff"/> attached —
        /// the prompt-bound form; every other field, including the
        /// presented revision, is identical.
        /// </summary>
        internal DocumentSyncCheck WithConflictDiff(DocumentConflictDiff? diff) =>
            new DocumentSyncCheck(
                State, Document, Diagnostics, ErrorMessage,
                PresentedRevision, DiskText, diff);
    }

    /// <summary>The human's answer to the SPEC §H7.3 conflict prompt.</summary>
    internal enum DocumentSyncChoice
    {
        /// <summary>Adopt the JSON on disk, discarding unsaved edits (SPEC §0.6 SG-17).</summary>
        ReloadJson = 0,

        /// <summary>Write the current document over the file — an explicit human overwrite only (SPEC §0.6 SG-17).</summary>
        OverwriteJson = 1,

        /// <summary>Apply nothing: the document stays open, the file stays untouched and the divergence remains.</summary>
        Cancel = 2,
    }
}
