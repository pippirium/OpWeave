#nullable enable

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.UnityAdapter;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The outcome of <see cref="DocumentValidation.Compile"/>: the
    /// flattened diagnostics plus the pipeline material an action consumes
    /// — the document, the snapshot the compile ran against and the §D
    /// report itself. <see cref="EnvironmentUnavailable"/> and
    /// <see cref="RegistryUnavailable"/> mark the two "keep last verdicts"
    /// situations where no fresh compile ran at all.
    /// </summary>
    internal sealed class DocumentCompileOutcome
    {
        /// <summary>The flattened diagnostics of the attempt.</summary>
        internal readonly List<Diagnostic> Diagnostics =
            new List<Diagnostic>();

        /// <summary>The document the compile validated; null when the production itself failed.</summary>
        internal WorkflowDocument? Document;

        /// <summary>The §C3 snapshot the compile ran against; null when none is published.</summary>
        internal RegistrySnapshot? Snapshot;

        /// <summary>The §D report; null when the compile never reached the compiler.</summary>
        internal ValidationReport? Report;

        /// <summary>No runner host/policy environment exists in this domain.</summary>
        internal bool EnvironmentUnavailable;

        /// <summary>The §C3 publication has not produced a snapshot yet.</summary>
        internal bool RegistryUnavailable;
    }

    /// <summary>
    /// The presentation-neutral document → policy-environment → §D
    /// compile pipeline of SPEC §H8 items 1-2: a document surface's
    /// deferred validation pass and its Validate / Dry Run / Run actions
    /// all run the same compile. The document producer, the policy
    /// environment and the registry snapshot are injected so the seam
    /// never reaches into presentation state.
    /// </summary>
    internal static class DocumentValidation
    {
        private static readonly IReadOnlyDictionary<string, TypeRef> s_noPortTypes =
            new Dictionary<string, TypeRef>(StringComparer.Ordinal);

        /// <summary>
        /// Runs the §D validation pipeline over the document
        /// <paramref name="produceDocument"/> supplies:
        /// <paramref name="mode"/> picks the validation stage —
        /// <see cref="ValidationMode.Static"/> for Validate and the Run
        /// gate, <see cref="ValidationMode.DryRun"/> for the Dry Run
        /// action — and <paramref name="actor"/> the C4/D6 policy actor.
        /// The outcome keeps the document, snapshot and report so an
        /// action can consume the <see cref="ValidationReport.Plan"/> the
        /// flattened diagnostics alone cannot hand back.
        /// </summary>
        /// <param name="produceDocument">
        /// The surface's document production — the graph's §H7 export for
        /// the Graph Toolkit surface, the session's current document for
        /// a document-native surface. Its diagnostics flatten first so a
        /// production refusal reports like a validation failure.
        /// </param>
        /// <param name="policyEnvironment">
        /// The settings-derived policy environment; a null result means
        /// no runner host is installed in this domain.
        /// </param>
        /// <param name="snapshotSource">
        /// The §C3 publication's current snapshot; a null result means no
        /// snapshot has been published yet.
        /// </param>
        /// <exception cref="ArgumentNullException">A delegate argument is null.</exception>
        internal static DocumentCompileOutcome Compile(
            Func<Result<WorkflowDocument>> produceDocument,
            Func<Result<RunPolicyEnvironment>?> policyEnvironment,
            Func<RegistrySnapshot?> snapshotSource,
            ValidationMode mode,
            ActorKind actor)
        {
            if (produceDocument is null)
            {
                throw new ArgumentNullException(nameof(produceDocument));
            }
            if (policyEnvironment is null)
            {
                throw new ArgumentNullException(nameof(policyEnvironment));
            }
            if (snapshotSource is null)
            {
                throw new ArgumentNullException(nameof(snapshotSource));
            }
            var outcome = new DocumentCompileOutcome();
            var produced = produceDocument();
            outcome.Diagnostics.AddRange(produced.Diagnostics);
            if (!produced.Ok)
            {
                return outcome;
            }
            var environment = policyEnvironment();
            if (!environment.HasValue)
            {
                outcome.EnvironmentUnavailable = true;
                return outcome;
            }
            var envResult = environment.Value;
            outcome.Diagnostics.AddRange(envResult.Diagnostics);
            if (!envResult.Ok)
            {
                return outcome;
            }
            var snapshot = snapshotSource();
            if (snapshot is null)
            {
                outcome.RegistryUnavailable = true;
                return outcome;
            }
            var bound = envResult.Value!;
            var document = produced.Value!;
            outcome.Document = document;
            outcome.Snapshot = snapshot;
            var declared = DeclaredInputTypes(document, snapshot);
            var refs = new RefResolver();
            var compiler = UnityWorkflowCompiler.Create(
                snapshot,
                (nodeId, parameters) => new UnityStaticContext(
                    nodeId,
                    parameters,
                    declared.TryGetValue(nodeId, out var types)
                        ? types
                        : s_noPortTypes,
                    snapshot.Types,
                    refs),
                new UnityTypeProbe(),
                UnityPlanProvenance.Capture(bound.IntegrityLevel, TypeProviders()),
                policyFor: bound.PolicyFor,
                allowedPaths: bound.AllowedPaths);
            outcome.Report = compiler.Validate(
                new ValidationRequest(document, null, mode, actor));
            outcome.Diagnostics.AddRange(outcome.Report.Errors);
            outcome.Diagnostics.AddRange(outcome.Report.Warnings);
            return outcome;
        }

        /// <summary>
        /// The per-node declared input-port Type IDs the
        /// <see cref="UnityStaticContext"/> factory closes over — the same
        /// map the Agent backend builds, so a document-level validation
        /// converts parameters identically to a run.
        /// </summary>
        internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, TypeRef>>
            DeclaredInputTypes(WorkflowDocument document, RegistrySnapshot snapshot)
        {
            var declared =
                new Dictionary<string, IReadOnlyDictionary<string, TypeRef>>(
                    StringComparer.Ordinal);
            var nodes = document.Nodes;
            for (var i = 0; i < nodes.Count; i++)
            {
                var types = new Dictionary<string, TypeRef>(StringComparer.Ordinal);
                var registered = snapshot.Find(nodes[i].Operation, nodes[i].Version);
                if (registered is not null)
                {
                    var inputs = registered.Descriptor.Inputs;
                    for (var p = 0; p < inputs.Count; p++)
                    {
                        var parsed = TypeRef.Parse(inputs[p].Type);
                        if (parsed.Ok)
                        {
                            types[inputs[p].Name] = parsed.Value!;
                        }
                    }
                }
                declared[nodes[i].Id] = types;
            }
            return declared;
        }

        /// <summary>
        /// The TypeProvider set of the last stage-4 build — the weak
        /// fingerprint bindings the §D7 planHash material needs; the
        /// standard pair is the same fallback the runner host's empty
        /// registry uses.
        /// </summary>
        internal static IReadOnlyList<TypeProviderCandidate> TypeProviders() =>
            RegistryBuildHost.Latest?.Providers ?? StandardTypeProviders();

        /// <summary>The standard Core + Unity TypeProvider pair.</summary>
        internal static IReadOnlyList<TypeProviderCandidate> StandardTypeProviders() =>
            new[]
            {
                new TypeProviderCandidate(
                    CoreTypeProvider.ProviderId, new CoreTypeProvider(),
                    OperationOrigin.Standard),
                new TypeProviderCandidate(
                    UnityTypeProvider.ProviderId, new UnityTypeProvider(),
                    OperationOrigin.Standard),
            };
    }
}
