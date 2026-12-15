#nullable enable

using System;
using OpWeave.Core.Persistence;

namespace OpWeave.DocumentServices
{
    /// <summary>What a <see cref="DocumentIntentPublisher.Publish"/> produced.</summary>
    internal enum DocumentIntentPublishStatus
    {
        /// <summary>Intent, publish, persist and clear all ran — the write is durable.</summary>
        Published = 0,

        /// <summary>The bound disk revision changed before publication — the intent was cleared and nothing was written.</summary>
        Changed = 1,

        /// <summary>The intent or the write itself failed; <see cref="DocumentIntentPublishResult.ErrorMessage"/> carries the reason.</summary>
        IoError = 2,

        /// <summary>
        /// The output was published but the persist step could not prove
        /// the new baseline durable: the intent record stands as the
        /// pending-persist state the next entry's recovery finishes
        /// (SPEC §H7 item 3).
        /// </summary>
        PersistPending = 3,
    }

    /// <summary>The outcome of <see cref="DocumentIntentPublisher.Publish"/>.</summary>
    internal sealed class DocumentIntentPublishResult
    {
        internal DocumentIntentPublishResult(
            DocumentIntentPublishStatus status,
            WorkflowDocumentFile.DiskRead? current,
            string? errorMessage)
        {
            Status = status;
            Current = current;
            ErrorMessage = errorMessage;
        }

        internal DocumentIntentPublishStatus Status { get; }

        /// <summary>The fresh disk read behind a <see cref="DocumentIntentPublishStatus.Changed"/>.</summary>
        internal WorkflowDocumentFile.DiskRead? Current { get; }

        internal string? ErrorMessage { get; }
    }

    /// <summary>
    /// The intent-protocol publishing write of SPEC §H7 item 3, shared by
    /// every document surface that funnels through
    /// <see cref="JsonSaveCoordinator"/>: write the intent record, publish
    /// the output, persist the caller's link and baseline, then clear the
    /// record.
    /// </summary>
    internal static class DocumentIntentPublisher
    {
        /// <summary>
        /// One publishing write's full protocol (SPEC §H7 item 3): write
        /// the intent record, publish the output, run
        /// <paramref name="persist"/>, then clear the record. The caller
        /// holds <paramref name="resolvedPath"/>'s coordinator exclusion
        /// for the whole span — the record is written and cleared inside
        /// it. <paramref name="persist"/> moves the caller's baseline and
        /// writes its own durable state; when it reports failure the
        /// intent is kept so the next run's recovery finishes the
        /// persist, and the publish reports
        /// <see cref="DocumentIntentPublishStatus.PersistPending"/> — the
        /// outcome is pending, never durable-and-done. A publish that
        /// landed but could not prove its directory entry durable is the
        /// same pending state: the intent stands so the next entry's
        /// recovery reconciles the already-applied output — or
        /// re-publishes when a crash actually lost the entry. A record the
        /// intent slot already holds that fails validation is never
        /// acted on — whatever the failing check: the slot stays sealed,
        /// the record's bytes stay exactly as found, and this write is
        /// refused rather than publishing untracked — a write the next
        /// entry could never reconcile through this intent identity,
        /// while overwriting, clearing or superseding the record would
        /// act on one this write does not own. Only a record that still
        /// validates — the pending write's own — may be superseded by
        /// this write's intent.
        /// </summary>
        /// <param name="intentIdentity">
        /// The identity the intent record is keyed and validated against
        /// (the graph asset GUID for the Graph Toolkit surface); null
        /// writes untracked — no intent record at all.
        /// </param>
        /// <param name="recordedPath">
        /// The recorded link the intent validates against (the surface's
        /// recorded JSON path).
        /// </param>
        /// <param name="siblingPath">
        /// The record's second validation path — the sibling
        /// <c>.opweave.json</c> an interrupted first link names.
        /// </param>
        /// <param name="forgetDecisions">
        /// The caller's per-path decision-memory retirement, invoked at
        /// the same point the GTK surface retires its remembered choices.
        /// </param>
        /// <param name="publishProbe">
        /// The caller's test seam for the publish gap — forwarded to
        /// <see cref="WorkflowDocumentFile.PublishCreate"/>'s beforeMove
        /// on a create; invoked immediately before
        /// <see cref="WorkflowDocumentFile.PublishReplace"/>'s own
        /// re-read on a bound replace.
        /// </param>
        /// <param name="publishPersistFault">
        /// The caller's test-only fault injection for the restart
        /// recovery gate: invoked after the output bytes are published
        /// and before <paramref name="persist"/> runs.
        /// </param>
        internal static DocumentIntentPublishResult Publish(
            JsonSaveCoordinator coordinator,
            string? intentIdentity,
            string recordedPath,
            string? siblingPath,
            string resolvedPath,
            string kind,
            string baseHash,
            DocumentPreparedOutput output,
            Func<bool> persist,
            Action<string>? forgetDecisions = null,
            Action<string>? publishProbe = null,
            Action<string>? publishPersistFault = null)
        {
            var guid = intentIdentity;
            var intentWritten = false;
            if (guid is not null)
            {
                if (!IntentSlotActionable(
                    coordinator, guid, recordedPath, siblingPath))
                {
                    return new DocumentIntentPublishResult(
                        DocumentIntentPublishStatus.IoError, null,
                        "the JSON was not written: the graph's intent record at " +
                        coordinator.IntentPathFor(guid) +
                        " could not be validated");
                }
                var intent = new JsonSyncIntent(
                    resolvedPath, guid, kind, baseHash,
                    JsonSaveCoordinator.Sha256Hex(output.Output.Bytes),
                    WorkflowDocumentFile.GuiOwnedHash(output.Document));
                var written = coordinator.WriteIntent(intent);
                if (!written.Ok)
                {
                    return new DocumentIntentPublishResult(
                        DocumentIntentPublishStatus.IoError, null, written.Error);
                }
                intentWritten = true;
            }
            DocumentPublishResult published;
            if (kind == JsonSaveCoordinator.IntentKindCreate)
            {
                published = WorkflowDocumentFile.PublishCreate(
                    resolvedPath, output.Output, publishProbe);
            }
            else
            {
                // The bound write's last word is the publish primitive's
                // own re-verification: the probe plants the raced write
                // BEFORE it, so the final byte comparison catches the
                // change — a post-verification seam would place the race
                // after the comparison that must see it.
                publishProbe?.Invoke(resolvedPath);
                published = WorkflowDocumentFile.PublishReplace(
                    resolvedPath, output.Output, baseHash);
            }
            if (published.Published)
            {
                // The restart recovery gate's crash point: the output is
                // durable, the intent record stands, and the baseline
                // persist has not run — exactly the state recovery (A)
                // and (B) reconcile from.
                publishPersistFault?.Invoke(resolvedPath);
                var persisted = persist();
                if (persisted && intentWritten)
                {
                    coordinator.ClearIntent(guid!);
                }
                forgetDecisions?.Invoke(resolvedPath);
                return new DocumentIntentPublishResult(
                    persisted
                        ? DocumentIntentPublishStatus.Published
                        : DocumentIntentPublishStatus.PersistPending,
                    null, null);
            }
            if (published.Status == DocumentPublishStatus.DurabilityUnproven)
            {
                // The publish landed — the output bytes are at the
                // destination — but the directory entry's durability is
                // unproven: not a durable publication and not a publish
                // that provably did not happen, so the intent is never
                // cleared. It stands as the pending write the next
                // entry's recovery reconciles — the disk already hashes
                // to the record's output, so the reconcile branch
                // applies with no rewrite and no prompt (SPEC §H7 item
                // 3); if a crash did lose the unproven entry, the
                // publish-never-happened branch clears the record and
                // the normal flow re-publishes.
                return new DocumentIntentPublishResult(
                    DocumentIntentPublishStatus.PersistPending, null,
                    published.ErrorMessage);
            }
            if (intentWritten)
            {
                // The publish provably did not happen — the record's
                // base no longer describes the disk; remove it so the
                // normal conflict path applies fresh.
                coordinator.ClearIntent(guid!);
            }
            if (published.Status == DocumentPublishStatus.IoError)
            {
                return new DocumentIntentPublishResult(
                    DocumentIntentPublishStatus.IoError, null, published.ErrorMessage);
            }
            return new DocumentIntentPublishResult(
                DocumentIntentPublishStatus.Changed,
                WorkflowDocumentFile.Read(resolvedPath), null);
        }

        // Whether the intent slot may be written or cleared: while the
        // record it holds validates for this identity — or none exists.
        // A record that fails any validation check is never acted on
        // (SPEC §H7 item 3): the slot stays sealed and its bytes stay
        // exactly as found — replacing, clearing or superseding it would
        // act on a record this write does not own, while publishing past
        // it would leave a write the next entry could never reconcile
        // through this intent. Recovery ignores it and reports it once
        // exactly like any invalid record.
        internal static bool IntentSlotActionable(
            JsonSaveCoordinator coordinator,
            string intentIdentity,
            string recordedPath,
            string? siblingPath)
        {
            var read = coordinator.ReadIntent(
                intentIdentity, recordedPath, siblingPath);
            return read.State != IntentReadState.Invalid;
        }
    }
}
