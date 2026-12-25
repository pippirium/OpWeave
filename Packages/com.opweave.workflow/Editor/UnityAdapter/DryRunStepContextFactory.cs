#nullable enable

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Operations;
using OpWeave.Core.Runtime;

namespace OpWeave.UnityAdapter
{
    /// <summary>
    /// The Unity-side <see cref="StepContext"/> factory the Core compiler's
    /// D8 Dry Run phase drives (SPEC §D8, §0.6 SG-06): each step gets a real
    /// <see cref="UnityStepContext"/> — the same CLR/Ref conversion surface a
    /// Run's Preflight sees — with the node's resolved input values, the
    /// SG-06 static port types and the pending-value map carrying every
    /// data-edge-fed port's producing node id (SPEC §D8 item 1).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A Dry Run owns no Run and writes no journal: the context's §F7
    /// recorder is the in-memory per-step recorder and its §F6 sink appends
    /// nowhere — Preflight is contractually side-effect-free (SPEC §C2
    /// item 7), so anything it records is diagnosis, never a change.
    /// </para>
    /// <para>
    /// What a Run would have established by the time it reaches the step is
    /// supplied instead: the settings allowed paths its acceptance freezes
    /// (SPEC §G7 item 1) and the prefab contents the preceding steps would
    /// hold open (SPEC §E6 item 4, §G6). A Ref written into such contents
    /// names an object that does not exist yet, so its port is pending like
    /// an edge-fed one.
    /// </para>
    /// <para>
    /// The §D8 item 3 Edit-Mode gate lives with the pipeline's editor-state
    /// seam, not here — this type only builds contexts.
    /// </para>
    /// </remarks>
    internal sealed class DryRunStepContextFactory
    {
        private readonly ITypeRegistry _types;
        private readonly RefResolver _refs;

        /// <summary>
        /// Binds the factory to the snapshot's type registry (the port
        /// Codec/Ref conversions resolve against it, matching the run loop's
        /// contexts) and a Ref resolver; a null resolver selects the default
        /// one.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="types"/> is null.</exception>
        internal DryRunStepContextFactory(ITypeRegistry types, RefResolver? refs = null)
        {
            _types = types ?? throw new ArgumentNullException(nameof(types));
            _refs = refs ?? new RefResolver();
        }

        /// <summary>
        /// Builds the <see cref="UnityStepContext"/> for one Dry Run step
        /// request — the pipeline supplies everything the SG-06 surface
        /// needs; the inert per-step recorder and sink keep the call's §F7/§F6
        /// surface intact.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        internal StepContext Create(DryRunStepRequest request)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            var contents = new DryRunPrefabContents(request.PrecedingSteps, _refs);
            return new UnityStepContext(
                request.Inputs,
                request.InputTypes,
                request.OutputTypes,
                _types,
                _refs,
                new StepChangeRecorder(request.StepIndex, request.NodeId),
                new StepLogSink(
                    "dryrun",
                    request.StepIndex,
                    (_, _, _, _) => Result<Unit>.Success(Unit.Value)),
                pendingProducers: PendingProducers(request, contents),
                operationId: request.OperationId,
                operationOrigin: request.Origin)
            {
                DryRunAllowedPaths = request.AllowedPaths,
                Resources = new StepResourceRegistry(
                    "dryrun",
                    request.StepIndex,
                    contents.HeldResources(),
                    (_, _, _) => Result<Unit>.Success(Unit.Value)),
            };
        }

        private IReadOnlyDictionary<string, string> PendingProducers(
            DryRunStepRequest request, DryRunPrefabContents contents)
        {
            var pending = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var port in request.PendingProducers)
            {
                pending.Add(port.Key, port.Value);
            }
            foreach (var port in request.Inputs)
            {
                if (port.Value.IsPresent && IsRefPort(request, port.Key) &&
                    contents.ProducerOf(port.Value.Value!) is { } producer)
                {
                    pending.Add(port.Key, producer);
                }
            }
            return pending;
        }

        // core.Json is kept as written, so only a Ref-typed port is read as one.
        private bool IsRefPort(DryRunStepRequest request, string port) =>
            request.InputTypes.TryGetValue(port, out var type) &&
            TypeRef.Parse(type) is { Ok: true } parsed &&
            _types.Resolve(parsed.Value!) is { Ok: true } definition &&
            definition.Value!.Kind == TypeKind.Ref;
    }
}
