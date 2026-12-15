#nullable enable

// T-W5.1-06 corpus-regeneration fixture. Unity skips folders ending in "~",
// so this never compiles into the package or its tests; the regeneration
// procedure in ../manifest.md installs it in disposable projects only.

using System;
using System.Collections.Generic;
using OpWeave.Core;
using OpWeave.Core.Operations;

namespace OpWeave.InteropCorpusFixture
{
    [OpWeaveOperation("test.interop.alpha", 1)]
    public sealed class InteropAlphaOperation : IOperation
    {
        public OperationDescriptor Descriptor { get; } = Op
            .Define("test.interop.alpha", 1)
            .Summary("Interop fixture alpha.")
            .Input("target", "unity.SceneRef", required: false)
            .Input("name", "core.String", required: false)
            .Input("config", "core.Json", required: false)
            .Input("opt", "core.Json", required: false)
            .Output("result", "unity.GameObjectRef")
            .Effects(EffectNames.Read)
            .Idempotency(Idempotency.Idempotent)
            .Build();

        public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) => NoEffects.None;

        public PreflightResult Preflight(StepContext ctx) => NoEffects.Preflight();

        public StepResult Execute(StepContext ctx) => StepResult.Succeeded();

        public StepResult Poll(StepContext ctx) => throw NoEffects.NotWaitable();

        public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) => NoEffects.Reconcile();

        public void Cancel(StepContext ctx)
        {
        }
    }

    [OpWeaveOperation("test.interop.beta", 1)]
    public sealed class InteropBetaOperation : IOperation
    {
        public OperationDescriptor Descriptor { get; } = Op
            .Define("test.interop.beta", 1)
            .Summary("Interop fixture beta.")
            .Input("source", "unity.GameObjectRef", required: false)
            .Input("count", "core.String", required: false)
            .Input("items", "core.List<core.String>", required: false)
            .Output("done", "core.Bool")
            .Effects(EffectNames.Read)
            .Idempotency(Idempotency.Idempotent)
            .Build();

        public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) => NoEffects.None;

        public PreflightResult Preflight(StepContext ctx) => NoEffects.Preflight();

        public StepResult Execute(StepContext ctx) => StepResult.Succeeded();

        public StepResult Poll(StepContext ctx) => throw NoEffects.NotWaitable();

        public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) => NoEffects.Reconcile();

        public void Cancel(StepContext ctx)
        {
        }
    }

    internal static class NoEffects
    {
        internal static readonly IReadOnlyList<Diagnostic> None = Array.Empty<Diagnostic>();

        internal static PreflightResult Preflight() =>
            new PreflightResult(None, Array.Empty<PlannedChange>(), JsonValue.Parse("{}").Value!);

        internal static NotSupportedException NotWaitable() =>
            new NotSupportedException("Immediate operations are never polled.");

        internal static ReconcileResult Reconcile() =>
            new ReconcileResult.Unknown("The interop corpus fixture records no evidence.");
    }
}
