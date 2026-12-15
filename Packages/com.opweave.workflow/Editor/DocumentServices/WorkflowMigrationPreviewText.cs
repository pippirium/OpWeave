#nullable enable

// T-W5.3-25 — complete redacted migration-preview rendering. Unlike the
// bounded conflict dialog, no entry cap or value truncation is applied: the
// human consents to exactly this ordered output. Values remain credential
// masked and document text is control-escaped.

using System.Collections.Generic;
using System.Globalization;
using System.Text;
using OpWeave.Core;
using OpWeave.Core.Migration;

namespace OpWeave.DocumentServices
{
    internal static class WorkflowMigrationPreviewText
    {
        internal static string RenderOrderedChanges(IReadOnlyList<MigrationChange> changes)
        {
            if (changes.Count == 0) return "(no migration steps)";
            var sb = new StringBuilder();
            for (var i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                sb.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(". ");
                if (change.Kind == MigrationChangeKind.SchemaVersion)
                {
                    sb.Append("schemaVersion ").Append(change.FromVersion)
                        .Append(" -> ").Append(change.ToVersion);
                }
                else
                {
                    sb.Append("node ").Append(Escape(change.NodeId ?? "(unknown)"))
                        .Append(" operation ").Append(Escape(change.OperationId ?? "(unknown)"))
                        .Append(" version ").Append(change.FromVersion)
                        .Append(" -> ").Append(change.ToVersion);
                }
                if (i + 1 < changes.Count) sb.Append('\n');
            }
            return sb.ToString();
        }

        internal static string RenderDiff(DocumentDiffResult? diff)
        {
            if (diff is null) return "(no migrated document to diff)";
            if (!diff.Compared) return "(the migration output could not be compared as a workflow document)";
            if (diff.Changes.Count == 0) return "(no member-level differences were classified)";
            var sb = new StringBuilder();
            for (var i = 0; i < diff.Changes.Count; i++)
            {
                if (i != 0) sb.Append('\n');
                sb.Append(RenderChange(diff.Changes[i]));
            }
            return sb.ToString();
        }

        internal static string RenderChange(DocumentChange change)
        {
            var kind = WorkflowDocumentDiff.KindName(change.Kind);
            var path = Escape(change.Path);
            if (change.Category == DocumentChangeCategory.MemberPresence)
            {
                return kind + " presence of " + path + ": " +
                    (string?)change.From + " -> " + (string?)change.To;
            }
            var line = kind + " " + path;
            switch (change.Kind)
            {
                case DocumentChangeKind.Changed:
                    return line + ": " + Value(change.From) + " -> " + Value(change.To);
                case DocumentChangeKind.Added when change.To is not null:
                    return line + ": " + Value(change.To);
                case DocumentChangeKind.Removed when change.From is not null:
                    return line + ": " + Value(change.From);
                default:
                    return line;
            }
        }

        internal static string RenderDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
        {
            if (diagnostics.Count == 0) return "(no diagnostics)";
            var sb = new StringBuilder();
            for (var i = 0; i < diagnostics.Count; i++)
            {
                if (i != 0) sb.Append('\n');
                var d = diagnostics[i];
                sb.Append(d.Severity.ToString().ToLowerInvariant()).Append(' ')
                    .Append(d.Code).Append(' ')
                    .Append(Escape(d.Message));
                if (!string.IsNullOrEmpty(d.JsonPath))
                {
                    sb.Append(" at ").Append(Escape(d.JsonPath!));
                }
                if (!string.IsNullOrEmpty(d.NodeId))
                {
                    sb.Append(" node ").Append(Escape(d.NodeId!));
                }
            }
            return sb.ToString();
        }

        private static string Value(Newtonsoft.Json.Linq.JToken? token) =>
            token is null
                ? "(none)"
                : DocumentConflictDiffText.EscapeControlText(
                    CredentialMask.MaskText(CanonicalJson.Serialize(token)));

        private static string Escape(string text) =>
            DocumentConflictDiffText.EscapeControlText(CredentialMask.MaskText(text));
    }
}
