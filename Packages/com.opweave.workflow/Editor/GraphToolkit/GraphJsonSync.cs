#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using Unity.GraphToolkit.Editor;
using UnityEditor;

namespace OpWeave.GraphToolkit
{
    /// <summary>What a <see cref="GraphJsonSync"/> open or save operation did.</summary>
    internal enum GraphJsonSyncOutcome
    {
        /// <summary>Nothing diverged (or nothing is linked); no prompt was shown and nothing was applied.</summary>
        NoAction = 0,

        /// <summary>The prompt was shown and the human chose Cancel; nothing was applied.</summary>
        Cancelled = 1,

        /// <summary>"Reload from JSON" was applied: the graph was rebuilt from the on-disk document and the sync baseline moved to it.</summary>
        Reloaded = 2,

        /// <summary>"Overwrite JSON" was applied: the graph's JSON form was written over the file and the sync baseline moved to it.</summary>
        Overwritten = 3,

        /// <summary>A GUI save wrote the JSON without a conflict — or reconciled an already-applied output without writing; the sync baseline moved to it.</summary>
        Saved = 4,

        /// <summary>
        /// The write was refused — a conflict nobody resolved, an unparseable
        /// target, a refused export or an I/O failure. The file is untouched.
        /// </summary>
        Refused = 5,

        /// <summary>"Reload from JSON" was chosen but there is no parseable document to reload (the file is missing or invalid).</summary>
        ReloadFailed = 6,

        /// <summary>
        /// The graph records a JSON path but no usable baseline document
        /// (<see cref="OpWeaveGraph.syncedJson"/> is empty or unparseable),
        /// so the SG-17 overwrite check cannot run — fail closed.
        /// </summary>
        BaselineUnavailable = 7,

        /// <summary>
        /// An applied action moved the graph's sync baseline but cannot
        /// yet prove it durable in the persisted <c>.opweavegraph</c>:
        /// on a publish the write's intent record stands as the
        /// pending-persist state the next entry's recovery reconciles
        /// (SPEC §H7 item 3). Reported instead of <see cref="Saved"/> —
        /// the baseline moved in memory only.
        /// </summary>
        PersistPending = 8,

        /// <summary>
        /// The explicit arbitrary-path import applied (T-W5.3-22): the
        /// selected file's document was validated and rebuilt into the
        /// graph as a one-shot copy — the link and sync baseline were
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

    /// <summary>The result of a <see cref="GraphJsonSync"/> open or save operation.</summary>
    internal sealed class GraphJsonSyncResult
    {
        internal GraphJsonSyncResult(
            DocumentSyncCheck check,
            GraphJsonSyncOutcome outcome,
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

        internal GraphJsonSyncOutcome Outcome { get; }

        internal bool PromptShown { get; }

        internal DocumentSyncChoice Choice { get; }

        /// <summary>The <see cref="GraphJsonFile"/> status behind the outcome when a write was attempted.</summary>
        internal DocumentSaveStatus? SaveStatus { get; }
    }

    /// <summary>
    /// The Graph Toolkit lane of the JSON source-of-truth sync of SPEC
    /// §H7 item 3: the <c>.opweavegraph</c> stores the JSON path and the
    /// last synced revisions (<see cref="OpWeaveGraph.jsonPath"/>,
    /// <see cref="OpWeaveGraph.syncedWorkflowHash"/>,
    /// <see cref="OpWeaveGraph.syncedBytesHash"/>,
    /// <see cref="OpWeaveGraph.syncedGuiOwnedHash"/>,
    /// <see cref="OpWeaveGraph.syncedJson"/>); an explicit save writes the
    /// JSON under the SG-17 rules; on open, a diverging GUI-owned
    /// projection offers the user "reload from JSON" or "overwrite JSON
    /// with graph". Nothing is overwritten without the choice, and every
    /// choice applies to exactly the disk revision it was shown.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The orchestration itself — every write's coordination through the
    /// <see cref="JsonSaveCoordinator"/>, the intent protocol, the
    /// revision-bound choice loop, the crash recovery and the explicit
    /// arbitrary-path copy — is lane-neutral and lives in
    /// <see cref="DocumentSyncWorkflow"/> (T-W5.3-26), driven through
    /// this type's <see cref="DocumentSyncSurface"/> implementation so
    /// the legacy document editor can reuse it. This type keeps what the
    /// GTK lane owns: the <c>.opweavegraph</c> link and baseline fields
    /// and their durable persist, the graph's §H7 export/import, the
    /// asset-path and GUID identity of the intent record, the open-check
    /// scheduling and the modal prompt surface, plus the session state
    /// and test seams the workflow is handed per call.
    /// </para>
    /// <para>
    /// The prompt is an injected delegate: production passes the modal
    /// dialog of <see cref="GraphJsonSyncDialog.ShowConflictPrompt"/>; tests
    /// pass a scripted answer. A null prompt on the save path means the
    /// write is automatic — a conflict is refused outright (SG-17).
    /// Graph Toolkit's own Save (Ctrl+S,
    /// <see cref="GraphDatabase.SaveGraph"/>) writes only the
    /// <c>.opweavegraph</c> — the JSON is written by the explicit save
    /// paths here, never by a serialization callback.
    /// </para>
    /// </remarks>
    internal static partial class GraphJsonSync
    {
        // Remembered §H7.3 decisions, keyed by
        // "resolved P | presented revision R | output | baseline B": the
        // session memory a prompt-less (automatic) attempt consults —
        // a repeated background write with the same key applies the
        // remembered choice instead of staying refused; a changed file,
        // graph or path produces a different key (SPEC §H7 item 3's
        // revision memory). It never suppresses a dialog: the open
        // drain's duplicate suppression is its own one-reopen scope and
        // every explicit path asks anew.
        // The memory is retired per path by ForgetDecisions whenever an
        // applied action moves that path's sync state: a remembered
        // answer was made for a world that no longer exists, and a later
        // recurrence of the identical key — a fresh session may have
        // deserialized a baseline the pending-persist never carried — is
        // a new request that must prompt anew.
        private static readonly DocumentDecisionMemory s_remembered =
            new DocumentDecisionMemory();

        // Intent records already reported this session, keyed by record
        // identity — the record path and its content hash: an invalid or
        // unreadable record is left untouched, reported once and never
        // acted upon — the report must not repeat on every entry, but a
        // DIFFERENT invalid record at the same path is a new problem
        // worth its own report.
        private static readonly HashSet<string> s_warnedIntents =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        // Test-only fault injection for the restart recovery gate
        // (GraphJsonSyncRestartEntry): invoked inside PublishWithIntent
        // after the output bytes are published and before the graph's
        // baseline persist runs — the process dies there, leaving the
        // intent record and the published JSON for the next session's
        // recovery. Production callers leave it null.
        internal static Action<string>? PublishPersistFault { get; set; }

        // Test-only probe for the create-only race points (SPEC §0.6
        // SG-17): invoked after a locked evaluation found the target
        // absent and immediately before the create-only publication runs —
        // the window in which an uncoordinated writer can plant a file the
        // publication must refuse, never replace. Production leaves it
        // null.
        internal static Action<string>? AbsenceProbe { get; set; }

        // Test-only probe for the publish gap: on a create it is forwarded
        // to WorkflowDocumentFile.PublishCreate's beforeMove seam (after the
        // absence check and the temp write, immediately before the publish
        // move); on a bound replace it runs immediately before
        // WorkflowDocumentFile.PublishReplace's own re-read — so the raced write
        // lands before the publish's final byte comparison, which catches
        // it instead of overwriting it. Production leaves it null.
        internal static Action<string>? PublishProbe { get; set; }

        // Test-only fault injection for the baseline persist (SPEC §H7
        // item 3): invoked inside PersistGraph before the write and the
        // proof run — a fault throws and the persist reports unproven
        // with the real .opweavegraph untouched, exactly the
        // pending-persist state a store that never ran leaves. Unlike
        // PublishPersistFault it also covers the paths that persist
        // without a publish (the reconcile, the reload). Production
        // leaves it null.
        internal static Action<OpWeaveGraph>? PersistFault { get; set; }

        // Test-only probe for the intent re-read under the path lock
        // (intent-reread-under-lock): invoked inside the workflow's
        // pending-intent recovery while the target path's exclusion is
        // held, after each re-read and revalidation of the intent record —
        // the window in which an uncoordinated writer can replace the
        // record the clear must never act on from the stale snapshot. The
        // argument is the record's own path. Production callers leave it
        // null; tests reset it explicitly.
        internal static Action<string>? IntentRecordProbe { get; set; }

        /// <summary>
        /// Records <paramref name="jsonPath"/> and <paramref name="document"/>
        /// as the graph's last synced state (SPEC §H7.3): the stored hashes
        /// are the document's <c>CanonicalWorkflow</c> hash, the GUI-owned
        /// projection hash (canonical + layout) and the SHA-256 of the
        /// exact bytes the file held, and the document itself is serialized
        /// into the graph so the SG-17 save baseline — including the
        /// non-GUI-owned members — survives a session.
        /// <paramref name="syncedBytesHash"/> is the lowercase-hex SHA-256
        /// of the exact on-disk bytes the sync was made against; when null
        /// (a caller that syncs to a document rather than to observed
        /// bytes) the hash of the canonical write of the document stands
        /// in — the byte-exact idempotency signal only fires when the real
        /// bytes were recorded.
        /// </summary>
        /// <exception cref="ArgumentNullException">Any argument is null.</exception>
        internal static void MarkSynced(
            OpWeaveGraph graph,
            string jsonPath,
            WorkflowDocument document,
            string? syncedBytesHash = null)
        {
            if (graph is null)
            {
                throw new ArgumentNullException(nameof(graph));
            }
            if (jsonPath is null)
            {
                throw new ArgumentNullException(nameof(jsonPath));
            }
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            graph.jsonPath = jsonPath;
            graph.syncedWorkflowHash = document.Canonical.WorkflowHash;
            graph.syncedJson = WorkflowSerializer.Write(document);
            graph.syncedBytesHash = syncedBytesHash ??
                JsonSaveCoordinator.Sha256Hex(s_utf8.GetBytes(graph.syncedJson));
            graph.syncedGuiOwnedHash = WorkflowDocumentFile.GuiOwnedHash(document);
        }

        // The write coordination of every entry below: one coordinator per
        // operation, rooted at the current Unity project — relative
        // .opweave.json paths resolve under it.
        internal static JsonSaveCoordinator Coordinator() =>
            new JsonSaveCoordinator(ProjectRootPath());

        private static string ProjectRootPath() =>
            Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));

        // ── The lane this adapter drives (T-W5.3-26) ───────────────────

        // The DocumentSyncSurface the lane-neutral workflow drives for
        // this graph: every member binds one of this type's graph-owned
        // facts — the .opweavegraph link and baseline fields, the §H7
        // export/import, the durable persist, the asset-derived identity
        // and paths. A fresh surface per call is intentional: the members
        // read the graph live so nothing snapshots stale state.
        private sealed class GraphJsonSyncSurface : DocumentSyncSurface
        {
            private readonly OpWeaveGraph _graph;

            internal GraphJsonSyncSurface(OpWeaveGraph graph)
            {
                _graph = graph;
            }

            public string LinkedPath => _graph.jsonPath;

            public string? BaselineOwnedHash => BaselineGuiOwnedHash(_graph);

            public WorkflowDocument? BaselineDocument => ReadBaseline(_graph);

            public Result<WorkflowDocument> Export(
                WorkflowDocument nonOwnedSource) =>
                GraphJsonConverter.Export(_graph, nonOwnedSource);

            public void RebuildFromDocument(WorkflowDocument document) =>
                GraphJsonConverter.Import(_graph, document);

            public void RecordBaseline(
                string displayPath,
                WorkflowDocument document,
                string? syncedBytesHash)
            {
                // Publication/reload establishes a new baseline. Any pending
                // migration overlay was either published by this save or made
                // stale by the reload; neither case may keep transforming the
                // next export (T-W5.3-25).
                _graph.pendingMigrationJson = "";
                MarkSynced(_graph, displayPath, document, syncedBytesHash);
            }

            public bool PersistBaseline() => PersistGraph(_graph);

            public string? IdentityKey => AssetGuidOf(_graph);

            public string? SiblingPath => SiblingPathOf(_graph);

            public string? DefaultSeedPath => AssetPathOf(_graph);

            public string DisplayPath(string recordedPath, string? siblingPath) =>
                GraphJsonSync.DisplayPath(_graph, recordedPath, siblingPath);

            // The lane's diagnostic vocabulary (T-W5.3-26): the workflow
            // composes its refusal messages from these words, so every
            // user-visible string stays byte-identical to what this lane
            // emitted before the orchestration moved.
            public string LaneNoun => "graph";

            public string BackingAssetKind => ".opweavegraph asset";

            public string SaveActionText => "OpWeave > Save Graph JSON";
        }

        // The lane the workflow runs over for this graph: the surface
        // plus the session state and test seams this type owns — the
        // remembered §H7.3 decisions, the warned intent records and every
        // probe — handed in per call so the workflow itself holds no
        // mutable static state.
        private static DocumentSyncLane LaneFor(OpWeaveGraph graph)
        {
            return new DocumentSyncLane(
                new GraphJsonSyncSurface(graph),
                s_remembered,
                s_warnedIntents,
                w => UnityEngine.Debug.LogWarning(w))
            {
                AbsenceProbe = AbsenceProbe,
                PublishProbe = PublishProbe,
                PublishPersistFault = PublishPersistFault,
                IntentRecordProbe = IntentRecordProbe,
            };
        }

        // The adapter's outcome mapping: DocumentSyncOutcome is the
        // lane-neutral copy of GraphJsonSyncOutcome — the two enums carry
        // the same members at the same values (T-W5.3-26) — so the
        // numeric cast is the whole conversion.
        private static GraphJsonSyncResult Adapt(DocumentSyncResult result)
        {
            return new GraphJsonSyncResult(
                result.Check, (GraphJsonSyncOutcome)result.Outcome,
                result.PromptShown, result.Choice, result.SaveStatus);
        }

        /// <summary>
        /// The explicit GUI JSON save of SPEC §H7.3: writes the graph's
        /// JSON form to the recorded path under the SG-17 rules — an
        /// automatic write is refused while the file's GUI-owned projection
        /// diverged — and moves the sync baseline to the written document.
        /// A null <paramref name="prompt"/> means the write is automatic
        /// (an Agent write or autosave): a conflict is refused without
        /// asking. A non-null prompt is the explicit human surface that may
        /// resolve the conflict. A graph that was never synced records no
        /// path yet: the save adopts the sibling <c>.opweave.json</c> of
        /// its <c>.opweavegraph</c> asset — the §H7.3 initial link the
        /// workflow performs. The orchestration lives in
        /// <see cref="DocumentSyncWorkflow.Save"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="graph"/> is null.</exception>
        internal static GraphJsonSyncResult Save(
            OpWeaveGraph graph,
            Func<DocumentSyncCheck, DocumentSyncChoice>? prompt)
        {
            if (graph is null)
            {
                throw new ArgumentNullException(nameof(graph));
            }
            return Adapt(DocumentSyncWorkflow.Save(LaneFor(graph), prompt));
        }

        /// <summary>
        /// One publishing write's full protocol (SPEC §H7 item 3): write
        /// the intent record, publish the output, persist the graph's
        /// link and baseline, then clear the record. The caller holds
        /// <paramref name="resolvedPath"/>'s coordinator exclusion for the
        /// whole span — the record is written and cleared inside it.
        /// <paramref name="persist"/> moves the baseline and writes the
        /// graph asset; when it reports failure the intent is kept so the
        /// next run's recovery finishes the persist, and the publish
        /// reports <see cref="DocumentIntentPublishStatus.PersistPending"/> —
        /// the outcome is pending, never durable-and-done. The
        /// presentation-neutral protocol lives in
        /// <see cref="DocumentIntentPublisher"/>, driven by
        /// <see cref="DocumentSyncWorkflow.PublishWithIntent"/>.
        /// </summary>
        internal static DocumentIntentPublishResult PublishWithIntent(
            JsonSaveCoordinator coordinator,
            OpWeaveGraph graph,
            string resolvedPath,
            string kind,
            string baseHash,
            DocumentPreparedOutput output,
            Func<bool> persist)
        {
            return DocumentSyncWorkflow.PublishWithIntent(
                coordinator, LaneFor(graph), resolvedPath, kind, baseHash,
                output, persist);
        }

        // The notification state T-W5.3-08's unsynced-edit warnings keep
        // — cleared alongside the rest of the session state in
        // ClearSyncTestState. Unimplemented here, it compiles away.
        static partial void ClearNotifyTestState();

        // The open-check state T-W5.3-07's machinery keeps — the queue,
        // the dedupe set and the per-GUID instrumentation — cleared
        // alongside the rest of the session state in ClearSyncTestState.
        // Unimplemented here, it compiles away.
        static partial void ClearOpenTestState();

        // The notification seam T-W5.3-08's unsynced-edit warning
        // implements (SPEC §H7 item 3): invoked by the open-check drain
        // after every performed check with its resulting check.
        // Unimplemented here, it compiles away.
        static partial void AfterOpenCheck(
            string guid, OpWeaveGraph g, DocumentSyncCheck c);

        // The graph asset path the recorded link displays — the recorded
        // path when linked, the sibling when the recovery reconciled the
        // first link.
        private static string DisplayPath(
            OpWeaveGraph graph, string recordedPath, string? siblingPath)
        {
            if (recordedPath.Length != 0)
            {
                return recordedPath;
            }
            if (siblingPath is not null)
            {
                return siblingPath;
            }
            var assetPath = AssetPathOf(graph);
            return assetPath is not null
                ? Path.ChangeExtension(assetPath, "opweave.json")!
                : recordedPath;
        }

        // The GUI-owned projection hash the graph would emit over the
        // given non-owned source — the "X" of the unsynced-edits
        // comparison. Null when the graph cannot export at all (treated
        // as differing). The projection itself lives in
        // DocumentSyncWorkflow.
        private static string? ProjectedGuiHash(
            OpWeaveGraph graph, WorkflowDocument nonOwnedSource)
        {
            return DocumentSyncWorkflow.ProjectedGuiHash(
                new GraphJsonSyncSurface(graph), nonOwnedSource);
        }

        // The single isolation seam of T-W5.3-16 (research B-05): the
        // one internal reset entry point every mutable static the type
        // carries funnels through — the remembered §H7.3 decisions, the
        // warn-once and unsynced-notify sets, the queued and scheduled
        // open checks, the per-GUID instrumentation, the live-graph
        // registry, the installed open choice provider, every test-only
        // fault hook and the dirty-mark reflection cache — so a
        // domain-reload boundary and consecutive fixtures can never
        // observe a previous run's state. The clear runs under the same
        // single-threaded editor discipline every mutation of these
        // seams uses; the remembered-decision map additionally keeps
        // its own lock, which the clear honours. SyncSeamOccupancy is
        // the matching inspection surface, and the T-W5.3-16 test's
        // reflection census proves no static field escapes coverage.
        internal static void ClearSyncTestState()
        {
            s_remembered.Clear();
            s_warnedIntents.Clear();
            AbsenceProbe = null;
            PublishProbe = null;
            PublishPersistFault = null;
            PersistFault = null;
            IntentRecordProbe = null;
            GraphDirtyMark.Reset();
            ClearNotifyTestState();
            ClearOpenTestState();
        }

        // The inspectability half of the isolation contract (T-W5.3-16):
        // one occupancy count per mutable static seam the type carries —
        // a fixture asserts "populated" and "cleared" through this single
        // view instead of reaching into private state, and the census
        // keeps the table covering every seam the reset clears.
        internal static IReadOnlyDictionary<string, int> SyncSeamOccupancy()
        {
            var seams = new Dictionary<string, int>(StringComparer.Ordinal);
            seams["s_remembered"] = s_remembered.Count;
            seams["s_warnedIntents"] = s_warnedIntents.Count;
            seams["s_unsyncedNotified"] = s_unsyncedNotified.Count;
            seams["PublishPersistFault"] = PublishPersistFault is null ? 0 : 1;
            seams["AbsenceProbe"] = AbsenceProbe is null ? 0 : 1;
            seams["PublishProbe"] = PublishProbe is null ? 0 : 1;
            seams["PersistFault"] = PersistFault is null ? 0 : 1;
            seams["IntentRecordProbe"] = IntentRecordProbe is null ? 0 : 1;
            seams["GraphDirtyMark"] = GraphDirtyMark.Resolved ? 1 : 0;
            seams["s_scheduledOpens"] = s_scheduledOpens.Count;
            seams["s_live"] = s_live.Count;
            seams["s_pendingOpenChecks"] = s_pendingOpenChecks.Count;
            seams["OpenCheckRequests"] = OpenCheckRequests.Count;
            seams["OpenChecksPerformed"] = OpenChecksPerformed.Count;
            seams["OpenDialogsShown"] = OpenDialogsShown.Count;
            seams["OpenEnableCount"] = OpenEnableCount.Count;
            seams["OpenChecksDropped"] = OpenChecksDropped.Count;
            seams["OpenCheckDropReason"] = OpenCheckDropReason.Count;
            seams["s_openChoiceProvider"] = s_openChoiceProvider is null ? 0 : 1;
            return seams;
        }

        private static string? SiblingPathOf(OpWeaveGraph graph)
        {
            var assetPath = AssetPathOf(graph);
            return assetPath is not null
                ? Path.ChangeExtension(assetPath, "opweave.json")
                : null;
        }

        private static string? AssetPathOf(OpWeaveGraph graph)
        {
            try
            {
                var assetPath = GraphDatabase.GetGraphAssetPath(graph);
                return string.IsNullOrEmpty(assetPath) ? null : assetPath;
            }
            catch (Exception e) when (e is InvalidOperationException || e is ArgumentException)
            {
                return null;
            }
        }

        private static string? AssetGuidOf(OpWeaveGraph graph)
        {
            var assetPath = AssetPathOf(graph);
            if (assetPath is null)
            {
                return null;
            }
            var guid = AssetDatabase.AssetPathToGUID(assetPath);
            return string.IsNullOrEmpty(guid) ? null : guid;
        }

        // The persisted baseline write every applied action performs:
        // MarkSynced already moved the in-memory fields; the graph asset
        // write makes them durable. GraphDatabase.SaveGraph writes only
        // when the graph's backing object carries the toolkit's dirty
        // flag — the flag real model mutations set through the public
        // graph APIs — so a baseline-only move on a model-clean graph
        // legitimately produces no write without the mark. No public
        // member marks it (a Graph is not a UnityEngine.Object —
        // EditorUtility.SetDirty and AssetDatabase.SaveAssetIfDirty do
        // not apply), so the persist reaches the model's own dirty
        // entry point through the same bounded reflection
        // GraphLiveValidation.ToolkitPass uses for its windowless pass;
        // a miss marks nothing and the save simply no-ops. The result
        // is proved, not assumed: the persisted .opweavegraph must
        // carry the graph's current link and baseline. A false return
        // keeps the publish's intent record as the pending-persist
        // state (SPEC §H7 item 3): the next entry's recovery finishes
        // the persist — no new store, no model mutation, no forced
        // write.
        private static bool PersistGraph(OpWeaveGraph graph)
        {
            try
            {
                PersistFault?.Invoke(graph);
                GraphDirtyMark.Mark(graph);
                GraphDatabase.SaveGraph(graph);
                var assetPath = AssetPathOf(graph);
                return assetPath is not null &&
                    PersistedFileCarriesSyncState(assetPath, graph);
            }
            catch (Exception)
            {
                // A graph that cannot be persisted now keeps its in-memory
                // baseline; the pending intent — when one was written —
                // covers the persist for the next entry's recovery.
                return false;
            }
        }

        // The toolkit dirty flag GraphDatabase.SaveGraph gates the
        // write on: internal GraphModel.SetGraphObjectDirty marks the
        // internal GraphObject the save serializes, and the model
        // hangs off the public graph's m_Implementation field — the
        // same members ToolkitPass resolves for ProcessGraph. The
        // flag's entry point (or, if the member moved, the GraphObject
        // property and its Dirty setter) is resolved once; when the
        // internals are not where the current toolkit keeps them,
        // nothing is marked and the pending-persist proof decides.
        private static class GraphDirtyMark
        {
            private const BindingFlags InstanceFlags =
                BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic;

            private static FieldInfo? s_implementation;
            private static MethodInfo? s_setGraphObjectDirty;
            private static PropertyInfo? s_graphObject;
            private static PropertyInfo? s_dirty;
            private static bool s_resolved;

            internal static void Mark(OpWeaveGraph graph)
            {
                try
                {
                    var model = ModelOf(graph);
                    if (model is null)
                    {
                        return;
                    }
                    if (!s_resolved)
                    {
                        s_resolved = true;
                        var modelType = model.GetType();
                        s_setGraphObjectDirty = modelType.GetMethod(
                            "SetGraphObjectDirty", InstanceFlags);
                        s_graphObject = modelType.GetProperty(
                            "GraphObject", InstanceFlags);
                        s_dirty = s_graphObject?.PropertyType.GetProperty(
                            "Dirty", InstanceFlags);
                    }
                    if (s_setGraphObjectDirty is not null)
                    {
                        s_setGraphObjectDirty.Invoke(model, null);
                    }
                    else if (s_dirty is not null &&
                        s_graphObject!.GetValue(model) is { } graphObject)
                    {
                        s_dirty.SetValue(graphObject, true);
                    }
                }
                catch (Exception)
                {
                    // A failed mark leaves the persist unwritten — the
                    // file proof keeps the pending intent standing.
                }
            }

            // The occupancy read SyncSeamOccupancy performs: a private
            // member's accessibility domain is its own type's program
            // text, so the containing GraphJsonSync cannot reach
            // s_resolved directly — the read is exposed on the nested
            // class itself, internal so nothing outside GraphJsonSync
            // gains a new surface.
            internal static bool Resolved => s_resolved;

            // The resolved-once cache is one of the type's static seams
            // (T-W5.3-16): the shared reset clears it so a later run
            // re-resolves rather than inheriting a previous run's world.
            internal static void Reset()
            {
                s_implementation = null;
                s_setGraphObjectDirty = null;
                s_graphObject = null;
                s_dirty = null;
                s_resolved = false;
            }

            private static object? ModelOf(OpWeaveGraph graph)
            {
                s_implementation ??= FindImplementation(graph.GetType());
                return s_implementation?.GetValue(graph);
            }

            // The graph model lives in the toolkit base types'
            // m_Implementation field — walk the hierarchy for it, the
            // same walk ToolkitPass makes.
            private static FieldInfo? FindImplementation(Type type)
            {
                for (var t = type; t is not null; t = t.BaseType)
                {
                    var field = t.GetField("m_Implementation", InstanceFlags);
                    if (field is not null)
                    {
                        return field;
                    }
                }
                return null;
            }
        }

        // The proof the persisted .opweavegraph carries the graph's
        // current link and baseline — the same read the reopen tests'
        // (6b') assertion performs: the serialized asset is text, so the
        // file carries the baseline exactly when the current
        // syncedBytesHash appears in it, and the link when the current
        // jsonPath does — verbatim, in the serializer's
        // backslash-escaped form or in the forward-slash-normalized
        // form. An empty link or an unrecorded baseline cannot be proved
        // from the text and fails closed. Reading the file never
        // touches the live instance.
        private static bool PersistedFileCarriesSyncState(
            string assetPath, OpWeaveGraph graph)
        {
            if (graph.jsonPath.Length == 0 || graph.syncedBytesHash.Length == 0)
            {
                return false;
            }
            string text;
            try
            {
                text = File.ReadAllText(assetPath);
            }
            catch (Exception e) when (e is IOException ||
                e is UnauthorizedAccessException || e is NotSupportedException ||
                e is ArgumentException || e is System.Security.SecurityException)
            {
                return false;
            }
            return text.Contains(graph.syncedBytesHash) &&
                (text.Contains(graph.jsonPath) ||
                    text.Contains(graph.jsonPath.Replace("\\", "\\\\")) ||
                    text.Contains(graph.jsonPath.Replace("\\", "/")));
        }

        // The baseline the graph's sync state records: the stored
        // GUI-owned projection hash, or — for assets synced before the
        // revision fields existed — the projection of the serialized
        // synced document. Null when no baseline exists at all.
        private static string? BaselineGuiOwnedHash(OpWeaveGraph graph)
        {
            if (graph.syncedGuiOwnedHash.Length != 0)
            {
                return graph.syncedGuiOwnedHash;
            }
            var baseline = ReadBaseline(graph);
            return baseline is null ? null : WorkflowDocumentFile.GuiOwnedHash(baseline);
        }

        private static WorkflowDocument? ReadBaseline(OpWeaveGraph graph)
        {
            if (graph.syncedJson.Length == 0)
            {
                return null;
            }
            var read = WorkflowSerializer.Read(graph.syncedJson);
            return read.Ok ? read.Value : null;
        }

        // ── SPEC §H7 item 3 (T-W5.3-22): explicit arbitrary-path copy ──
        //
        // The import/export entry points delegate to
        // DocumentSyncWorkflow's lane-neutral copy lane: the surface
        // supplies the §H7 export as document producer, the baseline or
        // asset seed as the copy's non-owned source and the refusal of
        // the graph's own linked path.

        /// <summary>
        /// Imports the workflow document at the human-selected
        /// <paramref name="path"/> into <paramref name="graph"/> as a
        /// one-shot copy: the file is read and validated through the §A3
        /// reader before anything mutates, the rebuild runs as the single
        /// <see cref="GraphJsonConverter"/> import, and the graph's link
        /// and sync baseline stay exactly where they were — the imported
        /// path never becomes a sync target, so the copy simply leaves
        /// the graph diverged from its linked state. A missing,
        /// unreadable or unparseable file is refused fail-closed with the
        /// read's diagnostics; no graph mutation and no file write happen
        /// on any refusal.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static GraphJsonSyncResult ImportJsonFrom(
            OpWeaveGraph graph, string path)
        {
            if (graph is null)
            {
                throw new ArgumentNullException(nameof(graph));
            }
            if (path is null)
            {
                throw new ArgumentNullException(nameof(path));
            }
            return Adapt(DocumentSyncWorkflow.ImportJsonFrom(
                LaneFor(graph), path));
        }

        /// <summary>
        /// Exports <paramref name="graph"/>'s §H7 document form to the
        /// human-selected <paramref name="path"/> as a one-shot copy: the
        /// output is built once from the graph over its own baseline — or
        /// the asset-name seed of the first-link rule when the graph
        /// never synced — then published under the explicit-copy rules:
        /// create-only when the target is absent, an explicit
        /// <paramref name="confirm"/> overwrite bound to the presented
        /// byte revision when it parses, a terminal refusal when it does
        /// not, and an idempotent reconcile when it already holds the
        /// output bytes. The link and sync baseline are never touched and
        /// no intent record is written: the copy carries the graph's
        /// document identity only. A path resolving to the graph's own
        /// linked JSON is refused — that target belongs to the canonical
        /// save, which alone may move the baseline. An unbuildable export
        /// (carried content that cannot re-emit unambiguously) is refused
        /// before any target read.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static GraphJsonSyncResult ExportJsonTo(
            OpWeaveGraph graph,
            string path,
            Func<DocumentSyncCheck, DocumentSyncChoice>? confirm)
        {
            if (graph is null)
            {
                throw new ArgumentNullException(nameof(graph));
            }
            if (path is null)
            {
                throw new ArgumentNullException(nameof(path));
            }
            return Adapt(DocumentSyncWorkflow.ExportJsonTo(
                LaneFor(graph), path, confirm));
        }
    }
}
