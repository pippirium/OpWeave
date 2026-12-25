#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using UnityEngine;

namespace OpWeave.UnityAdapter
{
    /// <summary>
    /// The Unity-side construction of the production
    /// <see cref="WorkflowCompiler"/> (SPEC §D1): the same snapshot-backed
    /// pipeline the public Core constructor builds, with the D8 Dry Run
    /// environment seams bound to the adapter's real implementations —
    /// each step's <see cref="StepContext"/> built through
    /// <see cref="DryRunStepContextFactory"/> (the
    /// <see cref="UnityStepContext"/> CLR/Ref conversion surface a Run's
    /// Preflight sees), the §D8 item 3 Edit-Mode gate answered by
    /// <see cref="EditorStateProbe"/> and its main-thread gate answered
    /// by <see cref="MainThreadDispatcher"/> (Play Mode or a background
    /// thread → OW-RUN-001, no Preflight runs).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The seams cannot be parameters of the public Core constructor
    /// because the context factory's request type is Core-internal: only
    /// an assembly inside the Core internals boundary — the adapter — can
    /// bind them, which is exactly the SPEC §0.6 SG-06 split (Core hosts
    /// no Unity implementation). Production binds them through the
    /// Core-internal <c>DryRunEnvironment</c> the
    /// <see cref="OpWeaveAdapterBootstrap"/> installs once per domain: the
    /// public snapshot-backed <see cref="WorkflowCompiler"/> constructor
    /// picks the registered environment up itself, so a production Dry
    /// Run needs no internal seam. This factory stays internal for the
    /// remaining case that seam cannot serve — a test that must inject a
    /// double for one probe (the §D8 Play Mode / off-thread refusals)
    /// while every other argument forwards unchanged: the D6 type probe,
    /// the §D7 planHash provenance and the D6 policy inputs the public
    /// constructor documents.
    /// </para>
    /// </remarks>
    internal static class UnityWorkflowCompiler
    {
        /// <summary>
        /// Builds the snapshot-backed production compiler with the D8
        /// seams bound and a <see cref="UnityStaticContext"/> for the D3 and
        /// D6 static checks. <paramref name="editorState"/> defaults to the
        /// live <see cref="EditorStateProbe"/>; a test injects its double
        /// through the same seam. <paramref name="childWorkflows"/> reads the
        /// children of <c>core.subworkflow</c> nodes (SPEC §D9) and defaults to
        /// the saved files of the open project, so no caller can leave it out
        /// and refuse a workflow another caller accepts.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="snapshot"/> is null; the remaining required
        /// arguments throw in the Core constructor.
        /// </exception>
        internal static WorkflowCompiler Create(
            RegistrySnapshot snapshot,
            IStaticTypeProbe typeProbe,
            IPlanProvenance provenance,
            IEditorState? editorState = null,
            IReadOnlyList<RegistryChange>? changes = null,
            Func<ActorKind, IPermissionPolicy>? policyFor = null,
            IReadOnlyList<string>? allowedPaths = null,
            IChildWorkflowSource? childWorkflows = null)
        {
            if (snapshot is null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }
            var refs = new RefResolver();
            return new WorkflowCompiler(
                snapshot,
                (nodeId, parameters, descriptor) => new UnityStaticContext(
                    nodeId, parameters, DeclaredTypes(descriptor), snapshot.Types, refs),
                typeProbe,
                provenance,
                new DryRunStepContextFactory(snapshot.Types).Create,
                editorState ?? new EditorStateProbe(),
                static () => MainThreadDispatcher.IsMainThread,
                changes,
                policyFor,
                allowedPaths,
                childWorkflows ?? new ProjectChildWorkflows(
                    Path.GetFullPath(Path.Combine(Application.dataPath, ".."))));
        }

        // The declared Type ID of each input port. They come from the Descriptor
        // and never from the node id: a child workflow may use the id of an
        // unrelated node of its parent (SPEC §D9).
        private static IReadOnlyDictionary<string, TypeRef> DeclaredTypes(
            OperationDescriptor descriptor)
        {
            var types = new Dictionary<string, TypeRef>(StringComparer.Ordinal);
            foreach (var port in descriptor.Inputs)
            {
                var type = TypeRef.Parse(port.Type);
                if (type.Ok)
                {
                    types[port.Name] = type.Value!;
                }
            }
            return types;
        }
    }
}
