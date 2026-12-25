#nullable enable

using System.Collections.Generic;
using System.Linq;
using OpWeave.Core.Operations;

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// The snapshot of one valid child workflow (SPEC §D9): one compilation
    /// reads the file once, and every node naming it shares this object.
    /// </summary>
    internal sealed class ChildWorkflow
    {
        internal ChildWorkflow(string path, ValidationContext context)
        {
            Path = path;
            Context = context;

            var document = context.Document;
            var defaults = ResolvedWorkflow.EffectiveInputs(
                context.ResolvedWorkflow!.ToToken(), null);
            Inputs = ReadOnlyCollections.CopyList(document.Inputs
                .Select(input => new PortDescriptor(
                    input.Id,
                    input.Type,
                    input.Required,
                    defaults.TryGetValue(input.Id, out var value) ? JsonValue.From(value) : null,
                    input.Description ?? string.Empty,
                    Constraints: null))
                .ToList());
            Outputs = ReadOnlyCollections.CopyList(document.Outputs
                .Select(output => new PortDescriptor(
                    output.Id,
                    context.OutputTypes![output.From.Node][output.From.Port].ToString(),
                    Required: false,
                    Default: null,
                    output.Description ?? string.Empty,
                    Constraints: null))
                .ToList());
        }

        /// <summary>The canonical path the file was read from.</summary>
        internal string Path { get; }

        /// <summary>
        /// The child's own D2–D5 result: document, execution order, suppliers,
        /// output types and resolved parameters. Nothing changes it after the
        /// child is resolved.
        /// </summary>
        internal ValidationContext Context { get; }

        /// <summary>The declared inputs as ports, with codec-normalized defaults.</summary>
        internal IReadOnlyList<PortDescriptor> Inputs { get; }

        /// <summary>
        /// The declared outputs as ports, typed by what the source port actually
        /// yields after <see cref="OperationDescriptor.OutputRefinement"/>.
        /// </summary>
        internal IReadOnlyList<PortDescriptor> Outputs { get; }
    }
}
