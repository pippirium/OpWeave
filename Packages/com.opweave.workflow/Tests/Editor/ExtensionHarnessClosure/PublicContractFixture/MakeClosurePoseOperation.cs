#nullable enable

// T-W2.10-06 [Edit] fixture: the fixture [OpWeaveOperation] whose input
// and output ports carry the fixture's own Type ID — the §X.5 / §X.6
// row that proves an Operation declaring custom-typed ports runs
// through the public SPEC §M.6 harness exactly like a standard one.
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Operations;

namespace OpWeave.ExtensionClosure.Fixture
{
    /// <summary>
    /// Reads <c>position</c> through the port's registered Codec and writes
    /// the translated pose back through the same Codec — the two
    /// conversions only exist while
    /// <c>test.fixture.closure.pose</c> resolves against the registry the
    /// run's context carries.
    /// </summary>
    [OpWeaveOperation("test.fixture.closure.make_pose", 1)]
    public sealed class MakeClosurePoseOperation : IOperation
    {
        public OperationDescriptor Descriptor { get; } = Op
            .Define("test.fixture.closure.make_pose", 1)
            .Summary("Translate a closure fixture pose.")
            .Input("position", ClosureTypeProvider.PoseTypeId, required: true)
            .Output("pose", ClosureTypeProvider.PoseTypeId)
            .Effects(EffectNames.Read)
            .Idempotency(Idempotency.Idempotent)
            .Build() with
            {
                // SPEC §C1 item 4: the live Registry registers this fixture
                // every run, so it carries the same complete-WF Example the
                // catalog does — parameters spelled the way the Codec
                // accepts them.
                Examples = new[]
                {
                    new OperationExample(
                        "Translate the closure fixture pose",
                        ParseExample(
                            "{\"schemaVersion\":\"1.0\"," +
                            "\"id\":\"example.fixture-closure-make-pose\"," +
                            "\"title\":\"Translate the closure fixture pose\"," +
                            "\"nodes\":[" +
                            "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
                            "{\"id\":\"makePose\"," +
                            "\"operation\":\"test.fixture.closure.make_pose\",\"version\":1," +
                            "\"parameters\":{\"position\":{\"x\":0,\"y\":1,\"z\":0}}}]," +
                            "\"controlEdges\":[{\"from\":\"start\",\"to\":\"makePose\"}]," +
                            "\"outputs\":[{\"id\":\"pose\"," +
                            "\"from\":{\"node\":\"makePose\",\"port\":\"pose\"}}]}")),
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
            var position = ctx.Get<ClosurePose>("position");
            ctx.SetOutput(
                "pose",
                new ClosurePose(position.X + 1, position.Y + 1, position.Z + 1));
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
