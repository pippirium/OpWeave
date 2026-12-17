#nullable enable

// T-W5.1-10 [Edit] production: the §H9 仕様 12 document-scoped
// Undo/Redo history. The history is a pair of per-window stacks of the
// immutable WorkflowDocument objects themselves — never UnityEditor.Undo
// records, never serialized bytes on disk — so Undo restores exactly the
// object state the edit started from and Redo restores exactly the object
// state that edit produced. The stacks live only on the window instance:
// two document windows never share them, and a domain reload starts the
// preserved current document with empty histories as SPEC §H9 仕様 9
// permits.

using System;
using System.Collections.Generic;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using UnityEngine;
using UnityEngine.UIElements;

namespace OpWeave.LegacyEditor
{
    internal sealed partial class LegacyWorkflowWindow
    {
        // In-memory only by design. Neither field is [SerializeField]:
        // domain reload may drop the history, but the serialized
        // m_documentJson current document remains the lane's state.
        private readonly List<WorkflowDocument> _undoDocuments =
            new List<WorkflowDocument>();
        private readonly List<WorkflowDocument> _redoDocuments =
            new List<WorkflowDocument>();

        // DocumentSyncWorkflow has one lane mutation for both an explicit
        // arbitrary-path import and a sync-driven reload. Only the import
        // is an admitted document edit (§H9 仕様 12); LegacyJsonSync marks
        // that call's duration so RebuildFromDocument can record it while
        // treating every other replacement as a sync reset, not an edit.
        private int _importReplacementDepth;

        /// <summary>The number of document edits the window can undo (test-facing).</summary>
        internal int UndoHistoryCount => _undoDocuments.Count;

        /// <summary>The number of document edits the window can redo (test-facing).</summary>
        internal int RedoHistoryCount => _redoDocuments.Count;

        internal bool CanUndoDocumentEdit =>
            Document is not null && _undoDocuments.Count != 0;

        internal bool CanRedoDocumentEdit =>
            Document is not null && _redoDocuments.Count != 0;

        /// <summary>
        /// Restores the exact immutable document state before the most
        /// recent document edit. This is an in-memory adoption only: the
        /// explicit-save/baseline machinery is not invoked and no file,
        /// Run, approval, journal or Unity scene/asset state is touched.
        /// The common adoption path rebuilds the projection and re-arms
        /// validation so the restored document is the state every surface
        /// shows (§H9 仕様 7/12).
        /// </summary>
        internal bool UndoDocumentEdit()
        {
            if (!CanUndoDocumentEdit)
            {
                return false;
            }
            var current = Document!;
            var previous = Pop(_undoDocuments);
            _redoDocuments.Add(current);
            _rejectedEdits.Clear();
            _detachedEdge = null;
            AdoptEdit(previous);
            return true;
        }

        /// <summary>
        /// Restores the exact immutable document state the most recently
        /// undone edit produced. Like Undo, this never writes the linked
        /// JSON and never replays or reverses execution side effects.
        /// </summary>
        internal bool RedoDocumentEdit()
        {
            if (!CanRedoDocumentEdit)
            {
                return false;
            }
            var current = Document!;
            var next = Pop(_redoDocuments);
            _undoDocuments.Add(current);
            _rejectedEdits.Clear();
            _detachedEdge = null;
            AdoptEdit(next);
            return true;
        }

        // Every admitted edit through ApplyEdit calls this before the new
        // document is adopted. The redo future is meaningful only while the
        // user keeps walking backward; the first new forward edit discards
        // it, matching the linear per-document history of §H9 仕様 12.
        private void RecordUndoableEdit(WorkflowDocument before)
        {
            _undoDocuments.Add(before);
            _redoDocuments.Clear();
        }

        private static WorkflowDocument Pop(List<WorkflowDocument> stack)
        {
            var index = stack.Count - 1;
            var document = stack[index];
            stack.RemoveAt(index);
            return document;
        }

        private void ClearDocumentEditHistory()
        {
            _undoDocuments.Clear();
            _redoDocuments.Clear();
        }

        internal void BeginImportDocumentReplacement()
        {
            _importReplacementDepth++;
        }

        internal void EndImportDocumentReplacement()
        {
            if (_importReplacementDepth > 0)
            {
                _importReplacementDepth--;
            }
        }

        // The one document-replacement boundary. An explicit import is an
        // edit and records the document it replaces; a sync-driven reload
        // is not an edit and starts a fresh lineage so Undo can never
        // smuggle discarded external-content choices back into the lane.
        private void PrepareDocumentReplacementHistory(WorkflowDocument replacement)
        {
            _detachedEdge = null;
            if (_importReplacementDepth == 0)
            {
                ClearDocumentEditHistory();
                return;
            }
            if (Document is not { } previous)
            {
                return;
            }
            // Importing serializer-identical content is a no-op edit: the
            // document object is still adopted by the sync lane, but there
            // is no visible forward transition for Undo to manufacture.
            if (string.Equals(
                m_documentJson, WorkflowSerializer.Write(replacement),
                StringComparison.Ordinal))
            {
                return;
            }
            RecordUndoableEdit(previous);
        }

        // The endpoint re-drag cancel path restores the document its own
        // delete half had just removed. That failed gesture is not a real
        // document edit pair: remove the delete half's history entry when
        // it is the exact top entry, then restore without recording a new
        // forward edit.
        private void RestoreCancelledDetachedEdge(
            WorkflowDocument before, IReadOnlyList<WorkflowDocument> redoBefore)
        {
            var retractedDelete = false;
            if (_undoDocuments.Count != 0 &&
                ReferenceEquals(_undoDocuments[_undoDocuments.Count - 1], before))
            {
                _undoDocuments.RemoveAt(_undoDocuments.Count - 1);
                retractedDelete = true;
            }
            // A directly cancelled re-drag has no net forward edit. Because
            // the provisional delete cleared the redo future before the
            // cancellation was known, restore the snapshot captured at that
            // delete. If another edit intervened, the delete is not the top
            // transition and the old future must stay discarded.
            if (retractedDelete)
            {
                _redoDocuments.Clear();
                _redoDocuments.AddRange(redoBefore);
            }
            _detachedEdge = null;
            AdoptEdit(before);
        }

        // Ctrl+Z / Ctrl+Y (and Ctrl+Shift+Z) inside this window operate on
        // this window's document history only. The handler never calls
        // UnityEditor.Undo and does not change the Edit > Undo menu item or
        // the §G3 scene/asset undo implementation; when this window has no
        // document transition to consume, the key event is left unhandled.
        internal void OnUndoRedoShortcut(KeyDownEvent keyDown)
        {
            if (keyDown is null ||
                (!keyDown.ctrlKey && !keyDown.commandKey))
            {
                return;
            }
            var handled = false;
            if (keyDown.keyCode == KeyCode.Z && !keyDown.shiftKey)
            {
                handled = UndoDocumentEdit();
            }
            else if (keyDown.keyCode == KeyCode.Y ||
                (keyDown.keyCode == KeyCode.Z && keyDown.shiftKey))
            {
                handled = RedoDocumentEdit();
            }
            if (handled)
            {
                keyDown.PreventDefault();
                keyDown.StopPropagation();
            }
        }
    }
}
