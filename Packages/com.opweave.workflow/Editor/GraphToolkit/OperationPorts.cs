#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.DocumentServices;
using Unity.GraphToolkit.Editor;

namespace OpWeave.GraphToolkit
{
    /// <summary>
    /// The ports one <see cref="OperationNode"/> shows: the effective
    /// Descriptor's, then every other name the node stores (SPEC §H6.2,
    /// §D9 item 13).
    /// </summary>
    /// <remarks>
    /// A port id is the document port name, because the ids are what existing
    /// graph assets store. The exceptions are the names the fixed control
    /// ports already occupy: Graph Toolkit accepts an id once per direction, so
    /// a data input <c>in</c>, a data output <c>next</c> and a control output
    /// other than <c>next</c> get an id with a prefix. The label always shows
    /// the document name.
    /// </remarks>
    internal readonly struct OperationPort
    {
        private const string DataPrefix = "data:";
        private const string ControlPrefix = "control:";

        // Graph Toolkit reserves the first for its node options and the second
        // for its sub ports, and throws on a port id that uses either.
        private const string OptionPrefix = "__option_";
        private const char SubPortSeparator = '.';

        private OperationPort(
            string id, string label, string? tooltip, PortDirection direction, bool isControl)
        {
            Id = id;
            Label = label;
            Tooltip = tooltip;
            Direction = direction;
            IsControl = isControl;
        }

        internal string Id { get; }

        internal string Label { get; }

        /// <summary>Null on a control port, which keeps the toolkit's own text.</summary>
        internal string? Tooltip { get; }

        internal PortDirection Direction { get; }

        internal bool IsControl { get; }

        // ── Port id and document name ───────────────────────────────────

        internal static string InputId(string name) =>
            name == OperationNode.ControlInputName ? DataPrefix + name : name;

        internal static string OutputId(string name) =>
            name == StartNode.NextOutputName ? DataPrefix + name : name;

        internal static string ControlOutputId(string name) =>
            name == StartNode.NextOutputName ? name : ControlPrefix + name;

        /// <summary>The document port name <paramref name="port"/> stands for.</summary>
        internal static string NameOf(IPort port) => NameOf(
            port.Name, port.Direction, port.DataType == typeof(OwControl));

        private static string NameOf(string id, PortDirection direction, bool isControl)
        {
            if (isControl)
            {
                return id.StartsWith(ControlPrefix, StringComparison.Ordinal)
                    ? id.Substring(ControlPrefix.Length)
                    : id;
            }
            var reserved = direction == PortDirection.Input
                ? OperationNode.ControlInputName
                : StartNode.NextOutputName;
            return id == DataPrefix + reserved ? reserved : id;
        }

        // ── The ports of a node ─────────────────────────────────────────

        /// <summary>
        /// The ports <paramref name="node"/> shows now, in order. This reads
        /// only the node and the Registry snapshot, never a file, and it works
        /// while there is no snapshot: the toolkit deletes the constant of a
        /// port that a load, an undo or a reload does not define.
        /// </summary>
        internal static List<OperationPort> Of(OperationNode node, ChildPorts? child)
        {
            var registered = GraphToolkitRegistry.FindOperation(node.operationId, node.version);
            var descriptor = child?.Descriptor ?? registered;
            var (inputs, controlOutputs, outputs) = node.HasStoredNames
                ? (node.inputNames, node.controlOutputNames, node.outputNames)
                : SavedNames(node);
            var undeclared = Undeclared(node, child, registered);

            var ports = new List<OperationPort>
            {
                new OperationPort(
                    OperationNode.ControlInputName, OperationNode.ControlInputName, null,
                    PortDirection.Input, isControl: true),
            };
            var inputIds = new HashSet<string>(StringComparer.Ordinal) { OperationNode.ControlInputName };
            var outputIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in Union(descriptor?.Inputs, inputs))
            {
                Add(ports, inputIds, InputId(input.Name), input, undeclared, PortDirection.Input, false);
            }
            foreach (var name in (descriptor?.ControlOutputs ?? Array.Empty<string>()).Union(controlOutputs))
            {
                var declared = descriptor?.ControlOutputs.Contains(name) ?? false;
                Add(ports, outputIds, ControlOutputId(name), (name, null),
                    declared ? null : undeclared, PortDirection.Output, true);
            }
            foreach (var output in Union(descriptor?.Outputs, outputs))
            {
                Add(ports, outputIds, OutputId(output.Name), output, undeclared, PortDirection.Output, false);
            }
            return ports;
        }

        /// <summary>Whether <paramref name="node"/> already shows exactly these ports.</summary>
        internal static bool AreShown(OperationNode node, List<OperationPort> ports)
        {
            // A wire without its port makes a graph view add a placeholder port
            // of another type. It is not one of ours.
            var shown = node.GetInputPorts().Concat(node.GetOutputPorts())
                .Where(p => p.DataType == typeof(OwValue) || p.DataType == typeof(OwControl))
                .ToList();
            return shown.Count == ports.Count && ports.Zip(shown, (port, actual) =>
                actual.Name == port.Id && actual.DisplayName == port.Label &&
                (port.Tooltip is null || actual.Tooltip == port.Tooltip)).All(same => same);
        }

        internal void AddTo(Node.IPortDefinitionContext context)
        {
            if (Direction == PortDirection.Input)
            {
                if (IsControl)
                {
                    context.AddInputPort<OwControl>(Id).WithDisplayName(Label).Build();
                    return;
                }
                context.AddInputPort<OwValue>(Id)
                    .WithDisplayName(Label)
                    .WithTooltip(Tooltip)
                    .WithConnectorUI(PortConnectorUI.Circle)
                    .Build();
                return;
            }
            if (IsControl)
            {
                context.AddOutputPort<OwControl>(Id).WithDisplayName(Label).Build();
                return;
            }
            context.AddOutputPort<OwValue>(Id)
                .WithDisplayName(Label)
                .WithTooltip(Tooltip)
                .Build();
        }

        private static void Add(
            List<OperationPort> ports,
            HashSet<string> ids,
            string id,
            (string Name, PortDescriptor? Declared) port,
            (string Label, string Tooltip)? undeclared,
            PortDirection direction,
            bool isControl)
        {
            // A name the toolkit cannot take gets no port. Its content stays in
            // the SG-17 carrier.
            if (port.Name.Length == 0 || id.IndexOf(SubPortSeparator) >= 0 ||
                (direction == PortDirection.Input &&
                    id.StartsWith(OptionPrefix, StringComparison.Ordinal)) ||
                NameOf(id, direction, isControl) != port.Name ||
                !ids.Add(id))
            {
                return;
            }
            var mark = port.Declared is null ? undeclared : null;
            ports.Add(new OperationPort(
                id,
                mark is null ? port.Name : port.Name + " (" + mark.Value.Label + ")",
                isControl ? null : port.Name + "\n" + (port.Declared is null
                    ? mark?.Tooltip ?? "The type is not known yet."
                    : TypeText(port.Declared, direction)),
                direction,
                isControl));
        }

        private static string TypeText(PortDescriptor port, PortDirection direction)
        {
            if (direction == PortDirection.Output)
            {
                return port.Type;
            }
            return port.Type + (port.Required ? ", required" : ", optional") +
                (port.Default is null ? "" : ", default " + port.Default.CanonicalText);
        }

        // What a name outside the Descriptor means. Null while that cannot be
        // said: before the first snapshot, and until a refresh has read the child.
        private static (string Label, string Tooltip)? Undeclared(
            OperationNode node, ChildPorts? child, OperationDescriptor? registered)
        {
            if (GraphToolkitRegistry.SnapshotSource() is null)
            {
                return null;
            }
            if (registered is null || node.operationId != SubworkflowBoundary.OperationId)
            {
                return ("not declared",
                    "The registered Operation has no port with this name. " +
                    "The content is kept until you remove it.");
            }
            if (child is null)
            {
                return null;
            }
            return child.ChildResolved
                ? ("not in child",
                    "The saved child workflow has no port with this name. " +
                    "The content is kept until you remove it.")
                : ("child not usable",
                    "The type is not known, because the child workflow cannot be used. " +
                    "The content is kept until you remove it.");
        }

        private static IEnumerable<(string Name, PortDescriptor? Declared)> Union(
            IReadOnlyList<PortDescriptor>? declared, List<string> names)
        {
            declared ??= Array.Empty<PortDescriptor>();
            return declared.Select(p => (p.Name, (PortDescriptor?)p))
                .Concat(names.Where(name => declared.All(p => p.Name != name))
                    .Select(name => (name, (PortDescriptor?)null)));
        }

        // ── The names a node stores ─────────────────────────────────────

        /// <summary>
        /// The names to store on <paramref name="node"/>: every declared one,
        /// then every other name in use. <paramref name="document"/> is what the
        /// node belongs to. <paramref name="live"/> says that the node is in a
        /// graph, so its ports can say what they hold.
        /// </summary>
        /// <remarks>
        /// Only <c>core.subworkflow</c> takes names from the document. Its ports
        /// depend on a file that anybody can change at any time. On another
        /// Operation an undeclared name is a mistake in the document, and the
        /// SG-17 carrier keeps its content (SPEC §0.6 SG-17).
        /// </remarks>
        internal static (List<string> Inputs, List<string> ControlOutputs, List<string> Outputs) NamesFor(
            OperationNode node, OperationDescriptor? descriptor, WorkflowDocument document, bool live)
        {
            var inputs = new List<string>();
            var controlOutputs = new List<string>();
            var outputs = new List<string>();
            if (node.operationId == SubworkflowBoundary.OperationId)
            {
                var id = node.nodeId;
                inputs.AddRange(document.Nodes.Where(n => n.Id == id).SelectMany(n => n.Parameters.Keys));
                inputs.AddRange(document.DataEdges.Where(e => e.To?.Node == id).Select(e => e.To.Port));
                inputs.AddRange(document.InputBindings.Where(b => b.To?.Node == id).Select(b => b.To.Port));
                controlOutputs.AddRange(document.ControlEdges.Where(e => e.From == id).Select(e => e.FromPort));
                outputs.AddRange(document.DataEdges.Where(e => e.From?.Node == id).Select(e => e.From.Port));
                outputs.AddRange(document.Outputs.Where(o => o.From?.Node == id).Select(o => o.From.Port));
            }
            if (live)
            {
                // The export leaves out a wire whose other end is missing. The
                // port still knows it.
                foreach (var port in node.GetInputPorts().Concat(node.GetOutputPorts()).Where(IsInUse))
                {
                    var names = port.Direction == PortDirection.Input ? inputs
                        : port.DataType == typeof(OwControl) ? controlOutputs : outputs;
                    names.Add(NameOf(port));
                }
            }
            return (
                Ordered(descriptor?.Inputs.Select(p => p.Name), node.inputNames, inputs),
                Ordered(descriptor?.ControlOutputs, node.controlOutputNames, controlOutputs),
                Ordered(descriptor?.Outputs.Select(p => p.Name), node.outputNames, outputs));
        }

        private static bool IsInUse(IPort port) =>
            port.DataType == typeof(OwControl)
                ? port.IsConnected && port.Name != OperationNode.ControlInputName
                : port.DataType == typeof(OwValue) && (port.IsConnected || HoldsValue(port));

        internal static bool HoldsValue(IPort port) =>
            port.TryGetValue<OwValue>(out var value) && !string.IsNullOrEmpty(value?.json);

        // Names that stay in use keep their place, so a refresh does not shuffle the ports.
        private static List<string> Ordered(
            IEnumerable<string>? declared, List<string> stored, List<string> used) =>
            (declared ?? Enumerable.Empty<string>())
                .Concat(stored.Where(used.Contains))
                .Concat(used)
                .Where(name => name is not null)
                .Distinct(StringComparer.Ordinal)
                .ToList();

        // An asset saved before the names were stored, and a node nobody refreshed
        // yet, have no lists. The toolkit itself still holds their constants and
        // wires by port id when it asks for the ports, but has no public API for it.
        private static (List<string> Inputs, List<string> ControlOutputs, List<string> Outputs) SavedNames(
            OperationNode node)
        {
            var inputs = new List<string>();
            var controlOutputs = new List<string>();
            var outputs = new List<string>();
            var model = typeof(Node).GetField(
                "m_Implementation", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(node);
            foreach (var constant in Items(model, "InputConstantsById"))
            {
                if (Read(constant, "Key") is string id &&
                    Read(Read(constant, "Value"), "ObjectValue") is OwValue value &&
                    !string.IsNullOrEmpty(value.json))
                {
                    inputs.Add(NameOf(id, PortDirection.Input, isControl: false));
                }
            }
            var guid = Read(model, "Guid");
            foreach (var wire in Items(Read(model, "GraphModel"), "WireModels"))
            {
                if (Equals(Read(wire, "ToNodeGuid"), guid) && Read(wire, "ToPortId") is string to &&
                    to != OperationNode.ControlInputName)
                {
                    inputs.Add(NameOf(to, PortDirection.Input, isControl: false));
                }
                if (Equals(Read(wire, "FromNodeGuid"), guid) && Read(wire, "FromPortId") is string from)
                {
                    var isControl = from == StartNode.NextOutputName ||
                        from.StartsWith(ControlPrefix, StringComparison.Ordinal);
                    (isControl ? controlOutputs : outputs)
                        .Add(NameOf(from, PortDirection.Output, isControl));
                }
            }
            return (inputs, controlOutputs, outputs);
        }

        private static IEnumerable<object> Items(object? source, string property) =>
            (Read(source, property) as IEnumerable)?.Cast<object?>().OfType<object>() ??
                Enumerable.Empty<object>();

        private static object? Read(object? source, string property) =>
            source?.GetType().GetProperty(
                property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(source);
    }
}
