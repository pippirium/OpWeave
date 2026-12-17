#nullable enable

// T-W5.1-09 [Edit] production: Workflow Inputs/Outputs and inputBindings
// editing for the §H9 document-native editor. The pane is deliberately
// IMGUI like the node inspector; every commit goes through the immutable
// document edit methods and invalid references remain user content for
// validation to diagnose.

using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    internal sealed partial class LegacyWorkflowWindow
    {
        // The widget a Workflow Input's Type ID picks for its default.
        // As in the node inspector, the typed part is used only while the
        // current JsonValue is absent or already the kind the widget can
        // hold; every other value — and every type on demand — uses the
        // generic JSON editor mandated by SPEC §H9 仕様 5.
        internal enum InputDefaultPart
        {
            Text,
            Bool,
            Int,
            Float,
            Json,
        }

        private bool _showWorkflowIO = true;
        private readonly Dictionary<string, string> _ioDefaultDrafts =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _ioDefaultRawMode =
            new HashSet<string>(StringComparer.Ordinal);
        private string _newBindingInput = "";
        private string _newBindingNode = "";
        private string _newBindingPort = "";

        private void DrawWorkflowIO(WorkflowDocument document)
        {
            _showWorkflowIO = EditorGUILayout.Foldout(
                _showWorkflowIO, "Workflow Inputs / Outputs", true);
            if (!_showWorkflowIO)
            {
                return;
            }

            EditorGUILayout.LabelField("Inputs", EditorStyles.boldLabel);
            foreach (var input in document.Inputs)
            {
                DrawWorkflowInput(document, input);
            }
            if (GUILayout.Button("Add Input"))
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                    document, null,
                    new WorkflowInput(
                        UniqueId(document.Inputs, "input"), "core.Json", false)));
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Input bindings", EditorStyles.boldLabel);
            for (var i = 0; i < document.InputBindings.Count; i++)
            {
                var binding = document.InputBindings[i];
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(
                        binding.FromInput + " → " + binding.To.Node + "." + binding.To.Port);
                    if (GUILayout.Button("Remove", GUILayout.Width(64f)))
                    {
                        ApplyEdit(LegacyDocumentEdits.RemoveInputBindingAt(document, i));
                    }
                }
            }
            _newBindingInput = EditorGUILayout.TextField("new input", _newBindingInput);
            _newBindingNode = EditorGUILayout.TextField("new node", _newBindingNode);
            _newBindingPort = EditorGUILayout.TextField("new port", _newBindingPort);
            using (new EditorGUI.DisabledScope(
                _newBindingInput.Length == 0 || _newBindingNode.Length == 0 ||
                _newBindingPort.Length == 0))
            {
                if (GUILayout.Button("Add Binding"))
                {
                    ApplyEdit(LegacyDocumentEdits.AddInputBinding(
                        document,
                        new InputBinding(
                            _newBindingInput,
                            new PortRef(_newBindingNode, _newBindingPort))));
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Outputs", EditorStyles.boldLabel);
            foreach (var output in document.Outputs)
            {
                DrawWorkflowOutput(document, output);
            }
            if (GUILayout.Button("Add Output"))
            {
                var node = document.Nodes.Count == 0 ? "" : document.Nodes[0].Id;
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowOutput(
                    document, null,
                    new WorkflowOutput(
                        UniqueId(document.Outputs, "output"),
                        new PortRef(node, "out"))));
            }
        }

        private void DrawWorkflowInput(WorkflowDocument document, WorkflowInput input)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(input.Id, EditorStyles.boldLabel);
                if (GUILayout.Button("Delete", GUILayout.Width(58f)))
                {
                    ApplyEdit(LegacyDocumentEdits.DeleteWorkflowInput(document, input.Id));
                    EditorGUILayout.EndVertical();
                    return;
                }
            }
            var nextId = EditorGUILayout.DelayedTextField("id", input.Id);
            if (nextId != input.Id)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                    document, input.Id, input with { Id = nextId }));
            }
            var nextType = EditorGUILayout.DelayedTextField("type", input.Type);
            if (nextType != input.Type)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                    document, input.Id, input with { Type = nextType }));
            }
            var nextRequired = EditorGUILayout.Toggle("required", input.Required);
            if (nextRequired != input.Required)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                    document, input.Id, input with { Required = nextRequired }));
            }
            var description = input.Description ?? "";
            var nextDescription = EditorGUILayout.DelayedTextField("description", description);
            if (nextDescription != description)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                    document, input.Id,
                    input with { Description = nextDescription.Length == 0 ? null : nextDescription }));
            }
            DrawInputDefault(document, input);
            EditorGUILayout.EndVertical();
        }

        private void DrawInputDefault(WorkflowDocument document, WorkflowInput input)
        {
            var hasDefault = input.Default is not null;
            var nextHasDefault = EditorGUILayout.Toggle("has default", hasDefault);
            if (nextHasDefault != hasDefault)
            {
                JsonValue? replacement = null;
                if (nextHasDefault)
                {
                    replacement = JsonValue.Parse("null").Value;
                }
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                    document, input.Id, input with { Default = replacement }));
                return;
            }
            if (!hasDefault)
            {
                return;
            }

            // The §H9 仕様 5 escape hatch: even a bool/string/number with a
            // typed part can be edited as generic JSON, so explicit null,
            // objects, arrays and type-invalid values are never unreachable.
            var key = input.Id;
            var raw = _ioDefaultRawMode.Contains(key);
            var nextRaw = EditorGUILayout.Toggle("edit default as JSON", raw);
            if (nextRaw != raw)
            {
                SetInputDefaultRawMode(key, nextRaw);
            }

            switch (InputDefaultPartForEdit(input))
            {
                case InputDefaultPart.Bool:
                    DrawInputDefaultBool(document, input, key);
                    break;
                case InputDefaultPart.Int:
                case InputDefaultPart.Float:
                    DrawInputDefaultNumber(document, input, key);
                    break;
                case InputDefaultPart.Text:
                    DrawInputDefaultText(document, input, key);
                    break;
                default:
                    DrawInputDefaultJson(document, input, key);
                    break;
            }
        }

        // The widget a Workflow Input default's Type ID picks — only when
        // the current default is absent or already the kind the widget can
        // hold. A kept type-invalid value always renders through the generic
        // JSON editor so the typed widget cannot rewrite or hide it.
        internal static InputDefaultPart InputDefaultPartFor(
            string type, bool hasDefault, JsonValue? value)
        {
            var tokenType = hasDefault && value is not null
                ? value.ToToken().Type
                : (JTokenType?)null;
            switch (type)
            {
                case "core.Bool":
                    return tokenType is null or JTokenType.Boolean
                        ? InputDefaultPart.Bool
                        : InputDefaultPart.Json;
                case "core.Int":
                    return tokenType is null or JTokenType.Integer
                        ? InputDefaultPart.Int
                        : InputDefaultPart.Json;
                case "core.Float":
                    return tokenType is null or JTokenType.Integer or JTokenType.Float
                        ? InputDefaultPart.Float
                        : InputDefaultPart.Json;
                case "core.String":
                case "unity.AssetPath":
                case "unity.TypeName":
                case "unity.HierarchyPath":
                    return tokenType is null or JTokenType.String
                        ? InputDefaultPart.Text
                        : InputDefaultPart.Json;
                default:
                    return InputDefaultPart.Json;
            }
        }

        // The effective part after the user's generic-JSON choice. Internal
        // so the EditMode tests can pin the reachability rule without driving
        // IMGUI repaint state.
        internal InputDefaultPart InputDefaultPartForEdit(WorkflowInput input)
        {
            if (input is null)
            {
                throw new ArgumentNullException(nameof(input));
            }
            return _ioDefaultRawMode.Contains(input.Id)
                ? InputDefaultPart.Json
                : InputDefaultPartFor(input.Type, input.Default is not null, input.Default);
        }

        internal void SetInputDefaultRawMode(string inputId, bool enabled)
        {
            if (inputId is null)
            {
                throw new ArgumentNullException(nameof(inputId));
            }
            if (enabled)
            {
                _ioDefaultRawMode.Add(inputId);
            }
            else
            {
                _ioDefaultRawMode.Remove(inputId);
            }
            _ioDefaultDrafts.Remove(inputId);
        }

        private void DrawInputDefaultBool(
            WorkflowDocument document, WorkflowInput input, string key)
        {
            var current = input.Default!.ToToken().Value<bool>();
            var next = EditorGUILayout.Toggle("default", current);
            if (next != current)
            {
                CommitInputDefaultText(document, input, key, next ? "true" : "false");
            }
        }

        private void DrawInputDefaultText(
            WorkflowDocument document, WorkflowInput input, string key)
        {
            var current = input.Default!.ToToken().Value<string>() ?? "";
            var next = EditorGUILayout.DelayedTextField("default", current);
            if (next != current)
            {
                CommitInputDefaultText(
                    document, input, key, CanonicalJson.Serialize(new JValue(next)));
            }
        }

        // Int and Float share the inspector's numeric text part: committed
        // text must be an invariant-culture number and a Canonical JSON
        // number, and the stored JsonValue is the parsed token itself. An
        // Int input can therefore keep a fractional JSON number for the
        // OW-TYPE-003 display instead of being silently coerced.
        private void DrawInputDefaultNumber(
            WorkflowDocument document, WorkflowInput input, string key)
        {
            var current = input.Default!.ToToken().ToString(Newtonsoft.Json.Formatting.None);
            _ioDefaultDrafts.TryGetValue(key, out var draft);
            var shown = draft ?? current;
            var next = EditorGUILayout.DelayedTextField("default", shown);
            if (next == shown)
            {
                return;
            }
            if (TryParseInputDefaultNumber(next, out var parsed, out var error) &&
                parsed is not null)
            {
                ApplyInputDefault(document, input, key, parsed);
            }
            else
            {
                _ioDefaultDrafts[key] = next;
                OnRejectedEdits(new[]
                {
                    error ?? ErrorCodes.Create(
                        ErrorCodes.OW_WF_001,
                        "The workflow input default does not parse as a JSON number."),
                });
            }
        }

        // The generic JSON editor available for every Workflow Input type.
        // Invalid text remains as the draft and the document is unchanged
        // (SG-02); explicit null is valid user content and round-trips as
        // default:null rather than meaning an absent default.
        private void DrawInputDefaultJson(
            WorkflowDocument document, WorkflowInput input, string key)
        {
            var current = input.Default!.CanonicalText;
            _ioDefaultDrafts.TryGetValue(key, out var draft);
            var shown = draft ?? current;
            var next = EditorGUILayout.DelayedTextField("default JSON", shown);
            if (next != shown)
            {
                CommitInputDefaultText(document, input, key, next);
            }
        }

        internal static bool TryParseInputDefaultNumber(
            string text, out JsonValue? value, out Diagnostic? error)
        {
            var numeric = double.TryParse(
                text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
            var parsed = JsonValue.Parse(text);
            var jsonNumber = parsed.Value?.ToToken() is JValue
            {
                Type: JTokenType.Integer or JTokenType.Float
            };
            if (numeric && parsed.Ok && jsonNumber)
            {
                value = parsed.Value;
                error = null;
                return true;
            }

            value = null;
            var reason = !parsed.Ok
                ? parsed.Diagnostics.Count == 0
                    ? "invalid JSON text"
                    : parsed.Diagnostics[0].Message
                : !jsonNumber
                    ? "the value is not a JSON number"
                    : "the text is not an invariant-culture number";
            error = ErrorCodes.Create(
                ErrorCodes.OW_WF_001,
                "The workflow input default does not parse as a JSON number: " + reason);
            return false;
        }

        private void CommitInputDefaultText(
            WorkflowDocument document, WorkflowInput input, string key, string text)
        {
            var parsed = JsonValue.Parse(text);
            if (parsed.Ok && parsed.Value is not null)
            {
                ApplyInputDefault(document, input, key, parsed.Value);
                return;
            }

            _ioDefaultDrafts[key] = text;
            var reason = parsed.Diagnostics.Count == 0
                ? "invalid JSON text"
                : parsed.Diagnostics[0].Message;
            OnRejectedEdits(new[]
            {
                ErrorCodes.Create(
                    ErrorCodes.OW_WF_001,
                    "The workflow input default does not parse as JSON: " + reason),
            });
        }

        private void ApplyInputDefault(
            WorkflowDocument document, WorkflowInput input, string key, JsonValue value)
        {
            _ioDefaultDrafts.Remove(key);
            ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                document, input.Id, input with { Default = value }));
        }

        private void DrawWorkflowOutput(WorkflowDocument document, WorkflowOutput output)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(output.Id, EditorStyles.boldLabel);
                if (GUILayout.Button("Delete", GUILayout.Width(58f)))
                {
                    ApplyEdit(LegacyDocumentEdits.DeleteWorkflowOutput(document, output.Id));
                    EditorGUILayout.EndVertical();
                    return;
                }
            }
            var nextId = EditorGUILayout.DelayedTextField("id", output.Id);
            if (nextId != output.Id)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowOutput(
                    document, output.Id, output with { Id = nextId }));
            }
            var node = EditorGUILayout.DelayedTextField("from.node", output.From.Node);
            if (node != output.From.Node)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowOutput(
                    document, output.Id,
                    output with { From = new PortRef(node, output.From.Port) }));
            }
            var port = EditorGUILayout.DelayedTextField("from.port", output.From.Port);
            if (port != output.From.Port)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowOutput(
                    document, output.Id,
                    output with { From = new PortRef(output.From.Node, port) }));
            }
            var description = output.Description ?? "";
            var nextDescription = EditorGUILayout.DelayedTextField("description", description);
            if (nextDescription != description)
            {
                ApplyEdit(LegacyDocumentEdits.UpsertWorkflowOutput(
                    document, output.Id,
                    output with { Description = nextDescription.Length == 0 ? null : nextDescription }));
            }
            EditorGUILayout.EndVertical();
        }

        // Drops editing state that is meaningful only for the document the
        // user was looking at. RebuildFromDocument calls this when reload or
        // import replaces that document, mirroring the inspector's Reset
        // boundary so invalid drafts and JSON-mode flags cannot bleed across.
        private void ResetWorkflowIOState()
        {
            _ioDefaultDrafts.Clear();
            _ioDefaultRawMode.Clear();
        }

        private static string UniqueId<T>(IReadOnlyList<T> existing, string prefix)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in existing)
            {
                switch (item)
                {
                    case WorkflowInput input: used.Add(input.Id); break;
                    case WorkflowOutput output: used.Add(output.Id); break;
                }
            }
            for (var i = 1;; i++)
            {
                var candidate = prefix + i;
                if (!used.Contains(candidate)) return candidate;
            }
        }

        // Test-facing funnels: the same ApplyEdit path the IMGUI controls use.
        internal LegacyEditResult UpsertInputEdit(
            string? originalId, WorkflowInput input) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.UpsertWorkflowInput(
                    document, originalId, input))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());

        internal LegacyEditResult DeleteInputEdit(string inputId) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.DeleteWorkflowInput(document, inputId))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());

        internal LegacyEditResult UpsertOutputEdit(
            string? originalId, WorkflowOutput output) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.UpsertWorkflowOutput(
                    document, originalId, output))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());

        internal LegacyEditResult DeleteOutputEdit(string outputId) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.DeleteWorkflowOutput(document, outputId))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());

        internal LegacyEditResult AddBindingEdit(InputBinding binding) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.AddInputBinding(document, binding))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());

        internal LegacyEditResult RemoveBindingAtEdit(int index) =>
            Document is { } document
                ? ApplyEdit(LegacyDocumentEdits.RemoveInputBindingAt(document, index))
                : LegacyEditResult.Rejected(Array.Empty<Diagnostic>());
    }
}
