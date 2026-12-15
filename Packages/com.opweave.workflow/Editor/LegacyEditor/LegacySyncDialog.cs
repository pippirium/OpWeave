#nullable enable

// T-W5.1-04 [Edit] production: the legacy lane's prompt surfaces — the
// modal conflict dialog and the export-overwrite confirmation. Batch mode
// has no modal answer, so every prompt resolves to Cancel and an
// unattended path can never silently overwrite the JSON (SPEC §0.6
// SG-17).

using OpWeave.DocumentServices;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The production prompts behind the SPEC §H7.3 choices for the
    /// legacy document lane: a modal
    /// <see cref="EditorUtility.DisplayDialogComplex"/> for the sync
    /// conflict and a <see cref="EditorUtility.DisplayDialog"/> for the
    /// export overwrite confirmation. The lane wording lives here so the
    /// shared workflow stays presentation-neutral.
    /// </summary>
    internal static class LegacySyncDialog
    {
        /// <summary>
        /// Shows the conflict dialog for <paramref name="check"/> and
        /// maps the answer to a <see cref="DocumentSyncChoice"/>.
        /// </summary>
        /// <exception cref="System.ArgumentNullException"><paramref name="check"/> is null.</exception>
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
            var detail = check.State == DocumentSyncState.Missing
                ? "the file no longer exists"
                : check.State == DocumentSyncState.InvalidJson
                    ? "the file no longer parses as a workflow document"
                    : check.State == DocumentSyncState.IoError
                        ? "the file could not be read"
                        : check.State == DocumentSyncState.UnemittableDocument
                            ? "the document carries content it cannot re-emit unambiguously"
                            : "the file was changed outside the editor";
            var answer = EditorUtility.DisplayDialogComplex(
                "OpWeave workflow JSON changed",
                "The JSON source of truth this document was last synced with diverged: " +
                detail + ".\n\nReload from JSON discards unsaved document changes; " +
                "Overwrite JSON writes the document over the file.",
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

        /// <summary>
        /// The explicit export's overwrite confirmation (SPEC §H7 item 3):
        /// the modal asks whether the presented existing file may be
        /// replaced — its answer binds to the check's presented byte
        /// revision, so a file that changed since the read is never
        /// silently overwritten. In batch mode it resolves to Cancel.
        /// </summary>
        internal static DocumentSyncChoice ShowExportConfirm(DocumentSyncCheck check)
        {
            if (check is null)
            {
                throw new System.ArgumentNullException(nameof(check));
            }
            if (Application.isBatchMode)
            {
                return DocumentSyncChoice.Cancel;
            }
            return EditorUtility.DisplayDialog(
                    "OpWeave workflow JSON export",
                    "A file already exists at the selected export path. " +
                        "Overwrite it with the document's workflow JSON?",
                    "Overwrite",
                    "Cancel")
                ? DocumentSyncChoice.OverwriteJson
                : DocumentSyncChoice.Cancel;
        }

        /// <summary>
        /// A refused command's one user-facing report — a modal outside
        /// batch mode, a console warning where no modal exists.
        /// </summary>
        internal static void Report(string title, string message)
        {
            if (Application.isBatchMode)
            {
                Debug.LogWarning(title + ": " + message);
                return;
            }
            EditorUtility.DisplayDialog(title, message, "OK");
        }
    }
}
