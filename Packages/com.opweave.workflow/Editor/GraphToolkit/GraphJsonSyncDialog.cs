#nullable enable

// T-W5.3-24 — the message now composes the bounded semantic diffs the
// workflow attaches to the presented check (DocumentSyncCheck
// .ConflictDiff: baseline→disk and baseline→this graph, both
// credential-masked by the diff service and length-capped by
// DocumentConflictDiffText). The dialog consumes the payload only —
// the choice stays bound to the check's PresentedRevision and Cancel
// remains byte- and graph-neutral exactly as before.

using OpWeave.DocumentServices;
using UnityEditor;
using UnityEngine;

namespace OpWeave.GraphToolkit
{
    /// <summary>
    /// The production prompt behind the SPEC §H7.3 choice "reload from JSON
    /// / overwrite JSON with graph": a modal
    /// <see cref="EditorUtility.DisplayDialogComplex"/> shown to the human.
    /// In batch mode — where no modal answer exists — every prompt resolves
    /// to <see cref="DocumentSyncChoice.Cancel"/> so an automatic path can
    /// never silently overwrite the JSON (SPEC §0.6 SG-17).
    /// </summary>
    internal static class GraphJsonSyncDialog
    {
        /// <summary>
        /// Shows the conflict dialog for <paramref name="check"/> and maps
        /// the answer to a <see cref="DocumentSyncChoice"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="check"/> is null.</exception>
        internal static DocumentSyncChoice ShowConflictPrompt(DocumentSyncCheck check)
        {
            if (check is null)
            {
                throw new System.ArgumentNullException(nameof(check));
            }
            if (Application.isBatchMode)
            {
                return DocumentSyncChoice.Cancel;
            }
            var answer = EditorUtility.DisplayDialogComplex(
                "OpWeave workflow JSON changed",
                FormatConflictMessage(check),
                "Reload from JSON",
                "Cancel",
                "Overwrite JSON");
            return answer switch
            {
                0 => DocumentSyncChoice.ReloadJson,
                2 => DocumentSyncChoice.OverwriteJson,
                _ => DocumentSyncChoice.Cancel,
            };
        }

        // The composed message the modal shows: the check's state-worded
        // divergence, then the consequence line for each button, then
        // the bounded diff sections the workflow attached (baseline→disk
        // names the external changes, baseline→current names this
        // graph's unsaved divergence). The consequence line must lead
        // the diff: DisplayDialogComplex is a fixed-size, non-scrolling
        // box, so a long diff could push a trailing line out of view and
        // a human could choose Reload without ever seeing that unsaved
        // graph work is discarded. A check carrying no diff renders
        // exactly the pre-T-W5.3-24 text.
        internal static string FormatConflictMessage(DocumentSyncCheck check)
        {
            var detail = check.State == DocumentSyncState.Missing
                ? "the file no longer exists"
                : check.State == DocumentSyncState.InvalidJson
                    ? "the file no longer parses as a workflow document"
                    : check.State == DocumentSyncState.IoError
                        ? "the file could not be read"
                        : check.State == DocumentSyncState.UnemittableDocument
                            ? "the graph carries content it cannot re-emit unambiguously"
                            : "the file was changed outside the editor";
            var message =
                "The JSON source of truth this graph was last synced with diverged: " +
                detail + "." +
                "\n\nReload from JSON discards unsaved graph changes; " +
                "Overwrite JSON writes the graph over the file.";
            var diffSection = DocumentConflictDiffText.Format(
                check.ConflictDiff,
                "Changed on disk since the last sync:",
                "Changed in this graph since the last sync:");
            return diffSection is null ? message : message + "\n\n" + diffSection;
        }
    }
}
