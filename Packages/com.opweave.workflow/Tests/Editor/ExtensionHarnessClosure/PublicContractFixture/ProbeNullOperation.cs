#nullable enable

// T-W2.10-06 [Edit] fixture: the fixture Operation whose one
// optional+Nullable custom-typed input distinguishes SPEC §0.4's two
// "no value" spellings — a port the caller said nothing about stays
// Missing, an explicit JSON null is a present value — through the public
// harness, the same answer a real run gives.
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Operations;

namespace OpWeave.ExtensionClosure.Fixture
{
    /// <summary>
    /// Reports which of the three input states <c>opt</c> arrived in:
    /// <c>"missing"</c> (no member), <c>"null"</c> (an explicit JSON null
    /// the Nullable port admits) or <c>"value"</c> (a pose object).
    /// </summary>
    [OpWeaveOperation("test.fixture.closure.probe_null", 1)]
    public sealed class ProbeNullOperation : IOperation
    {
        public OperationDescriptor Descriptor { get; } = Op
            .Define("test.fixture.closure.probe_null", 1)
            .Summary("Report the input state of the optional pose port.")
            .Output("present", "core.Bool")
            .Output("state", "core.String")
            .Effects(EffectNames.Read)
            .Idempotency(Idempotency.Idempotent)
            .Build() with
            {
                // The fluent builder has no Nullable member (SPEC §0.6
                // SG-05 keeps it on the record): the optional+Nullable
                // port is declared through the record itself.
                Inputs = new[]
                {
                    new PortDescriptor(
                        "opt", ClosureTypeProvider.PoseTypeId,
                        Required: false, Default: null,
                        Description: "An optional pose.",
                        Constraints: null, Nullable: true),
                },
                Examples = new[]
                {
                    new OperationExample(
                        "Probe the optional pose port",
                        ParseExample(
                            "{\"schemaVersion\":\"1.0\"," +
                            "\"id\":\"example.fixture-closure-probe-null\"," +
                            "\"title\":\"Probe the optional pose port\"," +
                            "\"nodes\":[" +
                            "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
                            "{\"id\":\"probe\"," +
                            "\"operation\":\"test.fixture.closure.probe_null\",\"version\":1}]," +
                            "\"controlEdges\":[{\"from\":\"start\",\"to\":\"probe\"}]," +
                            "\"outputs\":[{\"id\":\"state\"," +
                            "\"from\":{\"node\":\"probe\",\"port\":\"state\"}}]}")),
                },
            };

        public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
            Array.Empty<Diagnostic>();

        public PreflightResult Preflight(StepContext ctx) =>
            new PreflightResult(
                Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(),
                JsonValue.From(new JObject()));

        public StepResult Execute(StepContext ctx)
        {
            if (!ctx.IsPresent("opt"))
            {
                ctx.SetOutput("present", false);
                ctx.SetOutput("state", "missing");
                return StepResult.Succeeded();
            }
            var raw = ctx.Get<JsonValue>("opt");
            var isNull = raw.ToToken().Type == JTokenType.Null;
            ctx.SetOutput("present", true);
            ctx.SetOutput("state", isNull ? "null" : "value");
            return StepResult.Succeeded();
        }

        public StepResult Poll(StepContext ctx) =>
            throw new NotSupportedException("Immediate operations are never polled.");

        public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
            throw new NotSupportedException("Idempotent operations are never reconciled.");

        public void Cancel(StepContext ctx)
        {
        }

        private static JsonValue ParseExample(string text)
        {
            var parsed = JsonValue.Parse(text);
            if (!parsed.Ok || parsed.Value is null)
            {
                throw new InvalidOperationException(
                    "The closure fixture example workflow did not parse: " +
                    parsed.Diagnostics[0].Code);
            }
            return parsed.Value;
        }
    }
}
