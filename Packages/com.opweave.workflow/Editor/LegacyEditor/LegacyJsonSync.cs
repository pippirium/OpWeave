#nullable enable

// T-W5.1-04 [Edit] production: the legacy (6000.0) document lane's thin
// adapter over DocumentSyncWorkflow (SPEC §H9, §H7 item 3, §0.6 SG-17).
// Mirrors the Graph Toolkit lane's GraphJsonSync: every write's
// coordination, intent protocol, revision-bound choice loop, crash
// recovery and explicit arbitrary-path copy live in the lane-neutral
// workflow; this type owns only what the lane itself owns — the
// remembered §H7.3 decisions and warned intent records, the unsynced-edits
// notify dedupe, the prompt/file-picker test seams and the probe
// plumbing the lane hands the workflow per call. No second copy of any
// choice loop, decision memory, intent, hash or merge logic exists here.

using System;
using System.Collections.Generic;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.UnityAdapter;

namespace OpWeave.LegacyEditor
{
    internal static class LegacyJsonSync
    {
        // Remembered §H7.3 decisions, keyed by
        // "resolved P | presented revision R | output | baseline B" — the
        // session memory a prompt-less (automatic) attempt consults;
        // retired per path whenever an applied action moves that path's
        // sync state.
        private static readonly DocumentDecisionMemory s_remembered =
            new DocumentDecisionMemory();

        // Intent records already reported this session, keyed by record
        // identity — an invalid record is reported once and never acted
        // upon; a DIFFERENT invalid record at the same path is a new
        // problem worth its own report.
        private static readonly HashSet<string> s_warnedIntents =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The unsynced-edits warnings already emitted, keyed by
        // "identity | export projection hash": the verified open event
        // notifies exactly once per divergence shape (SPEC §H7 item 3).
        private static readonly HashSet<string> s_unsyncedNotified =
            new HashSet<string>(StringComparer.Ordinal);

        // Test-only probe for the create-only race points (SPEC §0.6
        // SG-17): forwarded to the lane's AbsenceProbe.
        internal static Action<string>? AbsenceProbe { get; set; }

        // Test-only probe for the publish gap: forwarded to the lane's
        // PublishProbe.
        internal static Action<string>? PublishProbe { get; set; }

        // Test-only fault injection for the restart recovery gate:
        // forwarded to the lane's PublishPersistFault.
        internal static Action<string>? PublishPersistFault { get; set; }

        // Test-only probe for the intent re-read under the path lock:
        // forwarded to the lane's IntentRecordProbe.
        internal static Action<string>? IntentRecordProbe { get; set; }

        /// <summary>
        /// The conflict prompt the save/open paths ask, or null for the
        /// production default — <see cref="LegacySyncDialog.ShowConflictPrompt"/>.
        /// Tests install a scripted answer and restore null afterwards.
        /// </summary>
        internal static Func<DocumentSyncCheck, DocumentSyncChoice>? ConflictChoiceProvider
        {
            get;
            set;
        }

        /// <summary>
        /// The export-overwrite confirmation's answer, or null for the
        /// production default — <see cref="LegacySyncDialog.ShowExportConfirm"/>.
        /// </summary>
        internal static Func<DocumentSyncCheck, DocumentSyncChoice>? ExportChoiceProvider
        {
            get;
            set;
        }

        internal static Func<DocumentSyncCheck, DocumentSyncChoice> ConflictPrompt =>
            ConflictChoiceProvider ?? LegacySyncDialog.ShowConflictPrompt;

        internal static Func<DocumentSyncCheck, DocumentSyncChoice> ExportConfirm =>
            ExportChoiceProvider ?? LegacySyncDialog.ShowExportConfirm;

        // The production binding held as ONE delegate instance: the seam
        // below is initialized, reset and occupancy-checked through this
        // field — a method-group conversion at each site would build a
        // fresh delegate that ReferenceEquals never sees as the default.
        private static readonly Func<RegistrySnapshot?> s_defaultRegistrySnapshot =
            DefaultRegistrySnapshot;

        // The published registry snapshot the projection resolves node
        // descriptors through — the same atomic publication point the
        // Graph Toolkit lane reads (SPEC §C3 step 8). The provider is the
        // lane's snapshot seam: production reads the shared publication;
        // tests substitute an in-memory snapshot and restore the default
        // via ClearSyncTestState.
        internal static Func<RegistrySnapshot?> RegistrySnapshotSource =
            s_defaultRegistrySnapshot;

        internal static RegistrySnapshot? RegistrySnapshot =>
            RegistrySnapshotSource();

        private static RegistrySnapshot? DefaultRegistrySnapshot() =>
            RegistryPublication.Shared.Snapshot;

        // The lane the workflow runs over for this surface: the surface
        // plus the session state and test seams this type owns — handed
        // in per call so the workflow itself holds no mutable static
        // state.
        private static DocumentSyncLane LaneFor(DocumentSyncSurface surface)
        {
            return new DocumentSyncLane(
                surface,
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

        /// <summary>
        /// The explicit document JSON save of SPEC §H7.3 — the
        /// orchestration lives in <see cref="DocumentSyncWorkflow.Save"/>.
        /// A null prompt is an automatic write: a conflict is refused
        /// without asking.
        /// </summary>
        internal static DocumentSyncResult Save(
            DocumentSyncSurface surface,
            Func<DocumentSyncCheck, DocumentSyncChoice>? prompt) =>
            DocumentSyncWorkflow.Save(LaneFor(surface), prompt);

        /// <summary>
        /// The open-time resolution of SPEC §H7.3 — intent recovery
        /// first, then the divergence choice loop — delegated to
        /// <see cref="DocumentSyncWorkflow.ResolveOnOpen"/>.
        /// </summary>
        internal static DocumentSyncResult ResolveOnOpen(
            DocumentSyncSurface surface,
            Func<DocumentSyncCheck, DocumentSyncChoice> prompt,
            Dictionary<string, DocumentSyncChoice>? rememberedPrompts) =>
            DocumentSyncWorkflow.ResolveOnOpen(
                LaneFor(surface), prompt, rememberedPrompts);

        /// <summary>
        /// The open evaluation without prompting — the state a focus
        /// check classifies first.
        /// </summary>
        internal static DocumentSyncCheck CheckOnOpen(DocumentSyncSurface surface) =>
            DocumentSyncWorkflow.CheckOnOpen(LaneFor(surface));

        /// <summary>
        /// The explicit arbitrary-path import (SPEC §H7 item 3): the
        /// selected file's document is validated and rebuilt into the
        /// lane as a one-shot copy — link and sync baseline untouched.
        /// </summary>
        internal static DocumentSyncResult ImportJsonFrom(
            DocumentSyncSurface surface, string path)
        {
            // The shared workflow's RebuildFromDocument mutation is also
            // used by sync-driven reloads. Mark only this explicit import
            // so the legacy window records it as the admitted document
            // replacement edit of SPEC §H9 仕様 12; reloads remain sync
            // operations outside the undo contract.
            var legacyWindow = surface as LegacyWorkflowWindow;
            legacyWindow?.BeginImportDocumentReplacement();
            try
            {
                return DocumentSyncWorkflow.ImportJsonFrom(LaneFor(surface), path);
            }
            finally
            {
                legacyWindow?.EndImportDocumentReplacement();
            }
        }

        /// <summary>
        /// The explicit arbitrary-path export (SPEC §H7 item 3): the
        /// document's form is published at the selected path under the
        /// explicit-copy rules — link and sync baseline untouched.
        /// </summary>
        internal static DocumentSyncResult ExportJsonTo(
            DocumentSyncSurface surface,
            string path,
            Func<DocumentSyncCheck, DocumentSyncChoice>? confirm) =>
            DocumentSyncWorkflow.ExportJsonTo(LaneFor(surface), path, confirm);

        /// <summary>
        /// The GUI-owned projection hash the lane would emit over the
        /// given non-owned source — the "X" of the unsynced-edits
        /// comparison.
        /// </summary>
        internal static string? ProjectedGuiHash(
            DocumentSyncSurface surface, WorkflowDocument nonOwnedSource) =>
            DocumentSyncWorkflow.ProjectedGuiHash(surface, nonOwnedSource);

        // The unsynced-edits test of SPEC §H7 item 3's verified events:
        // the file still holds exactly the recorded revision (nothing
        // external moved it) and the document's own GUI-owned export no
        // longer matches the baseline — the JSON is behind the document.
        // Returns the projection-hash dedupe key, null for every other
        // state.
        internal static string? UnsyncedExportHash(LegacyWorkflowWindow window)
        {
            if (window.BaselineBytesHash.Length == 0)
            {
                return null;
            }
            var coordinator = DocumentSyncWorkflow.Coordinator();
            var owned = coordinator.ResolveOwnedPath(window.LinkedPath);
            if (owned.Status != PathResolveStatus.Resolved)
            {
                return null;
            }
            var disk = WorkflowDocumentFile.Read(owned.ResolvedPath!);
            var diskDoc = disk.ParsedDocument;
            if (diskDoc is null || disk.BytesHash is null ||
                !string.Equals(
                    disk.BytesHash, window.BaselineBytesHash,
                    StringComparison.Ordinal))
            {
                return null;
            }
            var baselineHash = window.BaselineOwnedHash;
            if (baselineHash is null)
            {
                return null;
            }
            var projected = ProjectedGuiHash(window, diskDoc);
            return projected is not null &&
                !string.Equals(projected, baselineHash, StringComparison.Ordinal)
                ? projected
                : null;
        }

        // The verified-open notification (SPEC §H7 item 3): an InSync
        // check with a diverged export emits exactly one warning per
        // (identity, export hash) naming the explicit save — never a
        // write.
        internal static void AfterOpenCheck(
            LegacyWorkflowWindow window, DocumentSyncCheck check)
        {
            if (check.State != DocumentSyncState.InSync)
            {
                return;
            }
            var key = UnsyncedExportHash(window);
            if (key is not null &&
                s_unsyncedNotified.Add(
                    (window.IdentityKey ?? window.LinkedPath) + "|" + key))
            {
                UnityEngine.Debug.LogWarning(
                    "The workflow document at " + window.LinkedPath +
                    " has unsaved changes — the JSON is behind the " +
                    "document. Use the window's Save command to write it.");
            }
        }

        // The lane's single isolation seam (T-W5.3-16 pattern): every
        // mutable static this type carries funnels through one reset so a
        // domain-reload boundary and consecutive fixtures can never
        // observe a previous run's state.
        internal static void ClearSyncTestState()
        {
            s_remembered.Clear();
            s_warnedIntents.Clear();
            s_unsyncedNotified.Clear();
            AbsenceProbe = null;
            PublishProbe = null;
            PublishPersistFault = null;
            IntentRecordProbe = null;
            ConflictChoiceProvider = null;
            ExportChoiceProvider = null;
            RegistrySnapshotSource = s_defaultRegistrySnapshot;
        }

        // The inspectability half of the isolation contract: one
        // occupancy count per mutable static seam the type carries.
        internal static IReadOnlyDictionary<string, int> SyncSeamOccupancy()
        {
            return new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["s_remembered"] = s_remembered.Count,
                ["s_warnedIntents"] = s_warnedIntents.Count,
                ["s_unsyncedNotified"] = s_unsyncedNotified.Count,
                ["AbsenceProbe"] = AbsenceProbe is null ? 0 : 1,
                ["PublishProbe"] = PublishProbe is null ? 0 : 1,
                ["PublishPersistFault"] = PublishPersistFault is null ? 0 : 1,
                ["IntentRecordProbe"] = IntentRecordProbe is null ? 0 : 1,
                ["ConflictChoiceProvider"] = ConflictChoiceProvider is null ? 0 : 1,
                ["ExportChoiceProvider"] = ExportChoiceProvider is null ? 0 : 1,
                ["RegistrySnapshotSource"] =
                    ReferenceEquals(RegistrySnapshotSource, s_defaultRegistrySnapshot)
                        ? 0 : 1,
            };
        }
    }
}
