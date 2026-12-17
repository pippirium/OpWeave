#nullable enable

// T-W5.1-05 [Edit] production: the legacy (6000.0) document lane's edit
// operations (SPEC §H9 仕様 2–6). Every mutation composes on
// WorkflowDocumentSession.ToData, is re-created through
// WorkflowDocument.Create and must read back through
// WorkflowSerializer.Read — a rejected edit leaves the current document
// untouched and reports the Create or reader diagnostics, so no edit
// path can ever produce a document the file cannot hold. No edit silently
// replaces or deletes another member: removals name exactly what goes
// away, and additions only append.

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.DocumentServices;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The stable identity of one document edge a view element or a delete
    /// gesture points at. Control edges match on (From, FromPort, To);
    /// data edges on (From.Node, From.Port, To.Node, To.Port) — the exact
    /// member shapes of SPEC §A5. A dangling endpoint never occurs here:
    /// only rendered edges produce a reference.
    /// </summary>
    internal sealed class LegacyEdgeRef
    {
        internal LegacyEdgeRef(
            bool control, string from, string fromPort, string to, string toPort)
        {
            Control = control;
            From = from;
            FromPort = fromPort;
            To = to;
            ToPort = toPort;
        }

        internal bool Control { get; }
        internal string From { get; }
        internal string FromPort { get; }
        internal string To { get; }
        internal string ToPort { get; }

        internal bool Matches(ControlEdge edge) =>
            Control &&
            string.Equals(edge.From, From, StringComparison.Ordinal) &&
            string.Equals(edge.FromPort, FromPort, StringComparison.Ordinal) &&
            string.Equals(edge.To, To, StringComparison.Ordinal);

        internal bool Matches(DataEdge edge) =>
            !Control &&
            string.Equals(edge.From.Node, From, StringComparison.Ordinal) &&
            string.Equals(edge.From.Port, FromPort, StringComparison.Ordinal) &&
            string.Equals(edge.To.Node, To, StringComparison.Ordinal) &&
            string.Equals(edge.To.Port, ToPort, StringComparison.Ordinal);
    }

    /// <summary>
    /// The outcome of one document edit attempt: <see cref="Applied"/> —
    /// the new document, or the unchanged-document rejection with the
    /// diagnostics the attempt produced — plus any
    /// <see cref="SkippedStartIds"/> the StartNode guard kept (SPEC §H9
    /// 仕様 2: the document's only core.start is never deleted).
    /// </summary>
    internal sealed class LegacyEditResult
    {
        internal LegacyEditResult(
            bool applied,
            WorkflowDocument? document,
            IReadOnlyList<Diagnostic> diagnostics,
            IReadOnlyList<string> skippedStartIds)
        {
            Applied = applied;
            Document = document;
            Diagnostics = diagnostics;
            SkippedStartIds = skippedStartIds;
        }

        /// <summary>Whether the document changed.</summary>
        internal bool Applied { get; }

        /// <summary>The document after the edit; unchanged on rejection.</summary>
        internal WorkflowDocument? Document { get; }

        /// <summary>The diagnostics the attempt produced — Create rejections included.</summary>
        internal IReadOnlyList<Diagnostic> Diagnostics { get; }

        /// <summary>Node ids the delete guard refused (sole core.start).</summary>
        internal IReadOnlyList<string> SkippedStartIds { get; }

        internal static LegacyEditResult Rejected(IReadOnlyList<Diagnostic> diagnostics) =>
            new LegacyEditResult(false, null, diagnostics, Array.Empty<string>());
    }

    /// <summary>
    /// The §H9 仕様 2–6 document edits: node add/delete, control and data
    /// connections, edge removal and parameter writes. Each function
    /// returns a <see cref="LegacyEditResult"/>; the underlying
    /// <see cref="WorkflowDocument"/> is immutable, so a rejected
    /// <see cref="WorkflowDocument.Create"/> leaves the caller's document
    /// unchanged by construction.
    /// </summary>
    internal static class LegacyDocumentEdits
    {
        /// <summary>The Operation id of the StartNode (SPEC §H9 仕様 2, appendix I).</summary>
        internal const string StartOperationId = "core.start";

        /// <summary>The §A4 id grammar bound a generated node id stays inside.</summary>
        internal const int MaxNodeIdLength = 64;

        // The number of document nodes carrying the StartNode Operation —
        // §H9 仕様 2's zero/one/many cases.
        internal static int StartCount(WorkflowDocument document)
        {
            var count = 0;
            foreach (var node in document.Nodes)
            {
                if (string.Equals(
                    node.Operation, StartOperationId, StringComparison.Ordinal))
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// A fresh node id inside <paramref name="document"/>'s scope:
        /// <c>n</c> plus a random 32-hex suffix — always inside the §A4
        /// grammar <c>^[A-Za-z][A-Za-z0-9_]{0,63}$</c> — redrawn on
        /// collision with an id any existing node already carries.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
        internal static string NewNodeId(WorkflowDocument document)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in document.Nodes)
            {
                ids.Add(node.Id);
            }
            string candidate;
            do
            {
                candidate = "n" + Guid.NewGuid().ToString("N");
            }
            while (ids.Contains(candidate));
            return candidate;
        }

        /// <summary>
        /// Adds one node for <paramref name="operationId"/>@
        /// <paramref name="version"/> at the canvas position
        /// (<paramref name="x"/>, <paramref name="y"/>): the node is
        /// appended to <c>nodes</c> and its position to
        /// <c>layout.nodes</c> (SPEC §A8). <paramref name="nodeId"/> must
        /// already satisfy §A4 — the caller generates it through
        /// <see cref="NewNodeId"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException">A required argument is null.</exception>
        internal static LegacyEditResult AddNode(
            WorkflowDocument document,
            string operationId,
            int version,
            string nodeId,
            double x,
            double y)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (operationId is null)
            {
                throw new ArgumentNullException(nameof(operationId));
            }
            if (nodeId is null)
            {
                throw new ArgumentNullException(nameof(nodeId));
            }
            return Apply(document, data =>
            {
                data.Nodes ??= new List<NodeData>();
                data.Nodes.Add(new NodeData
                {
                    Id = nodeId,
                    Operation = operationId,
                    Version = version,
                });
                var positions = Positions(data);
                positions[nodeId] = new LayoutNodePosition(x, y);
            });
        }

        /// <summary>
        /// Adds or replaces one Workflow Input (SPEC §A6). Replacement is
        /// addressed by <paramref name="originalId"/> so an id edit is one
        /// immutable document edit; a null original id appends a new input.
        /// Dependent inputBindings are never rewritten or deleted here —
        /// a rename intentionally leaves them as missing-reference content
        /// for validation to diagnose (§H9, OW-VAL-011).
        /// </summary>
        internal static LegacyEditResult UpsertWorkflowInput(
            WorkflowDocument document,
            string? originalId,
            WorkflowInput input)
        {
            if (document is null) throw new ArgumentNullException(nameof(document));
            if (input is null) throw new ArgumentNullException(nameof(input));
            return Apply(document, data =>
            {
                data.Inputs ??= new List<WorkflowInput>();
                var index = originalId is null
                    ? -1
                    : IndexOfInput(data.Inputs, originalId);
                if (index >= 0)
                {
                    data.Inputs[index] = input;
                }
                else
                {
                    data.Inputs.Add(input);
                }
            });
        }

        /// <summary>Removes exactly the named Workflow Input and no dependent binding.</summary>
        internal static LegacyEditResult DeleteWorkflowInput(
            WorkflowDocument document, string inputId)
        {
            if (document is null) throw new ArgumentNullException(nameof(document));
            if (inputId is null) throw new ArgumentNullException(nameof(inputId));
            return Apply(document, data =>
            {
                if (data.Inputs is null) return;
                var index = IndexOfInput(data.Inputs, inputId);
                if (index >= 0) data.Inputs.RemoveAt(index);
            });
        }

        /// <summary>
        /// Adds or replaces one Workflow Output. Replacement is addressed by
        /// <paramref name="originalId"/>; invalid endpoint references are
        /// preserved for validation rather than repaired.
        /// </summary>
        internal static LegacyEditResult UpsertWorkflowOutput(
            WorkflowDocument document,
            string? originalId,
            WorkflowOutput output)
        {
            if (document is null) throw new ArgumentNullException(nameof(document));
            if (output is null) throw new ArgumentNullException(nameof(output));
            return Apply(document, data =>
            {
                data.Outputs ??= new List<WorkflowOutput>();
                var index = originalId is null
                    ? -1
                    : IndexOfOutput(data.Outputs, originalId);
                if (index >= 0)
                {
                    data.Outputs[index] = output;
                }
                else
                {
                    data.Outputs.Add(output);
                }
            });
        }

        /// <summary>Removes exactly the named Workflow Output.</summary>
        internal static LegacyEditResult DeleteWorkflowOutput(
            WorkflowDocument document, string outputId)
        {
            if (document is null) throw new ArgumentNullException(nameof(document));
            if (outputId is null) throw new ArgumentNullException(nameof(outputId));
            return Apply(document, data =>
            {
                if (data.Outputs is null) return;
                var index = IndexOfOutput(data.Outputs, outputId);
                if (index >= 0) data.Outputs.RemoveAt(index);
            });
        }

        /// <summary>
        /// Appends one inputBinding exactly as entered. Duplicate sources and
        /// missing references are representable document content: validation,
        /// not this edit, reports them (SPEC §A6/§H9).
        /// </summary>
        internal static LegacyEditResult AddInputBinding(
            WorkflowDocument document, InputBinding binding)
        {
            if (document is null) throw new ArgumentNullException(nameof(document));
            if (binding is null) throw new ArgumentNullException(nameof(binding));
            return Apply(document, data =>
            {
                data.InputBindings ??= new List<InputBinding>();
                data.InputBindings.Add(binding);
            });
        }

        /// <summary>
        /// Removes the binding at one stable list index. Index addressing is
        /// deliberate: duplicate identical bindings remain individually
        /// editable instead of collapsing into one hidden delete.
        /// </summary>
        internal static LegacyEditResult RemoveInputBindingAt(
            WorkflowDocument document, int index)
        {
            if (document is null) throw new ArgumentNullException(nameof(document));
            return Apply(document, data =>
            {
                if (data.InputBindings is not null &&
                    index >= 0 && index < data.InputBindings.Count)
                {
                    data.InputBindings.RemoveAt(index);
                }
            });
        }

        /// <summary>
        /// Writes the final positions of one completed node-move gesture —
        /// one or many stable node ids — into <c>layout.nodes</c>. Entries
        /// for nodes the document does not carry are ignored rather than
        /// materialized: §A8 drops such keys on read, so writing one would
        /// not round-trip. Every unrelated layout entry and note rides the
        /// <see cref="WorkflowDocumentSession.ToData"/> composition
        /// unchanged. A final position equal to the document's current
        /// position produces the serializer-identical document
        /// <see cref="Apply"/> already refuses as a no-op.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult SetNodePositions(
            WorkflowDocument document,
            IReadOnlyDictionary<string, LayoutNodePosition> positions)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (positions is null)
            {
                throw new ArgumentNullException(nameof(positions));
            }
            if (positions.Count == 0)
            {
                return new LegacyEditResult(
                    false, null,
                    Array.Empty<Diagnostic>(), Array.Empty<string>());
            }
            var existing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in document.Nodes)
            {
                existing.Add(node.Id);
            }
            var changed = new Dictionary<string, LayoutNodePosition>(
                StringComparer.Ordinal);
            foreach (var pair in positions)
            {
                if (pair.Key is null || pair.Value is null ||
                    !existing.Contains(pair.Key))
                {
                    continue;
                }
                // A node without a layout entry renders at the origin.
                // Treat that as its current effective position as well:
                // a zero-delta drop must not materialize an absent or
                // explicit-null layout member merely because the pointer
                // gesture completed (SPEC §A2/A8 presence distinctions).
                if (document.Layout?.Nodes is { } current &&
                    current.TryGetValue(pair.Key, out var position) &&
                    position is not null)
                {
                    if (position.X == pair.Value.X && position.Y == pair.Value.Y)
                    {
                        continue;
                    }
                }
                else if (pair.Value.X == 0d && pair.Value.Y == 0d)
                {
                    continue;
                }
                changed[pair.Key] = pair.Value;
            }
            if (changed.Count == 0)
            {
                return new LegacyEditResult(
                    false, null,
                    Array.Empty<Diagnostic>(), Array.Empty<string>());
            }
            return Apply(document, data =>
            {
                var target = Positions(data);
                foreach (var pair in changed)
                {
                    target[pair.Key] = pair.Value;
                }
            });
        }

        /// <summary>
        /// Removes the named nodes together with every incident
        /// <c>controlEdges</c> and <c>dataEdges</c> entry and their
        /// <c>layout.nodes</c> keys (SPEC §H9 仕様 4). Dangling
        /// <c>inputBindings</c> and <c>outputs</c> are kept — validation
        /// reports them as OW-VAL-011, never a silent delete. The
        /// document's only <c>core.start</c> is never removed: it lands
        /// in <see cref="LegacyEditResult.SkippedStartIds"/> instead
        /// (OD-11; extra start nodes are deletable individually).
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult DeleteNodes(
            WorkflowDocument document, IReadOnlyList<string> nodeIds)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (nodeIds is null)
            {
                throw new ArgumentNullException(nameof(nodeIds));
            }
            var requested = new HashSet<string>(nodeIds, StringComparer.Ordinal);
            var remove = new HashSet<string>(StringComparer.Ordinal);
            var skipped = new List<string>();
            var startCount = StartCount(document);
            foreach (var node in document.Nodes)
            {
                if (!requested.Contains(node.Id))
                {
                    continue;
                }
                if (startCount == 1 &&
                    string.Equals(
                        node.Operation, StartOperationId, StringComparison.Ordinal))
                {
                    skipped.Add(node.Id);
                    continue;
                }
                remove.Add(node.Id);
            }
            if (remove.Count == 0)
            {
                return new LegacyEditResult(
                    false, null, Array.Empty<Diagnostic>(), skipped);
            }
            var result = Apply(document, data =>
            {
                data.Nodes = RemoveWhere(
                    data.Nodes, n => remove.Contains(n.Id!));
                data.ControlEdges = RemoveWhere(
                    data.ControlEdges,
                    e => remove.Contains(e.From) || remove.Contains(e.To));
                data.DataEdges = RemoveWhere(
                    data.DataEdges,
                    e => remove.Contains(e.From.Node) || remove.Contains(e.To.Node));
                if (data.Layout?.Nodes is { } positions)
                {
                    var kept = new Dictionary<string, LayoutNodePosition>(
                        StringComparer.Ordinal);
                    foreach (var pair in positions)
                    {
                        if (!remove.Contains(pair.Key))
                        {
                            kept[pair.Key] = pair.Value;
                        }
                    }
                    data.Layout = new LayoutInfo(kept, data.Layout.Notes);
                }
            });
            return new LegacyEditResult(
                result.Applied, result.Document, result.Diagnostics, skipped);
        }

        /// <summary>
        /// Adds one control edge <paramref name="from"/>.<paramref name="fromPort"/>
        /// → <paramref name="to"/> — representable even when v1-invalid
        /// (branch, merge, cycle, an edge into core.start): the §D
        /// diagnostics show the breakage, the edge stays (SPEC §H9 仕様 6).
        /// An identical (from, fromPort, to) edge already in the document
        /// is the OW-WF-004 duplicate the §A4/D2 rule flags — the edit is
        /// refused and the document stays unchanged.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult ConnectControl(
            WorkflowDocument document, string from, string fromPort, string to)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (from is null)
            {
                throw new ArgumentNullException(nameof(from));
            }
            if (fromPort is null)
            {
                throw new ArgumentNullException(nameof(fromPort));
            }
            if (to is null)
            {
                throw new ArgumentNullException(nameof(to));
            }
            foreach (var existing in document.ControlEdges)
            {
                if (string.Equals(existing.From, from, StringComparison.Ordinal) &&
                    string.Equals(existing.FromPort, fromPort, StringComparison.Ordinal) &&
                    string.Equals(existing.To, to, StringComparison.Ordinal))
                {
                    return LegacyEditResult.Rejected(new[]
                    {
                        ErrorCodes.Create(
                            ErrorCodes.OW_WF_004,
                            $"Duplicate control edge from '{from}' on port " +
                                $"'{fromPort}' to '{to}' within the workflow.",
                            nodeId: from,
                            hint: "The edge already exists; remove it before " +
                                "connecting the same endpoints again."),
                    });
                }
            }
            return Apply(document, data =>
            {
                data.ControlEdges ??= new List<ControlEdge>();
                data.ControlEdges.Add(new ControlEdge(from, to, fromPort));
            });
        }

        /// <summary>
        /// Adds one data edge (<paramref name="fromNode"/>.
        /// <paramref name="fromPort"/>) → (<paramref name="toNode"/>.
        /// <paramref name="toPort"/>) — representable even when v1-invalid
        /// (type-mismatched or a second supplier): kept with the §D
        /// diagnostics it produces (SPEC §H9 仕様 6). An identical
        /// (fromNode, fromPort, toNode, toPort) edge already in the
        /// document is an edge duplicate — refused as OW-WF-004, the
        /// document unchanged (a second edge from a DIFFERENT source
        /// stays addable: that is the OW-VAL-006 merge case).
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult ConnectData(
            WorkflowDocument document,
            string fromNode, string fromPort, string toNode, string toPort)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (fromNode is null)
            {
                throw new ArgumentNullException(nameof(fromNode));
            }
            if (fromPort is null)
            {
                throw new ArgumentNullException(nameof(fromPort));
            }
            if (toNode is null)
            {
                throw new ArgumentNullException(nameof(toNode));
            }
            if (toPort is null)
            {
                throw new ArgumentNullException(nameof(toPort));
            }
            foreach (var existing in document.DataEdges)
            {
                if (string.Equals(existing.From.Node, fromNode, StringComparison.Ordinal) &&
                    string.Equals(existing.From.Port, fromPort, StringComparison.Ordinal) &&
                    string.Equals(existing.To.Node, toNode, StringComparison.Ordinal) &&
                    string.Equals(existing.To.Port, toPort, StringComparison.Ordinal))
                {
                    return LegacyEditResult.Rejected(new[]
                    {
                        ErrorCodes.Create(
                            ErrorCodes.OW_WF_004,
                            $"Duplicate data edge from '{fromNode}.{fromPort}' " +
                                $"to '{toNode}.{toPort}' within the workflow.",
                            nodeId: fromNode,
                            hint: "The edge already exists; remove it before " +
                                "connecting the same endpoints again."),
                    });
                }
            }
            return Apply(document, data =>
            {
                data.DataEdges ??= new List<DataEdge>();
                data.DataEdges.Add(new DataEdge(
                    new PortRef(fromNode, fromPort), new PortRef(toNode, toPort)));
            });
        }

        /// <summary>
        /// Removes exactly the edges <paramref name="edges"/> identifies —
        /// the document edge removal of a disconnect gesture (SPEC §H9
        /// 構成 2): no edge is replaced, only the named ones go away.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult RemoveEdges(
            WorkflowDocument document, IReadOnlyList<LegacyEdgeRef> edges)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (edges is null)
            {
                throw new ArgumentNullException(nameof(edges));
            }
            if (edges.Count == 0)
            {
                return new LegacyEditResult(
                    false, null, Array.Empty<Diagnostic>(), Array.Empty<string>());
            }
            var controls = new List<LegacyEdgeRef>();
            var datas = new List<LegacyEdgeRef>();
            foreach (var reference in edges)
            {
                if (reference is null)
                {
                    continue;
                }
                if (reference.Control)
                {
                    controls.Add(reference);
                }
                else
                {
                    datas.Add(reference);
                }
            }
            // Each named reference removes exactly ONE matching edge — a
            // document carrying identical copies (reachable only through
            // a file, the D2 pass's OW-WF-004 finding) keeps the rest.
            var controlsUsed = new bool[controls.Count];
            var datasUsed = new bool[datas.Count];
            return Apply(document, data =>
            {
                data.ControlEdges = RemoveWhere(
                    data.ControlEdges,
                    e => ConsumeMatch(controls, controlsUsed, e));
                data.DataEdges = RemoveWhere(
                    data.DataEdges,
                    e => ConsumeMatch(datas, datasUsed, e));
            });
        }

        /// <summary>
        /// The single-commit form of a Delete-selection gesture: node
        /// removals and edge removals compose into ONE
        /// <see cref="WorkflowDocument.Create"/>, so the delete is atomic —
        /// either every named element goes or none does.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult DeleteElements(
            WorkflowDocument document,
            IReadOnlyList<string> nodeIds,
            IReadOnlyList<LegacyEdgeRef> edges)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (nodeIds is null)
            {
                throw new ArgumentNullException(nameof(nodeIds));
            }
            if (edges is null)
            {
                throw new ArgumentNullException(nameof(edges));
            }
            if (edges.Count == 0)
            {
                return DeleteNodes(document, nodeIds);
            }
            var requested = new HashSet<string>(nodeIds, StringComparer.Ordinal);
            var skipped = new List<string>();
            var remove = new HashSet<string>(StringComparer.Ordinal);
            var startCount = StartCount(document);
            foreach (var node in document.Nodes)
            {
                if (!requested.Contains(node.Id))
                {
                    continue;
                }
                if (startCount == 1 &&
                    string.Equals(
                        node.Operation, StartOperationId, StringComparison.Ordinal))
                {
                    skipped.Add(node.Id);
                    continue;
                }
                remove.Add(node.Id);
            }
            var controls = new List<LegacyEdgeRef>();
            var datas = new List<LegacyEdgeRef>();
            foreach (var reference in edges)
            {
                if (reference is null)
                {
                    continue;
                }
                (reference.Control ? controls : datas).Add(reference);
            }
            if (remove.Count == 0 && controls.Count == 0 && datas.Count == 0)
            {
                return new LegacyEditResult(
                    false, null, Array.Empty<Diagnostic>(), skipped);
            }
            var controlsUsed = new bool[controls.Count];
            var datasUsed = new bool[datas.Count];
            var result = Apply(document, data =>
            {
                data.Nodes = RemoveWhere(
                    data.Nodes, n => remove.Contains(n.Id!));
                data.ControlEdges = RemoveWhere(
                    data.ControlEdges,
                    e => remove.Contains(e.From) || remove.Contains(e.To) ||
                        ConsumeMatch(controls, controlsUsed, e));
                data.DataEdges = RemoveWhere(
                    data.DataEdges,
                    e => remove.Contains(e.From.Node) || remove.Contains(e.To.Node) ||
                        ConsumeMatch(datas, datasUsed, e));
                if (data.Layout?.Nodes is { } positions)
                {
                    var kept = new Dictionary<string, LayoutNodePosition>(
                        StringComparer.Ordinal);
                    foreach (var pair in positions)
                    {
                        if (!remove.Contains(pair.Key))
                        {
                            kept[pair.Key] = pair.Value;
                        }
                    }
                    data.Layout = new LayoutInfo(kept, data.Layout.Notes);
                }
            });
            return new LegacyEditResult(
                result.Applied, result.Document, result.Diagnostics, skipped);
        }

        /// <summary>
        /// Writes <paramref name="value"/> as node <paramref name="nodeId"/>'s
        /// <c>parameters[portName]</c> — the exact JsonValue the user
        /// entered, never Codec-normalized (SPEC §H9 仕様 5, §B7). A
        /// written member turns the node's <c>parameters</c> presence to
        /// Present; a key that already exists is overwritten. A node id the
        /// document does not carry is refused with OW-VAL-011.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult SetParameter(
            WorkflowDocument document, string nodeId, string portName, JToken value)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (nodeId is null)
            {
                throw new ArgumentNullException(nameof(nodeId));
            }
            if (portName is null)
            {
                throw new ArgumentNullException(nameof(portName));
            }
            if (value is null)
            {
                throw new ArgumentNullException(nameof(value));
            }
            if (RefuseMissingNode(document, nodeId, portName) is { } refused)
            {
                return refused;
            }
            return Apply(document, data =>
            {
                var node = FindNode(data, nodeId)!;
                node.Parameters ??=
                    new Dictionary<string, JToken>(StringComparer.Ordinal);
                node.Parameters[portName] = value;
                node.ParametersPresence = MemberPresence.Present;
            });
        }

        /// <summary>
        /// Removes node <paramref name="nodeId"/>'s
        /// <c>parameters[portName]</c> — the "clear value" gesture that
        /// returns the port to Missing (SPEC §H9 仕様 5). The edit names
        /// exactly one member inside the object: when that was the last
        /// key, the object itself becomes explicit-empty but is not
        /// deleted as a side effect. This keeps the §A2/OD-08 presence
        /// state faithful for a document that already carried
        /// <c>"parameters": {}</c> or a non-empty object; setting a value
        /// into an absent or explicit-null member is itself the edit that
        /// produces an object, and clearing the key later is not an undo
        /// of that earlier presence change. Clearing a key that is not
        /// present changes nothing, so an already empty/null/absent
        /// member keeps its recorded state. A node id the document does
        /// not carry is refused with OW-VAL-011.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static LegacyEditResult ClearParameter(
            WorkflowDocument document, string nodeId, string portName)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (nodeId is null)
            {
                throw new ArgumentNullException(nameof(nodeId));
            }
            if (portName is null)
            {
                throw new ArgumentNullException(nameof(portName));
            }
            if (RefuseMissingNode(document, nodeId, portName) is { } refused)
            {
                return refused;
            }
            return Apply(document, data =>
            {
                var node = FindNode(data, nodeId);
                if (node?.Parameters is null ||
                    !node.Parameters.Remove(portName))
                {
                    return;
                }
                // Removing the last key leaves the object itself in the
                // explicit-empty state. The parent member is document
                // content (§A2/OD-08), not garbage for the clear gesture
                // to collect: the edit removed the named key, nothing
                // else.
            });
        }

        /// <summary>
        /// The generic-editor text gate of SPEC §H9 仕様 5: parses
        /// <paramref name="text"/> with the §0.3 Canonical JSON parser.
        /// A malformed text fails with an OW-WF-001 diagnostic addressed
        /// at the port — the caller leaves the document unchanged.
        /// Explicit <c>null</c> parses to the JSON null token — written
        /// only when the user types it (§A0/§A5).
        /// </summary>
        internal static bool TryParseValueText(
            string nodeId, string portName, string text,
            out JToken? value, out Diagnostic? error)
        {
            var parsed = JsonValue.Parse(text);
            if (!parsed.Ok || parsed.Value is null)
            {
                value = null;
                var reason = parsed.Diagnostics.Count == 0
                    ? "invalid JSON text"
                    : parsed.Diagnostics[0].Message;
                error = ErrorCodes.Create(
                    ErrorCodes.OW_WF_001,
                    "The parameter text does not parse as JSON: " + reason,
                    nodeId: nodeId,
                    port: portName);
                return false;
            }
            value = parsed.Value.ToToken();
            error = null;
            return true;
        }

        private static int IndexOfInput(IList<WorkflowInput> inputs, string id)
        {
            for (var i = 0; i < inputs.Count; i++)
            {
                if (string.Equals(inputs[i].Id, id, StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        private static int IndexOfOutput(IList<WorkflowOutput> outputs, string id)
        {
            for (var i = 0; i < outputs.Count; i++)
            {
                if (string.Equals(outputs[i].Id, id, StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        // ── internals ─────────────────────────────────────────────────

        private static LegacyEditResult Apply(
            WorkflowDocument document, Action<WorkflowDocumentData> mutate)
        {
            var data = WorkflowDocumentSession.ToData(document);
            Result<WorkflowDocument> created;
            try
            {
                mutate(data);
                created = WorkflowDocument.Create(data);
            }
            catch (ArgumentException exception)
            {
                // A value the §A5 model cannot represent (a JToken outside
                // the JSON value model the serializer can write) must
                // never reach the document — the same refusal shape a
                // Create rejection carries.
                return LegacyEditResult.Rejected(new[]
                {
                    ErrorCodes.Create(
                        ErrorCodes.OW_WF_001,
                        "The edit cannot be represented as a workflow " +
                        "document value: " + exception.Message),
                });
            }
            if (!created.Ok || created.Value is null)
            {
                return LegacyEditResult.Rejected(created.Diagnostics);
            }
            // An edit that produces an identical document is a no-op —
            // the same rule WorkflowDocumentSession.ApplyReplacement
            // uses: report not-applied so no rebuild or dirty flag fires.
            var written = WorkflowSerializer.Write(created.Value);
            if (string.Equals(
                written, WorkflowSerializer.Write(document),
                StringComparison.Ordinal))
            {
                return new LegacyEditResult(
                    false, null,
                    Array.Empty<Diagnostic>(), Array.Empty<string>());
            }
            // The reader that guards the file is the edit gate too: Create
            // accepts states WorkflowSerializer.Read rejects — a "$"-
            // prefixed key inside parameters (OW-WF-006), a string
            // parameter, node count or file past the SG-13 bounds
            // (OW-WF-008) — and such a document would save as a file that
            // no longer loads, and a domain reload would drop it unsaved.
            // The reader's own diagnostics are the refusal.
            var reread = WorkflowSerializer.Read(written);
            if (!reread.Ok)
            {
                return LegacyEditResult.Rejected(reread.Diagnostics);
            }
            return new LegacyEditResult(
                true, created.Value,
                created.Diagnostics, Array.Empty<string>());
        }

        private static Dictionary<string, LayoutNodePosition> Positions(
            WorkflowDocumentData data)
        {
            var positions = data.Layout?.Nodes is { } existing
                ? new Dictionary<string, LayoutNodePosition>(
                    existing, StringComparer.Ordinal)
                : new Dictionary<string, LayoutNodePosition>(
                    StringComparer.Ordinal);
            data.Layout = new LayoutInfo(
                positions,
                data.Layout?.Notes ?? (IReadOnlyList<LayoutNote>)
                    Array.Empty<LayoutNote>());
            return positions;
        }

        // A parameter edit addressed at a node the document does not carry
        // is refused, never a silent no-op: the edit references a node
        // that does not exist — OW-VAL-011's meaning (SPEC §J).
        private static LegacyEditResult? RefuseMissingNode(
            WorkflowDocument document, string nodeId, string portName)
        {
            foreach (var node in document.Nodes)
            {
                if (string.Equals(node.Id, nodeId, StringComparison.Ordinal))
                {
                    return null;
                }
            }
            return LegacyEditResult.Rejected(new[]
            {
                ErrorCodes.Create(
                    ErrorCodes.OW_VAL_011,
                    $"Node '{nodeId}' is not in the workflow; the " +
                        "parameter edit was not applied.",
                    nodeId: nodeId,
                    port: portName),
            });
        }

        private static NodeData? FindNode(WorkflowDocumentData data, string nodeId)
        {
            if (data.Nodes is null)
            {
                return null;
            }
            foreach (var node in data.Nodes)
            {
                if (node is not null &&
                    string.Equals(node.Id, nodeId, StringComparison.Ordinal))
                {
                    return node;
                }
            }
            return null;
        }

        // The one-match-per-reference consume of §H9 仕様 6: the first
        // unused reference that matches claims the edge — identical
        // copies beyond the named count stay in the document.
        private static bool ConsumeMatch(
            IReadOnlyList<LegacyEdgeRef> refs, bool[] used, ControlEdge edge)
        {
            for (var i = 0; i < refs.Count; i++)
            {
                if (!used[i] && refs[i].Matches(edge))
                {
                    used[i] = true;
                    return true;
                }
            }
            return false;
        }

        private static bool ConsumeMatch(
            IReadOnlyList<LegacyEdgeRef> refs, bool[] used, DataEdge edge)
        {
            for (var i = 0; i < refs.Count; i++)
            {
                if (!used[i] && refs[i].Matches(edge))
                {
                    used[i] = true;
                    return true;
                }
            }
            return false;
        }

        // Null in, null out: an absent member stays absent — a delete of
        // unrelated nodes must not materialize "controlEdges": [] where
        // the document had none (member presence is content, §A2/§A5).
        private static List<T>? RemoveWhere<T>(IList<T>? source, Func<T, bool> remove)
        {
            if (source is null)
            {
                return null;
            }
            var kept = new List<T>(source.Count);
            foreach (var item in source)
            {
                if (!remove(item))
                {
                    kept.Add(item);
                }
            }
            return kept;
        }
    }
}
