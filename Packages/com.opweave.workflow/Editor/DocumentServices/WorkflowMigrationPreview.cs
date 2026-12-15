#nullable enable

// T-W5.3-25 — lane-neutral explicit workflow migration preview (SPEC §A7,
// §H7 item 3, §0.6 SG-17). Reads caller-supplied text, runs WorkflowMigrator
// without mutating it, produces the exact original→migrated semantic diff and
// validates the migrated document before any buffer or file mutation. No file I/O.

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Migration;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.UnityAdapter;

namespace OpWeave.DocumentServices
{
    internal enum WorkflowMigrationPreviewStatus
    {
        Ready = 0,
        AlreadyCurrent = 1,
        UnreadableSource = 2,
        MigrationFailed = 3,
        InvalidMigratedDocument = 4,
        ValidationUnavailable = 5,
    }

    internal sealed class WorkflowMigrationPreview
    {
        internal WorkflowMigrationPreview(
            WorkflowMigrationPreviewStatus status,
            string sourceRevision,
            IReadOnlyList<MigrationChange>? orderedChanges,
            DocumentDiffResult? diff,
            IReadOnlyList<Diagnostic>? migrationDiagnostics,
            IReadOnlyList<Diagnostic>? validationDiagnostics,
            JObject? sourceDocument,
            JObject? migratedToken,
            string? migratedText,
            WorkflowDocument? migratedDocument,
            bool hasUnknownMembers)
        {
            Status = status;
            SourceRevision = sourceRevision;
            OrderedChanges = orderedChanges ?? Array.Empty<MigrationChange>();
            Diff = diff;
            MigrationDiagnostics = migrationDiagnostics ?? Array.Empty<Diagnostic>();
            ValidationDiagnostics = validationDiagnostics ?? Array.Empty<Diagnostic>();
            SourceDocument = sourceDocument;
            MigratedToken = migratedToken;
            MigratedText = migratedText;
            MigratedDocument = migratedDocument;
            HasUnknownMembers = hasUnknownMembers;
        }

        internal WorkflowMigrationPreviewStatus Status { get; }
        internal string SourceRevision { get; }
        internal IReadOnlyList<MigrationChange> OrderedChanges { get; }
        internal DocumentDiffResult? Diff { get; }
        internal IReadOnlyList<Diagnostic> MigrationDiagnostics { get; }
        internal IReadOnlyList<Diagnostic> ValidationDiagnostics { get; }
        internal JObject? SourceDocument { get; }
        internal JObject? MigratedToken { get; }
        internal string? MigratedText { get; }
        internal WorkflowDocument? MigratedDocument { get; }
        internal bool HasUnknownMembers { get; }

        // Ordinary §D validation errors are displayed and do not block an
        // explicit human Apply; unreadable output, failed/unavailable migration
        // validation and unknown members the model cannot preserve do block.
        internal bool CanApply =>
            Status == WorkflowMigrationPreviewStatus.Ready &&
            OrderedChanges.Count != 0 &&
            MigratedToken is not null &&
            MigratedText is not null &&
            MigratedDocument is not null &&
            !HasUnknownMembers;

        internal string? ApplyBlockedReason()
        {
            if (CanApply) return null;
            return Status switch
            {
                WorkflowMigrationPreviewStatus.AlreadyCurrent =>
                    "The workflow is already current; there is no migration to apply.",
                WorkflowMigrationPreviewStatus.UnreadableSource =>
                    "The workflow source could not be read as a JSON object.",
                WorkflowMigrationPreviewStatus.MigrationFailed =>
                    "The migration failed closed.",
                WorkflowMigrationPreviewStatus.InvalidMigratedDocument =>
                    "The migrated document is structurally unreadable.",
                WorkflowMigrationPreviewStatus.ValidationUnavailable =>
                    "The migrated document could not be validated in this editor state.",
                _ => HasUnknownMembers
                    ? "The migration output contains unknown members the document model cannot preserve."
                    : "The migration preview is not applicable.",
            };
        }
    }

    internal static class WorkflowMigrationPreviewBuilder
    {
        internal static WorkflowMigrationPreview Build(
            string sourceText,
            string sourceRevision,
            IReadOnlyList<IWorkflowMigration> workflowMigrations,
            IOperationMigrationCatalog operationMigrations,
            Func<Result<RunPolicyEnvironment>?> policyEnvironment,
            Func<RegistrySnapshot?> snapshotSource)
        {
            if (sourceText is null) throw new ArgumentNullException(nameof(sourceText));
            if (sourceRevision is null) throw new ArgumentNullException(nameof(sourceRevision));
            if (workflowMigrations is null) throw new ArgumentNullException(nameof(workflowMigrations));
            if (operationMigrations is null) throw new ArgumentNullException(nameof(operationMigrations));
            if (policyEnvironment is null) throw new ArgumentNullException(nameof(policyEnvironment));
            if (snapshotSource is null) throw new ArgumentNullException(nameof(snapshotSource));

            var strict = CanonicalJson.Parse(sourceText);
            if (!strict.Ok)
            {
                var syntax = strict.Diagnostics[0];
                return Failure(WorkflowMigrationPreviewStatus.UnreadableSource, sourceRevision,
                    ErrorCodes.Create(ErrorCodes.OW_WF_001, syntax.Message, jsonPath: syntax.JsonPath));
            }
            if (strict.Value is not JObject source)
            {
                return Failure(WorkflowMigrationPreviewStatus.UnreadableSource, sourceRevision,
                    ErrorCodes.Create(ErrorCodes.OW_WF_001,
                        "The workflow document root must be a JSON object.", jsonPath: "$"));
            }

            var sourceSnapshot = CanonicalJson.Serialize(source);
            var migrated = WorkflowMigrator.Migrate(source, workflowMigrations, operationMigrations);
            if (!migrated.Ok)
            {
                return new WorkflowMigrationPreview(
                    WorkflowMigrationPreviewStatus.MigrationFailed, sourceRevision, null, null,
                    migrated.Diagnostics, null, (JObject)source.DeepClone(), null, null, null, false);
            }
            if (CanonicalJson.Serialize(source) != sourceSnapshot)
            {
                return Failure(WorkflowMigrationPreviewStatus.MigrationFailed, sourceRevision,
                    ErrorCodes.Create(ErrorCodes.OW_WF_007,
                        "A migration mutated its input document.", jsonPath: "$"));
            }

            DocumentDiffResult diff;
            string migratedText;
            try
            {
                diff = WorkflowDocumentDiff.Compare(source, migrated.Value!.Document);
                migratedText = CanonicalJson.Serialize(migrated.Value.Document);
            }
            catch (Exception)
            {
                return Failure(WorkflowMigrationPreviewStatus.MigrationFailed, sourceRevision,
                    ErrorCodes.Create(ErrorCodes.OW_WF_007,
                        "A migration produced a document outside the JSON value model.", jsonPath: "$"));
            }

            var read = WorkflowSerializer.Read(migratedText);
            var hasUnknownMembers = HasUnknownMemberDiagnostic(read.Diagnostics);
            if (!read.Ok)
            {
                return new WorkflowMigrationPreview(
                    WorkflowMigrationPreviewStatus.InvalidMigratedDocument, sourceRevision,
                    migrated.Value.Changes, diff, null, read.Diagnostics,
                    (JObject)source.DeepClone(), (JObject)migrated.Value.Document.DeepClone(),
                    migratedText, null, hasUnknownMembers);
            }

            var outcome = DocumentValidation.Compile(
                () => read, policyEnvironment, snapshotSource,
                ValidationMode.Static, ActorKind.Human);
            var status = outcome.EnvironmentUnavailable || outcome.RegistryUnavailable
                ? WorkflowMigrationPreviewStatus.ValidationUnavailable
                : migrated.Value.Changes.Count == 0
                    ? WorkflowMigrationPreviewStatus.AlreadyCurrent
                    : WorkflowMigrationPreviewStatus.Ready;
            return new WorkflowMigrationPreview(
                status, sourceRevision, migrated.Value.Changes, diff, null, outcome.Diagnostics,
                (JObject)source.DeepClone(), (JObject)migrated.Value.Document.DeepClone(),
                migratedText, read.Value, hasUnknownMembers);
        }

        private static WorkflowMigrationPreview Failure(
            WorkflowMigrationPreviewStatus status, string revision, Diagnostic diagnostic) =>
            new WorkflowMigrationPreview(status, revision, null, null,
                new[] { diagnostic }, null, null, null, null, null, false);

        private static bool HasUnknownMemberDiagnostic(IReadOnlyList<Diagnostic> diagnostics)
        {
            for (var i = 0; i < diagnostics.Count; i++)
            {
                if (diagnostics[i].Code == ErrorCodes.OW_WF_006) return true;
            }
            return false;
        }
    }
}
