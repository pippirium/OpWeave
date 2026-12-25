#nullable enable

// T-W5.1-04 [Edit] production: the SPEC §H9 document-native legacy graph
// editor window for Unity 6000.0.67f1 — one window per .opweave.json
// document path. The window is the lane: it implements DocumentSyncSurface
// over its serialized document/sync state (the lane's own persisted
// state, durable across a same-session domain reload), projects the
// immutable WorkflowDocument into a read-only GraphView, and routes
// every disk/sync operation — save, open resolution, intent recovery,
// import and export — through DocumentSyncWorkflow via LegacyJsonSync.
// Nothing here reimplements the orchestration, choice loops, decision
// memory, intent, hashing or merge rules.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.DocumentServices;
using UnityEditor;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
using UnityEngine.UIElements;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The SPEC §H9 legacy workflow editor window: the document lane's
    /// <see cref="DocumentSyncSurface"/> implementation and its GraphView
    /// projection host. The serialized fields are the lane's durable
    /// record — linked path, current document and the sync baseline —
    /// carried verbatim across a same-session domain reload so the
    /// document, baseline revision and path survive a recompile and the
    /// view is rebuilt from the document (§H9 仕様 9).
    /// </summary>
    internal sealed partial class LegacyWorkflowWindow : EditorWindow, DocumentSyncSurface
    {
        // ── The lane's serialized record (its persisted state) ────────
        // The recorded link of SPEC §H7 item 3; empty while the window is
        // bound to a path whose file has never been written.
        [SerializeField] private string m_linkedPath = "";

        // The path the window is bound to before its first write — the
        // pending creation target. It plays the sibling/seed role the
        // Graph Toolkit lane's backing asset plays: the first save's
        // adopted target and the seed's identity source.
        [SerializeField] private string m_pendingPath = "";

        // The current document's §A3 write — reparsed on domain reload.
        [SerializeField] private string m_documentJson = "";

        // The recorded sync baseline: the document the lane was last
        // synced to (the merged output, which may carry non-owned members
        // the current document does not), the byte revision it was
        // observed at and its GUI-owned projection hash.
        [SerializeField] private string m_baselineJson = "";
        [SerializeField] private string m_baselineBytesHash = "";
        [SerializeField] private string m_baselineOwnedHash = "";

        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        // In-memory parse caches — rebuilt from the serialized fields
        // after a domain reload (the doc is never re-serialized back to
        // the file from these).
        private WorkflowDocument? _document;
        private WorkflowDocument? _baseline;
        private LegacyGraphView? _view;
        private Label? _issues;
        private IReadOnlyList<string> _projectionIssues =
            (IReadOnlyList<string>)Array.Empty<string>();

        // ── Authoring surfaces (T-W5.1-05: §H9 仕様 3–7) ──────────────
        // The inspector pane's state and its selected node; the live
        // validation's debounce; the diagnostics the last deferred pass
        // mapped to no node plus the latest refused edit's diagnostics —
        // the window's list half of §H9 仕様 7 and the SG-02 surface.
        private readonly LegacyInspector _inspector = new LegacyInspector();
        private string? _inspectedNodeId;
        private readonly LegacyLiveValidation.Debounce _debounce =
            new LegacyLiveValidation.Debounce();
        private readonly Dictionary<string, IReadOnlyList<Diagnostic>> _byNode =
            new Dictionary<string, IReadOnlyList<Diagnostic>>(
                StringComparer.Ordinal);
        private readonly List<Diagnostic> _unmappedDiagnostics =
            new List<Diagnostic>();
        private readonly List<Diagnostic> _rejectedEdits =
            new List<Diagnostic>();

        // ── Execution surfaces (T-W5.1-06: §H9 仕様 10) ─────────────
        // Run state is observation-only presentation state. It is not
        // serialized into the window's document record and never passes
        // through ApplyEdit/AdoptEdit.
        private readonly LegacyExecutionDisplay _executionDisplay;
        private string? _executionStatus;
        private Label? _executionStatusLabel;
        private Label? _runStatusLabel;

        // The last single-edge delete: the removed edge's view identity
        // and the document before it. Unity's endpoint re-drag
        // (EdgeDragHelper) deletes the dragged edge, then drops the same
        // Edge on the new port; a refused drop restores this document
        // exactly, so the rejected gesture leaves the document as it found
        // it (SPEC §H9 仕様 6) — a re-add would append and reorder
        // controlEdges. Matched by reference: only the dragged Edge still
        // carries the removed LegacyEdgeRef, every rebuild mints fresh
        // ones. Cleared by the next edit.
        private (LegacyEdgeRef Edge, WorkflowDocument Before, List<WorkflowDocument> RedoBefore)? _detachedEdge;
        private Vector2 _inspectorScroll;
        private Vector2 _diagnosticsScroll;

        // The window's one-session prompt memory for the focus and
        // deferred open checks (SPEC §H7 item 3): the same divergence
        // shape asks once per window session — a remembered choice is
        // applied or re-refused without a second dialog. A domain reload
        // ends the session.
        private readonly Dictionary<string, DocumentSyncChoice> _sessionPrompts =
            new Dictionary<string, DocumentSyncChoice>(StringComparer.Ordinal);

        private bool _openCheckScheduled;

        // Open-check instrumentation for tests: how many checks ran and
        // how many dialogs were shown for this window.
        internal int OpenChecksPerformed;
        internal int OpenDialogsShown;

        internal LegacyWorkflowWindow()
        {
            _executionDisplay = new LegacyExecutionDisplay(NodeExistsForExecution);
            _executionDisplay.Changed += OnExecutionDisplayChanged;
        }

        /// <summary>The path the window is bound to — the recorded link, else the pending target.</summary>
        internal string BoundPath =>
            m_linkedPath.Length != 0 ? m_linkedPath : m_pendingPath;

        /// <summary>The window's current document (lazy reparse of the serialized record).</summary>
        internal WorkflowDocument? Document =>
            _document ??= ReadDocument(m_documentJson);

        /// <summary>The lane's projection view (null before the window is shown).</summary>
        internal LegacyGraphView? View => _view;

        /// <summary>
        /// The projection diagnostics the last view rebuild produced —
        /// an unrenderable edge (a missing endpoint node) is reported
        /// here, never silently dropped.
        /// </summary>
        internal IReadOnlyList<string> ProjectionIssues => _projectionIssues;

        internal string BaselineBytesHash => m_baselineBytesHash;

        // ── Initialization (binding) ─────────────────────────────────

        /// <summary>
        /// Binds the window to an existing file: reads the document at
        /// <paramref name="storedPath"/> through the coordinator-resolved
        /// path and adopts it as both the current document and the sync
        /// baseline — the state a fresh open starts from. Returns false
        /// (with a refusal report) when the file cannot be read or parsed:
        /// an unparseable file is never edited (SPEC §0.6 SG-17) and a
        /// refused open binds nothing — the path is claimed only once
        /// the document reads, so a document-less window can never
        /// answer a later open or create for it.
        /// </summary>
        internal bool InitializeForOpen(string storedPath)
        {
            var owned = DocumentSyncWorkflow.Coordinator()
                .ResolveOwnedPath(storedPath);
            if (owned.Status != PathResolveStatus.Resolved)
            {
                LegacySyncDialog.Report(
                    "Open Workflow",
                    owned.ErrorMessage ?? "the path cannot be resolved");
                return false;
            }
            var disk = WorkflowDocumentFile.Read(owned.ResolvedPath!);
            if (disk.ParsedDocument is not { } document)
            {
                LegacySyncDialog.Report(
                    "Open Workflow",
                    disk.ErrorMessage ??
                    "the file does not parse as a workflow document");
                return false;
            }
            // The binding is claimed only now: a serialized pending path
            // that outlived a refusal would leave this window bound to
            // the failed path with no document — a dead shell the
            // registry keeps matching while it can never open the file.
            m_pendingPath = storedPath;
            m_linkedPath = storedPath;
            AdoptDocument(document);
            AdoptBaseline(storedPath, document, disk.BytesHash);
            ClearDocumentEditHistory();
            UpdateTitle();
            UpdateDirtyFlag();
            return true;
        }

        /// <summary>
        /// Binds the window to a not-yet-written target: the seeded
        /// document (schemaVersion/id/title from the file name per the
        /// shared seed rule, exactly one current-version core.start node)
        /// becomes the current document — unsaved until the first
        /// create-only write records the baseline. The seed's own
        /// <see cref="Result{T}"/> is returned so a seed failure can be
        /// reported and refused instead of reaching the export as an
        /// unguarded document (SPEC §0.6 SG-17).
        /// </summary>
        internal Result<WorkflowDocument> InitializeForCreate(string storedPath)
        {
            m_pendingPath = storedPath;
            var seeded = LegacyEditorCommands.BuildSeedDocument(storedPath);
            if (seeded.Ok && seeded.Value is { } document)
            {
                AdoptDocument(document);
            }
            ClearDocumentEditHistory();
            UpdateTitle();
            UpdateDirtyFlag();
            return seeded;
        }

        // ── Window lifecycle (Unity) ─────────────────────────────────

        private void OnEnable()
        {
            _document = null;
            _baseline = null;
            UpdateTitle();
            UpdateDirtyFlag();
            // The open check is deferred past the editor's settle point —
            // reopening (or surviving a domain reload) must never prompt
            // mid-import or mid-compilation.
            if (BoundPath.Length != 0)
            {
                ScheduleOpenCheck();
            }
        }

        private void OnDisable()
        {
            // §E8 subscriptions do not survive a domain reload. The GTK
            // lane deliberately treats execution display as in-flight
            // presentation state, so closing or unloading this window ends
            // the subscription instead of leaking a managed reference to a
            // closed window; a reopened/reloaded window starts unattached.
            _executionDisplay.Detach();
        }

        // Internal so the focus-path check can be driven directly from
        // the EditMode tests; Unity's message dispatch reaches it either
        // way.
        internal void OnFocus()
        {
            // External-change detection on focus (SPEC §H9 仕様 8): a file
            // that moved since the recorded revision shows its choice
            // once per session.
            if (_openCheckScheduled || BoundPath.Length == 0 ||
                Document is null)
            {
                return;
            }
            PerformOpenCheck();
        }

        private void CreateGUI() => BuildView();

        // The whole view construction — CreateGUI's path and the
        // EditMode fixtures' alike: a ScriptableObject.CreateInstance'd
        // window carries a detached rootVisualElement (no graphics view
        // is ever initialized), so the fixtures build and query the same
        // tree headlessly — the RunViewerWindow seam's shape.
        internal void BuildView()
        {
            var root = rootVisualElement;
            root.Clear();
            root.UnregisterCallback<KeyDownEvent>(
                OnUndoRedoShortcut, TrickleDown.TrickleDown);
            root.RegisterCallback<KeyDownEvent>(
                OnUndoRedoShortcut, TrickleDown.TrickleDown);
            var toolbar = new IMGUIContainer(DrawToolbar)
            {
                style = { height = 22f },
            };
            root.Add(toolbar);
            _issues = new Label
            {
                style =
                {
                    whiteSpace = WhiteSpace.Normal,
                    color = new StyleColor(new Color(0.95f, 0.6f, 0.2f)),
                    display = DisplayStyle.None,
                },
            };
            root.Add(_issues);
            _executionStatusLabel = new Label
            {
                style =
                {
                    whiteSpace = WhiteSpace.Normal,
                    color = new StyleColor(new Color(0.55f, 0.85f, 1f)),
                    display = DisplayStyle.None,
                },
            };
            root.Add(_executionStatusLabel);
            _runStatusLabel = new Label
            {
                style =
                {
                    whiteSpace = WhiteSpace.Normal,
                    color = new StyleColor(new Color(0.85f, 0.75f, 0.45f)),
                    display = DisplayStyle.None,
                },
            };
            root.Add(_runStatusLabel);
            UpdateExecutionStatusVisuals();
            var body = new VisualElement
            {
                style = { flexDirection = FlexDirection.Row, flexGrow = 1f },
            };
            _view = new LegacyGraphView();
            _view.ConnectRequested = OnConnectRequested;
            _view.ConnectCancelled = OnConnectCancelled;
            _view.DeleteRequested = OnDeleteRequested;
            _view.MoveRequested = OnMoveRequested;
            _view.AddOperationRequested = OnAddOperationRequested;
            _view.NodeSelectionChanged = OnNodeSelectionChanged;
            body.Add(_view);
            body.Add(new IMGUIContainer(DrawInspector)
            {
                style =
                {
                    width = 300f,
                    borderLeftWidth = 1f,
                    borderLeftColor =
                        new StyleColor(new Color(0.2f, 0.2f, 0.2f)),
                },
            });
            root.Add(body);
            root.Add(new IMGUIContainer(DrawDiagnostics)
            {
                style =
                {
                    maxHeight = 110f,
                    borderTopWidth = 1f,
                    borderTopColor =
                        new StyleColor(new Color(0.2f, 0.2f, 0.2f)),
                },
            });
            _inspector.SetParameter = SetParameterEdit;
            _inspector.ClearParameter = ClearParameterEdit;
            _inspector.Rejected = OnRejectedEdits;
            RebuildView();
            ArmLiveValidation();
        }

        internal void ScheduleOpenCheck()
        {
            if (_openCheckScheduled)
            {
                return;
            }
            _openCheckScheduled = true;
            EditorApplication.delayCall += RunScheduledOpenCheck;
        }

        private void RunScheduledOpenCheck()
        {
            // A manually performed check consumes the scheduled state
            // (PerformOpenCheck clears the flag) — the deferred entry
            // then no-ops instead of running the same check twice.
            if (this == null || !_openCheckScheduled)
            {
                return;
            }
            PerformOpenCheck();
        }

        /// <summary>
        /// The deferred open check's body — also the synchronous entry
        /// tests drive: intent recovery first, then the open divergence
        /// choice loop, then the verified-open unsynced notice.
        /// </summary>
        internal DocumentSyncResult? PerformOpenCheck() =>
            PerformSyncCheck(_sessionPrompts);

        // The synchronous open/focus/execution resolution body. The focus
        // and deferred-open drains pass the window's one-session prompt
        // memory; an explicit execution command passes null so the
        // revision-bound external-change choice is never suppressed by an
        // earlier focus-time Cancel (SPEC §H9 仕様 8/10).
        private DocumentSyncResult? PerformSyncCheck(
            Dictionary<string, DocumentSyncChoice>? rememberedPrompts)
        {
            _openCheckScheduled = false;
            if (BoundPath.Length == 0 || Document is null)
            {
                return null;
            }
            var result = LegacyJsonSync.ResolveOnOpen(
                this, LegacyJsonSync.ConflictPrompt, rememberedPrompts);
            AdoptSyncedDocument(result);
            OpenChecksPerformed++;
            if (result.PromptShown)
            {
                OpenDialogsShown++;
            }
            LegacyJsonSync.AfterOpenCheck(this, result.Check);
            UpdateDirtyFlag();
            UpdateTitle();
            RebuildView();
            ArmLiveValidation();
            return result;
        }

        // ── Toolbar commands (SPEC §H9 仕様 1) ────────────────────────

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            if (GUILayout.Button("New...", EditorStyles.toolbarButton))
            {
                LegacyEditorCommands.NewWorkflow();
            }
            if (GUILayout.Button("Open...", EditorStyles.toolbarButton))
            {
                LegacyEditorCommands.OpenWithPicker(this);
            }
            using (new EditorGUI.DisabledScope(!CanUndoDocumentEdit))
            {
                if (GUILayout.Button("Undo", EditorStyles.toolbarButton))
                {
                    UndoDocumentEdit();
                }
            }
            using (new EditorGUI.DisabledScope(!CanRedoDocumentEdit))
            {
                if (GUILayout.Button("Redo", EditorStyles.toolbarButton))
                {
                    RedoDocumentEdit();
                }
            }
            using (new EditorGUI.DisabledScope(Document is null))
            {
                if (GUILayout.Button("Save", EditorStyles.toolbarButton))
                {
                    SaveDocument();
                }
                if (GUILayout.Button("Import...", EditorStyles.toolbarButton))
                {
                    ImportJson();
                }
                if (GUILayout.Button("Export...", EditorStyles.toolbarButton))
                {
                    ExportJson();
                }
                if (GUILayout.Button("Validate", EditorStyles.toolbarButton))
                {
                    ValidateCommand();
                }
                if (GUILayout.Button("Dry Run", EditorStyles.toolbarButton))
                {
                    DryRunCommand();
                }
                if (GUILayout.Button("Run", EditorStyles.toolbarButton))
                {
                    RunCommand();
                }
                if (GUILayout.Button("Cancel", EditorStyles.toolbarButton))
                {
                    CancelCommand();
                }
            }
            if (GUILayout.Button("Run Viewer", EditorStyles.toolbarButton))
            {
                OpenRunViewerCommand();
            }
            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
        }

        // ── Execution commands (SPEC §H9 仕様 10) ───────────────────
        // Validate/Dry Run/Run first resolve an external JSON change through
        // the same revision-bound machinery as open/focus. Explicit execution
        // commands deliberately pass no focus-session prompt memory: a prior
        // focus-time Cancel must not silently authorize compiling a stale or
        // ambiguous document (SPEC §H9 仕様 8/10).

        internal LegacyExecutionResult ValidateCommand() =>
            ExecuteWithPreExecutionSync(
                "Validate", () => LegacyExecutionActions.Validate(this));

        internal LegacyExecutionResult DryRunCommand() =>
            ExecuteWithPreExecutionSync(
                "Dry Run", () => LegacyExecutionActions.DryRun(this));

        internal LegacyExecutionResult RunCommand() =>
            ExecuteWithPreExecutionSync(
                "Run", () => LegacyExecutionActions.Run(this));

        internal LegacyExecutionResult CancelCommand() =>
            RecordExecutionResult(LegacyExecutionActions.Cancel(this));

        internal LegacyExecutionResult OpenRunViewerCommand() =>
            RecordExecutionResult(LegacyExecutionActions.OpenRunViewer());

        private LegacyExecutionResult ExecuteWithPreExecutionSync(
            string action, Func<LegacyExecutionResult> command)
        {
            var sync = PerformSyncCheck(null);
            if (sync is not null && !ExecutionSyncCoherent(sync))
            {
                var cause = sync.Check.ErrorMessage ?? sync.Check.State.ToString();
                var message = sync.Outcome == DocumentSyncOutcome.Cancelled
                    ? action + " cancelled: external changes were not resolved."
                    : action + " could not run: external changes were not resolved (" +
                      cause + ").";
                return RecordExecutionResult(LegacyExecutionResult.Failed(
                    message, Array.Empty<Diagnostic>()));
            }
            return RecordExecutionResult(command());
        }

        private static bool ExecutionSyncCoherent(DocumentSyncResult result) =>
            result.Outcome is DocumentSyncOutcome.NoAction or
                DocumentSyncOutcome.Reloaded or
                DocumentSyncOutcome.Overwritten or
                DocumentSyncOutcome.Saved;

        private LegacyExecutionResult RecordExecutionResult(LegacyExecutionResult result)
        {
            _executionStatus = result.Message;
            UpdateExecutionStatusVisuals();
            return result;
        }

        /// <summary>
        /// The explicit save command (SPEC §H9 仕様 8): the write goes
        /// through the shared save coordinator via
        /// <see cref="DocumentSyncWorkflow.Save"/> with the session's
        /// recorded baseline; an unchanged document is never written.
        /// Returns the workflow's result — null when the window has no
        /// document to save.
        /// </summary>
        internal DocumentSyncResult? SaveDocument()
        {
            if (Document is null || BoundPath.Length == 0)
            {
                return null;
            }
            var result = LegacyJsonSync.Save(this, LegacyJsonSync.ConflictPrompt);
            AdoptSyncedDocument(result);
            AfterSyncResult();
            ReportIfRefused("Save Workflow", result);
            return result;
        }

        private void ImportJson()
        {
            var path = LegacyEditorCommands.SelectImportPath();
            if (string.IsNullOrEmpty(path))
            {
                return;
            }
            var result = LegacyJsonSync.ImportJsonFrom(this, path!);
            AfterSyncResult();
            ReportIfRefused("Import Workflow JSON", result);
        }

        private void ExportJson()
        {
            var path = LegacyEditorCommands.SelectExportPath();
            if (string.IsNullOrEmpty(path))
            {
                return;
            }
            var result = LegacyJsonSync.ExportJsonTo(
                this, path!, LegacyJsonSync.ExportConfirm);
            AfterSyncResult();
            ReportIfRefused("Export Workflow JSON", result);
        }

        // ── Unsaved-changes lifecycle (SPEC §H9 仕様 9) ───────────────
        //
        // EditorWindow.hasUnsavedChanges drives the container's close/quit
        // prompt: the container calls SaveChanges() and closes only when
        // the flag cleared — so a save the sync refuses or the human
        // cancels keeps the window open with the edits intact, Discard
        // discards without writing, and the prompt appears exactly once
        // (Unity's ContainerWindow.AskToClose is the single prompt site
        // for tab close and Editor quit alike).

        public override void SaveChanges()
        {
            SaveDocument();
            // The close-prompt's Save applies only while the window came
            // out clean: an applied write, a verified reconcile or a
            // reload moved the baseline onto the document. A refusal, a
            // cancellation, a pending persist and a NoAction that wrote
            // nothing all leave the edits — the flag stays set and the
            // window stays open.
            if (!IsDirty())
            {
                base.SaveChanges();
            }
        }

        public override void DiscardChanges()
        {
            // Discard is binding: nothing is written and the flag clears —
            // the window then closes with the edits gone.
            base.DiscardChanges();
        }

        private void AfterSyncResult()
        {
            UpdateDirtyFlag();
            UpdateTitle();
            RebuildView();
            ArmLiveValidation();
        }

        // A save the sync durably applied — written, explicitly
        // overwritten or reloaded — moved the recorded baseline onto the
        // synced document: the §H7 merge output whose GUI-owned members
        // are the window's own edits over the file's non-owned members
        // (id, schemaVersion, title, description, tags, x-* — SPEC §0.6
        // SG-17). The window's document adopts that synced form so it
        // agrees with the file as last read or written and the
        // owned-projection comparison reads clean: a raw document still
        // carrying an imported identity would hash its id against the
        // file's and the flag could never clear. A refusal, a
        // cancellation, a pending persist or a NoAction that wrote
        // nothing moved no durable baseline — the edits and the flag
        // stay, and the window stays open.
        private void AdoptSyncedDocument(DocumentSyncResult result)
        {
            if (result.Outcome != DocumentSyncOutcome.Saved &&
                result.Outcome != DocumentSyncOutcome.Overwritten &&
                result.Outcome != DocumentSyncOutcome.Reloaded)
            {
                return;
            }
            if (BaselineDocument is { } synced)
            {
                AdoptDocument(synced);
            }
        }

        // A refused sync outcome is reported once with the command name
        // and the check's actionable cause — never silence.
        private static void ReportIfRefused(string command, DocumentSyncResult result)
        {
            if (result.Outcome == DocumentSyncOutcome.Refused ||
                result.Outcome == DocumentSyncOutcome.BaselineUnavailable ||
                result.Outcome == DocumentSyncOutcome.ReloadFailed)
            {
                var cause = result.Check.ErrorMessage ??
                    result.Check.State.ToString();
                UnityEngine.Debug.LogWarning(command + " refused: " + cause);
            }
        }

        // ── Dirty tracking (kept cheap: recomputed on edits and
        // baseline moves only, never per repaint) ─────────────────────

        private void UpdateDirtyFlag()
        {
            hasUnsavedChanges = IsDirty();
        }

        internal bool IsDirty()
        {
            var document = Document;
            if (document is null)
            {
                return false;
            }
            var baselineHash = BaselineOwnedHash;
            return baselineHash is null ||
                !string.Equals(
                    WorkflowDocumentFile.GuiOwnedHash(document), baselineHash,
                    StringComparison.Ordinal);
        }

        private void UpdateTitle()
        {
            var bound = BoundPath;
            var fileName = bound.Length != 0
                ? Path.GetFileName(bound)
                : null;
            titleContent = new GUIContent(
                string.IsNullOrEmpty(fileName)
                    ? "Workflow Editor"
                    : fileName + " — OpWeave");
            saveChangesMessage =
                "Do you want to save the changes you made to \"" +
                (fileName ?? "the workflow document") + "\"?\n\n" +
                "Your changes will be lost if you don't save them.";
        }

        private void AdoptDocument(WorkflowDocument document)
        {
            _document = document;
            m_documentJson = WorkflowSerializer.Write(document);
        }

        private void AdoptBaseline(
            string displayPath, WorkflowDocument document, string? syncedBytesHash)
        {
            m_linkedPath = displayPath;
            _baseline = document;
            m_baselineJson = WorkflowSerializer.Write(document);
            m_baselineBytesHash = syncedBytesHash ??
                JsonSaveCoordinator.Sha256Hex(s_utf8.GetBytes(m_baselineJson));
            m_baselineOwnedHash = WorkflowDocumentFile.GuiOwnedHash(document);
        }

        internal void RebuildView()
        {
            if (_view is null)
            {
                return;
            }
            IReadOnlyList<string> issues = Array.Empty<string>();
            if (Document is { } document)
            {
                // The only place that reads the saved child workflows (SPEC §D9
                // item 13). The inspector draws the ports the view shows.
                var snapshot = LegacyJsonSync.RegistrySnapshot;
                issues = _view.Rebuild(
                    document, snapshot, ChildPorts.Resolve(document, snapshot));
            }
            _projectionIssues = issues;
            if (_issues is not null)
            {
                _issues.text = string.Join("\n", issues);
                _issues.style.display = issues.Count == 0
                    ? DisplayStyle.None
                    : DisplayStyle.Flex;
            }
            // The inspector keeps its node across the refresh (§H9 仕様
            // 5): the node's fresh element is re-selected, and a node the
            // document no longer carries closes the inspector.
            if (_inspectedNodeId is { } inspected)
            {
                if (_view.ElementFor(inspected) is { } element)
                {
                    _view.AddToSelection(element);
                }
                else
                {
                    OnNodeSelectionChanged(null);
                }
            }
            // The execution-state channel is external presentation state
            // exactly like validation diagnostics: reapply it after every
            // projection rebuild without touching the document or badges.
            _view.SetStepStates(_executionDisplay.StepStates);
        }

        private static WorkflowDocument? ReadDocument(string json)
        {
            if (json.Length == 0)
            {
                return null;
            }
            var read = WorkflowSerializer.Read(json);
            return read.Ok ? read.Value : null;
        }

        // ── Authoring funnels (T-W5.1-05: §H9 仕様 3–7) ──────────────
        // Every gesture reaches the document through ApplyEdit: an
        // applied result adopts the new document, refreshes the view and
        // re-arms the debounce; a rejected one leaves the document
        // untouched and lists its diagnostics (SPEC §H9 仕様 6).

        private LegacyEditResult ApplyEdit(LegacyEditResult result)
        {
            var before = Document;
            _detachedEdge = null;
            if (result.Applied && result.Document is { } next)
            {
                if (before is not null)
                {
                    RecordUndoableEdit(before);
                }
                _rejectedEdits.Clear();
                AdoptEdit(next);
            }
            else
            {
                OnRejectedEdits(result.Diagnostics);
            }
            // §H9 仕様 2: the delete command keeps the document's only
            // core.start. SPEC §J has no edit-refusal code — OW-VAL-001
            // names the zero-or-several document state, which this
            // document is not in — so the refusal is a GUI notice, never
            // a diagnostic. A detached (headless) window has no panel to
            // show it on.
            if (result.SkippedStartIds.Count != 0 &&
                rootVisualElement.panel is not null)
            {
                ShowNotification(new GUIContent(
                    "The workflow's only core.start node is not deleted."));
            }
            return result;
        }

        private void AdoptEdit(WorkflowDocument next)
        {
            AdoptDocument(next);
            UpdateDirtyFlag();
            RebuildView();
            ArmLiveValidation();
        }

        // The list holds the latest refused gesture's diagnostics: a new
        // refusal replaces them and an applied edit clears them, so the
        // list stays bounded however many refusals a session collects.
        private void OnRejectedEdits(IReadOnlyList<Diagnostic> diagnostics)
        {
            if (diagnostics.Count == 0)
            {
                return;
            }
            _rejectedEdits.Clear();
            _rejectedEdits.AddRange(diagnostics);
        }

        // The completed drag's pair → the document edge (§H9 仕様 6):
        // same-kind ports only reach this — the view's filter already
        // refused every other pairing. A refused re-drag of the edge the
        // drag's own delete just removed restores that edge.
        private void OnConnectRequested(
            Port output, Port input, LegacyEdgeRef? rerouted)
        {
            var detached = _detachedEdge;
            if (Document is not { } document ||
                output.node is not LegacyGraphView.LegacyGraphNode from ||
                input.node is not LegacyGraphView.LegacyGraphNode to ||
                output.userData is not LegacyGraphView.PortTag tag)
            {
                return;
            }
            var result = ApplyEdit(tag.Kind == LegacyGraphView.PortKind.Control
                ? LegacyDocumentEdits.ConnectControl(
                    document, from.NodeId, output.portName, to.NodeId)
                : LegacyDocumentEdits.ConnectData(
                    document, from.NodeId, output.portName,
                    to.NodeId, input.portName));
            if (!result.Applied && detached is { } removed &&
                ReferenceEquals(removed.Edge, rerouted))
            {
                RestoreCancelledDetachedEdge(removed.Before, removed.RedoBefore);
            }
        }

        // Empty-canvas and incompatible-port drops never produce a connect
        // request. When the drag started from an existing document edge,
        // its provisional delete is cancelled as a whole instead.
        private void OnConnectCancelled(LegacyEdgeRef rerouted)
        {
            if (_detachedEdge is { } removed &&
                ReferenceEquals(removed.Edge, rerouted))
            {
                RestoreCancelledDetachedEdge(removed.Before, removed.RedoBefore);
            }
        }

        // One completed move gesture → one immutable layout edit. The edit
        // layer's serializer-equality check makes a click or zero-delta drag
        // a non-edit, and only the explicit Save path may publish the result.
        private void OnMoveRequested(
            IReadOnlyDictionary<string, LayoutNodePosition> positions)
        {
            if (Document is { } document)
            {
                ApplyEdit(LegacyDocumentEdits.SetNodePositions(document, positions));
            }
        }

        // The delete gesture's element set → one atomic
        // DeleteElements edit: node elements by id, edge elements by
        // their document-edge tag (§H9 仕様 4/6).
        private void OnDeleteRequested(IReadOnlyList<GraphElement> elements)
        {
            if (Document is not { } document)
            {
                return;
            }
            var nodeIds = new List<string>();
            var edges = new List<LegacyEdgeRef>();
            foreach (var element in elements)
            {
                switch (element)
                {
                    case LegacyGraphView.LegacyGraphNode node:
                        nodeIds.Add(node.NodeId);
                        break;
                    case Edge { userData: LegacyEdgeRef reference }:
                        edges.Add(reference);
                        break;
                }
            }
            // Capture the redo future before the provisional delete: the
            // central edit boundary must clear it if the delete stands, but
            // a cancelled endpoint re-drag later proves there was no net
            // forward edit and restores this snapshot.
            var redoBefore = new List<WorkflowDocument>(_redoDocuments);
            var result = ApplyEdit(
                LegacyDocumentEdits.DeleteElements(document, nodeIds, edges));
            if (result.Applied && nodeIds.Count == 0 && edges.Count == 1)
            {
                _detachedEdge = (edges[0], document, redoBefore);
            }
        }

        // The "add an Operation here" gesture: the §C6 picker opens at
        // the document position — choosing an item funnels the add-node
        // edit back through AddOperationAt.
        private void OnAddOperationRequested(Vector2 position)
        {
            if (Document is null)
            {
                return;
            }
            LegacyAddOperationWindow.Open(
                position, () => Document!, AddOperationAt);
        }

        // The picker's add funnel: the §A4-grammar id is generated at
        // write time (§H9 仕様 4), the position lands in layout.nodes.
        internal LegacyEditResult AddOperationAt(
            RegisteredOperation operation, Vector2 position)
        {
            if (Document is not { } document)
            {
                return LegacyEditResult.Rejected(
                    Array.Empty<Diagnostic>());
            }
            return ApplyEdit(LegacyDocumentEdits.AddNode(
                document,
                operation.Descriptor.Id,
                operation.Descriptor.Version,
                LegacyDocumentEdits.NewNodeId(document),
                position.x, position.y));
        }

        private void OnNodeSelectionChanged(string? nodeId)
        {
            if (!string.Equals(_inspectedNodeId, nodeId, StringComparison.Ordinal))
            {
                _inspectedNodeId = nodeId;
                _inspector.Reset();
            }
        }

        // The inspector's parameter funnels — the edit result returns so
        // the pane can keep its draft when a write is rejected.
        internal LegacyEditResult SetParameterEdit(
            string nodeId, string portName, JToken value) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.SetParameter(
                    document, nodeId, portName, value))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());

        internal LegacyEditResult ClearParameterEdit(
            string nodeId, string portName) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.ClearParameter(
                    document, nodeId, portName))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());

        // ── §H9 仕様 7 live validation ────────────────────────────────

        // Arm the 300 ms quiet window after every document change and on
        // open: the deferred pass compiles through the shared
        // DocumentValidation pipeline.
        private void ArmLiveValidation()
        {
            if (Document is not null)
            {
                LegacyLiveValidation.OnDocumentChanged(
                    _debounce, DeliverLiveValidation);
            }
        }

        private void DeliverLiveValidation()
        {
            if (Document is { } document)
            {
                LegacyLiveValidation.ValidateNow(
                    _debounce, document, ApplyLiveDiagnostics);
            }
        }

        // The §H9 仕様 7 mapping: diagnostics by Diagnostic.NodeId onto
        // node badges, the rest into the window's list — a cheap repaint
        // (the badge sets replace element state; no layout pass runs).
        private void ApplyLiveDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
        {
            if (Document is { } document)
            {
                LegacyLiveValidation.SplitByNode(
                    document, diagnostics, _byNode, _unmappedDiagnostics);
            }
            _view?.SetDiagnostics(_byNode);
        }

        // The execution action layer publishes through the same validation
        // surface as the deferred pass. Execution status itself uses the
        // separate labels/map below, so a run never replaces validation
        // diagnostics and validation never writes runtime state.
        internal void PublishValidationDiagnostics(IReadOnlyList<Diagnostic> diagnostics) =>
            ApplyLiveDiagnostics(diagnostics);

        /// <summary>The window-owned execution display state (test-facing and action-layer-facing).</summary>
        internal LegacyExecutionDisplay ExecutionDisplay => _executionDisplay;

        /// <summary>The latest fixed-English execution action result (test-facing).</summary>
        internal string? ExecutionStatus => _executionStatus;

        /// <summary>The retained run-status fallback messages, including unknown-node events.</summary>
        internal IReadOnlyList<string> RunStatusMessages =>
            _executionDisplay.UnknownNodeEvents;

        // Attach only after the shared acceptance path returns a Run id —
        // a refusal, decline or acceptance failure has no subscription.
        internal void AttachExecutionDisplay(IRunEvents events, string runId) =>
            _executionDisplay.Attach(events, runId);

        private bool NodeExistsForExecution(string nodeId)
        {
            if (Document is not { } document)
            {
                return false;
            }
            foreach (var node in document.Nodes)
            {
                if (string.Equals(node.Id, nodeId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private void OnExecutionDisplayChanged()
        {
            _view?.SetStepStates(_executionDisplay.StepStates);
            UpdateExecutionStatusVisuals();
            Repaint();
        }

        private void UpdateExecutionStatusVisuals()
        {
            if (_executionStatusLabel is not null)
            {
                _executionStatusLabel.text = _executionStatus ?? "";
                _executionStatusLabel.style.display = string.IsNullOrEmpty(_executionStatus)
                    ? DisplayStyle.None
                    : DisplayStyle.Flex;
            }
            if (_runStatusLabel is not null)
            {
                var text = string.Join("\n", _executionDisplay.UnknownNodeEvents);
                _runStatusLabel.text = text;
                _runStatusLabel.style.display = text.Length == 0
                    ? DisplayStyle.None
                    : DisplayStyle.Flex;
            }
        }

        /// <summary>
        /// The §E8 refresh entry: the Registry snapshot changed — the
        /// port definitions are rebuilt from it and the deferred pass is
        /// re-armed so a node whose Operation left the Registry shows
        /// OW-OP-001 (SPEC §H9 仕様 3). The document itself is untouched.
        /// </summary>
        internal void RefreshFromRegistry()
        {
            RebuildView();
            ArmLiveValidation();
        }

        /// <summary>The diagnostics the last pass mapped to no node (test-facing).</summary>
        internal IReadOnlyList<Diagnostic> UnmappedDiagnostics =>
            _unmappedDiagnostics;

        /// <summary>The rejected-edit diagnostics the window lists (test-facing).</summary>
        internal IReadOnlyList<Diagnostic> RejectedEdits => _rejectedEdits;

        /// <summary>The node id the inspector shows (test-facing).</summary>
        internal string? InspectedNodeId => _inspectedNodeId;

        /// <summary>The input ports the inspector has a row for: those the view shows on the node.</summary>
        internal (IReadOnlyList<PortDescriptor>? Declared, IReadOnlyList<string> Undeclared)
            InspectedPorts =>
            _inspectedNodeId is { } nodeId && _view?.ElementFor(nodeId) is { } element
                ? LegacyInspector.PortsOf(element.Model, element.Descriptor)
                : (null, Array.Empty<string>());

        // The right-hand inspector pane (§H9 仕様 5): the inspector
        // draws the selected node's port rows; nothing selected shows a
        // hint. IMGUI is the pane's mechanism — GraphView projections
        // stay UITK.
        private void DrawInspector()
        {
            _inspectorScroll = EditorGUILayout.BeginScrollView(_inspectorScroll);
            if (Document is { } document)
            {
                if (_inspectedNodeId is { } nodeId)
                {
                    _inspector.Draw(
                        document, LegacyJsonSync.RegistrySnapshot,
                        InspectedPorts, nodeId);
                }
                else
                {
                    EditorGUILayout.HelpBox(
                        "Select a node to inspect its ports.",
                        MessageType.Info);
                }
                EditorGUILayout.Space();
                DrawWorkflowIO(document);
            }
            EditorGUILayout.EndScrollView();
        }

        // The window's diagnostics list (§H9 仕様 7's other half):
        // validation diagnostics no node claimed, then the rejected
        // edits — each with its node/port address.
        private void DrawDiagnostics()
        {
            var count = _unmappedDiagnostics.Count + _rejectedEdits.Count;
            if (count == 0)
            {
                return;
            }
            _diagnosticsScroll =
                EditorGUILayout.BeginScrollView(_diagnosticsScroll);
            foreach (var diagnostic in _unmappedDiagnostics)
            {
                EditorGUILayout.HelpBox(
                    DiagnosticLine(diagnostic),
                    diagnostic.Severity == Severity.Warning
                        ? MessageType.Warning
                        : MessageType.Error);
            }
            foreach (var diagnostic in _rejectedEdits)
            {
                EditorGUILayout.HelpBox(
                    "rejected: " + DiagnosticLine(diagnostic),
                    MessageType.Warning);
            }
            EditorGUILayout.EndScrollView();
        }

        private static string DiagnosticLine(Diagnostic diagnostic) =>
            diagnostic.Code + ": " + diagnostic.Message +
            (diagnostic.NodeId is { Length: > 0 } nodeId
                ? "  (node " + nodeId +
                  (diagnostic.Port is { Length: > 0 } port
                      ? "." + port
                      : "") + ")"
                : "");

        // ── DocumentSyncSurface ──────────────────────────────────────

        public string LinkedPath => m_linkedPath;

        public string? BaselineOwnedHash =>
            m_baselineOwnedHash.Length != 0
                ? m_baselineOwnedHash
                : BaselineDocument is { } baseline
                    ? WorkflowDocumentFile.GuiOwnedHash(baseline)
                    : (string?)null;

        public WorkflowDocument? BaselineDocument =>
            _baseline ??= ReadDocument(m_baselineJson);

        /// <summary>
        /// The §H7 document producer: the lane's owned members (nodes,
        /// controlEdges, dataEdges, inputs, inputBindings, outputs,
        /// layout — including the lane-owned layout.notes) come from the
        /// current document; every non-owned top-level member is copied
        /// unchanged from <paramref name="nonOwnedSource"/> with its
        /// lexical presence, so an external metadata edit survives the
        /// merge byte-exactly (SPEC §0.6 SG-17).
        /// </summary>
        public Result<WorkflowDocument> Export(WorkflowDocument nonOwnedSource)
        {
            if (nonOwnedSource is null)
            {
                throw new ArgumentNullException(nameof(nonOwnedSource));
            }
            if (Document is not { } current)
            {
                throw new InvalidOperationException(
                    "the legacy editor window holds no document to export");
            }
            var extensions =
                new Dictionary<string, JToken>(StringComparer.Ordinal);
            foreach (var pair in nonOwnedSource.Extensions)
            {
                extensions[pair.Key] = pair.Value.ToToken();
            }
            var nodes = new List<NodeData>(current.Nodes.Count);
            foreach (var node in current.Nodes)
            {
                Dictionary<string, JToken>? parameters = null;
                if (node.Parameters.Count != 0 ||
                    node.ParametersPresence == MemberPresence.Present)
                {
                    parameters =
                        new Dictionary<string, JToken>(StringComparer.Ordinal);
                    foreach (var pair in node.Parameters)
                    {
                        parameters[pair.Key] = pair.Value.ToToken();
                    }
                }
                nodes.Add(new NodeData
                {
                    Id = node.Id,
                    Operation = node.Operation,
                    Version = node.Version,
                    Parameters = parameters,
                    ParametersPresence = node.ParametersPresence,
                    Label = node.Label,
                    LabelPresence = node.LabelPresence,
                    Policy = node.Policy,
                });
            }
            return WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = nonOwnedSource.SchemaVersion,
                Id = nonOwnedSource.Id,
                Title = nonOwnedSource.Title,
                TitlePresence = nonOwnedSource.TitlePresence,
                Description = nonOwnedSource.Description,
                DescriptionPresence = nonOwnedSource.DescriptionPresence,
                Tags = nonOwnedSource.TagsPresence == MemberPresence.Present
                    ? new List<string>(nonOwnedSource.Tags)
                    : null,
                TagsPresence = nonOwnedSource.TagsPresence,
                Inputs = ProducedMember(
                    current.Inputs, nonOwnedSource.InputsPresence),
                InputsPresence = nonOwnedSource.InputsPresence,
                Outputs = ProducedMember(
                    current.Outputs, nonOwnedSource.OutputsPresence),
                OutputsPresence = nonOwnedSource.OutputsPresence,
                Nodes = nodes,
                ControlEdges = new List<ControlEdge>(current.ControlEdges),
                DataEdges = ProducedMember(
                    current.DataEdges, nonOwnedSource.DataEdgesPresence),
                DataEdgesPresence = nonOwnedSource.DataEdgesPresence,
                InputBindings = ProducedMember(
                    current.InputBindings,
                    nonOwnedSource.InputBindingsPresence),
                InputBindingsPresence = nonOwnedSource.InputBindingsPresence,
                Layout = current.Layout is not null ||
                        nonOwnedSource.LayoutPresence == MemberPresence.Present
                    ? new LayoutInfo(
                        current.Layout?.Nodes ??
                            new Dictionary<string, LayoutNodePosition>(),
                        current.Layout?.Notes ?? Array.Empty<LayoutNote>())
                    : null,
                LayoutPresence = nonOwnedSource.LayoutPresence,
                Extensions = extensions.Count == 0 ? null : extensions,
            });
        }

        // The §A2 member-presence rule for a produced list member — the
        // same rule the Graph Toolkit export's ProducedMember applies:
        // produced content is emitted while it has any, the
        // explicit-empty state only when the base document actually
        // carried it, an absent member never materialized.
        private static List<T>? ProducedMember<T>(
            IReadOnlyList<T> produced, MemberPresence presence) =>
            produced.Count == 0 && presence != MemberPresence.Present
                ? null
                : new List<T>(produced);

        /// <summary>
        /// The one mutation a "reload from JSON" choice or an explicit
        /// import applies: the rebuilt document becomes the lane's
        /// editable form — an unsaved change until the next sync.
        /// </summary>
        public void RebuildFromDocument(WorkflowDocument document)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            PrepareDocumentReplacementHistory(document);
            AdoptDocument(document);
            ResetWorkflowIOState();
            _sessionPrompts.Clear();
            UpdateDirtyFlag();
            RebuildView();
            ArmLiveValidation();
        }

        /// <summary>
        /// Records <paramref name="displayPath"/> and
        /// <paramref name="document"/> as the lane's last synced state in
        /// its serialized record (SPEC §H7.3): the GUI-owned projection
        /// hash, the byte revision and the document itself survive a
        /// domain reload because they live in the window's own serialized
        /// fields.
        /// </summary>
        public void RecordBaseline(
            string displayPath, WorkflowDocument document, string? syncedBytesHash)
        {
            if (displayPath is null)
            {
                throw new ArgumentNullException(nameof(displayPath));
            }
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            AdoptBaseline(displayPath, document, syncedBytesHash);
            UpdateDirtyFlag();
        }

        /// <summary>
        /// The lane's persisted state is the window's serialized fields
        /// — the same storage <see cref="RecordBaseline"/> already wrote —
        /// so the baseline is durable by construction (the fields carry
        /// across domain reload; no separate write step exists that can
        /// fail).
        /// </summary>
        public bool PersistBaseline() => true;

        /// <summary>
        /// The intent record's identity: the lane is the document file
        /// itself, so the key is a deterministic 32-hex hash of the bound
        /// path's full form — stable across relative/absolute spellings;
        /// null only while the window is unbound.
        /// </summary>
        public string? IdentityKey
        {
            get
            {
                var bound = BoundPath;
                return bound.Length == 0
                    ? null
                    : IdentityKeyFor(bound);
            }
        }

        internal static string IdentityKeyFor(string boundPath)
        {
            var full = Path.IsPathRooted(boundPath)
                ? Path.GetFullPath(boundPath)
                : Path.GetFullPath(Path.Combine(
                    LegacyEditorCommands.ProjectRootPath(), boundPath));
            return JsonSaveCoordinator.Sha256Hex(
                s_utf8.GetBytes(full.Replace('\\', '/').ToLowerInvariant()))
                .Substring(0, 32);
        }

        /// <summary>
        /// The record's second validation path and the adopted target a
        /// first link writes: the lane has no backing asset — the
        /// document file is its own sibling. For a not-yet-linked window
        /// the pending target is the adopted write path.
        /// </summary>
        public string? SiblingPath =>
            m_linkedPath.Length != 0
                ? m_linkedPath
                : m_pendingPath.Length != 0
                    ? m_pendingPath
                    : null;

        /// <summary>
        /// The path a first write's <see cref="WorkflowDocumentSeed"/>
        /// derives the document identity from — the bound path with its
        /// ".opweave.json" suffix stripped, so the seed's file-name rule
        /// names the document "Foo", never "Foo.opweave" — the same rule
        /// the GTK lane's backing-asset stem applies (SPEC §H9 仕様 2).
        /// </summary>
        public string? DefaultSeedPath =>
            SiblingPath is { } sibling
                ? LegacyEditorCommands.SeedStemPath(sibling)
                : null;

        public string DisplayPath(string recordedPath, string? siblingPath) =>
            recordedPath.Length != 0
                ? recordedPath
                : siblingPath ?? recordedPath;

        public string LaneNoun => "document";

        public string BackingAssetKind => ".opweave.json file";

        public string SaveActionText => "the Workflow Editor's Save command";
    }
}
