#nullable enable

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The merged write prepared for publication: the document the merge
    /// produced (the new baseline a MarkSynced-style record stores) and
    /// the §A3 output bytes carrying the non-owned members byte-exactly.
    /// </summary>
    internal sealed class DocumentPreparedOutput
    {
        internal DocumentPreparedOutput(
            WorkflowDocument document, WorkflowDocumentFile.Output output)
        {
            Document = document;
            Output = output;
        }

        internal WorkflowDocument Document { get; }

        internal WorkflowDocumentFile.Output Output { get; }
    }

    /// <summary>
    /// The outcome of building a <see cref="DocumentPreparedOutput"/>:
    /// <see cref="Ok"/> is the merge's own result (diagnostics travel
    /// separately — the caller decides whether warned carried items make
    /// the build a conflict or an explicit overwrite accepts the drop).
    /// </summary>
    internal sealed class DocumentPreparedBuild
    {
        internal bool Ok;

        internal IReadOnlyList<Diagnostic> Diagnostics = Array.Empty<Diagnostic>();

        internal DocumentPreparedOutput? Value;
    }

    /// <summary>What one locked evaluation of the save target says to do.</summary>
    internal enum DocumentSaveAction
    {
        /// <summary>The file's GUI-owned projection matches the baseline (or the file reconciles byte-exactly): the merged write proceeds.</summary>
        Merge = 0,

        /// <summary>A human-resolvable conflict: the check carries the disk state.</summary>
        Conflict = 1,

        /// <summary>A terminal refusal — unparseable JSON is never overwritten, even with consent (SPEC §0.6 SG-17).</summary>
        Refused = 2,
    }

    /// <summary>One locked evaluation of the save target.</summary>
    internal sealed class DocumentSaveEvaluation
    {
        internal DocumentSaveAction Action;

        internal WorkflowDocumentFile.DiskRead? Disk;

        internal DocumentPreparedOutput? Output;

        internal DocumentSyncCheck? Check;

        internal DocumentSaveStatus? SaveStatus;
    }

    /// <summary>
    /// The presentation-neutral revision/conflict evaluation of SPEC §0.6
    /// SG-17 and §H7 item 3: classifies a disk read against a recorded
    /// owned-projection baseline, evaluates a locked save target, builds
    /// the merged output and composes the decision-key material that
    /// binds a remembered choice to an exact (P, B, output, R) request.
    /// </summary>
    internal static class DocumentSyncEvaluation
    {
        /// <summary>
        /// The output key a decision binds to when no document can be
        /// produced — the build was refused or nothing exists to carry.
        /// </summary>
        internal const string UnemittableOutputKey = "unemittable";

        /// <summary>
        /// Maps a disk read to a <see cref="DocumentSyncCheck"/> against
        /// <paramref name="baselineOwnedHash"/> — the stored GUI-owned
        /// projection hash, or null when no baseline exists at all.
        /// </summary>
        internal static DocumentSyncCheck Classify(
            WorkflowDocumentFile.DiskRead disk, string? baselineOwnedHash)
        {
            if (disk.ErrorMessage is not null)
            {
                return new DocumentSyncCheck(
                    DocumentSyncState.IoError, null, null, disk.ErrorMessage,
                    null, disk.Text);
            }
            if (!disk.Exists)
            {
                return new DocumentSyncCheck(
                    DocumentSyncState.Missing, null, null, null,
                    JsonSaveCoordinator.IntentBaseAbsent, disk.Text);
            }
            var diskDoc = disk.ParsedDocument;
            if (diskDoc is null)
            {
                return new DocumentSyncCheck(
                    DocumentSyncState.InvalidJson, null,
                    disk.Document?.Diagnostics, null, disk.BytesHash, disk.Text);
            }
            var inSync = baselineOwnedHash is not null && string.Equals(
                WorkflowDocumentFile.GuiOwnedHash(diskDoc), baselineOwnedHash,
                StringComparison.Ordinal);
            return new DocumentSyncCheck(
                inSync ? DocumentSyncState.InSync : DocumentSyncState.ExternalModification,
                diskDoc, disk.Document?.Diagnostics, null, disk.BytesHash,
                disk.Text);
        }

        /// <summary>
        /// The locked evaluation of the save target (SPEC §0.6 SG-17):
        /// invalid JSON is a terminal refusal; a missing file or a
        /// diverged GUI-owned projection is a conflict; an equal
        /// projection merges — unless the document production itself
        /// refuses to re-emit carried items, which is the
        /// UnemittableDocument conflict only a human overwrite resolves.
        /// <paramref name="buildPrepared"/> produces the merged document
        /// over a non-owned source with the carry text — the caller's
        /// document producer composed with
        /// <see cref="BuildPrepared(Result{WorkflowDocument}, string?)"/>.
        /// </summary>
        internal static DocumentSaveEvaluation EvaluateForSave(
            WorkflowDocumentFile.DiskRead disk,
            string? baselineOwnedHash,
            Func<WorkflowDocument, string?, DocumentPreparedBuild> buildPrepared)
        {
            if (disk.ErrorMessage is not null)
            {
                return new DocumentSaveEvaluation
                {
                    Action = DocumentSaveAction.Refused,
                    Check = new DocumentSyncCheck(
                        DocumentSyncState.IoError, null, null, disk.ErrorMessage,
                        null, disk.Text),
                };
            }
            if (!disk.Exists)
            {
                return new DocumentSaveEvaluation
                {
                    Action = DocumentSaveAction.Conflict,
                    Disk = disk,
                    Check = new DocumentSyncCheck(
                        DocumentSyncState.Missing, null, null, null,
                        JsonSaveCoordinator.IntentBaseAbsent, disk.Text),
                };
            }
            var diskDoc = disk.ParsedDocument;
            if (diskDoc is null)
            {
                return new DocumentSaveEvaluation
                {
                    Action = DocumentSaveAction.Refused,
                    Disk = disk,
                    Check = new DocumentSyncCheck(
                        DocumentSyncState.InvalidJson, null,
                        disk.Document?.Diagnostics, null, disk.BytesHash,
                        disk.Text),
                    SaveStatus = DocumentSaveStatus.InvalidJson,
                };
            }
            var guiMatches = string.Equals(
                WorkflowDocumentFile.GuiOwnedHash(diskDoc),
                baselineOwnedHash ?? "",
                StringComparison.Ordinal);
            if (!guiMatches)
            {
                return new DocumentSaveEvaluation
                {
                    Action = DocumentSaveAction.Conflict,
                    Disk = disk,
                    Check = new DocumentSyncCheck(
                        DocumentSyncState.ExternalModification,
                        diskDoc, disk.Document?.Diagnostics, null, disk.BytesHash,
                        disk.Text),
                };
            }
            var built = buildPrepared(diskDoc, disk.Text);
            if (!built.Ok || built.Diagnostics.Count != 0)
            {
                return new DocumentSaveEvaluation
                {
                    Action = DocumentSaveAction.Conflict,
                    Disk = disk,
                    Check = new DocumentSyncCheck(
                        DocumentSyncState.UnemittableDocument, diskDoc,
                        built.Diagnostics, null, disk.BytesHash, disk.Text),
                };
            }
            return new DocumentSaveEvaluation
            {
                Action = DocumentSaveAction.Merge,
                Disk = disk,
                Output = built.Value,
            };
        }

        /// <summary>
        /// The monolith's build step: a merge result over a non-owned
        /// source, then the §A3 writer's output with the carried members'
        /// raw text preserved byte-exactly (SPEC §0.6 SG-17, §H7 item 3).
        /// </summary>
        internal static DocumentPreparedBuild BuildPrepared(
            Result<WorkflowDocument> merged, string? carryText)
        {
            if (!merged.Ok)
            {
                return new DocumentPreparedBuild
                {
                    Ok = false,
                    Diagnostics = merged.Diagnostics,
                };
            }
            var output = WorkflowDocumentFile.BuildOutput(merged.Value!, carryText);
            return new DocumentPreparedBuild
            {
                Ok = true,
                Diagnostics = merged.Diagnostics,
                Value = new DocumentPreparedOutput(merged.Value!, output),
            };
        }

        /// <summary>
        /// The byte-hash output key a decision binds to — the "output" of
        /// the (P, B, output, R) request key.
        /// </summary>
        internal static string OutputKey(DocumentPreparedOutput output) =>
            JsonSaveCoordinator.Sha256Hex(output.Output.Bytes);

        /// <summary>
        /// The identity of a §H7 item-3 save request and of the decision
        /// that answers it: the resolved target P, the presented disk
        /// revision R, the byte hash of the output the request would
        /// publish and the baseline B the request was made against. Any
        /// change to the file, the produced projection or the path yields
        /// a different key, so a remembered decision can never outlive
        /// the exact request it was made for.
        /// </summary>
        internal static string DecisionKey(
            string resolvedPath,
            DocumentSyncCheck check,
            string outputKey,
            string? baselineOwnedHash) =>
            string.Concat(
                resolvedPath, "|",
                check.PresentedRevision ?? JsonSaveCoordinator.IntentBaseAbsent, "|",
                outputKey, "|",
                baselineOwnedHash ?? "none");
    }
}
