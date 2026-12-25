#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// The default <see cref="IWorkflowCompiler"/> (SPEC §D1). The pipeline keeps the
    /// explicit SPEC §N.5.5 item 4 stage boundary — Resolve → Expand → Validate →
    /// Build Plan — where the Validate stage runs the phases in the SPEC §D1
    /// item 1 order D2 → D3 → D4 → D5 → D6, with D8 appended only for a
    /// <see cref="ValidationMode.DryRun"/> request. Expand links the children of
    /// <c>core.subworkflow</c> nodes into their parent (SPEC §D9) and does
    /// nothing to a workflow without one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The §D1 pipeline semantics: errors from the D2 phase stop the
    /// pipeline, Error diagnostics from later phases exclude only the node
    /// they name while remaining nodes stay checked, and the report holds at
    /// most <see cref="MaxDiagnostics"/> diagnostics ordered by node document
    /// order then code with <see cref="ValidationReport.Truncated"/> set
    /// beyond that. A <see cref="ValidationMode.DryRun"/> request appends the
    /// D8 preflight and carries its <see cref="ValidationReport.PlannedChanges"/>
    /// with <see cref="ValidationReport.Guarantee"/> <c>"none"</c> (SPEC §D8).
    /// </para>
    /// </remarks>
    public sealed class WorkflowCompiler : IWorkflowCompiler
    {
        /// <summary>Maximum diagnostics a report carries (SPEC §D1 item 3).</summary>
        internal const int MaxDiagnostics = 100;

        private readonly IReadOnlyList<IValidationPhase> _phases;
        private readonly IValidationPhase? _dryRunPhase;
        private readonly IOperationSource? _operations;
        private readonly ITypeRegistry? _types;
        private readonly RegistrySnapshot? _snapshot;
        private readonly IPlanProvenance? _provenance;
        private readonly IChildWorkflowSource? _childWorkflows;

        // Only ResolveSubworkflows(document) uses it. The checks hold for this
        // compiler's registry alone.
        private readonly Dictionary<string, (string Json, Result<ChildWorkflow> Child)> _lastChildChecks =
            new Dictionary<string, (string Json, Result<ChildWorkflow> Child)>(StringComparer.Ordinal);

        /// <summary>
        /// The snapshot-free pipeline: real D2 and D5, pending D3–D4, D6 and D8
        /// slots, and a Resolve stage with no operation source or type registry,
        /// so it converts nothing — and without a registry snapshot the D6
        /// phase has no descriptors to evaluate either. Production callers use
        /// the snapshot-backed overload below.
        /// </summary>
        public WorkflowCompiler()
            : this(
                DefaultPhases(new PendingValidationPhase(ValidationPhaseKind.D3)),
                new PendingValidationPhase(ValidationPhaseKind.D8))
        {
        }

        /// <summary>
        /// The RegistrySnapshot-backed production pipeline (SPEC §C3, §D3): the
        /// snapshot supplies the Resolve stage's (id, version) → Descriptor
        /// lookup (<see cref="IOperationSource"/>) and its type registry, so
        /// Resolve produces the <see cref="ResolvedWorkflow"/> for real
        /// compiler calls, and it backs the D3 phase's operation and parameter
        /// checks and the D4 phase's type and supplier checks.
        /// </summary>
        /// <param name="snapshot">The currently published Registry snapshot.</param>
        /// <param name="staticContextFactory">
        /// Builds the read-only <see cref="StaticContext"/> handed to
        /// <see cref="IOperation.ValidateStatic"/> (SPEC §0.6 SG-06: Core hosts
        /// no context implementation; UnityAdapter supplies the production
        /// one). Required: no node can satisfy the SPEC §D3 static-check
        /// contract without it, so a snapshot-backed compiler that cannot run
        /// the check is rejected at construction rather than reporting a
        /// published diagnostic that would misname the cause.
        /// </param>
        /// <param name="typeProbe">
        /// The D6 phase's <c>type_exists</c> probe (SPEC §D6 item 4).
        /// Required, following the D3-STATIC-02 precedent: Core hosts no
        /// probe implementation (SPEC §0.6 SG-06 — the Unity type space
        /// cannot be observed without an adapter), so a snapshot-backed
        /// compiler that cannot run the check is rejected at construction
        /// rather than silently skipping the verdict.
        /// </param>
        /// <param name="provenance">
        /// The Build Plan stage's planHash material source (SPEC §D7 item 5,
        /// §0.6 SG-11): the six Unity environment identifiers and the weak
        /// per-Type/Codec fingerprint atoms of the used definitions, produced
        /// Unity-side by W2.2. Required on the same precedent as
        /// <paramref name="typeProbe"/>: a snapshot-backed compiler that
        /// cannot produce the mandated hash inputs is rejected at
        /// construction rather than emitting a planHash assembled from
        /// guessed or empty identifiers — and the configured
        /// <see cref="IntegrityLevel"/> it carries is an explicit Build Plan
        /// input: <see cref="IntegrityLevel.Full"/> answers OW-OP-011 with no
        /// weak fallback (SPEC §0.1 F-05).
        /// </param>
        /// <param name="changes">
        /// The latest registry diff (SPEC §C3 rule 7) used for the
        /// previous-definition-source hint on OW-OP-001; the persisted-diff
        /// producer lands with T-W2.2-04. Null means no hint data.
        /// </param>
        /// <param name="policyFor">
        /// The D6 phase's per-actor permission policy lookup (SPEC §D6 item 1);
        /// null selects the SPEC §C4/§H4 defaults until the real settings
        /// source lands (T-W3.4-01).
        /// </param>
        /// <param name="allowedPaths">
        /// The allowed path prefixes constant <c>path_writable</c> ports are
        /// checked against (SPEC §D6 item 2); null selects the §H4 default
        /// <c>["Assets/"]</c>.
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="snapshot"/>, <paramref name="staticContextFactory"/>,
        /// <paramref name="typeProbe"/> or <paramref name="provenance"/> is null.
        /// </exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="snapshot"/> carries an Operation entry without an
        /// implementation instance, so its static check cannot run.
        /// </exception>
        /// <remarks>
        /// The D8 Dry Run environment binds the seams the host registered
        /// through the Core-internal <c>DryRunEnvironment</c> point: inside
        /// the Unity Editor the adapter's <c>[InitializeOnLoad]</c>
        /// bootstrap has installed the real <c>UnityStepContext</c> factory
        /// and the §D8 item 3 Edit-Mode main-thread probes, so a production
        /// Dry Run through this public entry point runs Preflight and
        /// reports planned changes. A host that installed no environment —
        /// pure .NET or a skipped bootstrap — leaves the gate failing
        /// closed with OW-RUN-001.
        /// </remarks>
        public WorkflowCompiler(
            RegistrySnapshot snapshot,
            Func<string, IReadOnlyDictionary<string, InputValue>, StaticContext> staticContextFactory,
            IStaticTypeProbe typeProbe,
            IPlanProvenance provenance,
            IReadOnlyList<RegistryChange>? changes = null,
            Func<ActorKind, IPermissionPolicy>? policyFor = null,
            IReadOnlyList<string>? allowedPaths = null)
            : this(
                snapshot,
                staticContextFactory is null
                    ? null!
                    : (nodeId, parameters, _) => staticContextFactory(nodeId, parameters),
                typeProbe,
                provenance,
                DryRunEnvironment.ContextFactoryFor(snapshot?.Types),
                DryRunEnvironment.EditorState,
                DryRunEnvironment.IsMainThread,
                changes,
                policyFor,
                allowedPaths)
        {
        }

        /// <summary>
        /// The snapshot-backed production pipeline with the D8 Dry Run
        /// environment seams bound (SPEC §D8): the pipeline is identical to
        /// the public constructor's, except the D8 phase builds each step's
        /// <see cref="StepContext"/> through
        /// <paramref name="dryRunContextFactory"/> — the UnityAdapter's
        /// <c>UnityStepContext</c> for the Editor-driven Dry Run — and gates
        /// on <paramref name="dryRunEditorState"/> and
        /// <paramref name="dryRunIsMainThread"/> for the §D8 item 3
        /// Edit-Mode main-thread requirement (Play Mode, a background
        /// thread or an unbound probe → OW-RUN-001, no Preflight). They
        /// default to the Core-only configuration: the JSON-level step
        /// context the run loop also falls back to, and no environment
        /// probes — so the gate fails closed and refuses every Dry Run.
        /// <paramref name="staticContextFactory"/> also receives the node's
        /// Descriptor: the node ids it sees include those of child workflows and
        /// linked steps, which the caller's document does not contain.
        /// <paramref name="childWorkflows"/> reads the children of
        /// <c>core.subworkflow</c> nodes (SPEC §D9); without it every such
        /// node is OW-VAL-016.
        /// </summary>
        internal WorkflowCompiler(
            RegistrySnapshot snapshot,
            Func<string, IReadOnlyDictionary<string, InputValue>, OperationDescriptor, StaticContext> staticContextFactory,
            IStaticTypeProbe typeProbe,
            IPlanProvenance provenance,
            Func<DryRunStepRequest, StepContext>? dryRunContextFactory,
            IEditorState? dryRunEditorState,
            Func<bool>? dryRunIsMainThread,
            IReadOnlyList<RegistryChange>? changes = null,
            Func<ActorKind, IPermissionPolicy>? policyFor = null,
            IReadOnlyList<string>? allowedPaths = null,
            IChildWorkflowSource? childWorkflows = null)
            : this(
                DefaultPhases(
                    new OperationValidationPhase(
                        snapshot ?? throw new ArgumentNullException(nameof(snapshot)),
                        staticContextFactory ?? throw new ArgumentNullException(nameof(staticContextFactory)),
                        changes),
                    new DataBindingValidationPhase(snapshot, snapshot.Types),
                    new PermissionValidationPhase(
                        snapshot,
                        staticContextFactory,
                        policyFor ?? PermissionValidationPhase.DefaultPolicyFor,
                        typeProbe ?? throw new ArgumentNullException(nameof(typeProbe)),
                        allowedPaths ?? PermissionValidationPhase.DefaultAllowedPaths)),
                new DryRunValidationPhase(
                    snapshot, dryRunEditorState, dryRunContextFactory, dryRunIsMainThread,
                    allowedPaths),
                snapshot,
                snapshot.Types,
                snapshot,
                provenance ?? throw new ArgumentNullException(nameof(provenance)),
                childWorkflows)
        {
        }

        // Phase list in the order the pipeline runs them; the D2-stop and node
        // exclusion rules key on each phase's declared ValidationPhaseKind, so test
        // doubles can observe the ordering contract directly.
        internal WorkflowCompiler(
            IReadOnlyList<IValidationPhase> phases,
            IValidationPhase? dryRunPhase = null)
            : this(phases, dryRunPhase, null, null)
        {
        }

        internal WorkflowCompiler(
            IReadOnlyList<IValidationPhase> phases,
            IValidationPhase? dryRunPhase,
            IOperationSource? operations,
            ITypeRegistry? types)
            : this(phases, dryRunPhase, operations, types, null, null)
        {
        }

        internal WorkflowCompiler(
            IReadOnlyList<IValidationPhase> phases,
            IValidationPhase? dryRunPhase,
            IOperationSource? operations,
            ITypeRegistry? types,
            RegistrySnapshot? snapshot,
            IPlanProvenance? provenance,
            IChildWorkflowSource? childWorkflows = null)
        {
            if (phases is null)
            {
                throw new ArgumentNullException(nameof(phases));
            }
            foreach (var phase in phases)
            {
                if (phase is null)
                {
                    throw new ArgumentException(
                        "The phase list must not contain null entries.", nameof(phases));
                }
            }
            _phases = ReadOnlyCollections.CopyList(phases);
            _dryRunPhase = dryRunPhase;
            _operations = operations;
            _types = types;
            _snapshot = snapshot;
            _provenance = provenance;
            _childWorkflows = childWorkflows;
        }

        /// <summary>Runs the pipeline stages and returns the structured report (SPEC §D1).</summary>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="request"/> has a null document.</exception>
        public ValidationReport Validate(ValidationRequest request)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (request.Document is null)
            {
                throw new ArgumentException(
                    "ValidationRequest.Document must not be null.", nameof(request));
            }

            var context = new ValidationContext(request);
            ResolveSubworkflows(context);

            ResolveStage(context);
            CompiledPlan? plan = null;
            if (context.Subworkflows.Count == 0)
            {
                RunValidateStage(context);
                if (!context.HasErrors)
                {
                    plan = BuildPlanStage(context, linked: null);
                }
            }
            else
            {
                RunAuthoredChecks(context);
                if (!context.HasErrors)
                {
                    plan = CompileLinked(context);
                }
            }
            return BuildReport(context, plan);
        }

        // The Expand stage and everything after it for a subworkflow parent that
        // passed the authored checks. The linked document goes through the same
        // stages as any other, which also rechecks the values and types that only
        // meet once parent and child are joined (SPEC §D9 item 8). D2 is left
        // out: a linked step id is not an authored node id.
        private CompiledPlan? CompileLinked(ValidationContext parent)
        {
            var linked = LinkedWorkflow.Create(parent);
            var context = linked.Context;
            ResolveStage(context);
            RunValidateStage(context, except: ValidationPhaseKind.D2);
            var plan = context.HasErrors ? null : BuildPlanStage(context, linked);
            linked.ReportToParent();
            parent.PlannedChanges.AddRange(context.PlannedChanges);
            return plan;
        }

        private static IReadOnlyList<IValidationPhase> DefaultPhases(
            IValidationPhase d3Phase,
            IValidationPhase? d4Phase = null,
            IValidationPhase? d6Phase = null) =>
            new IValidationPhase[]
            {
                new StructuralValidationPhase(),
                d3Phase,
                d4Phase ?? new PendingValidationPhase(ValidationPhaseKind.D4),
                new GraphValidationPhase(),
                d6Phase ?? new PendingValidationPhase(ValidationPhaseKind.D6),
            };

        /// <summary>
        /// Only the child boundary step of <see cref="Validate"/>, for a surface
        /// that shows the ports of <paramref name="document"/> (SPEC §D9 item 13).
        /// Each call reads the saved children again. A child whose text did not
        /// change since the last call on this compiler is not checked again.
        /// </summary>
        internal IReadOnlyDictionary<NodeModel, SubworkflowBoundary> ResolveSubworkflows(
            WorkflowDocument document)
        {
            // The actor decides D6 only, which does not run on a child.
            var context = new ValidationContext(new ValidationRequest(
                document, null, ValidationMode.Static, ActorKind.Human));
            ResolveSubworkflows(context, _lastChildChecks);
            return context.Subworkflows;
        }

        // SPEC §D9 item 4: resolves every referenced child before the parent's own
        // stages run, because the child's ports type the parent's parameters.
        private void ResolveSubworkflows(
            ValidationContext context,
            IDictionary<string, (string Json, Result<ChildWorkflow> Child)>? lastChecks = null)
        {
            if (_operations is null || _types is null)
            {
                return;
            }
            context.Subworkflows = SubworkflowBoundary.ResolveAll(
                context.Document, _operations, _types,
                new ChildWorkflowResolver(
                    _childWorkflows, _types, child => ValidateChild(child, context.Actor),
                    lastChecks));
        }

        // SPEC §D9 item 8: a child is checked on its own with its execution
        // inputs unknown.
        private ValidationContext ValidateChild(WorkflowDocument child, ActorKind actor)
        {
            var context = new ValidationContext(
                new ValidationRequest(child, null, ValidationMode.Static, actor));
            ResolveStage(context);
            RunAuthoredChecks(context);
            return context;
        }

        // The D2-D5 rules SPEC §D9 item 8 applies to a parent and each child on
        // its own; D6 and D8 judge the linked whole.
        private void RunAuthoredChecks(ValidationContext context)
        {
            RunValidateStage(context, except: ValidationPhaseKind.D6);
            CheckOutputPorts(context);
        }

        // Resolve stage (SPEC §N.5.5 item 4, §D0.2): produces the codec-resolved
        // ResolvedWorkflow and resolved execution inputs used as the planHash
        // input, delivered by T-W1.6-06. Without an injected operation source and
        // type registry the stage converts nothing.
        private void ResolveStage(ValidationContext context) =>
            new ResolveStage(_operations, _types).Run(context);

        // Validate stage (SPEC §D1 item 1-2): the phases run in list order
        // D2 → D3 → D4 → D5 → D6; errors produced by the D2 phase stop the
        // pipeline, later phases keep running on the nodes not excluded by their
        // Error diagnostics, and the D8 preflight is appended only for Dry Run.
        // A document that skips D6 skips D8 with it.
        private void RunValidateStage(
            ValidationContext context, ValidationPhaseKind? except = null)
        {
            foreach (var phase in _phases)
            {
                if (phase.Kind == except)
                {
                    continue;
                }
                var errorsBefore = context.ErrorCount;
                phase.Run(context);
                if (phase.Kind == ValidationPhaseKind.D2 && context.ErrorCount > errorsBefore)
                {
                    return;
                }
            }
            if (except != ValidationPhaseKind.D6 && context.Mode == ValidationMode.DryRun)
            {
                _dryRunPhase?.Run(context);
            }
        }

        // The Build Plan stage reports a workflow output naming an unknown port,
        // but neither a child nor an authored parent reaches that stage, and
        // linking needs every output to resolve.
        private static void CheckOutputPorts(ValidationContext context)
        {
            var document = context.Document;
            for (var i = 0; i < document.Outputs.Count; i++)
            {
                var from = document.Outputs[i].From;
                var node = document.Nodes.FirstOrDefault(candidate => candidate.Id == from.Node);
                if (node is not null &&
                    context.IsNodeActive(node.Id) &&
                    context.ArePortsKnown(node) &&
                    context.OutputTypes is not null &&
                    context.OutputTypes.TryGetValue(node.Id, out var ports) &&
                    !ports.ContainsKey(from.Port))
                {
                    context.Report(DataBindingValidationPhase.UnknownPort(
                        node, from.Port, "output", $"$.outputs[{i}].from.port"));
                }
            }
        }

        // Build Plan stage (SPEC §D7, §N.5.5 item 4): turns the validated
        // workflow into the immutable CompiledPlan. Reached only when
        // validation produced no errors, and builds only when every stage
        // input exists — a pipeline without a registry snapshot or the
        // SG-11 provenance source stays inert, matching the stage-boundary
        // convention of the other stages.
        private CompiledPlan? BuildPlanStage(ValidationContext context, LinkedWorkflow? linked)
        {
            if (_snapshot is null || _provenance is null ||
                context.ResolvedWorkflow is null || context.ExecutionOrder is null ||
                context.PortSuppliers is null || context.OutputTypes is null ||
                context.Effects is null || context.Approvals is null)
            {
                return null;
            }
            return new PlanBuilder(_snapshot, _provenance).Build(context, linked);
        }

        private static ValidationReport BuildReport(ValidationContext context, CompiledPlan? plan)
        {
            // SPEC §D1 item 3: diagnostics are ordered by node document order, then
            // by code. Diagnostics that do not resolve to a document node — a null
            // nodeId or one naming no declared node — sort before node-bound ones,
            // and OrderBy/ThenBy keeps emission order between equal keys.
            var ordered = context.Diagnostics
                .OrderBy(d => context.NodeOrder(d.NodeId))
                .ThenBy(d => d.Code, StringComparer.Ordinal)
                .ToList();

            var truncated = ordered.Count > MaxDiagnostics;
            if (truncated)
            {
                ordered = ordered.GetRange(0, MaxDiagnostics);
            }

            var errors = new List<Diagnostic>();
            var warnings = new List<Diagnostic>();
            foreach (var diagnostic in ordered)
            {
                // The report has no third list: every non-Error severity lands in
                // Warnings.
                (diagnostic.Severity == Severity.Error ? errors : warnings).Add(diagnostic);
            }

            return new ValidationReport(
                !context.HasErrors,
                ReadOnlyCollections.CopyList(errors),
                ReadOnlyCollections.CopyList(warnings),
                truncated,
                plan,
                context.Mode == ValidationMode.DryRun
                    ? ReadOnlyCollections.CopyList(context.PlannedChanges)
                    : null);
        }
    }
}
