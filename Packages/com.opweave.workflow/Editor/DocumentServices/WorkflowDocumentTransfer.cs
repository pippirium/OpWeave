#nullable enable

using System;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;

namespace OpWeave.DocumentServices
{
    /// <summary>What an explicit arbitrary-path transfer did (SPEC §H7 item 3, T-W5.3-22).</summary>
    internal enum DocumentTransferOutcome
    {
        /// <summary>The selected file read and validated; <see cref="DocumentTransferResult.Document"/> carries the document for the caller to apply.</summary>
        Imported = 0,

        /// <summary>The output was published at the selected path — a create-only write, an idempotent re-run reconciled without writing, or a confirmed revision-bound overwrite.</summary>
        Exported = 1,

        /// <summary>The human declined the overwrite confirmation (or no confirmation channel exists and the target needs one); nothing was written.</summary>
        Cancelled = 2,

        /// <summary>
        /// Refused fail-closed: the selected import file is missing or does
        /// not parse, or the export target holds content that is never
        /// overwritten — an unparseable existing file (SPEC §0.6 SG-17).
        /// </summary>
        Refused = 3,

        /// <summary>A read or publish hit an I/O failure; <see cref="DocumentTransferResult.ErrorMessage"/> carries it.</summary>
        IoError = 4,

        /// <summary>
        /// The output bytes landed at the destination but the containing
        /// directory's entry could not be proven durable — the write is on
        /// disk, its durability is not (SPEC §H7 item 3).
        /// </summary>
        DurabilityUnproven = 5,
    }

    /// <summary>The result of a <see cref="WorkflowDocumentTransfer"/> operation.</summary>
    internal sealed class DocumentTransferResult
    {
        internal DocumentTransferResult(
            DocumentTransferOutcome outcome,
            WorkflowDocument? document,
            DocumentSyncCheck? check,
            string? revision,
            string? errorMessage,
            bool confirmationShown,
            DocumentSyncChoice choice)
        {
            Outcome = outcome;
            Document = document;
            Check = check;
            Revision = revision;
            ErrorMessage = errorMessage;
            ConfirmationShown = confirmationShown;
            Choice = choice;
        }

        internal DocumentTransferOutcome Outcome { get; }

        /// <summary>The imported document (<see cref="DocumentTransferOutcome.Imported"/>) or the written merged document (<see cref="DocumentTransferOutcome.Exported"/>).</summary>
        internal WorkflowDocument? Document { get; }

        /// <summary>The evaluated disk state — the refusal's detail or the conflict the human answered; null on a clean import or export.</summary>
        internal DocumentSyncCheck? Check { get; }

        /// <summary>
        /// The byte revision bound to the outcome: the imported file's
        /// bytes hash, or the output key (lowercase-hex SHA-256 of the
        /// published bytes) an export wrote or reconciled.
        /// </summary>
        internal string? Revision { get; }

        /// <summary>The I/O detail on <see cref="DocumentTransferOutcome.IoError"/> and <see cref="DocumentTransferOutcome.DurabilityUnproven"/>.</summary>
        internal string? ErrorMessage { get; }

        /// <summary>Whether the overwrite confirmation ran at least once — the evidence an explicit consent was taken.</summary>
        internal bool ConfirmationShown { get; }

        /// <summary>The confirmation's last answer; <see cref="DocumentSyncChoice.Cancel"/> when none ran.</summary>
        internal DocumentSyncChoice Choice { get; }
    }

    /// <summary>
    /// The presentation-neutral engine of the SPEC §H7 item 3 explicit
    /// arbitrary-path copy (T-W5.3-22): a one-shot import or export at a
    /// path the human explicitly selected — inside or outside the project.
    /// It is deliberately separate from the canonical linked save: no
    /// JsonSaveCoordinator, no project-confinement guard, no path lock, no
    /// intent record, and no baseline move — because the copy never
    /// becomes a source-of-truth relation. It still reuses the same
    /// primitives: the §A3 read/validate, the byte-revision fingerprint,
    /// the create-only publish, the expected-revision replace whose final
    /// byte comparison runs immediately before the atomic same-directory
    /// replace, and the ordered durable publication (write → file fsync →
    /// atomic move/replace → directory-entry sync).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Export semantics are copy semantics: the published output is
    /// produced by the caller before the loop from the graph and the
    /// graph's own non-owned source — never merged over the target's
    /// bytes — so an overwrite replaces the target's document with the
    /// exported one, exactly once the human confirms. The confirmation is
    /// bound to the byte revision presented: a file that changed between
    /// the evaluation read and the publish fails
    /// <see cref="WorkflowDocumentFile.PublishReplace"/>'s final
    /// comparison, the stale consent is withdrawn, and the loop
    /// re-presents the new revision — no race is ever silently
    /// overwritten. A file planted between the absence check and the
    /// create-only publish likewise returns the loop to the
    /// confirm-or-refuse path instead of overwriting.
    /// </para>
    /// <para>
    /// Nothing here watches, schedules or synchronizes: each call reads
    /// and writes exactly once per explicit invocation. An unparseable
    /// existing target is a terminal refusal — invalid JSON is never
    /// overwritten, with or without consent (SPEC §0.6 SG-17). A re-run
    /// whose target already holds the identical bytes reconciles without
    /// a write and without a dialog (SPEC §H7 item 3 re-execution rule).
    /// </para>
    /// </remarks>
    internal static class WorkflowDocumentTransfer
    {
        /// <summary>
        /// Reads and validates the file the human selected for import.
        /// Nothing mutates — no write, no graph touch: the caller applies
        /// <see cref="DocumentTransferResult.Document"/> only on
        /// <see cref="DocumentTransferOutcome.Imported"/>. A missing,
        /// unreadable or unparseable file is refused fail-closed with the
        /// §A3 diagnostics the check carries.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        internal static DocumentTransferResult ReadForImport(string path)
        {
            if (path is null)
            {
                throw new ArgumentNullException(nameof(path));
            }
            var disk = WorkflowDocumentFile.Read(path);
            if (disk.ErrorMessage is not null)
            {
                return new DocumentTransferResult(
                    DocumentTransferOutcome.IoError, null,
                    new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null, disk.ErrorMessage),
                    null, disk.ErrorMessage, false, DocumentSyncChoice.Cancel);
            }
            if (!disk.Exists)
            {
                return new DocumentTransferResult(
                    DocumentTransferOutcome.Refused, null,
                    new DocumentSyncCheck(
                        DocumentSyncState.Missing, null, null, null,
                        JsonSaveCoordinator.IntentBaseAbsent),
                    null, null, false, DocumentSyncChoice.Cancel);
            }
            var document = disk.ParsedDocument;
            if (document is null)
            {
                return new DocumentTransferResult(
                    DocumentTransferOutcome.Refused, null,
                    new DocumentSyncCheck(
                        DocumentSyncState.InvalidJson, null,
                        disk.Document?.Diagnostics, null, disk.BytesHash),
                    null, null, false, DocumentSyncChoice.Cancel);
            }
            return new DocumentTransferResult(
                DocumentTransferOutcome.Imported, document, null,
                disk.BytesHash, null, false, DocumentSyncChoice.Cancel);
        }

        /// <summary>
        /// Publishes <paramref name="output"/> at the human-selected
        /// <paramref name="resolvedPath"/> under the explicit-copy rules:
        /// an absent target is a create-only write, an existing parseable
        /// target requires <paramref name="confirmOverwrite"/> to answer
        /// <see cref="DocumentSyncChoice.OverwriteJson"/> for the exact
        /// byte revision presented, and an unparseable target is refused.
        /// The evaluate → confirm → bound-publish loop repeats while a
        /// race invalidates the presented revision — every presented
        /// confirmation applies to exactly the bytes it was shown.
        /// </summary>
        /// <param name="resolvedPath">The canonical absolute path the caller resolved; this layer performs no project-confinement check.</param>
        /// <param name="output">The prepared output the caller produced from the source document — built once; the loop never rebuilds it.</param>
        /// <param name="confirmOverwrite">
        /// The explicit-consent surface: null is the no-consent channel of
        /// an unattended invocation, under which an existing target is
        /// never overwritten.
        /// </param>
        /// <param name="publishProbe">
        /// Test seam invoked before each publish attempt — a planted
        /// change lands before <see cref="WorkflowDocumentFile.PublishReplace"/>'s
        /// own re-verification so the race is detected, and before
        /// <see cref="WorkflowDocumentFile.PublishCreate"/>'s publish move
        /// so a planted file is refused, never replaced. Production
        /// callers leave it null.
        /// </param>
        /// <exception cref="ArgumentNullException">A required argument is null.</exception>
        internal static DocumentTransferResult Export(
            string resolvedPath,
            DocumentPreparedOutput output,
            Func<DocumentSyncCheck, DocumentSyncChoice>? confirmOverwrite,
            Action<string>? publishProbe = null)
        {
            if (resolvedPath is null)
            {
                throw new ArgumentNullException(nameof(resolvedPath));
            }
            if (output is null)
            {
                throw new ArgumentNullException(nameof(output));
            }
            var outputKey = DocumentSyncEvaluation.OutputKey(output);
            var confirmationShown = false;
            var choice = DocumentSyncChoice.Cancel;
            for (;;)
            {
                var disk = WorkflowDocumentFile.Read(resolvedPath);
                if (disk.ErrorMessage is not null)
                {
                    return new DocumentTransferResult(
                        DocumentTransferOutcome.IoError, null,
                        new DocumentSyncCheck(
                            DocumentSyncState.IoError, null, null,
                            disk.ErrorMessage),
                        null, disk.ErrorMessage, confirmationShown, choice);
                }
                if (disk.Exists && string.Equals(
                        disk.BytesHash, outputKey, StringComparison.Ordinal))
                {
                    // The target already holds exactly these bytes: the
                    // re-execution reconciles with no write, no mtime
                    // change and no dialog — byte-equal content parses
                    // identically, so no parse check is owed.
                    return new DocumentTransferResult(
                        DocumentTransferOutcome.Exported, output.Document, null,
                        outputKey, null, confirmationShown, choice);
                }
                if (!disk.Exists)
                {
                    var created = WorkflowDocumentFile.PublishCreate(
                        resolvedPath, output.Output, publishProbe);
                    switch (created.Status)
                    {
                        case DocumentPublishStatus.Published:
                            return new DocumentTransferResult(
                                DocumentTransferOutcome.Exported, output.Document,
                                null, outputKey, null, confirmationShown, choice);
                        case DocumentPublishStatus.AlreadyExists:
                            // A file was planted between the absence check
                            // and the publish move — the loop re-evaluates it
                            // as an existing target; it is never overwritten
                            // without the confirm path below.
                            continue;
                        case DocumentPublishStatus.DurabilityUnproven:
                            return new DocumentTransferResult(
                                DocumentTransferOutcome.DurabilityUnproven,
                                output.Document, null, outputKey,
                                created.ErrorMessage, confirmationShown, choice);
                        default:
                            return new DocumentTransferResult(
                                DocumentTransferOutcome.IoError, null, null,
                                null, created.ErrorMessage,
                                confirmationShown, choice);
                    }
                }
                var diskDocument = disk.ParsedDocument;
                if (diskDocument is null)
                {
                    // An unparseable existing target is never overwritten —
                    // the same terminal refusal as the linked save (SPEC
                    // §0.6 SG-17); consent does not rescue it.
                    return new DocumentTransferResult(
                        DocumentTransferOutcome.Refused, null,
                        new DocumentSyncCheck(
                            DocumentSyncState.InvalidJson, null,
                            disk.Document?.Diagnostics, null, disk.BytesHash),
                        null, null, confirmationShown, choice);
                }
                var check = new DocumentSyncCheck(
                    DocumentSyncState.ExternalModification, diskDocument,
                    disk.Document?.Diagnostics, null, disk.BytesHash);
                if (confirmOverwrite is null)
                {
                    // No consent channel: an existing target is never
                    // overwritten without an explicit answer.
                    return new DocumentTransferResult(
                        DocumentTransferOutcome.Refused, null, check,
                        null, null, confirmationShown, choice);
                }
                confirmationShown = true;
                choice = confirmOverwrite(check);
                if (choice != DocumentSyncChoice.OverwriteJson)
                {
                    return new DocumentTransferResult(
                        DocumentTransferOutcome.Cancelled, null, check,
                        null, null, confirmationShown, choice);
                }
                // The consent binds to disk.BytesHash — the revision the
                // check presented. PublishReplace re-verifies exactly those
                // bytes immediately before the atomic replace: a race loses
                // the consent and the loop re-presents the new revision.
                publishProbe?.Invoke(resolvedPath);
                var published = WorkflowDocumentFile.PublishReplace(
                    resolvedPath, output.Output, disk.BytesHash!);
                switch (published.Status)
                {
                    case DocumentPublishStatus.Published:
                        return new DocumentTransferResult(
                            DocumentTransferOutcome.Exported, output.Document,
                            null, outputKey, null, confirmationShown, choice);
                    case DocumentPublishStatus.ChangedSinceRead:
                        continue;
                    case DocumentPublishStatus.DurabilityUnproven:
                        return new DocumentTransferResult(
                            DocumentTransferOutcome.DurabilityUnproven,
                            output.Document, null, outputKey,
                            published.ErrorMessage, confirmationShown, choice);
                    default:
                        return new DocumentTransferResult(
                            DocumentTransferOutcome.IoError, null, null,
                            null, published.ErrorMessage,
                            confirmationShown, choice);
                }
            }
        }
    }
}
