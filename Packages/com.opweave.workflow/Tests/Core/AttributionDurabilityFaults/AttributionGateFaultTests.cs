#nullable enable

// T-W4.6-15 [Core] tests: local:T-W4.6-15:compile-import-attribution-faults
// — the Core half of the compile/import attribution fault rows (SPEC §T.2
// AT-F07, §G4, §F0, §F3; the approved REC-03 contract of
// docs/decisions/2026-11-27-compile-import-attribution.md). A Run parked
// inside an owned compile wait ([mark -> compile -> hold]) is interrupted
// at every journal fault point the generic matrix names, plus the three
// suspension-record faults only a busy-gated Run has, and recovered by the
// real FileRunStore + RunCoordinator + RunLoop + RunRecoveryEngine stack
// while the compile is still running. The restart boundary decides what
// the opWeaveInitiatedBusy seam can still prove: a same-session rebuild
// whose attribution window survived (owned), a same-session rebuild whose
// window degraded — an external interleave or a torn SessionState mirror —
// and a new session whose slots died with the old one (both unknown,
// fail-closed). The adapter-side tracker that produces those answers is
// proven by Tests/Editor/AttributionDurabilityFaults; here the Run
// machinery's half is pinned: interrupted attribution never causes a
// false resume (no step work while an unproven busy period holds the Run),
// never a false suspension (a proven-owned busy keeps the Run Running) and
// never a duplicate mutation (the compile request runs once per legitimate
// execution — once for a parked tail, exactly twice for a bare-StepStarted
// cut tail).
//
// Boundary precision: test.adf.compile is a controlled gate Operation, not
// the production compile request, and each row arranges one exact durable
// tail. post-mutation, outcome-publish and the journal-append row all keep
// an earlier step_waiting durable, so SPEC §F4 requires same-attempt Poll
// resume. The different initial-wait-loss branch (bare StepStarted after a
// mutation may have escaped) is row C-POST-001/C-JA-001 in
// compile-row-decisions.json and is not claimed to be covered here. Nothing
// in this Core suite answers the real successor-process compile-completion
// question; that evidence belongs to the explicit Editor process spike.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Recovery;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;

namespace OpWeave.Core.Tests
{
    internal sealed class AttributionGateFaultTests
    {
        private const string Session1 = "session-attr-fault-1";
        private const string Session2 = "session-attr-fault-2";
        private const string WorkflowId = "example.attr.fault";
        private const string Ts = "2026-12-06T00:00:00.000Z";
        private const string MarkOp = "test.adf.mark";
        private const string CompileOp = "test.adf.compile";
        private const string HoldOp = "test.adf.hold";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private string _root = null!;
        private readonly List<Fixture> _fixtures = new List<Fixture>();

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(
                Path.GetTempPath(), "OpWeave.AttrFault." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var fixture in _fixtures)
            {
                fixture.Coordinator.Dispose();
            }
            _fixtures.Clear();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        // ── The row table ───────────────────────────────────────────────
        // (fault point, restart mode, attribution after the boundary). The
        // generic boundary faults run under all three boundaries; the
        // domain-reload cell is same-session by definition; a Run already
        // suspended on an unproven busy period can never become owned
        // again (a degraded window is never upgraded and no new window
        // opens while no step runs), so its faults run unknown only.

        internal static readonly string[] BoundaryFaults =
        {
            "preflight", "journal-append", "pre-mutation", "post-mutation",
            "outcome-publish", "cache-write",
        };

        internal static readonly string[] SuspensionFaults =
        {
            "suspended-tail", "torn-suspension", "torn-resume",
        };

        internal static IEnumerable<TestCaseData> Rows()
        {
            foreach (var fault in BoundaryFaults)
            {
                yield return Row(fault, "same-session", "owned");
                yield return Row(fault, "same-session", "unknown");
                yield return Row(fault, "new-session", "unknown");
            }
            yield return Row("domain-reload", "same-session", "owned");
            yield return Row("domain-reload", "same-session", "unknown");
            foreach (var fault in SuspensionFaults)
            {
                yield return Row(fault, "same-session", "unknown");
                yield return Row(fault, "new-session", "unknown");
            }
        }

        private static TestCaseData Row(string fault, string mode, string attribution) =>
            new TestCaseData(fault, mode, attribution)
                .SetName(fault + " " + mode + " " + attribution);

        // ── The rows ────────────────────────────────────────────────────

        [TestCaseSource(nameof(Rows))]
        public void InterruptedAttribution_NoFalseResume_NoFalseSuspension_NoDuplicate(
            string fault, string mode, string attribution)
        {
            var because = fault + " " + mode + " " + attribution;
            var before = NewFixture(Session1);
            var runId = Arrange(before, fault);
            var suspendedBefore = Count(before, runId, "run_suspended");
            Kill(before);

            // The boundary: the compile is still running, and the seam
            // answers what the surviving attribution can prove.
            var after = NewFixture(mode == "same-session" ? Session1 : Session2);
            after.Editor.IsCompiling = true;
            after.OwnedBusy = attribution == "owned";
            var recovered = after.Engine.RecoverAtStartup(null);
            Assert.IsTrue(recovered.Ok,
                because + ": recovery failed: " + Describe(recovered.Diagnostics));

            BusyPhase(after, runId, fault, attribution, suspendedBefore, because);
            IdlePhase(after, runId, because);

            var lines = JournalLines(after, runId);
            for (var step = 0; step < 3; step++)
            {
                Assert.AreEqual(1, CountStep(lines, "step_succeeded", step),
                    because + ": step " + step + " lands its durable outcome " +
                    "exactly once; journal: " + string.Join(" | ", lines));
            }
            Assert.IsFalse(
                lines.Any(l => l.Contains("\"type\":\"step_needs_review\"")),
                because + ": an Idempotent compile wait never reviews");
            Assert.AreEqual(1, Executes(before, after, MarkOp),
                because + ": the finished step before the wait is never " +
                "re-executed");
            Assert.AreEqual(fault == "pre-mutation" ? 2 : 1,
                Executes(before, after, CompileOp),
                because + ": the compile request runs once per legitimate " +
                "execution — a parked tail resumes by polling, a cut tail " +
                "re-executes exactly once; never a duplicate request");
        }

        // While the compile still runs. Owned: the Run is never suspended
        // and keeps working the wait. Unknown: the first Tick suspends it,
        // and no resume attempt moves it — no Poll, no Execute, no further
        // run_resumed — until the busy period ends. A never-started Run
        // stays Queued under any busy period (the §E2 start gate never
        // consults attribution).
        private void BusyPhase(
            Fixture after, string runId, string fault, string attribution,
            int suspendedBefore, string because)
        {
            if (fault == "preflight")
            {
                for (var i = 0; i < 3; i++)
                {
                    Tick(after);
                }
                Assert.AreEqual(RunState.Queued, after.Coordinator.StateOf(runId),
                    because + ": a never-started Run is not started during " +
                    "any busy period");
                Assert.AreEqual(0, Count(after, runId, "run_started"),
                    because + ": no run_started while busy");
                Assert.IsEmpty(after.Events,
                    because + ": no step work before the Run may start");
                return;
            }
            if (attribution == "owned")
            {
                for (var i = 0; i < 3; i++)
                {
                    Tick(after);
                }
                Assert.AreEqual(RunState.Running, after.Coordinator.StateOf(runId),
                    because + ": a proven-owned busy keeps the Run Running; " +
                    "journal: " + string.Join(" | ", JournalLines(after, runId)));
                Assert.AreEqual(0, Count(after, runId, "run_suspended"),
                    because + ": no false suspension of an owned wait");
                Assert.IsTrue(
                    after.Events.Contains("poll:" + CompileOp),
                    because + ": the owned wait keeps being polled");
                return;
            }

            Tick(after);
            Assert.AreEqual(RunState.Suspended, after.Coordinator.StateOf(runId),
                because + ": an unproven busy period suspends the Run; journal: " +
                string.Join(" | ", JournalLines(after, runId)));
            var expectedSuspended = fault == "torn-suspension" ? 1 : Math.Max(1, suspendedBefore);
            Assert.AreEqual(expectedSuspended, Count(after, runId, "run_suspended"),
                because + ": exactly one durable suspension");
            var resumed = Count(after, runId, "run_resumed");
            for (var i = 0; i < 3; i++)
            {
                var probe = after.Engine.ReconcileSuspendedRun();
                Assert.IsTrue(probe.Ok,
                    because + ": the resume probe failed: " + Describe(probe.Diagnostics));
                Tick(after);
            }
            Assert.AreEqual(RunState.Suspended, after.Coordinator.StateOf(runId),
                because + ": no false resume while the busy period is unproven");
            Assert.AreEqual(resumed, Count(after, runId, "run_resumed"),
                because + ": no resume is journaled while busy");
            Assert.IsFalse(
                after.Events.Any(e => e.StartsWith("execute:", StringComparison.Ordinal) ||
                    e.StartsWith("poll:", StringComparison.Ordinal)),
                because + ": no step work under an unproven busy period: " +
                string.Join(", ", after.Events));
        }

        // The busy period ends: a suspended Run resumes through the §1.4
        // re-entry path, both waits release and the Run finishes.
        private void IdlePhase(Fixture after, string runId, string because)
        {
            after.Editor.IsCompiling = false;
            after.OwnedBusy = false;
            if (after.Coordinator.StateOf(runId) == RunState.Suspended)
            {
                var resumed = after.Engine.ReconcileSuspendedRun();
                Assert.IsTrue(resumed.Ok,
                    because + ": resume failed: " + Describe(resumed.Diagnostics));
                Assert.AreEqual(RunState.Running, after.Coordinator.StateOf(runId),
                    because + ": the idle Editor resumes the suspended Run");
            }
            after.CompileGate = true;
            after.HoldGate = true;
            for (var i = 0; i < 12; i++)
            {
                Tick(after);
                if (after.Coordinator.StateOf(runId) == RunState.Succeeded)
                {
                    return;
                }
            }
            Assert.Fail(because + ": the Run never finished; state " +
                after.Coordinator.StateOf(runId) + "; journal: " +
                string.Join(" | ", JournalLines(after, runId)));
        }

        // ── Arrange + inject ────────────────────────────────────────────

        // Parks the Run inside its owned compile wait, then applies the
        // fault point's durable cut. The pre-interruption state is the
        // owned busy period in flight: one Tick under it proves the Run
        // was Running (never suspended) when the boundary hit.
        private string Arrange(Fixture fixture, string fault)
        {
            var runId = AcceptRun(fixture);
            if (fault == "preflight")
            {
                fixture.Store.FlushPending();
                return runId;
            }
            ParkAt(fixture, runId, "\"type\":\"step_waiting\"", "\"step\":1");
            fixture.Editor.IsCompiling = true;
            fixture.OwnedBusy = true;
            Tick(fixture);
            Assert.AreEqual(RunState.Running, fixture.Coordinator.StateOf(runId),
                "the owned compile wait runs before the boundary");
            switch (fault)
            {
                case "journal-append":
                    AppendTorn(fixture, runId, "step_waiting\",\"step\":1,\"att");
                    break;
                case "pre-mutation":
                    CutAfterFirst(fixture, runId, "\"type\":\"step_started\"", "\"step\":1");
                    break;
                case "outcome-publish":
                    // The wait completed; its step_succeeded{1} was
                    // mid-write when the process died.
                    fixture.Editor.IsCompiling = false;
                    fixture.OwnedBusy = false;
                    fixture.CompileGate = true;
                    ParkAt(fixture, runId, "\"type\":\"step_waiting\"", "\"step\":2");
                    CutBeforeFirst(fixture, runId, "\"type\":\"step_succeeded\"", "\"step\":1");
                    AppendTorn(fixture, runId, "step_succ");
                    break;
                case "cache-write":
                    fixture.Store.FlushPending();
                    var state = Path.Combine(RunDir(fixture, runId), "state.json");
                    Assert.IsTrue(File.Exists(state), "no state.json to corrupt");
                    File.WriteAllText(state, "{\"version\":1,\"state\":\"R", Utf8);
                    break;
                case "suspended-tail":
                case "torn-suspension":
                case "torn-resume":
                    // The window degraded mid-wait: the Run suspends.
                    fixture.OwnedBusy = false;
                    Tick(fixture);
                    Assert.AreEqual(RunState.Suspended, fixture.Coordinator.StateOf(runId),
                        "the degraded window suspends the Run before the boundary");
                    if (fault == "torn-suspension")
                    {
                        CutBeforeLast(fixture, runId, "\"type\":\"run_suspended\"");
                        AppendTorn(fixture, runId, "run_susp");
                    }
                    else if (fault == "torn-resume")
                    {
                        // The busy period ended and the resume record was
                        // mid-write when the process died — then a new,
                        // unattributed compile started.
                        fixture.Editor.IsCompiling = false;
                        var resumed = fixture.Engine.ReconcileSuspendedRun();
                        Assert.IsTrue(resumed.Ok, Describe(resumed.Diagnostics));
                        Assert.AreEqual(RunState.Running,
                            fixture.Coordinator.StateOf(runId));
                        CutBeforeLast(fixture, runId, "\"type\":\"run_resumed\"");
                        AppendTorn(fixture, runId, "run_resu");
                    }
                    break;
            }
            fixture.Store.FlushPending();
            return runId;
        }

        private static void ParkAt(Fixture fixture, string runId, params string[] tail)
        {
            for (var i = 0; i < 12; i++)
            {
                Tick(fixture);
                var lines = JournalLines(fixture, runId);
                if (lines.Length != 0 && tail.All(t => lines[lines.Length - 1].Contains(t)))
                {
                    return;
                }
                Assert.AreEqual(RunState.Running, fixture.Coordinator.StateOf(runId),
                    "the Run left Running before parking: " + string.Join(" | ", lines));
            }
            Assert.Fail("the Run never parked at " + string.Join(" ", tail) + ": " +
                string.Join(" | ", JournalLines(fixture, runId)));
        }

        // ── Journal surgery ─────────────────────────────────────────────

        private static string JournalPath(Fixture fixture, string runId) =>
            Path.Combine(RunDir(fixture, runId), "journal.ndjson");

        private static string RunDir(Fixture fixture, string runId) =>
            Path.Combine(fixture.Root, "Runs", runId);

        private static string[] JournalLines(Fixture fixture, string runId)
        {
            fixture.Store.FlushPending();
            return File.ReadAllLines(JournalPath(fixture, runId));
        }

        private static void Keep(Fixture fixture, string runId, string[] lines, int count) =>
            File.WriteAllText(
                JournalPath(fixture, runId),
                string.Join("\n", lines.Take(count)) + "\n", Utf8);

        private static int IndexOf(string[] lines, string[] all, bool last)
        {
            var found = -1;
            for (var i = 0; i < lines.Length; i++)
            {
                if (all.All(f => lines[i].Contains(f)))
                {
                    found = i;
                    if (!last)
                    {
                        break;
                    }
                }
            }
            Assert.GreaterOrEqual(found, 0,
                "no journal line carries " + string.Join(" ", all) + ": " +
                string.Join(" | ", lines));
            return found;
        }

        // The bare step_started tail of a mid-Execute death.
        private static void CutAfterFirst(Fixture fixture, string runId, params string[] all)
        {
            var lines = JournalLines(fixture, runId);
            Keep(fixture, runId, lines, IndexOf(lines, all, last: false) + 1);
        }

        private static void CutBeforeFirst(Fixture fixture, string runId, params string[] all)
        {
            var lines = JournalLines(fixture, runId);
            Keep(fixture, runId, lines, IndexOf(lines, all, last: false));
        }

        private static void CutBeforeLast(Fixture fixture, string runId, params string[] all)
        {
            var lines = JournalLines(fixture, runId);
            Keep(fixture, runId, lines, IndexOf(lines, all, last: true));
        }

        // A torn final line the §F3 reader drops (OW-STORE-002). The
        // fragment stops before the full "type":"…" token so a count
        // never mistakes the torn bytes for a committed record.
        private static void AppendTorn(Fixture fixture, string runId, string fragment)
        {
            fixture.Store.FlushPending();
            File.AppendAllText(
                JournalPath(fixture, runId),
                "{\"seq\":999,\"ts\":\"" + Ts + "\",\"type\":\"" + fragment, Utf8);
        }

        private static int Count(Fixture fixture, string runId, string type) =>
            JournalLines(fixture, runId).Count(l => l.Contains("\"type\":\"" + type + "\""));

        private static int CountStep(string[] lines, string type, int step) =>
            lines.Count(l => l.Contains("\"type\":\"" + type + "\"") &&
                l.Contains("\"step\":" + step));

        private static int Executes(Fixture before, Fixture after, string op) =>
            before.Events.Count(e => e == "execute:" + op) +
            after.Events.Count(e => e == "execute:" + op);

        // ── Fixture ─────────────────────────────────────────────────────

        private Fixture NewFixture(string session)
        {
            var fixture = new Fixture(_root, session);
            _fixtures.Add(fixture);
            fixture.Register(() => new MarkOperation(MarkOp, fixture.Events), 'd');
            fixture.Register(
                () => new GateWaitOperation(CompileOp, fixture, () => fixture.CompileGate), 'e');
            fixture.Register(
                () => new GateWaitOperation(HoldOp, fixture, () => fixture.HoldGate), 'a');
            return fixture;
        }

        // The session dies: disposing the coordinator drops the OS
        // exclusion exactly as a crash leaves it.
        private void Kill(Fixture fixture)
        {
            fixture.Coordinator.Dispose();
            _fixtures.Remove(fixture);
        }

        private sealed class FakeEditorState : IEditorState
        {
            public bool IsEditMode { get; set; } = true;
            public bool IsCompiling { get; set; }
            public bool IsUpdating { get; set; }
        }

        private sealed class FakeClock : IClock
        {
            private DateTimeOffset _now =
                new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
            public DateTimeOffset UtcNow => _now;
            public void Advance(TimeSpan delta) => _now += delta;
        }

        private sealed class FakeRequirements : IRequirementEvaluator
        {
            public RequirementEvaluation Evaluate(
                Requirement requirement, StepContext context) =>
                RequirementEvaluation.Satisfied();
        }

        private sealed class UndoScope : IDisposable
        {
            public void Dispose()
            {
            }
        }

        /// <summary>One session over the shared root — the
        /// FaultInjectionCoreMatrixTests stack with the busy seam wired to
        /// <see cref="OwnedBusy"/>, the attribution answer this session can
        /// prove.</summary>
        private sealed class Fixture
        {
            private RunLoop? _loop;
            private RunRecoveryEngine? _engine;
            internal readonly string Root;
            internal readonly FileRunStore Store;
            internal readonly RunCoordinator Coordinator;
            internal readonly FakeClock Clock = new FakeClock();
            internal readonly FakeEditorState Editor = new FakeEditorState();
            internal readonly List<RegisteredOperation> Operations =
                new List<RegisteredOperation>();
            internal readonly Dictionary<string, Func<IOperation>> OpFactories =
                new Dictionary<string, Func<IOperation>>(StringComparer.Ordinal);
            internal readonly List<string> Events = new List<string>();
            internal bool OwnedBusy;
            internal bool CompileGate;
            internal bool HoldGate;

            internal Fixture(string root, string session)
            {
                Root = root;
                Store = new FileRunStore(root, session);
                Coordinator = new RunCoordinator(
                    Store,
                    (runId, plan, document, actor) =>
                        Store.CreateRun(runId, plan, document, actor),
                    Editor,
                    Clock,
                    () => Snapshot(),
                    () => CoordinatorRunLock.TryAcquire(root),
                    session);
            }

            internal RunLoop Loop => _loop ??= new RunLoop(
                Coordinator,
                Clock,
                Editor,
                DescriptorTestFixtures.CreateRegistry(),
                Snapshot(),
                Resolve,
                new FakeRequirements(),
                _ => new UndoScope(),
                () => OwnedBusy,
                captureEnvironment: DescriptorTestFixtures.CaptureCurrentEnvironment);

            internal RunRecoveryEngine Engine => _engine ??= new RunRecoveryEngine(
                Coordinator,
                Loop,
                Store,
                () => CoordinatorRunLock.TryAcquire(Root),
                () => true);

            internal RegistrySnapshot Snapshot() =>
                new RegistrySnapshot(
                    "reg_01J00000000000000000000000",
                    new string('f', 64),
                    Operations,
                    DescriptorTestFixtures.CreateRegistry(),
                    Array.Empty<RegistryChange>(),
                    Array.Empty<TypeRegistryFailure>());

            private Result<IOperation> Resolve(PlanStep step) =>
                OpFactories.TryGetValue(step.OperationId, out var factory)
                    ? Result<IOperation>.Success(factory())
                    : Result<IOperation>.Failure(ErrorCodes.Create(
                        ErrorCodes.OW_RUN_011,
                        "The step's Operation cannot be resolved.",
                        nodeId: step.NodeId));

            internal void Register(Func<IOperation> factory, char hashSeed)
            {
                var op = factory();
                OpFactories[op.Descriptor.Id] = factory;
                Operations.Add(new RegisteredOperation(
                    op.Descriptor, OperationOrigin.Custom, "Example.Operations",
                    null, new string(hashSeed, 64),
                    new string((char)(hashSeed + 1), 64)));
            }
        }

        private abstract class OpBase : IOperation
        {
            public abstract OperationDescriptor Descriptor { get; }
            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();
            public PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(), Json("{}"));
            public abstract StepResult Execute(StepContext ctx);
            public virtual StepResult Poll(StepContext ctx) =>
                throw new NotSupportedException("Immediate operations are never polled.");
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                new ReconcileResult.Unknown("This fixture never reconciles.");
            public void Cancel(StepContext ctx)
            {
            }
        }

        /// <summary>The finished step before the wait — its execute count
        /// proves recovery never re-runs it.</summary>
        private sealed class MarkOperation : OpBase
        {
            private readonly List<string> _events;
            private readonly string _id;

            internal MarkOperation(string id, List<string> events)
            {
                _id = id;
                _events = events;
                Descriptor = Op.Define(id, 1)
                    .Summary("Marks execution order.")
                    .Output("mark", "core.String")
                    .Effects(EffectNames.AssetModify)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                _events.Add("execute:" + _id);
                ctx.SetOutput("mark", "done:" + _id);
                return StepResult.Succeeded();
            }
        }

        /// <summary>An Idempotent Waitable whose Execute is the trigger —
        /// for the compile step, the compile request (its execute count is
        /// the duplicate-mutation proof) — and whose Poll finishes once
        /// the fixture's gate opens.</summary>
        private sealed class GateWaitOperation : OpBase
        {
            private readonly Fixture _fixture;
            private readonly Func<bool> _gate;
            private readonly string _id;

            internal GateWaitOperation(string id, Fixture fixture, Func<bool> gate)
            {
                _id = id;
                _fixture = fixture;
                _gate = gate;
                Descriptor = Op.Define(id, 1)
                    .Summary("Waits for the test gate.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Compile)
                    .Idempotency(Idempotency.Idempotent)
                    .Build() with
                    {
                        ExecutionMode = ExecutionMode.Waitable,
                    };
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                _fixture.Events.Add("execute:" + _id);
                return StepResult.Waiting(Json("\"gate\""), "gate");
            }

            public override StepResult Poll(StepContext ctx)
            {
                _fixture.Events.Add("poll:" + _id);
                if (!_gate())
                {
                    return StepResult.Waiting(Json("\"gate\""), "gate");
                }
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }
        }

        // ── Plan / accept / tick ────────────────────────────────────────

        private static PlanStep Step(
            int index, string nodeId, string operationId, char hashSeed,
            string outputPort, string outputType, int next) =>
            new PlanStep(
                index, nodeId, operationId, 1,
                new string(hashSeed, 64), new string((char)(hashSeed + 1), 64),
                new Dictionary<string, InputSource>(),
                new Dictionary<string, string> { [outputPort] = outputType },
                new Dictionary<string, int> { ["next"] = next },
                Array.Empty<string>(),
                30, new RetryPolicy(), Idempotency.Idempotent);

        private static CompiledPlan Plan()
        {
            var steps = new[]
            {
                Step(0, "n1", MarkOp, 'd', "mark", "core.String", 1),
                Step(1, "n2", CompileOp, 'e', "done", "core.Bool", 2),
                Step(2, "n3", HoldOp, 'a', "done", "core.Bool", -1),
            };
            var approvals = new List<ApprovalRequirement>();
            var inputsValue = Json("{}");
            var hashInput = JsonValue.From(new JObject
            {
                ["canonicalJsonVersion"] = 1,
                ["resolvedWorkflow"] = new JObject
                {
                    ["id"] = WorkflowId,
                    ["inputs"] = new JArray(),
                    ["outputs"] = new JArray(),
                },
                ["executionInputs"] = PlanHashInputParts.ExecutionInputs(
                    Array.Empty<string>(), inputsValue.ToToken()),
                ["steps"] = PlanHashInputParts.Steps(steps),
                ["transitions"] = PlanHashInputParts.Transitions(steps),
                ["retry"] = PlanHashInputParts.Retry(steps),
                ["timeouts"] = PlanHashInputParts.Timeouts(steps),
                ["requiredEffects"] = PlanHashInputParts.RequiredEffects(steps, approvals),
                ["usedOperationFingerprints"] =
                    PlanHashInputParts.OperationFingerprints(steps),
                ["usedTypeFingerprints"] = new JArray(),
                ["usedCodecFingerprints"] = new JArray(),
                ["environmentIdentifiers"] = new JObject
                {
                    ["unityVersion"] = "6000.0.0f1",
                    ["editorOS"] = "windows",
                    ["activeBuildTarget"] = "windows",
                    ["scriptingBackend"] = "mono",
                    ["apiCompatibilityLevel"] = "netstandard2.1",
                    ["scriptingDefineSymbols"] = new JArray(),
                },
            });
            return new CompiledPlan(
                "plan_01J00000000000000000000000",
                CanonicalJson.Sha256(hashInput.ToToken()),
                WorkflowId, new string('b', 64), new string('c', 64),
                inputsValue, steps,
                Array.Empty<PlanOutput>(),
                Array.Empty<string>(), approvals,
                Array.Empty<PlanSourceMapEntry>(), hashInput);
        }

        private static WorkflowDocument Doc()
        {
            var created = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = WorkflowId,
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "n1", Operation = MarkOp, Version = 1 },
                    new NodeData { Id = "n2", Operation = CompileOp, Version = 1 },
                    new NodeData { Id = "n3", Operation = HoldOp, Version = 1 },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("n1", "n2"),
                    new ControlEdge("n2", "n3"),
                },
            });
            Assert.IsTrue(created.Ok, "WorkflowDocument.Create failed.");
            return created.Value!;
        }

        private static string AcceptRun(Fixture fixture)
        {
            var accepted = fixture.Coordinator.Accept(
                Plan(), Doc(), ActorKind.Agent, new AcceptOptions(null, false));
            Assert.IsTrue(accepted.Ok,
                "acceptance failed: " + Describe(accepted.Diagnostics));
            return accepted.Value!.RunId;
        }

        private static void Tick(Fixture fixture)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            var tick = fixture.Loop.Tick();
            Assert.IsTrue(tick.Ok, "the tick failed: " + Describe(tick.Diagnostics));
        }

        private static JsonValue Json(string text)
        {
            var parsed = JsonValue.Parse(text);
            Assert.IsTrue(parsed.Ok, $"Fixture JSON was rejected: {text}");
            return parsed.Value!;
        }

        private static string Describe(IReadOnlyList<Diagnostic> diagnostics) =>
            diagnostics.Count == 0
                ? "<no diagnostics>"
                : string.Join("; ", diagnostics.Select(
                    d => d is null ? "<null>" : d.Code + " " + d.Message));
    }
}
