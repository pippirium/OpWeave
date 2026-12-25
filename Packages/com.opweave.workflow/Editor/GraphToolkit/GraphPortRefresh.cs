#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;

namespace OpWeave.GraphToolkit
{
    /// <summary>
    /// Brings the ports of a graph up to date with the Registry and with the
    /// saved child of every <c>core.subworkflow</c> node (SPEC §H6 item 5, §D9
    /// item 13). It never drops anything a person wrote: a name in use keeps
    /// its port, whether something declares it or not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The ports are only a view of the child file, so nothing here says that a
    /// child changed. What is wrong with the document is for the validation to
    /// report (SPEC §H8).
    /// </para>
    /// <para>
    /// A refresh runs on import, in the deferred validation pass, on a Registry
    /// change, on the open check, when a window gets the focus, and once when the
    /// first snapshot of a domain arrives. Only these read child files.
    /// </para>
    /// </remarks>
    [InitializeOnLoad]
    internal static class GraphPortRefresh
    {
        static GraphPortRefresh()
        {
            // A child is edited in another window or in another program.
            EditorWindow.windowFocusChanged += OnFocusChanged;
            EditorApplication.focusChanged += focused =>
            {
                if (focused)
                {
                    OnFocusChanged();
                }
            };
        }

        /// <summary>
        /// Refreshes <paramref name="graph"/>. This is no edit, so it makes no
        /// undo step. Without a snapshot nothing is known about any port, and the
        /// graph stays as it is. A failure is logged, so one graph never blocks
        /// the rest.
        /// </summary>
        internal static void Run(OpWeaveGraph graph)
        {
            try
            {
                if (GraphToolkitRegistry.SnapshotSource() is { } snapshot)
                {
                    GraphWindowUpdate.Run(graph, () => Apply(graph, snapshot));
                }
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private static bool Apply(OpWeaveGraph graph, RegistrySnapshot snapshot)
        {
            // A node without stored names takes its ports from the Registry. It
            // needs them before the export, or its wires are missing from the
            // names in use.
            foreach (var node in Operations(graph).Where(n => !n.HasStoredNames))
            {
                node.DefineNode();
            }
            var changes = Changes(graph, snapshot);
            if (changes.Count == 0 && !GraphJsonConverter.HasCarried(graph))
            {
                return false;
            }
            var canonical = GraphMigrationBufferGuard.IsCanonicalImport(graph);
            foreach (var change in changes)
            {
                change.Store();
                change.Node.DefineNode();
            }
            var adopted = GraphJsonConverter.AdoptCarried(graph);
            if (canonical)
            {
                // The refresh is not an edit. A migration may still replace this buffer.
                GraphMigrationBufferGuard.RecordCanonicalImport(graph);
            }
            return changes.Count != 0 || adopted;
        }

        /// <summary>
        /// Gives <paramref name="node"/>, which is not in a graph yet, the port
        /// names the imported <paramref name="document"/> needs.
        /// </summary>
        internal static void Prepare(
            OperationNode node, WorkflowDocument document, ChildPorts? child) =>
            new Change(node, child, document, live: false).Store();

        /// <summary>Refreshes every graph with a child once the focus change is over.</summary>
        internal static void OnFocusChanged()
        {
            EditorApplication.delayCall -= RunOnParents;
            EditorApplication.delayCall += RunOnParents;
        }

        private static void RunOnParents()
        {
            foreach (var graph in OpWeaveGraphTracker.Live)
            {
                if (Operations(graph).Any(n => n.operationId == SubworkflowBoundary.OperationId))
                {
                    Run(graph);
                }
            }
        }

        private static List<OperationNode> Operations(OpWeaveGraph graph) =>
            graph.GetNodes().OfType<OperationNode>().ToList();

        private static List<Change> Changes(OpWeaveGraph graph, RegistrySnapshot snapshot)
        {
            var exported = GraphJsonConverter.Export(graph, GraphLiveValidation.BaseDocument());
            if (!exported.Ok)
            {
                // Nothing says which names the graph uses, so all of them stay.
                return new List<Change>();
            }
            var children = ChildPorts.Resolve(exported.Value!, snapshot);
            // The export writes the nodes in this order. Their ids cannot tell them
            // apart: a node a person just duplicated has the id of its source.
            return graph.GetNodes()
                .Where(node => GraphJsonConverter.NodeIdOf(node) is not null)
                .Zip(exported.Value!.Nodes, (node, model) => (node, model))
                .Where(pair => pair.node is OperationNode)
                .Select(pair => new Change(
                    (OperationNode)pair.node,
                    children.TryGetValue(pair.model, out var child) ? child : null,
                    exported.Value!,
                    live: true))
                .Where(change => change.IsNeeded)
                .ToList();
        }

        // What one node stores after the refresh.
        private sealed class Change
        {
            private readonly ChildPorts? _child;
            private readonly List<string> _inputs;
            private readonly List<string> _controlOutputs;
            private readonly List<string> _outputs;

            internal Change(OperationNode node, ChildPorts? child, WorkflowDocument document, bool live)
            {
                Node = node;
                _child = child;
                (_inputs, _controlOutputs, _outputs) = OperationPort.NamesFor(
                    node,
                    child?.Descriptor ??
                        GraphToolkitRegistry.FindOperation(node.operationId, node.version),
                    document,
                    live);
            }

            internal OperationNode Node { get; }

            // The same names can still have another type, default or mark.
            internal bool IsNeeded =>
                !_inputs.SequenceEqual(Node.inputNames) ||
                !_controlOutputs.SequenceEqual(Node.controlOutputNames) ||
                !_outputs.SequenceEqual(Node.outputNames) ||
                !OperationPort.AreShown(Node, OperationPort.Of(Node, _child));

            internal void Store()
            {
                Node.inputNames = _inputs;
                Node.controlOutputNames = _controlOutputs;
                Node.outputNames = _outputs;
                Node.childPorts = _child;
            }
        }
    }
}
