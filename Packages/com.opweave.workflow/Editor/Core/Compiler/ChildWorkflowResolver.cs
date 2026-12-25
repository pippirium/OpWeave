#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using OpWeave.Core.Model;

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// Resolves <c>workflowPath</c> values to child workflows for one
    /// compilation (SPEC §D9 items 4, 5 and 8). A path is read and checked
    /// once; a new compilation needs a new resolver, which reads the files
    /// again and may reuse the last check of a text that did not change.
    /// </summary>
    /// <remarks>
    /// Diagnostics describe the child: the hint names the child file and the
    /// JsonPath inside it, and the location members stay empty for the caller
    /// to fill with the referencing node.
    /// </remarks>
    internal sealed class ChildWorkflowResolver
    {
        private readonly IChildWorkflowSource? _source;
        private readonly ITypeRegistry _types;
        private readonly Func<WorkflowDocument, ValidationContext> _validate;
        private readonly Dictionary<string, Result<ChildWorkflow>> _resolved =
            new Dictionary<string, Result<ChildWorkflow>>(StringComparer.Ordinal);
        private readonly IDictionary<string, (string Json, Result<ChildWorkflow> Child)> _lastChecks;

        /// <param name="source">The host's reader; null resolves no child.</param>
        /// <param name="types">The registry child input types must resolve in.</param>
        /// <param name="validate">
        /// Runs Resolve and D2–D5 on a child document with its execution inputs
        /// unknown.
        /// </param>
        /// <param name="lastChecks">
        /// The last checked text of each canonical path and its result. Resolvers
        /// with the same registry may share it; null checks every child again.
        /// </param>
        internal ChildWorkflowResolver(
            IChildWorkflowSource? source,
            ITypeRegistry types,
            Func<WorkflowDocument, ValidationContext> validate,
            IDictionary<string, (string Json, Result<ChildWorkflow> Child)>? lastChecks = null)
        {
            _source = source;
            _types = types;
            _validate = validate;
            _lastChecks = lastChecks ??
                new Dictionary<string, (string Json, Result<ChildWorkflow> Child)>(StringComparer.Ordinal);
        }

        /// <summary>
        /// The child at <paramref name="workflowPath"/>, with its warnings, or
        /// the errors that make it unusable.
        /// </summary>
        internal Result<ChildWorkflow> Resolve(string workflowPath)
        {
            if (!_resolved.TryGetValue(workflowPath, out var result))
            {
                result = Load(workflowPath);
                _resolved[workflowPath] = result;
            }
            return result;
        }

        private Result<ChildWorkflow> Load(string workflowPath)
        {
            if (workflowPath.IndexOf('\\') >= 0 ||
                workflowPath.Split('/').Any(segment => segment.Length == 0 || segment == ".."))
            {
                return Unresolved(
                    workflowPath,
                    "Use a '/'-separated path from the project root without empty or '..' segments.");
            }
            if (_source is null)
            {
                return Unresolved(workflowPath, "This host cannot read child workflows.");
            }
            var read = _source.Read(workflowPath);
            if (!read.Ok)
            {
                return Unresolved(
                    workflowPath, string.Join(" ", read.Diagnostics.Select(d => d.Message)));
            }

            // Another spelling of a file this compilation already resolved
            // shares that snapshot, even when the file changed in between.
            var (path, json) = read.Value!;
            if (!_resolved.TryGetValue(path, out var result))
            {
                if (!_lastChecks.TryGetValue(path, out var last) || last.Json != json)
                {
                    last = (json, Check(path, json));
                    _lastChecks[path] = last;
                }
                result = last.Child;
                _resolved[path] = result;
            }
            return result;
        }

        private Result<ChildWorkflow> Check(string path, string json)
        {
            var parsed = WorkflowSerializer.Read(json);
            var diagnostics = parsed.Diagnostics.Select(d => InChild(path, d)).ToList();
            if (!parsed.Ok)
            {
                return Result<ChildWorkflow>.Failure(diagnostics);
            }

            var document = parsed.Value!;
            var composition = CompositionErrors(document).Select(d => InChild(path, d)).ToList();
            if (composition.Count != 0)
            {
                return Result<ChildWorkflow>.Failure(diagnostics.Concat(composition));
            }

            var context = _validate(document);
            if (!context.HasErrors)
            {
                CheckInputTypes(context);
            }
            diagnostics.AddRange(context.Diagnostics.Select(d => InChild(path, d, context)));
            return context.HasErrors
                ? Result<ChildWorkflow>.Failure(diagnostics)
                : Result<ChildWorkflow>.Success(new ChildWorkflow(path, context), diagnostics);
        }

        // SPEC §D9 item 5. Every recursion passes through a core.subworkflow
        // node, so refusing the node refuses direct and indirect recursion.
        private static IEnumerable<Diagnostic> CompositionErrors(WorkflowDocument document)
        {
            for (var i = 0; i < document.Nodes.Count; i++)
            {
                if (document.Nodes[i].Operation == SubworkflowBoundary.OperationId)
                {
                    yield return ErrorCodes.Create(
                        ErrorCodes.OW_VAL_017,
                        "The child workflow contains a 'core.subworkflow' node; a child cannot reference another workflow.",
                        jsonPath: $"$.nodes[{i}].operation");
                }
            }
            for (var i = 0; i < document.Inputs.Count; i++)
            {
                if (document.Inputs[i].Id == SubworkflowBoundary.PathPort)
                {
                    yield return ErrorCodes.Create(
                        ErrorCodes.OW_VAL_017,
                        "The child workflow declares an input named 'workflowPath', which is the fixed input of 'core.subworkflow'.",
                        jsonPath: $"$.inputs[{i}].id",
                        hint: "Rename the child workflow input.");
                }
            }
        }

        // D4 checks a declared input type only where the input is bound, but
        // every child input becomes a port of the parent's node.
        private void CheckInputTypes(ValidationContext context)
        {
            var inputs = context.Document.Inputs;
            for (var i = 0; i < inputs.Count; i++)
            {
                var type = TypeRef.Parse(inputs[i].Type);
                var diagnostics = type.Ok ? _types.Resolve(type.Value!).Diagnostics : type.Diagnostics;
                foreach (var diagnostic in diagnostics)
                {
                    context.Report(diagnostic with { JsonPath = $"$.inputs[{i}].type" });
                }
            }
        }

        private static Result<ChildWorkflow> Unresolved(string workflowPath, string hint) =>
            Result<ChildWorkflow>.Failure(ErrorCodes.Create(
                ErrorCodes.OW_VAL_016,
                $"The child workflow '{workflowPath}' does not exist, cannot be read, or does not resolve inside the project.",
                hint: hint));

        /// <summary>
        /// <paramref name="diagnostic"/>, which locates a finding in the child at
        /// <paramref name="path"/>, with that location moved into the hint.
        /// </summary>
        internal static Diagnostic InChild(
            string path, Diagnostic diagnostic, ValidationContext? child = null)
        {
            var node = child?.NodeOrder(diagnostic.NodeId) ?? -1;
            var location = diagnostic.JsonPath ?? (node < 0 ? "$" : $"$.nodes[{node}]");
            if (diagnostic.JsonPath is null && diagnostic.Port is not null)
            {
                location += $", port '{diagnostic.Port}'";
            }
            var hint = $"In child workflow '{path}' at {location}.";
            return diagnostic with
            {
                NodeId = null,
                Port = null,
                JsonPath = null,
                Hint = diagnostic.Hint is null ? hint : hint + " " + diagnostic.Hint,
            };
        }
    }
}
