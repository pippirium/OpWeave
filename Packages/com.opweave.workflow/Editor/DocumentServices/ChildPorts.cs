#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.UnityAdapter;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The ports a graph editor shows on one <c>core.subworkflow</c> node (SPEC
    /// §D9 item 13), taken from the child file as it is saved now.
    /// </summary>
    /// <remarks>
    /// This says only which ports exist. The validation of the same document
    /// reports what is wrong with a child, and the editor keeps every port the
    /// document uses, whether <see cref="Descriptor"/> has it or not.
    /// </remarks>
    internal sealed class ChildPorts
    {
        private static readonly IReadOnlyDictionary<NodeModel, ChildPorts> s_none =
            new Dictionary<NodeModel, ChildPorts>();

        // The compiler remembers the children it checked. Their steps are judged by
        // the Registry and by the project settings, so it serves one state of both.
        private static RegistrySnapshot? s_snapshot;
        private static string? s_settings;
        private static WorkflowCompiler? s_compiler;

        private ChildPorts(OperationDescriptor descriptor, bool childResolved)
        {
            Descriptor = descriptor;
            ChildResolved = childResolved;
        }

        /// <summary>
        /// The registered Descriptor with the child's inputs after
        /// <c>workflowPath</c> and the child's outputs. It is the registered one
        /// unchanged while <see cref="ChildResolved"/> is false.
        /// </summary>
        internal OperationDescriptor Descriptor { get; }

        /// <summary>
        /// False when <c>workflowPath</c> names no valid child. The node's other
        /// ports are then unknown rather than nonexistent.
        /// </summary>
        internal bool ChildResolved { get; }

        /// <summary>
        /// The ports of every <c>core.subworkflow</c> node of
        /// <paramref name="document"/>. A node without an entry has the ports of
        /// its registered Descriptor: any other Operation, a version that is not
        /// registered, and every node while <paramref name="snapshot"/> is null.
        /// </summary>
        /// <remarks>
        /// Each call reads the child files, so call it when the ports may have
        /// changed and keep the result; never call it while drawing. A child is
        /// checked again only when its text, the project settings or the snapshot
        /// changed.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
        internal static IReadOnlyDictionary<NodeModel, ChildPorts> Resolve(
            WorkflowDocument document, RegistrySnapshot? snapshot)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (snapshot is null || !HasSubworkflow(document))
            {
                return s_none;
            }
            var settings = SettingsText();
            if (s_compiler is null || !ReferenceEquals(s_snapshot, snapshot) ||
                s_settings != settings)
            {
                s_compiler = UnityWorkflowCompiler.Create(
                    snapshot, new UnityTypeProbe(), new NoPlanProvenance());
                s_snapshot = snapshot;
                s_settings = settings;
            }
            var ports = new Dictionary<NodeModel, ChildPorts>();
            foreach (var pair in s_compiler.ResolveSubworkflows(document))
            {
                ports.Add(pair.Key, new ChildPorts(
                    pair.Value.Descriptor, pair.Value.Child is not null));
            }
            return ports;
        }

        // Null without a settings file, which means the defaults. A file nobody can
        // read allows as little as an empty one (OW-CFG-001).
        private static string? SettingsText()
        {
            try
            {
                return File.ReadAllText(OpWeaveSettingsLoader.DefaultFilePath);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception e) when (
                e is IOException or UnauthorizedAccessException or SecurityException)
            {
                return "";
            }
        }

        private static bool HasSubworkflow(WorkflowDocument document)
        {
            for (var i = 0; i < document.Nodes.Count; i++)
            {
                if (document.Nodes[i].Operation == SubworkflowBoundary.OperationId)
                {
                    return true;
                }
            }
            return false;
        }

        // Capturing the real provenance takes longer than resolving a small child,
        // and only a Plan needs it.
        private sealed class NoPlanProvenance : IPlanProvenance
        {
            public IntegrityLevel IntegrityLevel => throw NoPlan();

            public Result<PlanEnvironment> Environment => throw NoPlan();

            public Result<PlanTypeFingerprint> TypeFingerprintFor(TypeDefinition definition) =>
                throw NoPlan();

            public Result<PlanCodecIdentity> CodecIdentityFor(TypeDefinition definition) =>
                throw NoPlan();

            private static InvalidOperationException NoPlan() =>
                new InvalidOperationException("Port resolution builds no Plan.");
        }
    }
}
