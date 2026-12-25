#nullable enable

// T-W5.1-05 [Edit] production: the §H9 仕様 5 node inspector — an IMGUI
// panel that shows, for every input port, name, Type ID, required,
// default and the current supply source (parameter / data edge /
// inputBinding / default / Missing), plus the editing surface:
// type-specific parts for the §B3 primitives and the generic JSON
// editor every type must offer. Written values are the user's own
// JsonValue — never Codec-Normalized; clearing returns the port to
// Missing; unparseable text leaves the document unchanged with an
// OW-WF-001 diagnostic; a kept value whose type does not fit is shown
// with the Codec Validate diagnostics (OW-TYPE-003).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The per-node inspector pane (SPEC §H9 仕様 5). Purely IMGUI: the
    /// window calls <see cref="Draw"/> inside its OnGUI with the current
    /// document, snapshot and selected node id; edits go back through the
    /// <see cref="SetParameter"/>/<see cref="ClearParameter"/> funnels so
    /// every write is a document edit the window adopts (or rejects and
    /// lists). No state is read back from the view.
    /// </summary>
    internal sealed class LegacyInspector
    {
        // The widget a port's Type ID picks (§H9 仕様 5: dedicated parts
        // for the §B3 primitives, the generic JSON editor for everything
        // else — and for every type on demand).
        private enum Part
        {
            Text,
            Bool,
            Int,
            Float,
            Json,
        }

        // nodeId\0port → the text the field currently holds: a draft that
        // failed to parse stays visible (SG-02 keeps the document
        // unchanged; dropping the user's text would hide the rejection),
        // and a JSON-mode edit buffer survives repaint.
        private readonly Dictionary<string, string> _drafts =
            new Dictionary<string, string>(StringComparer.Ordinal);

        // nodeId\0port where the user picked the generic JSON editor over
        // the type-specific part — every type must offer it (§H9 仕様 5).
        private readonly HashSet<string> _rawMode =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// The window's parameter funnel: (nodeId, port, token) → the
        /// document edit's result. The token is exactly what the user
        /// entered — no Normalize anywhere on this path.
        /// </summary>
        internal Func<string, string, JToken, LegacyEditResult>? SetParameter;

        /// <summary>The window's clear funnel: (nodeId, port) → the document edit's result.</summary>
        internal Func<string, string, LegacyEditResult>? ClearParameter;

        /// <summary>Rejected-edit diagnostics the window lists (OW-WF-001 parse failures).</summary>
        internal Action<IReadOnlyList<Diagnostic>>? Rejected;

        /// <summary>
        /// Drops every draft and raw-mode flag — called when the
        /// inspected node changes so no stale text bleeds across nodes.
        /// </summary>
        internal void Reset()
        {
            _drafts.Clear();
            _rawMode.Clear();
        }

        /// <summary>
        /// The input ports the pane has a row for: those of
        /// <paramref name="descriptor"/> (null while the Operation is not
        /// registered), then every parameter it does not declare, so nothing in
        /// the document is hidden or unreachable.
        /// </summary>
        internal static (IReadOnlyList<PortDescriptor>? Declared, IReadOnlyList<string> Undeclared)
            PortsOf(NodeModel model, OperationDescriptor? descriptor) =>
            (descriptor?.Inputs, model.Parameters.Keys
                .Where(name => descriptor is null ||
                    descriptor.Inputs.All(port => port.Name != name))
                .ToList());

        /// <summary>
        /// Draws the inspector for node <paramref name="nodeId"/> of
        /// <paramref name="document"/> — its header and one row per port of
        /// <paramref name="ports"/> (<see cref="PortsOf"/>).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> or <paramref name="nodeId"/> is null.</exception>
        internal void Draw(
            WorkflowDocument document,
            RegistrySnapshot? snapshot,
            (IReadOnlyList<PortDescriptor>? Declared, IReadOnlyList<string> Undeclared) ports,
            string nodeId)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (nodeId is null)
            {
                throw new ArgumentNullException(nameof(nodeId));
            }
            NodeModel? model = null;
            foreach (var candidate in document.Nodes)
            {
                if (string.Equals(candidate.Id, nodeId, StringComparison.Ordinal))
                {
                    model = candidate;
                    break;
                }
            }
            if (model is null)
            {
                EditorGUILayout.HelpBox(
                    "The selected node is not in the document.",
                    MessageType.Info);
                return;
            }

            EditorGUILayout.LabelField(
                "Node", model.Id.Length != 0 ? model.Id : "(unnamed)");
            EditorGUILayout.LabelField(
                "Operation", model.Operation + " v" + model.Version);
            if (model.Label is { } label)
            {
                EditorGUILayout.LabelField("Label", label);
            }

            if (ports.Declared is null)
            {
                EditorGUILayout.HelpBox(
                    model.Operation +
                    " is not in the registry snapshot (OW-OP-001); " +
                    "its parameters, edges and position are preserved.",
                    MessageType.Warning);
            }
            else
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Input ports", EditorStyles.boldLabel);
                foreach (var port in ports.Declared)
                {
                    DrawPort(document, snapshot, model, port);
                }
            }

            // Parameters the descriptor does not declare are document
            // content — shown and editable through the generic editor,
            // never hidden (§H9 仕様 5: nothing silently dropped).
            if (ports.Undeclared.Count != 0)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField(
                    "Parameters without a declared port",
                    EditorStyles.boldLabel);
                foreach (var name in ports.Undeclared)
                {
                    DrawPort(document, snapshot, model, null, name);
                }
            }
        }

        private void DrawPort(
            WorkflowDocument document,
            RegistrySnapshot? snapshot,
            NodeModel model,
            PortDescriptor? port,
            string? undeclaredName = null)
        {
            var portName = port?.Name ?? undeclaredName!;
            var key = model.Id + "\0" + portName;
            var hasParameter = model.Parameters.TryGetValue(portName, out var value);

            // ── header row: name · Type ID · required · default ──────
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(
                    portName + (port is { Required: true } ? " *" : ""),
                    GUILayout.MinWidth(120f));
                GUILayout.FlexibleSpace();
                EditorGUILayout.LabelField(
                    port is null ? "(undeclared)" : port.Type,
                    EditorStyles.miniLabel,
                    GUILayout.MinWidth(80f));
                var raw = _rawMode.Contains(key) || port is null;
                var next = GUILayout.Toggle(raw, "JSON", GUILayout.Width(48f));
                if (next != raw && port is not null)
                {
                    if (next)
                    {
                        _rawMode.Add(key);
                    }
                    else
                    {
                        _rawMode.Remove(key);
                    }
                    _drafts.Remove(key);
                }
            }
            EditorGUILayout.LabelField(
                "  source: " + SourceText(document, model, portName, port),
                EditorStyles.miniLabel);
            if (port?.Default is { } fallback)
            {
                EditorGUILayout.LabelField(
                    "  default: " + fallback.CanonicalText,
                    EditorStyles.miniLabel);
            }

            // ── the editing surface ──────────────────────────────────
            var kind = PartFor(port, hasParameter, value);
            if (port is null || _rawMode.Contains(key))
            {
                kind = Part.Json;
            }
            switch (kind)
            {
                case Part.Bool:
                    DrawBool(model.Id, portName, hasParameter, value);
                    break;
                case Part.Int:
                case Part.Float:
                    DrawNumber(model.Id, portName, hasParameter, value);
                    break;
                case Part.Text:
                    DrawText(model.Id, portName, hasParameter, value);
                    break;
                default:
                    DrawJson(model.Id, portName, hasParameter, value);
                    break;
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(!hasParameter))
                {
                    if (GUILayout.Button("Clear", GUILayout.Width(48f)))
                    {
                        _drafts.Remove(key);
                        Apply(ClearParameter?.Invoke(model.Id, portName));
                    }
                }
            }

            // The display-side Codec check of §H9 仕様 5: a kept value
            // whose type does not fit is shown with its diagnostics —
            // never normalized, never hidden.
            if (hasParameter && port is not null && snapshot is not null &&
                TypeRef.Parse(port.Type) is { Ok: true, Value: { } type })
            {
                var diagnostics = ValueValidation.Validate(
                    snapshot.Types, type, value!,
                    port.Constraints, port.Nullable);
                foreach (var diagnostic in diagnostics)
                {
                    EditorGUILayout.HelpBox(
                        diagnostic.Code + ": " + diagnostic.Message,
                        diagnostic.Severity == Severity.Warning
                            ? MessageType.Warning
                            : MessageType.Error);
                }
            }
            EditorGUILayout.Space();
        }

        // The widget a port's Type ID picks — only when the current
        // parameter is absent or already the kind the widget can hold;
        // a kept type-invalid value always renders through the generic
        // JSON editor so nothing is rewritten by the choice of widget.
        private static Part PartFor(
            PortDescriptor? port, bool hasParameter, JsonValue? value)
        {
            if (port is null)
            {
                return Part.Json;
            }
            var tokenType = hasParameter ? value!.ToToken().Type : (JTokenType?)null;
            switch (port.Type)
            {
                case "core.Bool":
                    return tokenType is null or JTokenType.Boolean
                        ? Part.Bool
                        : Part.Json;
                case "core.Int":
                    return tokenType is null or JTokenType.Integer
                        ? Part.Int
                        : Part.Json;
                case "core.Float":
                    return tokenType is null or JTokenType.Integer or JTokenType.Float
                        ? Part.Float
                        : Part.Json;
                case "core.String":
                case "unity.AssetPath":
                case "unity.TypeName":
                case "unity.HierarchyPath":
                    return tokenType is null or JTokenType.String
                        ? Part.Text
                        : Part.Json;
                default:
                    return Part.Json;
            }
        }

        private void DrawText(
            string nodeId, string portName, bool hasParameter, JsonValue? value)
        {
            var key = nodeId + "\0" + portName;
            var current = hasParameter
                ? value!.ToToken().Value<string>() ?? ""
                : "";
            _drafts.TryGetValue(key, out var draft);
            var next = EditorGUILayout.DelayedTextField(draft ?? current);
            if (next != (draft ?? current))
            {
                _drafts.Remove(key);
                Apply(SetParameter?.Invoke(nodeId, portName, new JValue(next)));
            }
        }

        private void DrawBool(
            string nodeId, string portName, bool hasParameter, JsonValue? value)
        {
            var current =
                hasParameter && value!.ToToken() is JValue { Type: JTokenType.Boolean } v &&
                v.Value is bool b && b;
            var next = EditorGUILayout.Toggle("value", current);
            if (next != current)
            {
                Apply(SetParameter?.Invoke(nodeId, portName, new JValue(next)));
            }
        }

        // The Int/Float rows share one path: a delayed text field whose
        // committed text must parse as a culture-invariant number AND as
        // a §0.3 Canonical JSON value — the stored token is the parsed
        // JsonValue's own, never a long/double round-trip: "0.10" stays a
        // binary64 0.1 (kept for the Int port's OW-TYPE-003 check, §H9
        // 仕様 5) and "1e20" is kept instead of being wrongly rejected as
        // an Int64. Text that is no JSON number stays as the draft and
        // reports OW-WF-001 — the document is untouched (SG-02).
        private void DrawNumber(
            string nodeId, string portName, bool hasParameter, JsonValue? value)
        {
            var key = nodeId + "\0" + portName;
            var current = hasParameter
                ? value!.ToToken().ToString(Newtonsoft.Json.Formatting.None)
                : "";
            _drafts.TryGetValue(key, out var draft);
            var shown = draft ?? current;
            var next = EditorGUILayout.DelayedTextField(shown);
            if (next == shown)
            {
                return;
            }
            var numeric = double.TryParse(
                next, NumberStyles.Float,
                CultureInfo.InvariantCulture, out _);
            var parses = LegacyDocumentEdits.TryParseValueText(
                nodeId, portName, next, out var token, out var parseError);
            if (numeric && parses &&
                token is JValue { Type: JTokenType.Integer or JTokenType.Float })
            {
                _drafts.Remove(key);
                Apply(SetParameter?.Invoke(nodeId, portName, token));
            }
            else
            {
                _drafts[key] = next;
                Rejected?.Invoke(new[]
                {
                    parseError ??
                    ErrorCodes.Create(
                        ErrorCodes.OW_WF_001,
                        "The parameter text does not parse as a JSON " +
                        "number: " + next,
                        nodeId: nodeId,
                        port: portName),
                });
            }
        }

        // The generic JSON editor — available for every type (§H9 仕様
        // 5). Committed text is parsed with the §0.3 Canonical parser;
        // a failure stays as the draft and reports OW-WF-001 exactly
        // once per commit.
        private void DrawJson(
            string nodeId, string portName, bool hasParameter, JsonValue? value)
        {
            var key = nodeId + "\0" + portName;
            var current = hasParameter ? value!.CanonicalText : "";
            _drafts.TryGetValue(key, out var draft);
            var shown = draft ?? current;
            var next = EditorGUILayout.DelayedTextField(shown);
            if (next == shown)
            {
                return;
            }
            if (LegacyDocumentEdits.TryParseValueText(
                nodeId, portName, next, out var token, out var error) &&
                token is not null)
            {
                _drafts.Remove(key);
                Apply(SetParameter?.Invoke(nodeId, portName, token));
            }
            else
            {
                _drafts[key] = next;
                if (error is not null)
                {
                    Rejected?.Invoke(new[] { error });
                }
            }
        }

        // The supply-source line of §H9 仕様 5: every present source is
        // named — a port can carry a parameter AND an edge (kept, shown
        // with OW-VAL-006 by validation).
        private static string SourceText(
            WorkflowDocument document, NodeModel model,
            string portName, PortDescriptor? port)
        {
            var sources = new List<string>(4);
            if (model.Parameters.ContainsKey(portName))
            {
                sources.Add("parameter");
            }
            foreach (var edge in document.DataEdges)
            {
                if (string.Equals(edge.To.Node, model.Id, StringComparison.Ordinal) &&
                    string.Equals(edge.To.Port, portName, StringComparison.Ordinal))
                {
                    sources.Add("edge " + edge.From.Node + "." + edge.From.Port);
                }
            }
            foreach (var binding in document.InputBindings)
            {
                if (string.Equals(binding.To.Node, model.Id, StringComparison.Ordinal) &&
                    string.Equals(binding.To.Port, portName, StringComparison.Ordinal))
                {
                    sources.Add("input " + binding.FromInput);
                }
            }
            if (sources.Count == 0)
            {
                sources.Add(port?.Default is not null ? "default" : "Missing");
            }
            return string.Join(" + ", sources);
        }

        private void Apply(LegacyEditResult? result)
        {
            if (result is not null && !result.Applied &&
                result.Diagnostics.Count > 0)
            {
                Rejected?.Invoke(result.Diagnostics);
            }
        }
    }
}
