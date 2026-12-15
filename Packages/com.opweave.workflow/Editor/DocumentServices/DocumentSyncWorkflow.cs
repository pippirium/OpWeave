#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The lane-neutral JSON source-of-truth sync orchestration of SPEC
    /// §H7 item 3 (T-W5.3-26): the explicit save, the revision-bound
    /// choice loop, the intent publication and crash recovery, the
    /// decision memory and the explicit arbitrary-path import/export —
    /// the code T-W5.3-17 left inside the Graph Toolkit adapter, moved
    /// here so every editor lane (the Graph Toolkit GUI today, the
    /// 6000.0.67f1 document-native legacy editor of §H9) drives one
    /// shared implementation through its own <see cref="DocumentSyncSurface"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every OpWeave-controlled write to a <c>.opweave.json</c> funnels
    /// through the <see cref="JsonSaveCoordinator"/>: the path resolves
    /// inside the project (junctions and reparse points included), the
    /// per-path OS exclusion serializes all writers across processes, a
    /// publishing write carries an intent record
    /// (intent → publish → persist → clear), a create is always
    /// create-only, and a replace is bound to the exact disk revision it
    /// consented to — the final byte comparison immediately before the
    /// atomic same-directory replace.
    /// </para>
    /// <para>
    /// A lane that was never synced establishes the link on its first
    /// save: <see cref="Save"/> adopts the surface's sibling
    /// <c>.opweave.json</c> as the source of truth — creating it from
    /// the lane's export when absent, linking through the §H7.3 choice
    /// when it already holds a document — and the surface's
    /// <see cref="DocumentSyncSurface.RecordBaseline"/> records the path
    /// and baseline in the lane's own durable state.
    /// </para>
    /// <para>
    /// The prompt is an injected delegate: the lane passes its modal
    /// surface (the Graph Toolkit lane passes
    /// <c>GraphJsonSyncDialog.ShowConflictPrompt</c>); tests pass a
    /// scripted answer. A null prompt on the save path means the write is
    /// automatic — a conflict is refused outright (SG-17).
    /// </para>
    /// <para>
    /// The workflow holds no mutable static state. The remembered §H7.3
    /// decisions, the warned-intent records and every test-only seam
    /// stay owned by the lane and arrive on <see cref="DocumentSyncLane"/>:
    /// a lane resets exactly its own state, and a second lane's session
    /// can never observe the first's memory.
    /// </para>
    /// </remarks>
    internal static class DocumentSyncWorkflow
    {
        // The write coordination of every entry below: one coordinator per
        // operation, rooted at the current Unity project — relative
        // .opweave.json paths resolve under it.
        internal static JsonSaveCoordinator Coordinator() =>
            new JsonSaveCoordinator(ProjectRootPath());

        private static string ProjectRootPath() =>
            Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));

        /// <summary>
        /// The explicit lane JSON save of SPEC §H7.3: writes the lane's
        /// JSON form to the recorded path under the SG-17 rules — an
        /// automatic write is refused while the file's GUI-owned projection
        /// diverged — and moves the sync baseline to the written document.
        /// A null <paramref name="prompt"/> means the write is automatic
        /// (an Agent write or autosave): a conflict is refused without
        /// asking. A non-null prompt is the explicit human surface that may
        /// resolve the conflict. A lane that was never synced records no
        /// path yet: the save adopts the sibling <c>.opweave.json</c> of
        /// its backing asset — the §H7.3 initial link of
        /// <see cref="SaveNewLink"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="lane"/> is null.</exception>
        internal static DocumentSyncResult Save(
            DocumentSyncLane lane,
            Func<DocumentSyncCheck, DocumentSyncChoice>? prompt)
        {
            if (lane is null)
            {
                throw new ArgumentNullException(nameof(lane));
            }
            var coordinator = Coordinator();
            var path = lane.Surface.LinkedPath;
            var guid = lane.Surface.IdentityKey;
            if (path.Length == 0)
            {
                return SaveNewLink(coordinator, lane, guid, prompt);
            }

            var sibling = lane.Surface.SiblingPath;
            var recovered = TryRecoverIntent(
                coordinator, lane, guid, path, sibling, prompt,
                out var handled);
            if (recovered is not null)
            {
                return recovered;
            }
            if (!handled)
            {
                var held = GuardHeldIntent(coordinator, lane, guid);
                if (held is not null)
                {
                    return held;
                }
            }

            var baseline = lane.Surface.BaselineDocument;
            if (baseline is null)
            {
                // Without the synced document the required re-check of the
                // on-disk hash cannot run — fail closed rather than guess
                // (SPEC §0.6 SG-17).
                return new DocumentSyncResult(
                    SyncStateOfOpen(lane), DocumentSyncOutcome.BaselineUnavailable,
                    false, DocumentSyncChoice.Cancel, null);
            }

            var owned = coordinator.ResolveOwnedPath(path);
            if (owned.Status != PathResolveStatus.Resolved)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null, owned.ErrorMessage),
                    DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel, null);
            }
            var resolved = owned.ResolvedPath!;
            var acquired = coordinator.TryAcquire(resolved);
            if (acquired.Status != AcquireStatus.Acquired)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        acquired.Status == AcquireStatus.Busy
                            ? "the JSON file is being written by another OpWeave process"
                            : acquired.ErrorMessage),
                    DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel, null);
            }
            DocumentSaveEvaluation? eval;
            using (acquired.Lock)
            {
                eval = EvaluateForSave(lane, resolved, baseline);
                if (eval.Action == DocumentSaveAction.Merge)
                {
                    return MergeLocked(
                        coordinator, lane, resolved, path, eval, promptShown: false);
                }
            }
            // Below the lock: the bound executors and the prompt loop
            // re-acquire the path's exclusion themselves.
            if (eval.Action == DocumentSaveAction.Refused)
            {
                // A terminal refusal — unparseable JSON is never
                // overwritten, even with consent (SPEC §0.6 SG-17).
                return new DocumentSyncResult(
                    eval.Check!, DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, eval.SaveStatus);
            }
            if (prompt is null)
            {
                // An automatic save has no dialog: a decision remembered
                // for this exact (P, B, output, R) request applies, bound
                // to the presented revision; anything else stays refused.
                var remembered = TryRememberedDecision(
                    coordinator, lane, resolved, path, eval.Check!,
                    DecisionCarrier(
                        eval.Check!, baseline, ChoiceContext.SaveLinked, null),
                    baseline, null);
                return remembered ?? new DocumentSyncResult(
                    eval.Check!, DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, eval.SaveStatus);
            }
            return RunChoiceLoop(
                coordinator, lane, prompt, eval.Check,
                ChoiceContext.SaveLinked, resolved, path, baseline);
        }

        // The locked evaluation of the save target (SPEC §0.6 SG-17):
        // invalid JSON is a terminal refusal; a missing file or a diverged
        // GUI-owned projection is a conflict; an equal projection merges —
        // unless the export itself refuses to re-emit carried items, which
        // is the UnemittableDocument conflict only a human overwrite
        // resolves. The presentation-neutral evaluation lives in
        // DocumentSyncEvaluation; the lane supplies the baseline hash and
        // the §H7 export as the document producer.
        private static DocumentSaveEvaluation EvaluateForSave(
            DocumentSyncLane lane,
            string resolvedPath,
            WorkflowDocument baseline)
        {
            return DocumentSyncEvaluation.EvaluateForSave(
                WorkflowDocumentFile.Read(resolvedPath),
                lane.Surface.BaselineOwnedHash,
                (nonOwnedSource, carryText) =>
                    BuildPrepared(lane, nonOwnedSource, carryText));
        }

        // The merged write of an in-projection file (SPEC §0.6 SG-17): an
        // already-applied output reconciles without a write or mtime
        // change; otherwise the merge publishes through the intent
        // protocol bound to the disk's current revision — a publish the
        // final byte comparison finds raced is a new conflict, never an
        // overwrite.
        private static DocumentSyncResult MergeLocked(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string resolvedPath,
            string displayPath,
            DocumentSaveEvaluation eval,
            bool promptShown)
        {
            var disk = eval.Disk!;
            var output = eval.Output!;
            if (string.Equals(
                disk.BytesHash,
                JsonSaveCoordinator.Sha256Hex(output.Output.Bytes),
                StringComparison.Ordinal))
            {
                lane.Surface.RecordBaseline(
                    displayPath, disk.ParsedDocument!, disk.BytesHash);
                var persisted = lane.Surface.PersistBaseline();
                ForgetDecisions(lane, resolvedPath);
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.InSync, disk.ParsedDocument,
                        disk.Document?.Diagnostics, null, disk.BytesHash),
                    persisted
                        ? DocumentSyncOutcome.Saved
                        : DocumentSyncOutcome.PersistPending,
                    promptShown, DocumentSyncChoice.Cancel,
                    DocumentSaveStatus.Saved);
            }
            var published = PublishWithIntent(
                coordinator, lane, resolvedPath,
                JsonSaveCoordinator.IntentKindUpdate, disk.BytesHash!, output,
                () =>
                {
                    lane.Surface.RecordBaseline(displayPath, output.Document,
                        JsonSaveCoordinator.Sha256Hex(output.Output.Bytes));
                    return lane.Surface.PersistBaseline();
                });
            if (published.Status == DocumentIntentPublishStatus.Published)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.InSync, output.Document, null, null,
                        JsonSaveCoordinator.Sha256Hex(output.Output.Bytes)),
                    DocumentSyncOutcome.Saved, promptShown, DocumentSyncChoice.Cancel,
                    DocumentSaveStatus.Saved);
            }
            if (published.Status == DocumentIntentPublishStatus.PersistPending)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.InSync, output.Document, null, null,
                        JsonSaveCoordinator.Sha256Hex(output.Output.Bytes)),
                    DocumentSyncOutcome.PersistPending, promptShown,
                    DocumentSyncChoice.Cancel, DocumentSaveStatus.Saved);
            }
            if (published.Status == DocumentIntentPublishStatus.Changed)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.ExternalModification,
                        published.Current is { } current ? current.ParsedDocument : null,
                        published.Current?.Document?.Diagnostics, null,
                        published.Current?.BytesHash, published.Current?.Text),
                    DocumentSyncOutcome.Refused, promptShown, DocumentSyncChoice.Cancel,
                    DocumentSaveStatus.ExternalModification);
            }
            return new DocumentSyncResult(
                new DocumentSyncCheck(
                    DocumentSyncState.IoError, null, null, published.ErrorMessage),
                DocumentSyncOutcome.Refused, promptShown, DocumentSyncChoice.Cancel,
                DocumentSaveStatus.IoError);
        }

        // The SPEC §H7.3 initial link: a lane that was never synced has no
        // recorded JSON path, so the save adopts the sibling
        // .opweave.json of its backing asset as the source of truth.
        // A lane not backed by an asset yet has no path to adopt and stays
        // unlinked. A file the adopted path already holds is the JSON
        // source of truth — the lane links to it only through the §H7.3
        // choice (reload rebuilds the lane from it, an explicit overwrite
        // writes the lane over it — a revision-bound update, never a
        // create); an automatic save refuses because neither rebasing the
        // lane nor overwriting the file may happen silently (SPEC §0.6
        // SG-17).
        private static DocumentSyncResult SaveNewLink(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string? guid,
            Func<DocumentSyncCheck, DocumentSyncChoice>? prompt)
        {
            var assetPath = lane.Surface.DefaultSeedPath;
            if (assetPath is null || lane.Surface.SiblingPath is not { } path)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(DocumentSyncState.Unlinked, null, null, null),
                    DocumentSyncOutcome.NoAction, false, DocumentSyncChoice.Cancel, null);
            }

            var recovered = TryRecoverIntent(
                coordinator, lane, guid, "", path, prompt,
                out var handled);
            if (recovered is not null)
            {
                return recovered;
            }
            if (!handled)
            {
                var held = GuardHeldIntent(coordinator, lane, guid);
                if (held is not null)
                {
                    return held;
                }
            }

            var owned = coordinator.ResolveOwnedPath(path);
            if (owned.Status != PathResolveStatus.Resolved)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null, owned.ErrorMessage),
                    DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel, null);
            }
            var resolved = owned.ResolvedPath!;
            var acquired = coordinator.TryAcquire(resolved);
            if (acquired.Status != AcquireStatus.Acquired)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        acquired.Status == AcquireStatus.Busy
                            ? "the JSON file is being written by another OpWeave process"
                            : acquired.ErrorMessage),
                    DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel, null);
            }
            DocumentSyncCheck? conflict = null;
            using (acquired.Lock)
            {
                var disk = WorkflowDocumentFile.Read(resolved);
                if (disk.ErrorMessage is not null)
                {
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null, disk.ErrorMessage),
                        DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel, null);
                }
                var diskDoc = disk.ParsedDocument;
                if (disk.Exists && diskDoc is null)
                {
                    // An unparseable file is never linked or overwritten
                    // — even by an explicit human choice (SPEC §0.6
                    // SG-17). No prompt is shown: there is no valid
                    // document to reload and nothing may be destroyed.
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.InvalidJson, null,
                            disk.Document?.Diagnostics, null, disk.BytesHash,
                            disk.Text),
                        DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel,
                        DocumentSaveStatus.InvalidJson);
                }
                if (disk.Exists)
                {
                    // The existing-file conflict: decided below the lock.
                    conflict = new DocumentSyncCheck(
                        DocumentSyncState.ExternalModification,
                        diskDoc, disk.Document?.Diagnostics, null, disk.BytesHash,
                        disk.Text);
                }
                else
                {
                    // Nothing at the adopted path: the create-only first
                    // write — absent stays create-only through the
                    // prompt, the absence check and the publication
                    // (SPEC §0.6 SG-17).
                    var seed = WorkflowDocumentSeed.Create(assetPath);
                    if (!seed.Ok)
                    {
                        return new DocumentSyncResult(
                            new DocumentSyncCheck(
                                DocumentSyncState.UnemittableDocument, null,
                                seed.Diagnostics, null,
                                JsonSaveCoordinator.IntentBaseAbsent),
                            DocumentSyncOutcome.Refused, false,
                            DocumentSyncChoice.Cancel,
                            DocumentSaveStatus.InvalidDocument);
                    }
                    var built = BuildPrepared(lane, seed.Value!, null);
                    if (!built.Ok || built.Diagnostics.Count != 0)
                    {
                        conflict = new DocumentSyncCheck(
                            DocumentSyncState.UnemittableDocument, null,
                            built.Diagnostics, null,
                            JsonSaveCoordinator.IntentBaseAbsent);
                    }
                    else
                    {
                        var created = CreateLocked(
                            coordinator, lane, resolved, path, built.Value!,
                            promptShown: false);
                        if (created is not null)
                        {
                            return created;
                        }
                        // A file appeared at publication — the §H7.3
                        // existing-file conflict decided below the lock.
                        var current = WorkflowDocumentFile.Read(resolved);
                        conflict = new DocumentSyncCheck(
                            DocumentSyncState.ExternalModification,
                            current.ParsedDocument, current.Document?.Diagnostics,
                            null, current.BytesHash, current.Text);
                    }
                }
            }
            if (prompt is null)
            {
                // An automatic save has no dialog: a decision remembered
                // for this exact (P, B, output, R) request applies, bound
                // to the presented revision; anything else stays refused.
                var remembered = TryRememberedDecision(
                    coordinator, lane, resolved, path, conflict!,
                    DecisionCarrier(
                        conflict!, null, ChoiceContext.SaveFirstLink, assetPath),
                    null, assetPath);
                if (remembered is not null)
                {
                    return remembered;
                }
                return new DocumentSyncResult(
                    conflict!, DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel,
                    conflict.State == DocumentSyncState.UnemittableDocument
                        ? DocumentSaveStatus.InvalidDocument
                        : (DocumentSaveStatus?)null);
            }
            return RunChoiceLoop(
                coordinator, lane, prompt, conflict,
                ChoiceContext.SaveFirstLink, resolved, path, null, assetPath);
        }

        // The create-only first write inside the lock: absent → intent →
        // create-only publish → persist → clear. Null when a file appeared
        // at publication — the §H7.3 existing-file conflict the caller
        // surfaces (SPEC §0.6 SG-17).
        private static DocumentSyncResult? CreateLocked(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string resolvedPath,
            string displayPath,
            DocumentPreparedOutput output,
            bool promptShown)
        {
            lane.AbsenceProbe?.Invoke(resolvedPath);
            var published = PublishWithIntent(
                coordinator, lane, resolvedPath,
                JsonSaveCoordinator.IntentKindCreate,
                JsonSaveCoordinator.IntentBaseAbsent, output,
                () =>
                {
                    lane.Surface.RecordBaseline(displayPath, output.Document,
                        JsonSaveCoordinator.Sha256Hex(output.Output.Bytes));
                    return lane.Surface.PersistBaseline();
                });
            if (published.Status == DocumentIntentPublishStatus.Published)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(DocumentSyncState.Unlinked, null, null, null),
                    DocumentSyncOutcome.Saved, promptShown, DocumentSyncChoice.Cancel,
                    DocumentSaveStatus.Saved);
            }
            if (published.Status == DocumentIntentPublishStatus.PersistPending)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(DocumentSyncState.Unlinked, null, null, null),
                    DocumentSyncOutcome.PersistPending, promptShown,
                    DocumentSyncChoice.Cancel, DocumentSaveStatus.Saved);
            }
            if (published.Status == DocumentIntentPublishStatus.Changed)
            {
                return null;
            }
            return new DocumentSyncResult(
                new DocumentSyncCheck(
                    DocumentSyncState.IoError, null, null, published.ErrorMessage),
                DocumentSyncOutcome.Refused, promptShown, DocumentSyncChoice.Cancel,
                DocumentSaveStatus.IoError);
        }

        // ── The revision-bound choice loop (SPEC §0.6 SG-17) ────────────

        private enum ChoiceContext
        {
            Open = 0,
            SaveLinked = 1,
            SaveFirstLink = 2,
        }

        // The loop every explicit path shares: each iteration presents a
        // fresh check carrying the current disk revision R; the human's
        // answer applies only while the file still hashes to R — a changed
        // or missing file invalidates the decision and leads to a new
        // prompt for the new revision, forever fail-closed. Every prompt
        // answer is remembered under its exact
        // (P, B, output projection, R) key — in the session map an
        // automatic attempt reuses, and, when the caller supplies
        // <paramref name="rememberedPrompts"/>, in the open drain's
        // one-reopen scope: a repeated request with the same key inside
        // that scope applies the remembered choice instead of showing a
        // duplicate dialog (SPEC §H7 item 3's "at most one dialog per
        // reopen" coalescing). Explicit paths pass null: a fresh human
        // request always prompts again.
        private static DocumentSyncResult RunChoiceLoop(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            Func<DocumentSyncCheck, DocumentSyncChoice> prompt,
            DocumentSyncCheck? firstCheck,
            ChoiceContext context,
            string? resolvedPath = null,
            string? displayPath = null,
            WorkflowDocument? baseline = null,
            string? assetPath = null,
            Dictionary<string, DocumentSyncChoice>? rememberedPrompts = null)
        {
            var check = firstCheck;
            var promptShown = false;
            for (;;)
            {
                if (check is null)
                {
                    var evaluated = EvaluateForPrompt(
                        coordinator, lane, resolvedPath!, displayPath!,
                        baseline, context, assetPath);
                    if (evaluated.Result is not null)
                    {
                        evaluated.Result = new DocumentSyncResult(
                            evaluated.Result.Check,
                            evaluated.Result.Outcome,
                            promptShown,
                            evaluated.Result.Choice,
                            evaluated.Result.SaveStatus);
                        return evaluated.Result;
                    }
                    check = evaluated.Check!;
                }
                var choice = DocumentSyncChoice.Cancel;
                var key = DecisionKey(
                    lane, resolvedPath!, check,
                    DecisionCarrier(check, baseline, context, assetPath));
                var reused = rememberedPrompts is not null &&
                    rememberedPrompts.TryGetValue(key, out choice);
                if (!reused)
                {
                    choice = prompt(EnrichForPrompt(lane, check, baseline));
                    promptShown = true;
                    if (rememberedPrompts is not null)
                    {
                        rememberedPrompts[key] = choice;
                    }
                    // Bounded: a decision whose key no longer recurs
                    // is dead weight — a full map sheds it all rather
                    // than growing without limit.
                    lane.Remembered.Remember(key, choice);
                }
                switch (choice)
                {
                    case DocumentSyncChoice.ReloadJson:
                        var reloaded = TryReloadBound(
                            coordinator, lane, resolvedPath!, displayPath!,
                            check);
                        if (reloaded is not null)
                        {
                            reloaded = new DocumentSyncResult(
                                reloaded.Check, reloaded.Outcome, promptShown,
                                reloaded.Choice, reloaded.SaveStatus);
                            return reloaded;
                        }
                        break;

                    case DocumentSyncChoice.OverwriteJson:
                        var overwritten = TryOverwriteBound(
                            coordinator, lane, resolvedPath!, displayPath!,
                            check, baseline, assetPath, promptShown);
                        if (overwritten is not null)
                        {
                            return overwritten;
                        }
                        break;

                    default:
                        return new DocumentSyncResult(
                            check, DocumentSyncOutcome.Cancelled, promptShown,
                            choice, check.State == DocumentSyncState.UnemittableDocument
                                ? DocumentSaveStatus.InvalidDocument
                                : (DocumentSaveStatus?)null);
                }
                check = null;
            }
        }

        private sealed class PromptEvaluation
        {
            internal DocumentSyncCheck? Check;
            internal DocumentSyncResult? Result;
        }

        // The presented form of a prompt-bound check: the bounded
        // baseline-relative diffs the conflict dialog shows (T-W5.3-24),
        // attached without touching the consent channel — the choice the
        // human makes still binds to PresentedRevision alone, so a race
        // invalidates exactly as before. A check that cannot be diffed
        // (no baseline, no comparable side) goes to the prompt as-is.
        private static DocumentSyncCheck EnrichForPrompt(
            DocumentSyncLane lane,
            DocumentSyncCheck check,
            WorkflowDocument? baseline)
        {
            var diff = DocumentConflictDiff.Build(lane.Surface, check, baseline);
            return diff is null ? check : check.WithConflictDiff(diff);
        }

        // The fresh check each loop iteration presents: the disk state
        // under the path's lock, in the calling context's semantics —
        // open: disk states only; linked save: the same conflict/merge
        // evaluation the save used (a mergeable state means the conflict
        // evaporated and the merged write simply proceeds); first link:
        // missing means create, existing means the §H7.3 conflict.
        private static PromptEvaluation EvaluateForPrompt(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string resolvedPath,
            string displayPath,
            WorkflowDocument? baseline,
            ChoiceContext context,
            string? assetPath)
        {
            var acquired = coordinator.TryAcquire(resolvedPath);
            if (acquired.Status != AcquireStatus.Acquired)
            {
                return new PromptEvaluation
                {
                    Result = new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null,
                            acquired.Status == AcquireStatus.Busy
                                ? "the JSON file is being written by another OpWeave process"
                                : acquired.ErrorMessage),
                        DocumentSyncOutcome.Refused, false,
                        DocumentSyncChoice.Cancel, null),
                };
            }
            using (acquired.Lock)
            {
                switch (context)
                {
                    case ChoiceContext.Open:
                    {
                        var disk = WorkflowDocumentFile.Read(resolvedPath);
                        var check = DocumentSyncEvaluation.Classify(
                            disk, lane.Surface.BaselineOwnedHash);
                        if (check.State == DocumentSyncState.Unlinked ||
                            check.State == DocumentSyncState.InSync)
                        {
                            // The presented conflict evaporated — there is
                            // nothing left to decide (SPEC §0.6 SG-17).
                            return new PromptEvaluation
                            {
                                Result = new DocumentSyncResult(
                                    check, DocumentSyncOutcome.NoAction, false,
                                    DocumentSyncChoice.Cancel, null),
                            };
                        }
                        return new PromptEvaluation { Check = check };
                    }
                    case ChoiceContext.SaveLinked:
                    {
                        var eval = EvaluateForSave(lane, resolvedPath, baseline!);
                        if (eval.Action == DocumentSaveAction.Merge)
                        {
                            return new PromptEvaluation
                            {
                                Result = MergeLocked(
                                    coordinator, lane, resolvedPath, displayPath,
                                    eval, promptShown: false),
                            };
                        }
                        if (eval.Action == DocumentSaveAction.Refused)
                        {
                            return new PromptEvaluation
                            {
                                Result = new DocumentSyncResult(
                                    eval.Check!, DocumentSyncOutcome.Refused, false,
                                    DocumentSyncChoice.Cancel, eval.SaveStatus),
                            };
                        }
                        return new PromptEvaluation { Check = eval.Check };
                    }
                    default:
                    {
                        var disk = WorkflowDocumentFile.Read(resolvedPath);
                        if (disk.ErrorMessage is not null)
                        {
                            return new PromptEvaluation
                            {
                                Result = new DocumentSyncResult(
                                    new DocumentSyncCheck(
                                        DocumentSyncState.IoError, null, null,
                                        disk.ErrorMessage),
                                    DocumentSyncOutcome.Refused, false,
                                    DocumentSyncChoice.Cancel, null),
                            };
                        }
                        var diskDoc = disk.ParsedDocument;
                        if (disk.Exists && diskDoc is null)
                        {
                            return new PromptEvaluation
                            {
                                Result = new DocumentSyncResult(
                                    new DocumentSyncCheck(
                                        DocumentSyncState.InvalidJson, null,
                                        disk.Document?.Diagnostics, null,
                                        disk.BytesHash, disk.Text),
                                    DocumentSyncOutcome.Refused, false,
                                    DocumentSyncChoice.Cancel,
                                    DocumentSaveStatus.InvalidJson),
                            };
                        }
                        if (disk.Exists)
                        {
                            return new PromptEvaluation
                            {
                                Check = new DocumentSyncCheck(
                                    DocumentSyncState.ExternalModification,
                                    diskDoc, disk.Document?.Diagnostics, null,
                                    disk.BytesHash, disk.Text),
                            };
                        }
                        // Absent: the first-link create — the export's own
                        // refusal is a conflict; otherwise the create
                        // proceeds inside this same lock.
                        var seed = WorkflowDocumentSeed.Create(assetPath!);
                        if (!seed.Ok)
                        {
                            return new PromptEvaluation
                            {
                                Result = new DocumentSyncResult(
                                    new DocumentSyncCheck(
                                        DocumentSyncState.UnemittableDocument, null,
                                        seed.Diagnostics, null,
                                        JsonSaveCoordinator.IntentBaseAbsent),
                                    DocumentSyncOutcome.Refused, false,
                                    DocumentSyncChoice.Cancel,
                                    DocumentSaveStatus.InvalidDocument),
                            };
                        }
                        var built = BuildPrepared(lane, seed.Value!, null);
                        if (!built.Ok || built.Diagnostics.Count != 0)
                        {
                            return new PromptEvaluation
                            {
                                Check = new DocumentSyncCheck(
                                    DocumentSyncState.UnemittableDocument, null,
                                    built.Diagnostics, null,
                                    JsonSaveCoordinator.IntentBaseAbsent),
                            };
                        }
                        var created = CreateLocked(
                            coordinator, lane, resolvedPath, displayPath,
                            built.Value!, promptShown: false);
                        if (created is not null)
                        {
                            return new PromptEvaluation { Result = created };
                        }
                        var current = WorkflowDocumentFile.Read(resolvedPath);
                        return new PromptEvaluation
                        {
                            Check = new DocumentSyncCheck(
                                DocumentSyncState.ExternalModification,
                                current.ParsedDocument, current.Document?.Diagnostics,
                                null, current.BytesHash, current.Text),
                        };
                    }
                }
            }
        }

        // "Reload from JSON" bound to the presented revision R (SPEC §0.6
        // SG-17): under the lock the file must still hash to R — a changed
        // or missing file invalidates the choice and the loop presents the
        // new revision. A reload that applies rebuilds the lane from the
        // on-disk document, moves the baseline to it and persists.
        private static DocumentSyncResult? TryReloadBound(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string resolvedPath,
            string displayPath,
            DocumentSyncCheck check)
        {
            if (check.Document is null)
            {
                return new DocumentSyncResult(
                    check, DocumentSyncOutcome.ReloadFailed, true,
                    DocumentSyncChoice.ReloadJson, null);
            }
            var acquired = coordinator.TryAcquire(resolvedPath);
            if (acquired.Status != AcquireStatus.Acquired)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        acquired.Status == AcquireStatus.Busy
                            ? "the JSON file is being written by another OpWeave process"
                            : acquired.ErrorMessage),
                    DocumentSyncOutcome.Refused, true,
                    DocumentSyncChoice.ReloadJson, null);
            }
            using (acquired.Lock)
            {
                var disk = WorkflowDocumentFile.Read(resolvedPath);
                var diskDoc = disk.ParsedDocument;
                if (!disk.Exists || diskDoc is null ||
                    !string.Equals(
                        disk.BytesHash, check.PresentedRevision, StringComparison.Ordinal))
                {
                    // A changed, missing or newly-invalid file invalidates
                    // the presented decision — a new prompt shows the new
                    // revision (SPEC §0.6 SG-17).
                    return null;
                }
                lane.Surface.RebuildFromDocument(diskDoc);
                lane.Surface.RecordBaseline(displayPath, diskDoc, disk.BytesHash);
                // The record clears only once the persisted file
                // provably carries the reloaded baseline; kept, it is
                // exactly the pending-persist of the revision just
                // reloaded — the next entry's recovery reconciles it
                // (SPEC §H7 item 3). The outcome follows the same
                // proof: an unproven persist is pending, never done.
                var persisted = lane.Surface.PersistBaseline();
                var guid = lane.Surface.IdentityKey;
                if (persisted && guid is not null &&
                    IntentSlotActionable(coordinator, lane, guid))
                {
                    coordinator.ClearIntent(guid);
                }
                ForgetDecisions(lane, resolvedPath);
                return new DocumentSyncResult(
                    check,
                    persisted
                        ? DocumentSyncOutcome.Reloaded
                        : DocumentSyncOutcome.PersistPending,
                    true, DocumentSyncChoice.ReloadJson, null);
            }
        }

        // "Overwrite JSON" bound to the presented revision R (SPEC §0.6
        // SG-17): under the lock the file must still hash to R — a changed
        // file invalidates the choice and the loop presents the new
        // revision; unparseable JSON is a terminal refusal even with
        // consent; a still-matching file — or a still-absent one — is
        // published through the intent protocol as a revision-bound
        // update (or a create-only write), never a blind overwrite.
        private static DocumentSyncResult? TryOverwriteBound(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string resolvedPath,
            string displayPath,
            DocumentSyncCheck check,
            WorkflowDocument? baseline,
            string? assetPath,
            bool promptShown)
        {
            var acquired = coordinator.TryAcquire(resolvedPath);
            if (acquired.Status != AcquireStatus.Acquired)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        acquired.Status == AcquireStatus.Busy
                            ? "the JSON file is being written by another OpWeave process"
                            : acquired.ErrorMessage),
                    DocumentSyncOutcome.Refused, promptShown,
                    DocumentSyncChoice.OverwriteJson, null);
            }
            using (acquired.Lock)
            {
                var disk = WorkflowDocumentFile.Read(resolvedPath);
                var diskDoc = disk.ParsedDocument;
                if (disk.Exists && diskDoc is null)
                {
                    // Unparseable content is never destroyed — even with
                    // consent (SPEC §0.6 SG-17).
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.InvalidJson, null,
                            disk.Document?.Diagnostics, null, disk.BytesHash,
                            disk.Text),
                        DocumentSyncOutcome.Refused, promptShown,
                        DocumentSyncChoice.OverwriteJson,
                        DocumentSaveStatus.InvalidJson);
                }
                var revision = check.PresentedRevision;
                var currentRevision = disk.Exists
                    ? disk.BytesHash
                    : JsonSaveCoordinator.IntentBaseAbsent;
                if (!string.Equals(
                    currentRevision, revision, StringComparison.Ordinal))
                {
                    // The file changed between prompt and write — the
                    // consent was bound to the old revision; a new prompt
                    // presents the new one.
                    return null;
                }
                WorkflowDocument? nonOwnedSource;
                if (disk.Exists)
                {
                    nonOwnedSource = diskDoc!;
                }
                else
                {
                    nonOwnedSource = baseline ??
                        (assetPath is not null ? WorkflowDocumentSeed.Create(assetPath).Value : null);
                    if (nonOwnedSource is null)
                    {
                        return new DocumentSyncResult(
                            check, DocumentSyncOutcome.BaselineUnavailable,
                            promptShown, DocumentSyncChoice.OverwriteJson, null);
                    }
                }
                var built = BuildPrepared(lane, nonOwnedSource, disk.Text);
                if (!built.Ok)
                {
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.UnemittableDocument, diskDoc,
                            built.Diagnostics, null, disk.BytesHash, disk.Text),
                        DocumentSyncOutcome.Refused, promptShown,
                        DocumentSyncChoice.OverwriteJson,
                        DocumentSaveStatus.InvalidDocument);
                }
                var output = built.Value!;
                var kind = disk.Exists
                    ? JsonSaveCoordinator.IntentKindUpdate
                    : JsonSaveCoordinator.IntentKindCreate;
                var baseHash = disk.Exists
                    ? disk.BytesHash!
                    : JsonSaveCoordinator.IntentBaseAbsent;
                var published = PublishWithIntent(
                    coordinator, lane, resolvedPath, kind, baseHash, output,
                    () =>
                    {
                        lane.Surface.RecordBaseline(displayPath, output.Document,
                            JsonSaveCoordinator.Sha256Hex(output.Output.Bytes));
                        return lane.Surface.PersistBaseline();
                    });
                switch (published.Status)
                {
                    case DocumentIntentPublishStatus.Published:
                        return new DocumentSyncResult(
                            new DocumentSyncCheck(
                                DocumentSyncState.InSync, output.Document, null, null,
                                JsonSaveCoordinator.Sha256Hex(output.Output.Bytes)),
                            DocumentSyncOutcome.Overwritten, promptShown,
                            DocumentSyncChoice.OverwriteJson,
                            DocumentSaveStatus.Saved);
                    case DocumentIntentPublishStatus.PersistPending:
                        return new DocumentSyncResult(
                            new DocumentSyncCheck(
                                DocumentSyncState.InSync, output.Document, null, null,
                                JsonSaveCoordinator.Sha256Hex(output.Output.Bytes)),
                            DocumentSyncOutcome.PersistPending, promptShown,
                            DocumentSyncChoice.OverwriteJson,
                            DocumentSaveStatus.Saved);
                    case DocumentIntentPublishStatus.Changed:
                        // The file changed between the bound check and the
                        // publication's final byte comparison — invalidate
                        // and present the new revision (SPEC §0.6 SG-17).
                        return null;
                    default:
                        return new DocumentSyncResult(
                            new DocumentSyncCheck(
                                DocumentSyncState.IoError, null, null,
                                published.ErrorMessage),
                            DocumentSyncOutcome.Refused, promptShown,
                            DocumentSyncChoice.OverwriteJson,
                            DocumentSaveStatus.IoError);
                }
            }
        }

        // ── The intent protocol (SPEC §H7 item 3) ────────────────────────

        /// <summary>
        /// One publishing write's full protocol (SPEC §H7 item 3): write
        /// the intent record, publish the output, persist the lane's
        /// link and baseline, then clear the record. The caller holds
        /// <paramref name="resolvedPath"/>'s coordinator exclusion for the
        /// whole span — the record is written and cleared inside it.
        /// <paramref name="persist"/> moves the baseline and writes the
        /// lane's durable state; when it reports failure the intent is
        /// kept so the next run's recovery finishes the persist, and the
        /// publish reports <see cref="DocumentIntentPublishStatus.PersistPending"/> —
        /// the outcome is pending, never durable-and-done. The
        /// presentation-neutral protocol lives in
        /// <see cref="DocumentIntentPublisher"/>; the lane supplies the
        /// intent identity, the recorded link and sibling paths and its
        /// own decision-memory + test seams.
        /// </summary>
        internal static DocumentIntentPublishResult PublishWithIntent(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string resolvedPath,
            string kind,
            string baseHash,
            DocumentPreparedOutput output,
            Func<bool> persist)
        {
            return DocumentIntentPublisher.Publish(
                coordinator,
                lane.Surface.IdentityKey,
                lane.Surface.LinkedPath,
                lane.Surface.SiblingPath,
                resolvedPath,
                kind,
                baseHash,
                output,
                persist,
                path => ForgetDecisions(lane, path),
                lane.PublishProbe,
                lane.PublishPersistFault);
        }

        // The interim guard of T-W5.3-05 (SPEC §H7 item 3): while the
        // lane's identity-keyed intent slot holds ANY record the recovery
        // did not handle, the save is refused with a fixed English
        // message naming the record path — the record is never
        // superseded, cleared or acted on, and every Invalid record stays
        // non-actionable. A leftover record — a crash between publish and
        // persist — always resolves to refusal.
        private static DocumentSyncResult? GuardHeldIntent(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string? guid)
        {
            if (guid is null)
            {
                return null;
            }
            var read = coordinator.ReadIntent(
                guid, lane.Surface.LinkedPath, lane.Surface.SiblingPath);
            if (read.State == IntentReadState.Absent)
            {
                return null;
            }
            if (read.State == IntentReadState.Invalid)
            {
                WarnInvalidIntentOnce(coordinator, lane, guid, read.Warning);
            }
            return new DocumentSyncResult(
                new DocumentSyncCheck(
                    DocumentSyncState.IoError, null, null,
                    "the " + lane.Surface.LaneNoun +
                    "'s pending JSON sync intent record at " +
                    coordinator.IntentPathFor(guid) +
                    " was not resolved; the save is refused until it is resolved"),
                DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel, null);
        }

        // The pending-intent reconciliation every save entry runs before
        // its normal flow: find the lane's record, prove it names this
        // lane and this path, then under the path's lock — re-read and
        // revalidate it, since a record may have been replaced since the
        // first read — and reconcile: the published output already on
        // disk reconciles to the recorded baseline when the lane's own
        // projection still matches, a lane that moved prompts the §H7.3
        // choice, a record whose publish never reached the disk is
        // cleared and the normal flow runs. Every clear goes through
        // ClearIntentIfUnchanged against the re-read snapshot — a record
        // that changed after the lock was taken is never cleared from
        // the stale snapshot; one retry absorbs a single replacement,
        // then the save refuses. An invalid record is reported once,
        // left untouched and never acted upon. Null means "nothing
        // pending — run the normal flow".
        private static DocumentSyncResult? TryRecoverIntent(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string? guid,
            string recordedPath,
            string? siblingPath,
            Func<DocumentSyncCheck, DocumentSyncChoice>? prompt,
            out bool handled)
        {
            handled = false;
            if (guid is null)
            {
                return null;
            }
            var read = coordinator.ReadIntent(guid, recordedPath, siblingPath);
            if (read.State == IntentReadState.Absent)
            {
                return null;
            }
            if (read.State == IntentReadState.Invalid)
            {
                WarnInvalidIntentOnce(coordinator, lane, guid, read.Warning);
                return null;
            }
            var acquired = coordinator.TryAcquire(read.Intent!.Path);
            if (acquired.Status != AcquireStatus.Acquired)
            {
                // The path's lock is unreachable — the record is held
                // and the interim guard's refusal reports it.
                return null;
            }
            DocumentSyncCheck? conflict = null;
            JsonSyncIntent? presented = null;
            using (acquired.Lock)
            {
                // Under the lock the record is re-read and revalidated —
                // one retry when a compare-and-clear finds it changed,
                // then the save refuses (intent-reread-under-lock).
                for (var attempt = 0; attempt < 2 && conflict is null; attempt++)
                {
                    var current = coordinator.ReadIntent(
                        guid, recordedPath, siblingPath);
                    if (current.State == IntentReadState.Absent)
                    {
                        // The record went away — nothing left pending.
                        handled = true;
                        return null;
                    }
                    if (current.State == IntentReadState.Invalid)
                    {
                        WarnInvalidIntentOnce(
                            coordinator, lane, guid, current.Warning);
                        return null;
                    }
                    var intent = current.Intent!;
                    lane.IntentRecordProbe?.Invoke(coordinator.IntentPathFor(guid));
                    var disk = WorkflowDocumentFile.Read(intent.Path);
                    var diskDoc = disk.ParsedDocument;
                    if (disk.Exists && diskDoc is not null &&
                        string.Equals(
                            disk.BytesHash, intent.OutputHash,
                            StringComparison.Ordinal))
                    {
                        // The publish reached the disk; the question is
                        // whether the lane's own GUI-owned projection
                        // still matches the output the intent recorded.
                        var projected = ProjectedGuiHash(lane.Surface, diskDoc);
                        if (projected is null ||
                            !string.Equals(
                                projected, intent.OutputGuiHash,
                                StringComparison.Ordinal))
                        {
                            // The lane moved since the intent — the
                            // §H7.3 choice decides below the lock:
                            // Cancel keeps the record, Reload adopts the
                            // published JSON and clears it, Overwrite
                            // replaces the pending intent with its own
                            // revision-bound update.
                            conflict = new DocumentSyncCheck(
                                DocumentSyncState.ExternalModification,
                                diskDoc, disk.Document?.Diagnostics, null,
                                disk.BytesHash, disk.Text);
                            presented = intent;
                            break;
                        }
                        // Reconcile: record the link and baseline — no
                        // rebuild, no prompt, no write.
                        lane.Surface.RecordBaseline(
                            lane.Surface.DisplayPath(recordedPath, siblingPath),
                            diskDoc, disk.BytesHash);
                        // The record clears only once the persisted file
                        // provably carries the reconciled baseline — and
                        // only while it is still the record that was
                        // re-read under this lock; kept, it is exactly
                        // this publish's pending-persist — the next entry
                        // reaches this same branch, still without a
                        // prompt or a write.
                        var persisted = lane.Surface.PersistBaseline();
                        if (persisted)
                        {
                            var cleared = coordinator.ClearIntentIfUnchanged(
                                guid, current.RecordHash!);
                            if (!cleared.Ok)
                            {
                                return new DocumentSyncResult(
                                    new DocumentSyncCheck(
                                        DocumentSyncState.IoError, null,
                                        null, cleared.Error),
                                    DocumentSyncOutcome.Refused, false,
                                    DocumentSyncChoice.Cancel, null);
                            }
                            if (!cleared.Cleared)
                            {
                                // The record changed under the lock —
                                // never cleared from the stale snapshot;
                                // retry the re-read once.
                                continue;
                            }
                        }
                        ForgetDecisions(lane, intent.Path);
                        return new DocumentSyncResult(
                            new DocumentSyncCheck(
                                DocumentSyncState.InSync, diskDoc,
                                disk.Document?.Diagnostics, null,
                                disk.BytesHash),
                            persisted
                                ? DocumentSyncOutcome.Saved
                                : DocumentSyncOutcome.PersistPending,
                            false, DocumentSyncChoice.Cancel,
                            DocumentSaveStatus.Saved);
                    }
                    else if ((!disk.Exists &&
                            intent.BaseHash == JsonSaveCoordinator.IntentBaseAbsent) ||
                        (disk.Exists && diskDoc is not null &&
                            string.Equals(
                                disk.BytesHash, intent.BaseHash,
                                StringComparison.Ordinal)))
                    {
                        // The disk still holds exactly the revision the
                        // intent was bound to (or the expected absence):
                        // the publish never happened — the record is
                        // stale, the normal flow decides. The clear is
                        // bound to the re-read snapshot only.
                        var cleared = coordinator.ClearIntentIfUnchanged(
                            guid, current.RecordHash!);
                        if (!cleared.Ok)
                        {
                            return new DocumentSyncResult(
                                new DocumentSyncCheck(
                                    DocumentSyncState.IoError, null,
                                    null, cleared.Error),
                                DocumentSyncOutcome.Refused, false,
                                DocumentSyncChoice.Cancel, null);
                        }
                        if (cleared.Cleared)
                        {
                            handled = true;
                            return null;
                        }
                        continue;
                    }
                    else
                    {
                        // The disk changed past both the intent's base
                        // and its output — an external revision nobody
                        // consented over: the stale record clears and the
                        // normal conflict path applies (SPEC §0.6 SG-17),
                        // still bound to the re-read snapshot only.
                        var cleared = coordinator.ClearIntentIfUnchanged(
                            guid, current.RecordHash!);
                        if (!cleared.Ok)
                        {
                            return new DocumentSyncResult(
                                new DocumentSyncCheck(
                                    DocumentSyncState.IoError, null,
                                    null, cleared.Error),
                                DocumentSyncOutcome.Refused, false,
                                DocumentSyncChoice.Cancel, null);
                        }
                        if (cleared.Cleared)
                        {
                            handled = true;
                            return null;
                        }
                        continue;
                    }
                }
            }
            if (conflict is null)
            {
                // Every attempt found the record changed — it was never
                // cleared or reconciled from a stale snapshot; the save
                // is refused until the record is resolved.
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        "the " + lane.Surface.LaneNoun +
                        "'s pending JSON sync intent record at " +
                        coordinator.IntentPathFor(guid) +
                        " changed while it was being reconciled; the save " +
                        "is refused until it is resolved"),
                    DocumentSyncOutcome.Refused, false, DocumentSyncChoice.Cancel, null);
            }
            if (prompt is null)
            {
                // The lane moved since the interrupted write — an
                // automatic save cannot resolve the recovery conflict;
                // the record stays for a later explicit retry.
                return new DocumentSyncResult(
                    conflict, DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, null);
            }
            return RunRecoveryChoiceLoop(
                coordinator, lane, presented!, prompt, conflict,
                lane.Surface.DisplayPath(recordedPath, siblingPath));
        }

        // The choice loop for the recovery conflict: like RunChoiceLoop,
        // but the base file is the intent's published output — Reload
        // adopts it, Overwrite replaces the pending intent with its own
        // revision-bound update, Cancel leaves the record in place.
        private static DocumentSyncResult RunRecoveryChoiceLoop(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            JsonSyncIntent intent,
            Func<DocumentSyncCheck, DocumentSyncChoice> prompt,
            DocumentSyncCheck check,
            string displayPath)
        {
            var promptShown = false;
            var current = check;
            var baseline = lane.Surface.BaselineDocument;
            for (;;)
            {
                var choice = prompt(EnrichForPrompt(lane, current, baseline));
                promptShown = true;
                switch (choice)
                {
                    case DocumentSyncChoice.ReloadJson:
                        var reloaded = TryReloadBound(
                            coordinator, lane, intent.Path,
                            displayPath, current);
                        if (reloaded is not null)
                        {
                            return new DocumentSyncResult(
                                reloaded.Check, reloaded.Outcome, promptShown,
                                reloaded.Choice, reloaded.SaveStatus);
                        }
                        break;

                    case DocumentSyncChoice.OverwriteJson:
                        var overwritten = TryOverwriteBound(
                            coordinator, lane, intent.Path,
                            displayPath, current,
                            null, null, promptShown);
                        if (overwritten is not null)
                        {
                            return overwritten;
                        }
                        break;

                    default:
                        // Cancel: the intent record stays — a later
                        // explicit retry asks again.
                        return new DocumentSyncResult(
                            current, DocumentSyncOutcome.Cancelled, promptShown,
                            choice, null);
                }
                // The bound attempt invalidated: re-evaluate under the
                // path's lock — the same re-check RunChoiceLoop gets
                // through EvaluateForPrompt. A conflict that evaporated
                // — the published output gone or the disk now matching
                // the lane's baseline — has nothing left to decide
                // (SPEC §0.6 SG-17); the record stays for the next
                // entry's recovery.
                var acquired = coordinator.TryAcquire(intent.Path);
                if (acquired.Status != AcquireStatus.Acquired)
                {
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null,
                            acquired.Status == AcquireStatus.Busy
                                ? "the JSON file is being written by another OpWeave process"
                                : acquired.ErrorMessage),
                        DocumentSyncOutcome.Refused, promptShown,
                        DocumentSyncChoice.Cancel, null);
                }
                using (acquired.Lock)
                {
                    current = DocumentSyncEvaluation.Classify(
                        WorkflowDocumentFile.Read(intent.Path),
                        lane.Surface.BaselineOwnedHash);
                }
                if (current.State == DocumentSyncState.InSync ||
                    current.State == DocumentSyncState.Missing)
                {
                    return new DocumentSyncResult(
                        current, DocumentSyncOutcome.NoAction, promptShown,
                        DocumentSyncChoice.Cancel, null);
                }
            }
        }

        // The warn-once report every invalid record shares: the record's
        // own bytes when they can be read — a different invalid record at
        // the same path is a new problem worth one report — falling back
        // to the fixed warning when the bytes cannot be read.
        private static void WarnInvalidIntentOnce(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string guid,
            string? warning)
        {
            var intentPath = coordinator.IntentPathFor(guid);
            if (lane.WarnedIntents.Add(InvalidIntentKey(intentPath, warning)))
            {
                lane.ReportWarning?.Invoke(warning ?? "");
            }
        }

        // The "reported once" identity of an invalid intent record: the
        // record's own bytes when they can be read — a different invalid
        // record at the same path is a new problem worth one report —
        // falling back to the fixed warning when the bytes cannot be
        // read, so an unreadable record still reports once.
        private static string InvalidIntentKey(string intentPath, string? warning)
        {
            try
            {
                if (File.Exists(intentPath))
                {
                    return intentPath + "|" +
                        JsonSaveCoordinator.Sha256Hex(
                            File.ReadAllBytes(intentPath));
                }
            }
            catch (Exception e) when (e is IOException ||
                e is UnauthorizedAccessException || e is NotSupportedException ||
                e is ArgumentException || e is System.Security.SecurityException)
            {
                // Fall through to the warning-based key.
            }
            return intentPath + "|" + (warning ?? "");
        }

        /// <summary>
        /// The open-time resolution of SPEC §H7.3: a pending intent record
        /// is reconciled first — a crash between publish and persist is
        /// finished (or offered to the human when the lane moved) — then
        /// when the JSON's GUI-owned projection differs from the stored
        /// sync state <paramref name="prompt"/> offers "reload from JSON" /
        /// "overwrite JSON" (or Cancel) and the chosen action is
        /// applied to exactly the revision the prompt showed. An unchanged
        /// file resolves without a prompt. A direct call is an explicit
        /// request: it asks again even for a revision a previous open
        /// already decided — only a queued drain carries a prompt memory,
        /// scoped to its own pass, so a later, separate reopen asks anew.
        /// </summary>
        /// <exception cref="ArgumentNullException">Either argument is null.</exception>
        internal static DocumentSyncResult ResolveOnOpen(
            DocumentSyncLane lane,
            Func<DocumentSyncCheck, DocumentSyncChoice> prompt,
            Dictionary<string, DocumentSyncChoice>? rememberedPrompts = null)
        {
            if (lane is null)
            {
                throw new ArgumentNullException(nameof(lane));
            }
            if (prompt is null)
            {
                throw new ArgumentNullException(nameof(prompt));
            }
            var coordinator = Coordinator();
            var guid = lane.Surface.IdentityKey;
            // The sibling path is the record's second validation path
            // (SPEC §H7 item 3): an interrupted first link names it, and a
            // lane that never recorded a link recovers it only through
            // the sibling rule — passing null would misreport that record
            // as invalid and never reconcile it.
            var recovered = TryRecoverIntent(
                coordinator, lane, guid, lane.Surface.LinkedPath,
                lane.Surface.SiblingPath, prompt, out var handled);
            if (recovered is not null)
            {
                return recovered;
            }
            if (!handled)
            {
                var held = GuardHeldIntent(coordinator, lane, guid);
                if (held is not null)
                {
                    return held;
                }
            }

            var check = CheckOnOpen(lane);
            if (check.State == DocumentSyncState.Unlinked ||
                check.State == DocumentSyncState.InSync)
            {
                return new DocumentSyncResult(
                    check, DocumentSyncOutcome.NoAction, false,
                    DocumentSyncChoice.Cancel, null);
            }
            var owned = coordinator.ResolveOwnedPath(lane.Surface.LinkedPath);
            if (owned.Status != PathResolveStatus.Resolved)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null, owned.ErrorMessage),
                    DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, null);
            }
            return RunChoiceLoop(
                coordinator, lane, prompt, check, ChoiceContext.Open,
                owned.ResolvedPath!, lane.Surface.LinkedPath,
                lane.Surface.BaselineDocument,
                rememberedPrompts: rememberedPrompts);
        }

        /// <summary>
        /// Compares the on-disk JSON at the lane's recorded path with the
        /// stored sync state (SPEC §H7.3): parses the current file and
        /// maps the outcome to <see cref="DocumentSyncState"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="lane"/> is null.</exception>
        internal static DocumentSyncCheck CheckOnOpen(DocumentSyncLane lane)
        {
            if (lane is null)
            {
                throw new ArgumentNullException(nameof(lane));
            }
            return SyncStateOfOpen(lane);
        }

        // The standalone relation a reopened lane's stored sync state
        // bears to its file — the open evaluation without the lane's own
        // scheduling machinery.
        private static DocumentSyncCheck SyncStateOfOpen(DocumentSyncLane lane)
        {
            if (lane.Surface.LinkedPath.Length == 0)
            {
                return new DocumentSyncCheck(DocumentSyncState.Unlinked, null, null, null);
            }
            return DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(lane.Surface.LinkedPath),
                lane.Surface.BaselineOwnedHash);
        }

        // The GUI-owned projection hash the lane would emit over the
        // given non-owned source — the "X" of the recovery comparison.
        // Null when the lane cannot export at all (treated as differing).
        internal static string? ProjectedGuiHash(
            DocumentSyncSurface surface, WorkflowDocument nonOwnedSource)
        {
            var built = BuildPrepared(surface, nonOwnedSource, null);
            return built.Ok && built.Value is not null
                ? WorkflowDocumentFile.GuiOwnedHash(built.Value!.Document)
                : null;
        }

        // Whether the lane's intent slot may be written or cleared: while
        // the record it holds validates for this lane — or none exists.
        // A record that fails any validation check is never acted on
        // (SPEC §H7 item 3): the slot stays sealed and its bytes stay
        // exactly as found — replacing, clearing or superseding it would
        // act on a record this write does not own, while publishing past
        // it would leave a write the next entry could never reconcile
        // through this lane's intent. Recovery ignores it and reports it
        // once exactly like any invalid record.
        private static bool IntentSlotActionable(
            JsonSaveCoordinator coordinator, DocumentSyncLane lane, string guid)
        {
            return DocumentIntentPublisher.IntentSlotActionable(
                coordinator, guid,
                lane.Surface.LinkedPath, lane.Surface.SiblingPath);
        }

        // The non-owned document a write in this check would merge over:
        // the file's own document when it parses, else the context's seed
        // — the baseline document for a linked save or open, the
        // lane-derived seed for a first link. Null when nothing exists
        // to carry — the decision key then marks the output unemittable.
        private static WorkflowDocument? DecisionCarrier(
            DocumentSyncCheck check,
            WorkflowDocument? baseline,
            ChoiceContext context,
            string? assetPath)
        {
            if (check.Document is not null)
            {
                return check.Document;
            }
            if (context == ChoiceContext.SaveFirstLink && assetPath is not null)
            {
                var seed = WorkflowDocumentSeed.Create(assetPath);
                return seed.Ok ? seed.Value : null;
            }
            return baseline;
        }

        // The identity of a §H7 item-3 save request and of the decision
        // that answers it: the resolved target P, the presented disk
        // revision R, the byte hash of the output the request would
        // publish and the baseline B the request was made against. Any
        // change to the file, the lane's projection or the path yields a
        // different key, so a remembered decision can never outlive the
        // exact request it was made for.
        private static string DecisionKey(
            DocumentSyncLane lane,
            string resolvedPath,
            DocumentSyncCheck check,
            WorkflowDocument? carrier)
        {
            var outputKey = DocumentSyncEvaluation.UnemittableOutputKey;
            if (carrier is not null)
            {
                var built = BuildPrepared(lane, carrier, null);
                if (built.Ok && built.Value is not null)
                {
                    outputKey = DocumentSyncEvaluation.OutputKey(built.Value!);
                }
            }
            return DocumentSyncEvaluation.DecisionKey(
                resolvedPath, check, outputKey, lane.Surface.BaselineOwnedHash);
        }

        // Applies a remembered §H7.3 decision to an automatic attempt (an
        // Agent write or autosave has no prompt): when the exact request
        // key was decided before, the remembered choice runs — still
        // bound to R under the lock — and when it was never decided the
        // automatic attempt stays refused. An invalidated revision falls
        // back to refusal: nobody may act on a decision the disk moved
        // past.
        private static DocumentSyncResult? TryRememberedDecision(
            JsonSaveCoordinator coordinator,
            DocumentSyncLane lane,
            string resolvedPath,
            string displayPath,
            DocumentSyncCheck check,
            WorkflowDocument? carrier,
            WorkflowDocument? baseline,
            string? assetPath)
        {
            var key = DecisionKey(lane, resolvedPath, check, carrier);
            if (!lane.Remembered.TryRemember(key, out var choice))
            {
                return null;
            }
            DocumentSyncResult? applied;
            switch (choice)
            {
                case DocumentSyncChoice.ReloadJson:
                    applied = TryReloadBound(
                        coordinator, lane, resolvedPath, displayPath, check);
                    break;
                case DocumentSyncChoice.OverwriteJson:
                    applied = TryOverwriteBound(
                        coordinator, lane, resolvedPath, displayPath, check,
                        baseline, assetPath, promptShown: false);
                    break;
                default:
                    applied = null;
                    break;
            }
            // The remembered application never shows a dialog: the bound
            // executors report the prompt flag of a human-driven call —
            // normalize it before the result sees it.
            return applied is null
                ? new DocumentSyncResult(
                    check, DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, null)
                : new DocumentSyncResult(
                    applied.Check, applied.Outcome, false, applied.Choice,
                    applied.SaveStatus);
        }

        // Retires every remembered decision made for a path: an applied
        // action moved that path's sync state (a publish rewrote the
        // JSON, a reload or reconcile moved the baseline), so each
        // remembered answer was made for a world that no longer exists.
        // A later recurrence of the identical key — a fresh session may
        // have deserialized a baseline the pending-persist never
        // carried — is a new request and must prompt anew; a decided
        // revision asks no second time only while nothing intervened.
        // Keys begin "resolvedPath |" and '|' is not a legal path
        // character, so the prefix match is exact.
        private static void ForgetDecisions(DocumentSyncLane lane, string resolvedPath) =>
            lane.Remembered.Forget(resolvedPath);

        // The monolith's BuildOutput(lane, nonOwnedSource, carryText):
        // the lane's export merged over the non-owned source, then the
        // §A3 writer's output with the carried members' raw text preserved
        // byte-exactly (SPEC §0.6 SG-17, §H7 item 3). The build itself is
        // DocumentSyncEvaluation's; the lane supplies the §H7 export as
        // the document producer.
        private static DocumentPreparedBuild BuildPrepared(
            DocumentSyncLane lane, WorkflowDocument nonOwnedSource, string? carryText) =>
            BuildPrepared(lane.Surface, nonOwnedSource, carryText);

        private static DocumentPreparedBuild BuildPrepared(
            DocumentSyncSurface surface, WorkflowDocument nonOwnedSource, string? carryText)
        {
            return DocumentSyncEvaluation.BuildPrepared(
                surface.Export(nonOwnedSource), carryText);
        }

        // ── SPEC §H7 item 3 (T-W5.3-22): explicit arbitrary-path copy ──
        //
        // The import/export lane for a path the human explicitly selected —
        // inside or outside the project. It is a one-shot copy in both
        // directions, deliberately NOT the canonical lane: no path is
        // adopted, no baseline moves, no intent record is written, no
        // project confinement applies, and nothing here schedules, watches
        // or synchronizes. The commands' file pickers supply the path;
        // WorkflowDocumentTransfer supplies the read/evaluate/publish loop
        // over the shared §H7 item 3 primitives; this layer supplies the
        // lane glue — the §H7 export as document producer, the baseline
        // or asset seed as the copy's non-owned source, and the refusal of
        // the lane's own linked path so the copy can never masquerade as
        // the source-of-truth save. A success result carries a check in
        // the Unlinked state: the copy formed no sync relation, and the
        // document plus the written/read byte revision ride on it as
        // evidence.

        /// <summary>
        /// Imports the workflow document at the human-selected
        /// <paramref name="path"/> into the lane as a one-shot copy: the
        /// file is read and validated through the §A3 reader before
        /// anything mutates, the rebuild runs as the lane's single
        /// import, and the lane's link and sync baseline stay exactly
        /// where they were — the imported path never becomes a sync
        /// target, so the copy simply leaves the lane diverged from its
        /// linked state. A missing, unreadable or unparseable file is
        /// refused fail-closed with the read's diagnostics; no lane
        /// mutation and no file write happen on any refusal.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static DocumentSyncResult ImportJsonFrom(
            DocumentSyncLane lane, string path)
        {
            if (lane is null)
            {
                throw new ArgumentNullException(nameof(lane));
            }
            if (path is null)
            {
                throw new ArgumentNullException(nameof(path));
            }
            var resolved = ResolveArbitraryPath(path);
            if (resolved is null)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        "the selected path is not a usable file path"),
                    DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, null);
            }
            var read = WorkflowDocumentTransfer.ReadForImport(resolved);
            if (read.Outcome != DocumentTransferOutcome.Imported)
            {
                // Missing, unparseable or unreadable: nothing applied —
                // the check carries the cause and the §A3 diagnostics.
                return new DocumentSyncResult(
                    read.Check ?? new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        read.ErrorMessage),
                    DocumentSyncOutcome.Refused, read.ConfirmationShown,
                    read.Choice, null);
            }
            // The document validated before this line runs; the rebuild
            // is the one lane mutation, and neither RecordBaseline nor
            // the link ever touch it.
            lane.Surface.RebuildFromDocument(read.Document!);
            return new DocumentSyncResult(
                new DocumentSyncCheck(
                    DocumentSyncState.Unlinked, read.Document, null, null,
                    read.Revision),
                DocumentSyncOutcome.Imported, false,
                DocumentSyncChoice.Cancel, null);
        }

        /// <summary>
        /// Exports the lane's §H7 document form to the human-selected
        /// <paramref name="path"/> as a one-shot copy: the output is
        /// built once from the lane over its own baseline — or the
        /// default seed of <see cref="SaveNewLink"/> when the lane never
        /// synced — then published under the explicit-copy rules:
        /// create-only when the target is absent, an explicit
        /// <paramref name="confirm"/> overwrite bound to the presented
        /// byte revision when it parses, a terminal refusal when it does
        /// not, and an idempotent reconcile when it already holds the
        /// output bytes. The link and sync baseline are never touched and
        /// no intent record is written: the copy carries the lane's
        /// document identity only. A path resolving to the lane's own
        /// linked JSON is refused — that target belongs to the canonical
        /// save, which alone may move the baseline. An unbuildable export
        /// (carried content that cannot re-emit unambiguously) is refused
        /// before any target read.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static DocumentSyncResult ExportJsonTo(
            DocumentSyncLane lane,
            string path,
            Func<DocumentSyncCheck, DocumentSyncChoice>? confirm)
        {
            if (lane is null)
            {
                throw new ArgumentNullException(nameof(lane));
            }
            if (path is null)
            {
                throw new ArgumentNullException(nameof(path));
            }
            var resolved = ResolveArbitraryPath(path);
            if (resolved is null)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        "the selected path is not a usable file path"),
                    DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, null);
            }
            if (lane.Surface.LinkedPath.Length != 0)
            {
                var owned = Coordinator().ResolveOwnedPath(lane.Surface.LinkedPath);
                if (owned.Status == PathResolveStatus.Resolved &&
                    string.Equals(
                        owned.ResolvedPath, resolved,
                        PathComparisonForOs))
                {
                    // The copy lane never targets the lane's own source
                    // of truth — that write belongs to the canonical save
                    // with its conflict handling, intent records and
                    // baseline move.
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null,
                            "the selected path is the " + lane.Surface.LaneNoun +
                                "'s linked JSON source of truth — run " +
                                lane.Surface.SaveActionText),
                        DocumentSyncOutcome.Refused, false,
                        DocumentSyncChoice.Cancel, null);
                }
            }
            var assetPath = lane.Surface.DefaultSeedPath;
            if (assetPath is not null &&
                string.Equals(
                    ResolveArbitraryPath(assetPath) ?? "", resolved,
                    PathComparisonForOs))
            {
                // An export writes .opweave.json — never the lane's own
                // backing asset.
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null,
                        "the selected path is the " + lane.Surface.LaneNoun +
                            "'s own " + lane.Surface.BackingAssetKind),
                    DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel, null);
            }
            var nonOwnedSource = lane.Surface.BaselineDocument;
            if (nonOwnedSource is null)
            {
                if (assetPath is null)
                {
                    // No synced baseline and no default path means no
                    // document identity to copy — the seed rule cannot
                    // derive one, so the export refuses rather than
                    // inventing identity.
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.UnemittableDocument, null, null,
                            "the " + lane.Surface.LaneNoun +
                                " has no synced baseline and no asset " +
                                "name to seed a document identity from"),
                        DocumentSyncOutcome.Refused, false,
                        DocumentSyncChoice.Cancel, null);
                }
                var seed = WorkflowDocumentSeed.Create(assetPath);
                if (!seed.Ok)
                {
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.UnemittableDocument, null,
                            seed.Diagnostics, null),
                        DocumentSyncOutcome.Refused, false,
                        DocumentSyncChoice.Cancel,
                        DocumentSaveStatus.InvalidDocument);
                }
                nonOwnedSource = seed.Value!;
            }
            var built = BuildPrepared(lane, nonOwnedSource, null);
            if (!built.Ok || built.Diagnostics.Count != 0)
            {
                return new DocumentSyncResult(
                    new DocumentSyncCheck(
                        DocumentSyncState.UnemittableDocument, null,
                        built.Diagnostics, null),
                    DocumentSyncOutcome.Refused, false,
                    DocumentSyncChoice.Cancel,
                    DocumentSaveStatus.InvalidDocument);
            }
            var transfer = WorkflowDocumentTransfer.Export(
                resolved, built.Value!, confirm, lane.PublishProbe);
            switch (transfer.Outcome)
            {
                case DocumentTransferOutcome.Exported:
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.Unlinked, transfer.Document,
                            null, null, transfer.Revision),
                        DocumentSyncOutcome.Exported,
                        transfer.ConfirmationShown, transfer.Choice,
                        DocumentSaveStatus.Saved);
                case DocumentTransferOutcome.Cancelled:
                    return new DocumentSyncResult(
                        transfer.Check ?? new DocumentSyncCheck(
                            DocumentSyncState.ExternalModification, null,
                            null, null),
                        DocumentSyncOutcome.Cancelled,
                        transfer.ConfirmationShown, transfer.Choice, null);
                case DocumentTransferOutcome.DurabilityUnproven:
                    return new DocumentSyncResult(
                        new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null,
                            "the export bytes were written but the " +
                                "directory entry's durability could not " +
                                "be proven: " + transfer.ErrorMessage),
                        DocumentSyncOutcome.Refused,
                        transfer.ConfirmationShown, transfer.Choice, null);
                case DocumentTransferOutcome.IoError:
                    return new DocumentSyncResult(
                        transfer.Check ?? new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null,
                            transfer.ErrorMessage),
                        DocumentSyncOutcome.Refused,
                        transfer.ConfirmationShown, transfer.Choice,
                        DocumentSaveStatus.IoError);
                default:
                    return new DocumentSyncResult(
                        transfer.Check ?? new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null,
                            transfer.ErrorMessage),
                        DocumentSyncOutcome.Refused,
                        transfer.ConfirmationShown, transfer.Choice, null);
            }
        }

        // The canonical absolute form of a human-selected arbitrary path,
        // or null when the path text is unusable. Unlike
        // JsonSaveCoordinator.ResolveOwnedPath this performs no
        // project-confinement check — the selected path is the operation's
        // entire scope.
        private static string? ResolveArbitraryPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception e) when (e is ArgumentException ||
                e is NotSupportedException || e is IOException ||
                e is System.Security.SecurityException)
            {
                return null;
            }
        }

        // The comparison the linked-path guard uses: ordinal on
        // case-sensitive filesystems, case-insensitive on Windows — the
        // same choice JsonSaveCoordinator makes for its resolved paths.
        private static StringComparison PathComparisonForOs =>
            Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
    }
}
