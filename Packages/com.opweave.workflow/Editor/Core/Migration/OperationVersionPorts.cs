#nullable enable

using System;
using System.Collections.Generic;
using OpWeave.Core.Operations;

namespace OpWeave.Core.Migration
{
    /// <summary>
    /// The port names one registered Operation version declares, projected per
    /// <see cref="OperationPortKind"/> for the migration framework. When an
    /// <see cref="IOperationMigrationCatalog"/> supplies them, the framework
    /// rejects a rename whose <see cref="OperationPortRename.From"/> names a
    /// port the migration-source version never declared — the SPEC §A7
    /// "contradictory declaration" case (OW-WF-007).
    /// </summary>
    internal sealed record OperationVersionPorts(
        IReadOnlyList<string> Inputs,
        IReadOnlyList<string> Outputs,
        IReadOnlyList<string> Controls)
    {
        private readonly IReadOnlyList<string> _inputs = CheckList(Inputs, nameof(Inputs));
        private readonly IReadOnlyList<string> _outputs = CheckList(Outputs, nameof(Outputs));
        private readonly IReadOnlyList<string> _controls = CheckList(Controls, nameof(Controls));

        /// <summary>The declared input port names of this version; never null.</summary>
        public IReadOnlyList<string> Inputs
        {
            get => _inputs;
            init => _inputs = CheckList(value, nameof(Inputs));
        }

        /// <summary>The declared output port names of this version; never null.</summary>
        public IReadOnlyList<string> Outputs
        {
            get => _outputs;
            init => _outputs = CheckList(value, nameof(Outputs));
        }

        /// <summary>The declared control output port names of this version; never null.</summary>
        public IReadOnlyList<string> Controls
        {
            get => _controls;
            init => _controls = CheckList(value, nameof(Controls));
        }

        /// <summary>Whether <paramref name="name"/> is a declared port of <paramref name="kind"/>.</summary>
        internal bool Contains(OperationPortKind kind, string name)
        {
            var names = kind switch
            {
                OperationPortKind.Input => _inputs,
                OperationPortKind.Output => _outputs,
                OperationPortKind.Control => _controls,
                _ => null,
            };
            if (names is null)
            {
                return false;
            }
            for (var i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>The port names <paramref name="descriptor"/> declares.</summary>
        internal static OperationVersionPorts FromDescriptor(OperationDescriptor descriptor)
        {
            if (descriptor is null)
            {
                throw new ArgumentNullException(nameof(descriptor));
            }
            return new OperationVersionPorts(
                PortNames(descriptor.Inputs),
                PortNames(descriptor.Outputs),
                descriptor.ControlOutputs);
        }

        private static IReadOnlyList<string> PortNames(IReadOnlyList<PortDescriptor> ports)
        {
            var names = new List<string>(ports.Count);
            for (var i = 0; i < ports.Count; i++)
            {
                names.Add(ports[i].Name);
            }
            return names;
        }

        private static IReadOnlyList<string> CheckList(
            IReadOnlyList<string> values, string name)
        {
            var copy = ReadOnlyCollections.CopyList(values);
            for (var i = 0; i < copy.Count; i++)
            {
                if (copy[i] is null)
                {
                    throw new ArgumentException(
                        "Port name entries must not be null.", name);
                }
            }
            return copy;
        }
    }
}
