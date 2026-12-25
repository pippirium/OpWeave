#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// What one <c>core.subworkflow</c> node looks like from its parent (SPEC
    /// §D9 item 2): the fixed <c>workflowPath</c> input plus the ports of the
    /// child it names.
    /// </summary>
    internal sealed class SubworkflowBoundary
    {
        internal const string OperationId = "core.subworkflow";
        internal const string PathPort = "workflowPath";

        private SubworkflowBoundary(
            OperationDescriptor descriptor,
            ChildWorkflow? child,
            IReadOnlyList<Diagnostic> diagnostics)
        {
            Descriptor = descriptor;
            Child = child;
            Diagnostics = diagnostics;
        }

        /// <summary>
        /// The Descriptor the checks use for this node. It carries the child's
        /// ports, or only <c>workflowPath</c> while <see cref="Child"/> is null.
        /// Only validation sees it: the registered Descriptor stays unchanged.
        /// </summary>
        internal OperationDescriptor Descriptor { get; }

        /// <summary>
        /// The resolved child, or null when it could not be resolved. The
        /// node's other ports are then unknown rather than nonexistent.
        /// </summary>
        internal ChildWorkflow? Child { get; }

        /// <summary>
        /// The findings about the child, located at the node's
        /// <c>workflowPath</c>. Empty when <c>workflowPath</c> itself is
        /// missing or malformed; the ordinary parameter checks report that.
        /// </summary>
        internal IReadOnlyList<Diagnostic> Diagnostics { get; }

        /// <summary>
        /// The boundary of every <c>core.subworkflow</c> node of
        /// <paramref name="document"/> whose (id, version) is registered.
        /// </summary>
        internal static IReadOnlyDictionary<NodeModel, SubworkflowBoundary> ResolveAll(
            WorkflowDocument document,
            IOperationSource operations,
            ITypeRegistry types,
            ChildWorkflowResolver children)
        {
            var boundaries = new Dictionary<NodeModel, SubworkflowBoundary>();
            for (var i = 0; i < document.Nodes.Count; i++)
            {
                var node = document.Nodes[i];
                if (node.Operation == OperationId &&
                    operations.Find(node.Operation, node.Version) is { } registered)
                {
                    boundaries[node] = Resolve(node, i, registered, types, children);
                }
            }
            return boundaries;
        }

        private static SubworkflowBoundary Resolve(
            NodeModel node,
            int index,
            OperationDescriptor registered,
            ITypeRegistry types,
            ChildWorkflowResolver children)
        {
            var path = ConstantPath(node, registered, types);
            if (path is null)
            {
                return new SubworkflowBoundary(registered, null, Array.Empty<Diagnostic>());
            }

            var resolved = children.Resolve(path);
            var diagnostics = resolved.Diagnostics
                .Select(diagnostic => AtReference(diagnostic, node, index))
                .ToList();
            if (!resolved.Ok)
            {
                return new SubworkflowBoundary(registered, null, diagnostics);
            }

            var child = resolved.Value!;
            return new SubworkflowBoundary(
                registered with
                {
                    Inputs = registered.Inputs.Concat(child.Inputs).ToList(),
                    Outputs = child.Outputs,
                },
                child,
                diagnostics);
        }

        /// <summary>
        /// A finding inside the child, located at the <c>workflowPath</c> of the
        /// parent node <paramref name="node"/> that references it.
        /// </summary>
        internal static Diagnostic AtReference(Diagnostic diagnostic, NodeModel node, int index) =>
            diagnostic with
            {
                NodeId = node.Id,
                Port = PathPort,
                JsonPath = $"$.nodes[{index}].parameters.{PathPort}",
            };

        // The written workflowPath, or null when the ordinary checks refuse it.
        private static string? ConstantPath(
            NodeModel node, OperationDescriptor registered, ITypeRegistry types)
        {
            var port = registered.Inputs.First(input => input.Name == PathPort);
            return node.Parameters.TryGetValue(PathPort, out var value) &&
                ValueValidation.Validate(
                    types, TypeRef.Parse(port.Type).Value!, value, port.Constraints,
                    port.Nullable).Count == 0
                    ? (string?)value.ToToken()
                    : null;
        }
    }
}
