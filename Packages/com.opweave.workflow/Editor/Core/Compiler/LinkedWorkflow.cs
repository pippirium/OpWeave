#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using OpWeave.Core.Model;

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// A valid parent with the steps of its children in place of its
    /// <c>core.subworkflow</c> nodes (SPEC §D9 items 6 and 7). The result is an
    /// ordinary flat document, so the checks and the Build Plan stage treat it
    /// exactly like the same steps written into the parent by hand.
    /// </summary>
    internal sealed class LinkedWorkflow
    {
        // Node is the authored node. Reference and Child are the core.subworkflow
        // node and its child for a child's step, null for the parent's own.
        private sealed record Step(string Id, NodeModel Node, NodeModel? Reference, ChildWorkflow? Child);

        private readonly ValidationContext _parent;
        private readonly Dictionary<string, Step> _steps;

        private LinkedWorkflow(
            ValidationContext parent, IReadOnlyList<Step> steps, ValidationContext context)
        {
            _parent = parent;
            _steps = steps.ToDictionary(step => step.Id, StringComparer.Ordinal);
            Context = context;
            SourceMap = steps
                .Select((step, index) => (step, index))
                .Where(item => item.step.Child is not null)
                .Select(item => new PlanSourceMapEntry(
                    item.index, item.step.Child!.Path + "#" + item.step.Node.Id))
                .ToList();
        }

        /// <summary>
        /// The validation of the linked document. Its node ids are the runtime
        /// step ids, <c>&lt;subworkflowNodeId&gt;/&lt;childNodeId&gt;</c> for a child's step.
        /// </summary>
        internal ValidationContext Context { get; }

        /// <summary>The authored parent's hash; the linked document is never stored.</summary>
        internal string WorkflowHash => _parent.Document.Canonical.WorkflowHash;

        /// <summary>The child file and node each child step came from (SPEC §D9 item 10).</summary>
        internal IReadOnlyList<PlanSourceMapEntry> SourceMap { get; }

        /// <summary>
        /// Links <paramref name="parent"/>, which must have passed D2–D5 with
        /// every child resolved.
        /// </summary>
        internal static LinkedWorkflow Create(ValidationContext parent)
        {
            var steps = new List<Step>();
            foreach (var node in parent.ExecutionOrder!)
            {
                if (!parent.Subworkflows.TryGetValue(node, out var boundary))
                {
                    steps.Add(new Step(node.Id, node, null, null));
                    continue;
                }
                steps.AddRange(boundary.Child!.Context.ExecutionOrder!
                    .Where(leaf => leaf.Operation != V1ControlFlowRules.StartOperationId)
                    .Select(leaf => new Step(StepId(node.Id, leaf.Id), leaf, node, boundary.Child)));
            }

            var nodes = new List<NodeData>();
            var dataEdges = new List<DataEdge>();
            var inputBindings = new List<InputBinding>();
            var childDefaults = new HashSet<PortRef>();
            var valueless = new HashSet<PortRef>();
            foreach (var step in steps)
            {
                var parameters = new Dictionary<string, JToken>(StringComparer.Ordinal);
                var authored = step.Child?.Context ?? parent;
                foreach (var pair in authored.PortSuppliers![step.Node.Id])
                {
                    var target = new PortRef(step.Id, pair.Key);
                    var supplier = pair.Value;
                    if (step.Child is not null)
                    {
                        if (supplier is PortSupplier.Edge inner)
                        {
                            dataEdges.Add(new DataEdge(
                                new PortRef(StepId(step.Reference!.Id, inner.Node), inner.Port), target));
                            continue;
                        }
                        if (supplier is PortSupplier.Input childInput)
                        {
                            // SPEC §D9 item 7: whatever the parent gave the child
                            // input, a default or nothing included, is what the port
                            // gets. The port's own Descriptor default never applies.
                            supplier = parent.PortSuppliers![step.Reference!.Id][childInput.InputId];
                            if (supplier is PortSupplier.Default @default)
                            {
                                parameters.Add(pair.Key, @default.Value.ToToken());
                                childDefaults.Add(target);
                            }
                            else if (supplier is PortSupplier.Absent)
                            {
                                valueless.Add(target);
                            }
                        }
                    }
                    switch (supplier)
                    {
                        case PortSupplier.Edge edge:
                            dataEdges.Add(new DataEdge(
                                Source(parent, new PortRef(edge.Node, edge.Port)), target));
                            break;
                        case PortSupplier.Input input:
                            inputBindings.Add(new InputBinding(input.InputId, target));
                            break;
                        case PortSupplier.Parameter parameter:
                            parameters.Add(pair.Key, parameter.Value.ToToken());
                            break;
                    }
                }
                nodes.Add(new NodeData
                {
                    Id = step.Id,
                    Operation = step.Node.Operation,
                    Version = step.Node.Version,
                    Parameters = parameters,
                    Label = step.Node.Label,
                    Policy = step.Node.Policy,
                });
            }

            var document = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = parent.Document.SchemaVersion,
                Id = parent.Document.Id,
                Inputs = parent.Document.Inputs.ToList(),
                Outputs = parent.Document.Outputs
                    .Select(output => output with { From = Source(parent, output.From) })
                    .ToList(),
                Nodes = nodes,
                ControlEdges = steps
                    .Zip(steps.Skip(1), (from, to) => new ControlEdge(from.Id, to.Id))
                    .ToList(),
                DataEdges = dataEdges,
                InputBindings = inputBindings,
            }).Value!;
            return new LinkedWorkflow(
                parent,
                steps,
                new ValidationContext(parent.Request with { Document = document })
                {
                    ChildDefaultPorts = childDefaults,
                    ValuelessPorts = valueless,
                });
        }

        /// <summary>
        /// Adds the findings about the linked document to the parent's, located
        /// in the authored files. The checks before linking already reported some
        /// of them.
        /// </summary>
        internal void ReportToParent()
        {
            foreach (var diagnostic in Context.Diagnostics.Select(ToAuthored))
            {
                if (!_parent.Diagnostics.Contains(diagnostic))
                {
                    _parent.Report(diagnostic);
                }
            }
        }

        private Diagnostic ToAuthored(Diagnostic diagnostic)
        {
            if (diagnostic.Code == ErrorCodes.OW_VAL_010)
            {
                return diagnostic with
                {
                    Hint = "The count includes the steps of the referenced child workflows. " +
                        diagnostic.Hint,
                };
            }
            if (diagnostic.NodeId is null || !_steps.TryGetValue(diagnostic.NodeId, out var step))
            {
                return diagnostic;
            }

            var linkedNode = $"$.nodes[{Context.NodeOrder(step.Id)}]";
            var authored = step.Child?.Context ?? _parent;
            var path = diagnostic.JsonPath;
            if (path is not null && path.StartsWith(linkedNode, StringComparison.Ordinal))
            {
                path = $"$.nodes[{authored.NodeOrder(step.Node.Id)}]" +
                    path.Substring(linkedNode.Length);
            }
            else if (path is not null && diagnostic.Port is not null &&
                (path.StartsWith("$.dataEdges[", StringComparison.Ordinal) ||
                    path.StartsWith("$.inputBindings[", StringComparison.Ordinal)))
            {
                path = SupplierPath(authored, step.Node.Id, diagnostic.Port);
            }
            diagnostic = diagnostic with { NodeId = step.Node.Id, JsonPath = path };
            return step.Child is null ? diagnostic : ToReference(diagnostic, step);
        }

        // A finding about a port the child fills from one of its inputs belongs to
        // what the parent gave that input; any other belongs to the child file.
        private Diagnostic ToReference(Diagnostic diagnostic, Step step)
        {
            var child = step.Child!;
            var reference = step.Reference!;
            var document = child.Context.Document;
            var port = new PortRef(step.Node.Id, diagnostic.Port ?? string.Empty);
            var binding = document.InputBindings.FirstOrDefault(candidate => candidate.To == port);
            if (binding is not null)
            {
                if (_parent.PortSuppliers![reference.Id][binding.FromInput] is not PortSupplier.Default)
                {
                    diagnostic = diagnostic with
                    {
                        JsonPath = SupplierPath(child.Context, port.Node, port.Port),
                    };
                    return ChildWorkflowResolver.InChild(child.Path, diagnostic) with
                    {
                        NodeId = reference.Id,
                        Port = binding.FromInput,
                        JsonPath = SupplierPath(_parent, reference.Id, binding.FromInput),
                    };
                }
                var index = document.Inputs.TakeWhile(input => input.Id != binding.FromInput).Count();
                diagnostic = diagnostic with { JsonPath = $"$.inputs[{index}].default" };
            }
            return SubworkflowBoundary.AtReference(
                ChildWorkflowResolver.InChild(child.Path, diagnostic, child.Context),
                reference, _parent.NodeOrder(reference.Id));
        }

        // Where an authored document supplies a port, or the node when it does not.
        private static string SupplierPath(ValidationContext authored, string nodeId, string port)
        {
            var target = new PortRef(nodeId, port);
            var document = authored.Document;
            for (var i = 0; i < document.DataEdges.Count; i++)
            {
                if (document.DataEdges[i].To == target)
                {
                    return $"$.dataEdges[{i}]";
                }
            }
            for (var i = 0; i < document.InputBindings.Count; i++)
            {
                if (document.InputBindings[i].To == target)
                {
                    return $"$.inputBindings[{i}]";
                }
            }
            var node = authored.NodeOrder(nodeId);
            return document.Nodes[node].Parameters.ContainsKey(port)
                ? StructuralValidationPhase.MemberPath($"$.nodes[{node}].parameters", port)
                : $"$.nodes[{node}]";
        }

        // The step port that produces what the parent reads from.
        private static PortRef Source(ValidationContext parent, PortRef from)
        {
            var node = parent.Document.Nodes[parent.NodeOrder(from.Node)];
            if (!parent.Subworkflows.TryGetValue(node, out var boundary))
            {
                return from;
            }
            var output = boundary.Child!.Context.Document.Outputs.First(o => o.Id == from.Port);
            return new PortRef(StepId(from.Node, output.From.Node), output.From.Port);
        }

        private static string StepId(string subworkflowNodeId, string childNodeId) =>
            subworkflowNodeId + "/" + childNodeId;
    }
}
