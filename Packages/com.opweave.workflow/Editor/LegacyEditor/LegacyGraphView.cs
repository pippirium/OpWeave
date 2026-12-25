#nullable enable

// T-W5.1-04 [Edit] production: the legacy (6000.0) document lane's
// GraphView projection (SPEC §H9 構成 2). The view renders the
// session's immutable WorkflowDocument: every document node becomes a
// Node whose ports come from the registry snapshot's Descriptor — plus
// whatever ports the document's own edges and bindings imply, so content
// the registry does not describe still renders — and every document edge
// becomes an Edge, including v1-invalid edges, which are never dropped
// or rewritten. Workflow inputs and outputs render as read-only
// boundary elements (§H9 仕様 11) so inputBindings and outputs have
// real endpoints. layout.nodes positions elements; layout.notes render
// as read-only StickyNotes. Nothing flows back: the document is always
// the source of truth — gestures are translated into document edits by
// the window and the projection is rebuilt from the resulting document
// (T-W5.1-05: §H9 仕様 4–6 edit gestures).

using System;
using System.Collections.Generic;
using System.Linq;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
using UnityEngine.UIElements;

namespace OpWeave.LegacyEditor
{
    /// <summary>
    /// The read-only GraphView projection of a <see cref="WorkflowDocument"/>
    /// (SPEC §H9 構成 2). Renders the document exactly: nodes, control and
    /// data edges (including v1-invalid ones), workflow inputs/outputs as
    /// boundary elements and layout.notes as sticky notes. The deprecated
    /// and experimental API calls the projection needs — Port.Create,
    /// SetPosition, the manipulator set — are confined to this adapter.
    /// </summary>
    /// <remarks>
    /// Edit gestures (T-W5.1-05): ports are all created
    /// <see cref="Port.Capacity.Multi"/> so GraphView's Single-capacity
    /// replacement semantics can never silently replace an existing edge
    /// (SPEC §H9 仕様 6); a completed drag reports through
    /// <see cref="ConnectRequested"/>, a delete gesture through
    /// <see cref="DeleteRequested"/> — the window turns each into a
    /// document edit and rebuilds the projection, so the view never
    /// carries state the document does not.
    /// </remarks>
    internal sealed class LegacyGraphView : GraphView, IEdgeConnectorListener
    {
        /// <summary>The control input port's display name (SPEC §C1: the single v1 control input).</summary>
        internal const string ControlInputPortName = "in";

        /// <summary>The boundary elements' single port's name.</summary>
        internal const string BoundaryPortName = "value";

        private static readonly Color ControlPortColor =
            new Color(0.92f, 0.72f, 0.25f);
        private static readonly Color DataPortColor =
            new Color(0.45f, 0.75f, 0.95f);
        private static readonly Color ProblemColor =
            new Color(0.95f, 0.45f, 0.35f);

        /// <summary>The kind of document member a port belongs to — the drag-filter key of §H9 仕様 6.</summary>
        internal enum PortKind
        {
            Control,
            Data,
        }

        /// <summary>
        /// The tag every port carries: its member kind (the §H9 仕様 6
        /// compatibility key) and whether it belongs to a boundary
        /// element — boundary ports render inputBindings/outputs but are
        /// never editable in v0.1.3 (§H9 仕様 11/12), so they are excluded
        /// from the compatible-port filter.
        /// </summary>
        internal sealed class PortTag
        {
            internal PortTag(PortKind kind, bool boundary)
            {
                Kind = kind;
                Boundary = boundary;
            }

            internal PortKind Kind { get; }
            internal bool Boundary { get; }
        }

        // ── Gesture callbacks the window binds ────────────────────────

        /// <summary>
        /// A completed edge drag: the source (output) and destination
        /// (input) ports, plus the document edge the drag re-routes —
        /// the dragged edge's own <see cref="LegacyEdgeRef"/> when an
        /// existing edge's endpoint was re-dragged, null for a new
        /// connection. The window translates them into a document edge;
        /// the view does not connect anything itself.
        /// </summary>
        internal Action<Port, Port, LegacyEdgeRef?>? ConnectRequested;

        /// <summary>
        /// An existing document edge's endpoint re-drag ended without a
        /// compatible document connection — dropped on empty canvas or on
        /// a port the §H9 pairing filter rejects. The window uses this to
        /// restore the provisional delete; a new-edge drag has no document
        /// edge reference and never reaches this callback.
        /// </summary>
        internal Action<LegacyEdgeRef>? ConnectCancelled;

        /// <summary>
        /// A delete gesture over the current selection: the window
        /// translates the selected node elements and edge elements into
        /// document removals.
        /// </summary>
        internal Action<IReadOnlyList<GraphElement>>? DeleteRequested;

        /// <summary>
        /// The "add an Operation here" request — from the canvas context
        /// menu or a drag ended on empty canvas; the position is already
        /// in document (content) coordinates.
        /// </summary>
        internal Action<Vector2>? AddOperationRequested;

        /// <summary>
        /// A document node element gained or lost selection:
        /// the node id, or null when the selection moved off nodes.
        /// </summary>
        internal Action<string?>? NodeSelectionChanged;

        /// <summary>
        /// One completed node-move gesture: the stable node id and final
        /// content position of every moved document node. Several drag
        /// notifications coalesce into this single callback so the window
        /// can write one document edit — the unit T-W5.1-10's Undo/Redo
        /// consumes.
        /// </summary>
        internal Action<IReadOnlyDictionary<string, LayoutNodePosition>>? MoveRequested;

        private readonly Dictionary<string, LayoutNodePosition> _pendingMoves =
            new Dictionary<string, LayoutNodePosition>(StringComparer.Ordinal);
        private bool _moveFlushQueued;
        private bool _rebuilding;

        private readonly Dictionary<string, LegacyGraphNode> _nodes =
            new Dictionary<string, LegacyGraphNode>(StringComparer.Ordinal);

        // The badge set the live validation last published — re-applied
        // to elements on every Rebuild so a projection refresh keeps the
        // current verdicts visible (SPEC §H9 仕様 7).
        private readonly Dictionary<string, List<Diagnostic>> _diagnostics =
            new Dictionary<string, List<Diagnostic>>(StringComparer.Ordinal);

        // The execution-state set the window's §E8 display last published —
        // a second, independent channel from validation badges. It survives
        // the same projection rebuild without ever overwriting a badge.
        private readonly Dictionary<string, StepState> _stepStates =
            new Dictionary<string, StepState>(StringComparer.Ordinal);

        internal LegacyGraphView()
        {
            style.flexGrow = 1f;
            Insert(0, new GridBackground());
            this.SetupZoom(
                ContentZoomer.DefaultMinScale, ContentZoomer.DefaultMaxScale);
            this.AddManipulator(new ContentDragger());
            this.AddManipulator(new SelectionDragger());
            this.AddManipulator(new RectangleSelector());
            graphViewChanged += OnGraphViewChanged;
            deleteSelection = OnDeleteSelection;
        }

        /// <summary>
        /// The number of node elements the last <see cref="Rebuild"/>
        /// produced (test-facing).
        /// </summary>
        internal int NodeElementCount => _nodes.Count;

        /// <summary>
        /// The element the last <see cref="Rebuild"/> produced for a
        /// document node id (test-facing).
        /// </summary>
        internal LegacyGraphNode? ElementFor(string nodeId) =>
            nodeId is not null &&
            _nodes.TryGetValue(nodeId, out var element)
                ? element
                : null;

        /// <summary>
        /// Rebuilds the whole projection from
        /// <paramref name="document"/> — the document's nodes become
        /// elements whose ports come from the registry
        /// <paramref name="snapshot"/> descriptor — for a subworkflow node
        /// from its saved child in <paramref name="childPorts"/> — (plus the
        /// ports the document's edges and bindings imply, so content neither
        /// describes still renders), its edges become connected
        /// <see cref="Edge"/>s, its layout positions the elements and its
        /// inputs, inputBindings, outputs and layout.notes are shown
        /// read-only (SPEC §H9 仕様 11). Edges whose endpoint node is
        /// absent cannot render — each is reported in the returned issue
        /// list rather than silently dropped. The document itself is
        /// never modified.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
        internal IReadOnlyList<string> Rebuild(
            WorkflowDocument document, RegistrySnapshot? snapshot,
            IReadOnlyDictionary<NodeModel, ChildPorts>? childPorts = null)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            // RemoveElement — never DeleteElements — for the rebuild's
            // clear: DeleteElements reports elementsToRemove through
            // graphViewChanged and the gesture funnel would read its own
            // projection refresh as a user delete (T-W5.1-03 gv-2: the
            // view is disposable state; the document is not). The same
            // guard suppresses any position notifications SetPosition
            // raises while layout.nodes is reapplied: projection refresh
            // is never a move gesture and must never dirty the document.
            _rebuilding = true;
            foreach (var element in graphElements.ToList())
            {
                RemoveElement(element);
            }
            _nodes.Clear();
            var issues = new List<string>();
            var startCount = 0;

            foreach (var model in document.Nodes)
            {
                ChildPorts? child = null;
                childPorts?.TryGetValue(model, out child);
                var descriptor = child?.Descriptor ??
                    snapshot?.Find(model.Operation, model.Version)?.Descriptor;
                var element = new LegacyGraphNode(this, model, descriptor, child);
                AddElement(element);
                var id = model.Id;
                if (id.Length == 0)
                {
                    issues.Add("a node without an id cannot be addressed by edges");
                    continue;
                }
                if (!_nodes.TryAdd(id, element))
                {
                    issues.Add(
                        "node id '" + id + "' is used more than once; " +
                        "edges attach to the first element");
                }
                if (model.Operation == "core.start")
                {
                    startCount++;
                }
                // Re-attach the last published badge set — a rebuild
                // must not clear the verdicts the validation produced.
                if (_diagnostics.TryGetValue(id, out var badges))
                {
                    element.SetDiagnostics(badges);
                }
                // Re-attach the independent execution-state channel as
                // well — rebuilding the projection is presentation-only
                // and must never erase a run's visible StepState.
                if (_stepStates.TryGetValue(id, out var stepState))
                {
                    element.SetStepState(stepState);
                }
            }
            if (startCount == 0)
            {
                issues.Add(
                    "the document has no core.start node; v1 requires " +
                    "exactly one");
            }
            else if (startCount > 1)
            {
                issues.Add(
                    "the document carries " + startCount +
                    " core.start nodes; v1 requires exactly one — " +
                    "all are rendered unchanged");
            }

            var layoutNodes = document.Layout?.Nodes;
            if (layoutNodes is not null)
            {
                foreach (var pair in layoutNodes)
                {
                    if (_nodes.TryGetValue(pair.Key, out var element))
                    {
                        element.SetPosition(new Rect(
                            (float)pair.Value.X, (float)pair.Value.Y, 0f, 0f));
                    }
                }
            }

            foreach (var edge in document.ControlEdges)
            {
                var from = NodeFor(edge.From, "control edge", issues);
                var to = NodeFor(edge.To, "control edge", issues);
                if (from is null || to is null)
                {
                    continue;
                }
                Connect(
                    from.ControlPortFor(edge.FromPort),
                    to.ControlInput,
                    new LegacyEdgeRef(
                        control: true,
                        edge.From, edge.FromPort, edge.To, ""));
            }
            foreach (var edge in document.DataEdges)
            {
                var from = NodeFor(edge.From.Node, "data edge", issues);
                var to = NodeFor(edge.To.Node, "data edge", issues);
                if (from is null || to is null)
                {
                    continue;
                }
                Connect(
                    from.DataPortFor(edge.From.Port, Direction.Output),
                    to.DataPortFor(edge.To.Port, Direction.Input),
                    new LegacyEdgeRef(
                        control: false,
                        edge.From.Node, edge.From.Port,
                        edge.To.Node, edge.To.Port));
            }

            // The workflow inputs/outputs are shown read-only as boundary
            // elements so inputBindings and outputs render as real edges
            // (SPEC §H9 仕様 11: displayed, never edited).
            var inputElements =
                new Dictionary<string, Port>(StringComparer.Ordinal);
            var inputIndex = 0;
            foreach (var input in document.Inputs)
            {
                var element = new LegacyBoundaryNode(
                    "input: " + input.Id + " (" + input.Type + ")",
                    Direction.Output, DataPortColor);
                element.SetPosition(new Rect(-280f, inputIndex * 90f, 0f, 0f));
                inputIndex++;
                AddElement(element);
                inputElements[input.Id] = element.BoundaryPort;
            }
            foreach (var binding in document.InputBindings)
            {
                var to = NodeFor(binding.To.Node, "input binding", issues);
                if (to is null)
                {
                    continue;
                }
                if (!inputElements.TryGetValue(binding.FromInput, out var fromPort))
                {
                    issues.Add(
                        "input binding '" + binding.FromInput + "' -> '" +
                        binding.To.Node + "." + binding.To.Port +
                        "': workflow input '" + binding.FromInput +
                        "' is not in the document");
                    continue;
                }
                // Boundaries are never edited: a boundary edge carries no
                // delete identity — the select+delete gesture skips it.
                Connect(fromPort, to.DataPortFor(binding.To.Port, Direction.Input), null);
            }
            var outputIndex = 0;
            foreach (var output in document.Outputs)
            {
                var element = new LegacyBoundaryNode(
                    "output: " + output.Id, Direction.Input, DataPortColor);
                element.SetPosition(new Rect(1400f, outputIndex * 90f, 0f, 0f));
                outputIndex++;
                AddElement(element);
                var from = NodeFor(output.From.Node, "output", issues);
                if (from is null)
                {
                    continue;
                }
                Connect(
                    from.DataPortFor(output.From.Port, Direction.Output),
                    element.BoundaryPort, null);
            }

            if (document.Layout is { } layout)
            {
                foreach (var note in layout.Notes)
                {
                    var sticky = new StickyNote
                    {
                        title = "note",
                        contents = note.Text,
                        // Read-only in v0.1.3 (§H9 仕様 12): not deletable
                        // and not movable — a moved note could never reach
                        // the document.
                        capabilities = Capabilities.Selectable,
                    };
                    sticky.SetPosition(new Rect(
                        (float)note.X, (float)note.Y, 200f, 120f));
                    AddElement(sticky);
                }
            }
            _rebuilding = false;
            return issues;
        }

        /// <summary>
        /// The badge set <see cref="LegacyLiveValidation"/> publishes:
        /// replaces the per-node diagnostics and materializes a badge on
        /// every node element the ids resolve to. Entries whose node id
        /// names no document node are kept for the window's list.
        /// </summary>
        internal void SetDiagnostics(
            IReadOnlyDictionary<string, IReadOnlyList<Diagnostic>> byNode)
        {
            _diagnostics.Clear();
            foreach (var pair in byNode)
            {
                _diagnostics[pair.Key] = new List<Diagnostic>(pair.Value);
            }
            foreach (var pair in _nodes)
            {
                pair.Value.SetDiagnostics(
                    _diagnostics.TryGetValue(pair.Key, out var badges)
                        ? badges
                        : (IReadOnlyList<Diagnostic>)Array.Empty<Diagnostic>());
            }
        }

        /// <summary>The diagnostics the last publish attached to a node id (test-facing).</summary>
        internal IReadOnlyList<Diagnostic> DiagnosticsFor(string nodeId) =>
            _diagnostics.TryGetValue(nodeId, out var badges)
                ? badges
                : (IReadOnlyList<Diagnostic>)Array.Empty<Diagnostic>();

        /// <summary>The badge text a node element shows, or null when it carries none (test-facing).</summary>
        internal string? BadgeFor(string nodeId) =>
            ElementFor(nodeId)?.BadgeText;

        /// <summary>
        /// Publishes the execution display's per-node StepState map. This is
        /// a separate channel from validation diagnostics: publishing one
        /// never clears or rewrites the other.
        /// </summary>
        internal void SetStepStates(IReadOnlyDictionary<string, StepState> states)
        {
            if (states is null)
            {
                throw new ArgumentNullException(nameof(states));
            }
            _stepStates.Clear();
            foreach (var pair in states)
            {
                _stepStates[pair.Key] = pair.Value;
            }
            foreach (var pair in _nodes)
            {
                pair.Value.SetStepState(
                    _stepStates.TryGetValue(pair.Key, out var state)
                        ? state
                        : (StepState?)null);
            }
        }

        /// <summary>The execution state the last publish attached to a node id, or null (test-facing).</summary>
        internal StepState? StepStateFor(string nodeId) =>
            _stepStates.TryGetValue(nodeId, out var state) ? state : (StepState?)null;

        /// <summary>The execution-state pill text a node element shows, or null (test-facing).</summary>
        internal string? StepStateTextFor(string nodeId) =>
            ElementFor(nodeId)?.StepStateText;

        // ── §H9 仕様 6 drag-filter ────────────────────────────────────

        /// <summary>
        /// The §H9 仕様 6 pre-filter: a port pairs only with a port of the
        /// same member kind in the opposite direction — control↔control,
        /// data↔data, output→input. Boundary ports are excluded: the
        /// workflow inputs/outputs they belong to are read-only in
        /// v0.1.3. Every other representable combination stays
        /// connectable — v1-invalid edges are created and kept for the
        /// diagnostics to show (branch, merge, cycle, type-mismatch).
        /// </summary>
        public override List<Port> GetCompatiblePorts(
            Port startPort, NodeAdapter nodeAdapter)
        {
            var startTag = startPort.userData as PortTag;
            if (startTag is null || startTag.Boundary)
            {
                return new List<Port>();
            }
            return ports.ToList()
                .Where(p => p != startPort &&
                    p.direction != startPort.direction &&
                    p.userData is PortTag tag &&
                    tag.Kind == startTag.Kind &&
                    !tag.Boundary)
                .ToList();
        }

        // ── Gesture entry points (document edits live in the window) ──

        /// <summary>
        /// A completed port-drag: the edge's endpoints are resolved and
        /// the pair is handed to <see cref="ConnectRequested"/> — the view
        /// adds no element itself; the resulting document edit rebuilds
        /// the projection.
        /// </summary>
        public void OnDrop(GraphView graphView, Edge edge)
        {
            RequestConnect(edge);
        }

        // The single connect funnel: every drop source — our own
        // EdgeConnector's OnDrop above and the graphViewChanged
        // edgesToCreate consume below — resolves to the same
        // ConnectRequested document edit. A pair that fails the §H9
        // 仕様 6 pairing is refused: it never reaches the document and
        // never becomes an element. A re-dragged edge still carries the
        // LegacyEdgeRef it rendered — the edge the drop re-routes.
        private void RequestConnect(Edge edge)
        {
            // A boundary edge has no document edge to re-route. Even when
            // EdgeDragHelper transiently points it at a document port,
            // the gesture is rejected before the window can read it as a
            // new document connection (§H9 仕様 11/12).
            if (edge is LegacyBoundaryEdge)
            {
                return;
            }
            if (edge.output is { } output && edge.input is { } input &&
                Compatible(output, input))
            {
                ConnectRequested?.Invoke(
                    output, input, edge.userData as LegacyEdgeRef);
            }
            else if (edge.userData is LegacyEdgeRef cancelled)
            {
                ConnectCancelled?.Invoke(cancelled);
            }
        }

        /// <summary>
        /// A drag ended on empty canvas: the "add an Operation here"
        /// gesture — the window opens the §C6 picker at the drop point.
        /// </summary>
        public void OnDropOutsidePort(Edge edge, Vector2 position)
        {
            // A boundary edge's drag is rejected as a whole: it must not
            // open the add-Operation picker as a side effect (§H9 仕様 11).
            if (edge is LegacyBoundaryEdge)
            {
                return;
            }
            // Re-dragging an existing document edge onto empty canvas is a
            // cancelled re-route, not the new-connection add-Operation
            // gesture: the provisional document delete must be restored.
            if (edge.userData is LegacyEdgeRef cancelled)
            {
                ConnectCancelled?.Invoke(cancelled);
                return;
            }
            // EdgeDragHelper passes the pointer event's world/panel
            // position (the same coordinate space as the port worldBound
            // hit test in Unity 6000.0.67f1), not a point already local
            // to this GraphView. Convert from world space directly into
            // the content container; treating it as view-local would
            // offset the drop by the toolbar/window position.
            AddOperationRequested?.Invoke(ToContentPositionFromWorld(position));
        }

        /// <summary>The canvas context menu: the add-Operation gesture entry.</summary>
        public override void BuildContextualMenu(ContextualMenuPopulateEvent evt)
        {
            var mousePosition = evt.localMousePosition;
            evt.menu.AppendAction(
                "Add Operation…",
                _ => AddOperationRequested?.Invoke(
                    ToContentPosition(mousePosition)));
            evt.StopPropagation();
        }

        // The delete gesture, reached through the assigned
        // `deleteSelection` delegate (the "Delete" command runs
        // DeleteSelectionCallback → DeleteSelectionOperation → delegate;
        // the public GraphView.DeleteSelection() bypasses the delegate
        // and only reaches the elementsToRemove funnel below — tests and
        // any caller must drive the delegate): the current selection is
        // collected and handed to DeleteRequested; the resulting document
        // edit rebuilds the projection. Elements that carry no document
        // identity (boundary nodes, notes) are not part of the set.
        // Only the "Delete" operation deletes: Cut runs
        // DeleteSelectionOperation("Cut") after a copy that produces
        // nothing here (no serializeGraphElements), so honoring it would
        // remove the selection with nothing to paste back.
        private void OnDeleteSelection(string operationName, AskUser askUser)
        {
            if (string.Equals(operationName, "Delete", StringComparison.Ordinal))
            {
                RequestDeleteSelection();
            }
        }

        // The set the delete gesture means: every selected element that
        // carries document identity — node elements, and edges tagged
        // with the document-edge entry they render. Boundary elements
        // and notes are read-only (§H9 仕様 11/12): never part of it.
        private void RequestDeleteSelection()
        {
            var items = new List<GraphElement>();
            foreach (var selectable in selection)
            {
                if (selectable is GraphElement element &&
                    DocumentElement(element))
                {
                    items.Add(element);
                }
            }
            if (items.Count != 0)
            {
                DeleteRequested?.Invoke(items);
            }
        }

        // The graphViewChanged funnel — elementsToRemove (deletes) and
        // edgesToCreate (connects), the two producers left once the
        // deleteSelection delegate owns the delete gesture and our own
        // EdgeConnector reports through OnDrop. Rebuild never reaches
        // this: it clears via RemoveElement, not DeleteElements.
        private GraphViewChange OnGraphViewChanged(GraphViewChange change)
        {
            if (change.elementsToRemove is not null)
            {
                var tagged = new List<GraphElement>();
                foreach (var element in change.elementsToRemove)
                {
                    if (element is not null && DocumentElement(element))
                    {
                        tagged.Add(element);
                    }
                }
                if (tagged.Count != 0)
                {
                    DeleteRequested?.Invoke(tagged);
                }
                // GraphView disconnects/removes every element still present
                // in the RETURNED list. Filtering the document callback alone
                // is not enough: an untagged boundary edge rejected by that
                // callback would otherwise disappear from the projection even
                // though no document edit rebuilt it (§H9 構成 2/仕様 11).
                change.elementsToRemove = tagged;
            }
            if (change.movedElements is { } movedElements)
            {
                CollectMovedElements(movedElements);
            }
            if (change.edgesToCreate is { } edgesToCreate)
            {
                // The endpoint re-drag's drop arrives here, not at
                // OnDrop: EdgeManipulator drags through
                // port.edgeConnector — the default connector
                // Port.Create wired, which RemoveManipulator cannot
                // clear (edgeConnector is get-only) — so
                // DefaultEdgeConnectorListener.OnDrop reports the edge
                // through edgesToCreate. Route each pair into the same
                // RequestConnect document edit and hand back an EMPTY
                // (never null — the listener iterates it) list:
                // DefaultEdgeConnectorListener.AddElements exactly the
                // returned edgesToCreate, so the view materializes no
                // document-less element (6000.0.67f1 GraphViewModule).
                foreach (var edge in edgesToCreate)
                {
                    if (edge is not null)
                    {
                        RequestConnect(edge);
                    }
                }
                change.edgesToCreate = new List<Edge>();
            }
            return change;
        }

        // GraphView reports every drag step as already-moved elements.
        // Keep only the latest rectangle per stable node id; the gesture-end
        // mouse event publishes the coalesced set as one document edit.
        private void CollectMovedElements(IEnumerable<GraphElement> movedElements)
        {
            if (_rebuilding)
            {
                return;
            }
            foreach (var element in movedElements)
            {
                if (element is not LegacyGraphNode node)
                {
                    continue;
                }
                // Node.SetPosition writes style.left/top. GetPosition reads
                // resolvedStyle/layout, which is still unresolved in a
                // batch EditMode domain and may lag the gesture even in a
                // live one; the style values are the exact content position
                // the move just wrote (T-W5.1-03 gv-4).
                var position = new Vector2(
                    node.style.left.value.value,
                    node.style.top.value.value);
                if (float.IsNaN(position.x) || float.IsNaN(position.y))
                {
                    position = node.GetPosition().position;
                }
                if (float.IsNaN(position.x) || float.IsNaN(position.y))
                {
                    continue;
                }
                _pendingMoves[node.NodeId] =
                    new LayoutNodePosition(position.x, position.y);
            }
            if (_pendingMoves.Count != 0)
            {
                // SelectionDragger emits movedElements inside its mouse-up
                // handler. Never rebuild synchronously inside that UI event;
                // the zero-delay flush runs after its propagation completes.
                QueueMoveFlushAfterEvent();
            }
        }

        private void QueueMoveFlushAfterEvent()
        {
            if (_moveFlushQueued || _pendingMoves.Count == 0)
            {
                return;
            }
            _moveFlushQueued = true;
            schedule.Execute(() =>
            {
                _moveFlushQueued = false;
                FlushPendingMoves();
            }).StartingIn(0);
        }

        // Test-facing as well as the gesture flush: publishes the coalesced
        // final positions exactly once. An empty set is silence — clicking a
        // node without moving it is not a document edit.
        internal void FlushPendingMoves()
        {
            if (_pendingMoves.Count == 0)
            {
                return;
            }
            var positions = new Dictionary<string, LayoutNodePosition>(
                _pendingMoves, StringComparer.Ordinal);
            _pendingMoves.Clear();
            MoveRequested?.Invoke(positions);
        }

        // Whether an element names document content the delete funnel can
        // translate: a node element (by id) or an edge tagged with its
        // document-edge entry.
        private static bool DocumentElement(GraphElement element) =>
            element is LegacyGraphNode ||
            element is Edge { userData: LegacyEdgeRef };

        // Same-kind and opposite-direction — the two ends of a legal
        // §H9 仕様 6 pairing.
        private static bool Compatible(Port output, Port input) =>
            output.direction == Direction.Output &&
            input.direction == Direction.Input &&
            output.userData is PortTag outTag && !outTag.Boundary &&
            input.userData is PortTag inTag && !inTag.Boundary &&
            outTag.Kind == inTag.Kind;

        // The document coordinate of a point in the view's local space:
        // the content container's transform carries the pan/zoom, so a
        // coordinate conversion through it lands on content coordinates.
        private Vector2 ToContentPosition(Vector2 viewLocal) =>
            FiniteContentPosition(
                this.ChangeCoordinatesTo(contentViewContainer, viewLocal));

        // The document coordinate of a world/panel-space pointer position.
        // EdgeDragHelper hit-tests this value against Port.worldBound and
        // passes it unchanged to OnDropOutsidePort, so WorldToLocal is the
        // inverse of the exact space Unity uses (6000.0.67f1
        // EdgeDragHelper.HandlePointerOrMouseUp/GetEndPort).
        private Vector2 ToContentPositionFromWorld(Vector2 worldPosition) =>
            FiniteContentPosition(contentViewContainer.WorldToLocal(worldPosition));

        private Vector2 FiniteContentPosition(Vector2 point)
        {
            if (float.IsNaN(point.x) || float.IsNaN(point.y))
            {
                // Before the first layout pass the transform cannot
                // resolve — stagger from the origin instead.
                var stagger = 24f * (_nodes.Count % 8);
                return new Vector2(stagger, stagger);
            }
            return point;
        }

        private LegacyGraphNode? NodeFor(
            string nodeId, string kind, List<string> issues)
        {
            if (nodeId.Length != 0 &&
                _nodes.TryGetValue(nodeId, out var element))
            {
                return element;
            }
            issues.Add(
                kind + ": node '" + nodeId +
                "' is not in the document; the edge cannot be shown");
            return null;
        }

        private void Connect(Port output, Port input, LegacyEdgeRef? identity)
        {
            Edge edge;
            if (identity is null)
            {
                // Boundary edges render inputBindings/outputs but are not
                // document edges. They are selectable for inspection only:
                // never deletable, never pickable as drag handles and their
                // endpoints are pinned to the read-only projection (§H9
                // 仕様 11/12).
                edge = new LegacyBoundaryEdge(output, input);
            }
            else
            {
                edge = new Edge
                {
                    // Deletable so the select+delete disconnect gesture sees
                    // it; the tag names the document edge it renders.
                    capabilities = Capabilities.Selectable | Capabilities.Deletable,
                    userData = identity,
                };
            }
            edge.output = output;
            edge.input = input;
            output.Connect(edge);
            input.Connect(edge);
            AddElement(edge);
        }

        private Port MakePort(
            string name, Direction direction, Color color, PortTag tag)
        {
            // Every port is Multi: the document decides whether a second
            // connection is valid — GraphView's Single-capacity
            // replacement is never allowed to silently replace an edge
            // (SPEC §H9 仕様 6, decision D5).
            var port = Port.Create<Edge>(
                Orientation.Horizontal, direction, Port.Capacity.Multi,
                typeof(object));
            port.portName = name;
            port.portColor = color;
            port.userData = tag;
            // The view listens for the drop itself: the document edit —
            // not the edge element — is the outcome (§H9 構成 2).
            // Port.Create pre-wires a default connector that would add
            // the edge element itself, so the default is detached and
            // ours registered instead — ours also owns OnDropOutsidePort
            // (drag-to-canvas opens the add-Operation picker), which the
            // no-op default listener cannot deliver. edgeConnector is
            // get-only and still resolves the detached default: an
            // endpoint re-drag (EdgeManipulator) uses it, and its drop
            // comes back as edgesToCreate in OnGraphViewChanged — the
            // funnel there consumes it into the same document edit.
            port.RemoveManipulator(port.edgeConnector);
            port.AddManipulator(new EdgeConnector<Edge>(this));
            return port;
        }

        /// <summary>
        /// One document node's element: descriptor-declared ports plus
        /// whatever ports the document's edges imply. Nodes are movable,
        /// selectable and deletable; the move gesture is coalesced by the
        /// owning view into one layout.nodes document edit (§H9 構成 2).
        /// </summary>
        internal sealed class LegacyGraphNode : Node
        {
            private const string PolicyNote =
                "timeoutSeconds and maxAttempts on this node have no effect. " +
                "Set them on the steps inside the child workflow.";

            private readonly LegacyGraphView _owner;

            // Set for a subworkflow node only.
            private readonly ChildPorts? _child;
            private readonly Dictionary<string, Port> _dataInputs =
                new Dictionary<string, Port>(StringComparer.Ordinal);
            private readonly Dictionary<string, Port> _dataOutputs =
                new Dictionary<string, Port>(StringComparer.Ordinal);
            private readonly Dictionary<string, Port> _controlOutputs =
                new Dictionary<string, Port>(StringComparer.Ordinal);
            private readonly Label _badge;
            private readonly Label _stepState;
            private bool _badgeVisible;
            private bool _stepStateVisible;

            internal LegacyGraphNode(
                LegacyGraphView owner,
                NodeModel model, OperationDescriptor? descriptor,
                ChildPorts? child)
            {
                _owner = owner;
                _child = child;
                Model = model;
                Descriptor = descriptor;
                title = model.Label ??
                    (model.Id.Length != 0 ? model.Id : "(unnamed node)");
                tooltip = model.Operation + " v" + model.Version;
                userData = model.Id;
                capabilities = Capabilities.Selectable |
                    Capabilities.Deletable | Capabilities.Movable;
                ControlInput = owner.MakePort(
                    ControlInputPortName, Direction.Input,
                    ControlPortColor, new PortTag(PortKind.Control, false));
                inputContainer.Add(ControlInput);
                if (descriptor is not null)
                {
                    foreach (var name in descriptor.ControlOutputs)
                    {
                        _controlOutputs[name] = AddPort(
                            name, Direction.Output, ControlPortColor,
                            new PortTag(PortKind.Control, false));
                    }
                    foreach (var port in descriptor.Inputs)
                    {
                        _dataInputs[port.Name] =
                            AddDeclaredPort(port, Direction.Input);
                    }
                    foreach (var port in descriptor.Outputs)
                    {
                        _dataOutputs[port.Name] =
                            AddDeclaredPort(port, Direction.Output);
                    }
                }
                if (child is not null)
                {
                    // An edge or a binding asks for its port itself. A value
                    // does not, and the child may no longer have its port.
                    foreach (var name in model.Parameters.Keys)
                    {
                        DataPortFor(name, Direction.Input);
                    }
                }
                if (model.Operation == SubworkflowBoundary.OperationId &&
                    model.Policy is { TimeoutSeconds: not null } or
                        { MaxAttempts: not null })
                {
                    mainContainer.Add(new HelpBox(PolicyNote, HelpBoxMessageType.Info)
                    {
                        style = { maxWidth = 280f },
                    });
                }
                titleContainer.Add(new Label(
                    model.Operation + " v" + model.Version));
                _badge = new Label
                {
                    style =
                    {
                        color = new StyleColor(ProblemColor),
                        unityFontStyleAndWeight = FontStyle.Bold,
                        display = DisplayStyle.None,
                    },
                };
                titleContainer.Add(_badge);
                _stepState = new Label
                {
                    style =
                    {
                        color = new StyleColor(new Color(0.55f, 0.85f, 1f)),
                        unityFontStyleAndWeight = FontStyle.Bold,
                        display = DisplayStyle.None,
                    },
                };
                titleContainer.Add(_stepState);
                RefreshExpandedState();
                RefreshPorts();
            }

            /// <summary>The document node this element renders.</summary>
            internal NodeModel Model { get; }

            /// <summary>
            /// What declares the ports of this element: the registered
            /// Descriptor, on a subworkflow node with the ports of its saved
            /// child. Null while the Operation is not registered.
            /// </summary>
            internal OperationDescriptor? Descriptor { get; }

            /// <summary>The document node id.</summary>
            internal string NodeId => Model.Id;

            internal Port ControlInput { get; }

            /// <summary>The badge's current text — null while the node carries no diagnostics.</summary>
            internal string? BadgeText => _badgeVisible ? _badge.text : null;

            /// <summary>The execution-state pill's current text — null while the node carries none.</summary>
            internal string? StepStateText => _stepStateVisible ? _stepState.text : null;

            // The §H9 仕様 10 execution-state pill: a second visual channel
            // beside the validation badge. It is presentation-only run state
            // and never overwrites the diagnostic badge's text or visibility.
            internal void SetStepState(StepState? state)
            {
                if (state is null)
                {
                    _stepStateVisible = false;
                    _stepState.style.display = DisplayStyle.None;
                    _stepState.text = "";
                    _stepState.tooltip = "";
                    return;
                }
                _stepState.text = "step: " + state.Value;
                _stepState.tooltip = "Run step state: " + state.Value;
                _stepStateVisible = true;
                _stepState.style.display = DisplayStyle.Flex;
            }

            // The control output port named by a document edge — created
            // on demand so an edge to a port the descriptor does not
            // declare still renders (SPEC §H9 構成 2: every document edge
            // is rendered, including v1-invalid ones).
            internal Port ControlPortFor(string name)
            {
                if (!_controlOutputs.TryGetValue(name, out var port))
                {
                    port = AddPort(
                        name, Direction.Output, ControlPortColor,
                        new PortTag(PortKind.Control, false));
                    _controlOutputs[name] = port;
                }
                return port;
            }

            internal Port DataPortFor(string name, Direction direction)
            {
                var ports = direction == Direction.Input
                    ? _dataInputs
                    : _dataOutputs;
                if (!ports.TryGetValue(name, out var port))
                {
                    port = AddPort(
                        name, direction,
                        _child is null ? DataPortColor : ProblemColor,
                        new PortTag(PortKind.Data, false));
                    ports[name] = port;
                    if (_child is not null)
                    {
                        port.tooltip = _child.ChildResolved
                            ? "The child workflow has no port with this name. " +
                              "What uses it is kept until you remove it."
                            : "The child workflow is missing or not valid, so its " +
                              "ports are unknown. What uses this port is kept.";
                        AddCaption(
                            port,
                            _child.ChildResolved ? "not in child" : "child not usable")
                            .style.color = new StyleColor(ProblemColor);
                    }
                }
                return port;
            }

            // A port the Descriptor or the saved child declares. Its type,
            // default and required flag are in the tooltip, and on a
            // subworkflow node also beside the name: the graph does not show
            // the child they come from.
            private Port AddDeclaredPort(PortDescriptor descriptor, Direction direction)
            {
                var port = AddPort(
                    descriptor.Name, direction, DataPortColor,
                    new PortTag(PortKind.Data, false));
                port.tooltip = descriptor.Type +
                    (descriptor.Default is { } fallback
                        ? " = " + fallback.CanonicalText
                        : "") +
                    (descriptor.Required ? ", required" : "");
                if (_child is not null)
                {
                    AddCaption(port, port.tooltip).style.opacity = 0.6f;
                }
                return port;
            }

            private static Label AddCaption(Port port, string text)
            {
                var caption = new Label(text)
                {
                    style =
                    {
                        maxWidth = 220f,
                        overflow = Overflow.Hidden,
                        textOverflow = TextOverflow.Ellipsis,
                        whiteSpace = WhiteSpace.NoWrap,
                    },
                };
                port.Add(caption);
                return caption;
            }

            // The §H9 仕様 7 node badge: a one-line summary of the
            // diagnostics the live validation mapped to this node —
            // cleared when the published set names the node no more.
            internal void SetDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
            {
                if (diagnostics.Count == 0)
                {
                    _badgeVisible = false;
                    _badge.style.display = DisplayStyle.None;
                    _badge.text = "";
                    return;
                }
                var errors = 0;
                var warnings = 0;
                foreach (var diagnostic in diagnostics)
                {
                    if (diagnostic.Severity == Severity.Error)
                    {
                        errors++;
                    }
                    else if (diagnostic.Severity == Severity.Warning)
                    {
                        warnings++;
                    }
                }
                _badge.text = diagnostics[0].Code +
                    (diagnostics.Count > 1
                        ? " +" + (diagnostics.Count - 1)
                        : "") +
                    "  (" + errors + "E/" + warnings + "W)";
                _badge.tooltip = string.Join(
                    "\n",
                    diagnostics.Select(d =>
                        d.Code + ": " + d.Message));
                _badgeVisible = true;
                _badge.style.display = DisplayStyle.Flex;
            }

            public override void OnSelected()
            {
                base.OnSelected();
                _owner.NodeSelectionChanged?.Invoke(NodeId);
            }

            // A rebuild removes every element, and GraphView unselects a
            // selected one as it detaches — after UIToolkit has already
            // cleared its parent (6000.0 SetParent → SetPanel). Only an
            // element still in the view reports, so a projection refresh
            // never reads as the user deselecting the node.
            public override void OnUnselected()
            {
                base.OnUnselected();
                if (parent is not null)
                {
                    _owner.NodeSelectionChanged?.Invoke(null);
                }
            }

            private Port AddPort(
                string name, Direction direction, Color color, PortTag tag)
            {
                var port = _owner.MakePort(name, direction, color, tag);
                if (direction == Direction.Input)
                {
                    inputContainer.Add(port);
                }
                else
                {
                    outputContainer.Add(port);
                }
                RefreshExpandedState();
                RefreshPorts();
                return port;
            }
        }

        /// <summary>
        /// A read-only edge rendering one inputBinding/output endpoint.
        /// GraphView's EdgeManipulator does not consult Capabilities, and
        /// EdgeDragHelper nulls a rejected edge's endpoints after a drop
        /// outside a port; the projection therefore pins the endpoints
        /// itself instead of relying on deletion filtering alone. Picking
        /// is disabled so the read-only edge does not begin that gesture in
        /// the first place.
        /// </summary>
        private sealed class LegacyBoundaryEdge : Edge
        {
            private readonly Port _fixedOutput;
            private readonly Port _fixedInput;
            private bool _restoring;

            internal LegacyBoundaryEdge(Port output, Port input)
            {
                _fixedOutput = output;
                _fixedInput = input;
                capabilities = Capabilities.Selectable;
                pickingMode = PickingMode.Ignore;
                // PickingMode is per-element rather than inherited, and
                // EdgeControl is the child hit target.
                edgeControl.pickingMode = PickingMode.Ignore;
            }

            public override void OnPortChanged(bool isInput)
            {
                if (!_restoring &&
                    (!ReferenceEquals(output, _fixedOutput) ||
                     !ReferenceEquals(input, _fixedInput)))
                {
                    _restoring = true;
                    try
                    {
                        output = _fixedOutput;
                        input = _fixedInput;
                    }
                    finally
                    {
                        _restoring = false;
                    }
                }
                base.OnPortChanged(isInput);
            }
        }

        /// <summary>
        /// A read-only boundary element for one workflow input or output:
        /// a titled box with a single port the binding/output edges land
        /// on. Boundary ports never pair in the §H9 仕様 6 filter.
        /// </summary>
        private sealed class LegacyBoundaryNode : Node
        {
            internal LegacyBoundaryNode(
                string caption, Direction direction, Color color)
            {
                title = caption;
                capabilities = Capabilities.Selectable;
                BoundaryPort = MakeBoundaryPort(
                    BoundaryPortName, direction, color);
                if (direction == Direction.Input)
                {
                    inputContainer.Add(BoundaryPort);
                }
                else
                {
                    outputContainer.Add(BoundaryPort);
                }
                RefreshExpandedState();
                RefreshPorts();
            }

            internal Port BoundaryPort { get; }

            private static Port MakeBoundaryPort(
                string name, Direction direction, Color color)
            {
                var port = Port.Create<Edge>(
                    Orientation.Horizontal, direction, Port.Capacity.Multi,
                    typeof(object));
                port.portName = name;
                port.portColor = color;
                port.userData = new PortTag(PortKind.Data, boundary: true);
                return port;
            }
        }
    }
}
