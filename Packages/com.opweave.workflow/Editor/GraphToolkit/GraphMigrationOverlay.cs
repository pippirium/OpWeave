#nullable enable

// T-W5.3-25 — pending explicit-migration overlay. The graph buffer does not
// own schemaVersion/id/title/description/tags/x-*; after migration Apply this
// carrier remembers the exact original→migrated pair. Export applies
// migration-only non-owned changes onto the current save base while preserving
// concurrent external edits. A member changed both ways refuses non-explicit
// overwrite rather than silently choosing a winner.

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;

namespace OpWeave.GraphToolkit
{
    internal static class GraphMigrationOverlay
    {
        internal static string CreateCarrier(
            JObject originalDocument, JObject migratedDocument, string sourceRevision)
        {
            if (originalDocument is null) throw new ArgumentNullException(nameof(originalDocument));
            if (migratedDocument is null) throw new ArgumentNullException(nameof(migratedDocument));
            if (sourceRevision is null) throw new ArgumentNullException(nameof(sourceRevision));
            return CanonicalJson.Serialize(new JObject
            {
                ["format"] = 1,
                ["sourceRevision"] = sourceRevision,
                ["original"] = originalDocument.DeepClone(),
                ["migrated"] = migratedDocument.DeepClone(),
            });
        }

        internal static WorkflowDocument NonOwnedBaseForExport(
            OpWeaveGraph graph,
            WorkflowDocument current,
            out IReadOnlyList<Diagnostic> diagnostics)
        {
            if (graph is null) throw new ArgumentNullException(nameof(graph));
            if (current is null) throw new ArgumentNullException(nameof(current));
            var diags = new List<Diagnostic>();
            diagnostics = diags;
            if (string.IsNullOrEmpty(graph.pendingMigrationJson)) return current;

            var parsed = CanonicalJson.Parse(graph.pendingMigrationJson);
            if (!parsed.Ok || parsed.Value is not JObject carrier ||
                carrier["original"] is not JObject originalToken ||
                carrier["migrated"] is not JObject migratedToken)
            {
                diags.Add(Refusal("$", "The pending migration record is malformed."));
                return current;
            }
            // The original token may declare an older schemaVersion whose
            // members are otherwise already in the shape the migration
            // accepted. Parse a schema-normalized copy solely as a structural
            // model; schemaVersion itself is compared from the raw tokens
            // below. A genuinely different old shape fails closed here rather
            // than guessing at members the current model cannot represent.
            var originalForRead = (JObject)originalToken.DeepClone();
            if (migratedToken["schemaVersion"] is not null)
            {
                originalForRead["schemaVersion"] = migratedToken["schemaVersion"]!.DeepClone();
            }
            var originalRead = WorkflowSerializer.Read(CanonicalJson.Serialize(originalForRead));
            var migratedRead = WorkflowSerializer.Read(CanonicalJson.Serialize(migratedToken));
            if (!originalRead.Ok || !migratedRead.Ok)
            {
                diags.Add(Refusal("$", "The pending migration record is unreadable."));
                return current;
            }
            var original = originalRead.Value!;
            var migrated = migratedRead.Value!;

            var originalSchemaVersion = originalToken["schemaVersion"] is JValue originalSchema &&
                originalSchema.Type == JTokenType.String
                    ? (string?)originalSchema.Value ?? original.SchemaVersion
                    : original.SchemaVersion;
            var schemaVersion = ChooseText(current.SchemaVersion, originalSchemaVersion,
                migrated.SchemaVersion, "schemaVersion", diags);
            var id = ChooseText(current.Id, original.Id, migrated.Id, "id", diags);
            var title = ChooseNullableText(current.Title, current.TitlePresence,
                original.Title, original.TitlePresence,
                migrated.Title, migrated.TitlePresence, "title", diags);
            var description = ChooseNullableText(current.Description, current.DescriptionPresence,
                original.Description, original.DescriptionPresence,
                migrated.Description, migrated.DescriptionPresence, "description", diags);
            var tags = ChooseTags(current, original, migrated, diags);
            var extensions = ChooseExtensions(current, original, migrated, diags);

            // GUI-owned values are rebuilt from the graph. Their presence
            // states, and layout notes the graph cannot represent, come from
            // the migrated document because Apply imported exactly that
            // document. Required nodes/controlEdges are placeholders replaced
            // by GraphJsonConverter before the exported document is created.
            var data = new WorkflowDocumentData
            {
                SchemaVersion = schemaVersion,
                Id = id,
                Title = title.Value,
                TitlePresence = title.Presence,
                Description = description.Value,
                DescriptionPresence = description.Presence,
                Tags = tags.Presence == MemberPresence.Present && tags.Value is not null
                    ? new List<string>(tags.Value)
                    : null,
                TagsPresence = tags.Presence,
                InputsPresence = migrated.InputsPresence,
                OutputsPresence = migrated.OutputsPresence,
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
                DataEdgesPresence = migrated.DataEdgesPresence,
                InputBindingsPresence = migrated.InputBindingsPresence,
                Layout = migrated.Layout,
                LayoutPresence = migrated.LayoutPresence,
                Extensions = extensions.Count == 0 ? null : extensions,
            };
            var adjusted = WorkflowDocument.Create(data);
            if (!adjusted.Ok)
            {
                diags.Add(Refusal("$", "The pending migration base is invalid."));
                return current;
            }
            return adjusted.Value!;
        }

        private readonly struct NullableTextChoice
        {
            internal NullableTextChoice(string? value, MemberPresence presence)
            {
                Value = value;
                Presence = presence;
            }
            internal string? Value { get; }
            internal MemberPresence Presence { get; }
        }

        private static string ChooseText(
            string current, string original, string migrated, string member,
            List<Diagnostic> diags)
        {
            if (string.Equals(original, migrated, StringComparison.Ordinal)) return current;
            if (string.Equals(current, original, StringComparison.Ordinal)) return migrated;
            diags.Add(Refusal("$." + member,
                "A pending migration change conflicts with an external document edit."));
            return migrated;
        }

        private static NullableTextChoice ChooseNullableText(
            string? current, MemberPresence currentPresence,
            string? original, MemberPresence originalPresence,
            string? migrated, MemberPresence migratedPresence,
            string member, List<Diagnostic> diags)
        {
            var migrationUnchanged = originalPresence == migratedPresence &&
                string.Equals(original, migrated, StringComparison.Ordinal);
            if (migrationUnchanged) return new NullableTextChoice(current, currentPresence);
            var externallyUnchanged = currentPresence == originalPresence &&
                string.Equals(current, original, StringComparison.Ordinal);
            if (externallyUnchanged) return new NullableTextChoice(migrated, migratedPresence);
            diags.Add(Refusal("$." + member,
                "A pending migration change conflicts with an external document edit."));
            return new NullableTextChoice(migrated, migratedPresence);
        }

        private readonly struct TagsChoice
        {
            internal TagsChoice(IReadOnlyList<string>? value, MemberPresence presence)
            {
                Value = value;
                Presence = presence;
            }
            internal IReadOnlyList<string>? Value { get; }
            internal MemberPresence Presence { get; }
        }

        private static TagsChoice ChooseTags(
            WorkflowDocument current, WorkflowDocument original, WorkflowDocument migrated,
            List<Diagnostic> diags)
        {
            bool Same(WorkflowDocument a, WorkflowDocument b) =>
                a.TagsPresence == b.TagsPresence && a.Tags.SequenceEqual(b.Tags, StringComparer.Ordinal);
            if (Same(original, migrated)) return new TagsChoice(current.Tags, current.TagsPresence);
            if (Same(current, original)) return new TagsChoice(migrated.Tags, migrated.TagsPresence);
            diags.Add(Refusal("$.tags",
                "A pending migration change conflicts with an external document edit."));
            return new TagsChoice(migrated.Tags, migrated.TagsPresence);
        }

        private static Dictionary<string, JToken> ChooseExtensions(
            WorkflowDocument current, WorkflowDocument original, WorkflowDocument migrated,
            List<Diagnostic> diags)
        {
            var keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var key in current.Extensions.Keys) keys.Add(key);
            foreach (var key in original.Extensions.Keys) keys.Add(key);
            foreach (var key in migrated.Extensions.Keys) keys.Add(key);
            var output = new Dictionary<string, JToken>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var hasCurrent = current.Extensions.TryGetValue(key, out var c);
                var hasOriginal = original.Extensions.TryGetValue(key, out var o);
                var hasMigrated = migrated.Extensions.TryGetValue(key, out var m);
                var migrationUnchanged = hasOriginal == hasMigrated &&
                    (!hasOriginal || o!.CanonicalText == m!.CanonicalText);
                if (migrationUnchanged)
                {
                    if (hasCurrent) output[key] = c!.ToToken();
                    continue;
                }
                var externallyUnchanged = hasCurrent == hasOriginal &&
                    (!hasCurrent || c!.CanonicalText == o!.CanonicalText);
                if (externallyUnchanged)
                {
                    if (hasMigrated) output[key] = m!.ToToken();
                    continue;
                }
                diags.Add(Refusal("$." + key,
                    "A pending migration change conflicts with an external document edit."));
                if (hasMigrated) output[key] = m!.ToToken();
            }
            return output;
        }

        private static Diagnostic Refusal(string jsonPath, string message) =>
            ErrorCodes.Create(ErrorCodes.OW_UNITY_002, message, jsonPath: jsonPath);
    }
}
