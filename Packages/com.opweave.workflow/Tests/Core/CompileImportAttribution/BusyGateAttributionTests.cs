#nullable enable

// T-W4.1-03 [Core] tests: the SPEC §G4 / §E3 item 4 attribution contract as
// the RunLoop sees it — the opWeaveInitiatedBusy seam is the ONLY surface
// Core consults, and the §G4 three-valued rule behind it lives in the
// adapter (the [Edit] suite). The cases here pin the fail-closed half the
// Core side owns: a waiting step that merely overlaps the busy period in
// time is never proof, an owned busy keeps the Run Running while the
// affected step stays Waiting, an attribution that lapses mid-busy
// suspends, and the resume driver applies the same gate.
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// [Core] §G4 attribution gate tests: the RunLoop's
    /// <c>opWeaveInitiatedBusy</c> seam is consulted only while the Editor
    /// reports compile/import busy, its answer alone decides Running vs
    /// Suspended, and neither a Waiting step overlapping in time nor any
    /// other ambient fact upgrades the answer.
    /// </summary>
    internal sealed class BusyGateAttributionTests
    {
        private const string Session = "session-busygate-test";
        private const string WorkflowId = "example.busygate";

        private string _root = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(
                Path.GetTempPath(), "OpWeave.BusyGate." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var fixture in _fixtures)
            {
                fixture.CoordinatorCreated?.Dispose();
            }
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        private readonly List<Fixture> _fixtures = new List<Fixture>();

        private Fixture NewFixture()
        {
            var fixture = new Fixture
            {
                AcquireLock = () => CoordinatorRunLock.TryAcquire(_root),
            };
            _fixtures.Add(fixture);
            return fixture;
        }

        // ── SPEC §G4: a waiting step overlapping in time is never proof ──

        [Test]
        public void WaitingStepAloneDuringBusy_SuspendsTheRun()
        {
            // "時間の重なりだけでは帰属は unknown のままである" — at the
            // Core surface that is exactly the seam answering unproven:
            // a step Waiting through the same period the Editor is busy
            // changes nothing.
            var fixture = NewFixture();
            var holding = new HoldingWaitable();
            fixture.Register(holding, 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.gate.holding", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(fixture, Plan(steps));
            Assert.IsTrue(fixture.Loop.Tick().Ok);

            fixture.Editor.IsCompiling = true;
            Assert.IsTrue(fixture.Loop.Tick().Ok);

            var suspended = RecordsOfType(fixture, JournalRecordType.RunSuspended);
            Assert.AreEqual(1, suspended.Count);
            Assert.AreEqual(
                "external_compile_or_import", (string?)DataOf(suspended[0])["reason"]);
            Assert.AreEqual(RunState.Suspended, fixture.Coordinator.StateOf(runId));
        }

        [Test]
        public void BusyBeforeRunStarts_KeepsRunQueued()
        {
            // The §E2 item 4 start gate answers "Editor admits it" — it
            // never consults attribution, so even an owned busy period
            // leaves a Queued Run Queued (never Suspending it: §G4's
            // owned-busy clause covers a Run already Running).
            var fixture = NewFixture();
            var holding = new HoldingWaitable();
            fixture.Register(holding, 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.gate.holding", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(fixture, Plan(steps));

            fixture.Editor.IsUpdating = true;
            fixture.OpWeaveBusy = true;
            Assert.IsTrue(fixture.Loop.Tick().Ok);

            Assert.AreEqual(RunState.Queued, fixture.Coordinator.StateOf(runId));
            Assert.AreEqual(
                0, RecordsOfType(fixture, JournalRecordType.RunSuspended).Count,
                "a never-started Run has nothing to suspend");
            Assert.AreEqual(
                0, RecordsOfType(fixture, JournalRecordType.StepStarted).Count,
                "the start gate lands before any step work");
        }

        // ── SPEC §E3 item 4: owned busy keeps the Run Running ────────────

        [Test]
        public void OwnedBusyKeepsWaitingStepWaiting_NotSuspended()
        {
            var fixture = NewFixture();
            var holding = new HoldingWaitable();
            fixture.Register(holding, 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.gate.holding", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(fixture, Plan(steps));
            Assert.IsTrue(fixture.Loop.Tick().Ok);

            fixture.Editor.IsCompiling = true;
            fixture.OpWeaveBusy = true;
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
            Assert.IsTrue(fixture.Loop.Tick().Ok);

            Assert.AreEqual(
                0, RecordsOfType(fixture, JournalRecordType.RunSuspended).Count,
                "an owned busy period must never suspend");
            Assert.AreEqual(
                RunState.Running, fixture.Coordinator.StateOf(runId),
                "the Run stays Running while its step waits through");
        }

        [Test]
        public void AttributionLapseMidBusy_SuspendsAtNextTick()
        {
            // Owned one Tick, unproven the next: the answer is re-evaluated
            // at every Tick head, so a record that closed mid-busy hands
            // the Run back to the fail-closed path.
            var fixture = NewFixture();
            var holding = new HoldingWaitable();
            fixture.Register(holding, 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.gate.holding", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(fixture, Plan(steps));
            Assert.IsTrue(fixture.Loop.Tick().Ok);

            fixture.Editor.IsCompiling = true;
            fixture.OpWeaveBusy = true;
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
            Assert.IsTrue(fixture.Loop.Tick().Ok);
            Assert.AreEqual(
                0, RecordsOfType(fixture, JournalRecordType.RunSuspended).Count);

            fixture.OpWeaveBusy = false;
            Assert.IsTrue(fixture.Loop.Tick().Ok);

            Assert.AreEqual(
                1, RecordsOfType(fixture, JournalRecordType.RunSuspended).Count,
                "the window's end returns the busy period to unproven");
            Assert.AreEqual(RunState.Suspended, fixture.Coordinator.StateOf(runId));
        }

        // ── The resume driver applies the same gate (§F4) ────────────────

        [Test]
        public void ResumeGate_BusyUnproven_StaysSuspended()
        {
            var fixture = NewFixture();
            var holding = new HoldingWaitable();
            fixture.Register(holding, 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.gate.holding", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(fixture, Plan(steps));
            Assert.IsTrue(fixture.Loop.Tick().Ok);
            fixture.Editor.IsCompiling = true;
            Assert.IsTrue(fixture.Loop.Tick().Ok);
            Assert.AreEqual(RunState.Suspended, fixture.Coordinator.StateOf(runId));

            var resumed = fixture.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Suspended, resumed.Value!.State);
            Assert.AreEqual(
                0, RecordsOfType(fixture, JournalRecordType.RunResumed).Count);
        }

        [Test]
        public void ResumeGate_OwnedBusy_ResumesToRunning()
        {
            var fixture = NewFixture();
            var holding = new HoldingWaitable();
            fixture.Register(holding, 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.gate.holding", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(fixture, Plan(steps));
            Assert.IsTrue(fixture.Loop.Tick().Ok);
            fixture.Editor.IsCompiling = true;
            Assert.IsTrue(fixture.Loop.Tick().Ok);
            Assert.AreEqual(RunState.Suspended, fixture.Coordinator.StateOf(runId));

            fixture.OpWeaveBusy = true;
            var resumed = fixture.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Assert.AreEqual(
                1, RecordsOfType(fixture, JournalRecordType.RunResumed).Count);
        }

        // ── Fixtures ────────────────────────────────────────────────────────

        private sealed class FakeEditorState : IEditorState
        {
            public bool IsEditMode { get; set; } = true;
            public bool IsCompiling { get; set; }
            public bool IsUpdating { get; set; }
        }

        private sealed class FakeClock : IClock
        {
            private DateTimeOffset _now =
                new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
            public DateTimeOffset UtcNow => _now;
            public void Advance(TimeSpan delta) => _now += delta;
        }

        private sealed class FakeRunStore : IRunStore
        {
            internal readonly List<JournalRecord> Appended = new List<JournalRecord>();

            public Result<Unit> CreateRun(string runId, CompiledPlan plan, WorkflowDocument doc) =>
                Result<Unit>.Success(Unit.Value);

            internal Result<Unit> CreateRun(
                string runId, CompiledPlan plan, WorkflowDocument document, ActorKind actor) =>
                CreateRun(runId, plan, document);

            public Result<Unit> Append(string runId, JournalRecord record, Durability durability)
            {
                Appended.Add(record);
                return Result<Unit>.Success(Unit.Value);
            }

            public Result<RunSnapshot> Load(string runId) =>
                Result<RunSnapshot>.Failure(
                    ErrorCodes.Create(ErrorCodes.OW_STORE_001, "not wired"));

            public Result<IReadOnlyList<RunIndexEntry>> List(RunQuery query) =>
                throw new NotSupportedException("The fake store does not list.");

            public Result<Unit> Delete(string runId) =>
                throw new NotSupportedException("The fake store does not delete.");
        }

        private sealed class FakeRequirements : IRequirementEvaluator
        {
            public RequirementEvaluation Evaluate(Requirement requirement, StepContext context) =>
                RequirementEvaluation.Satisfied();
        }

        private sealed class FakeUndo : IDisposable
        {
            private readonly FakeUndoScope _scope;

            internal FakeUndo(FakeUndoScope scope) => _scope = scope;

            public void Dispose() => _scope.Closed++;
        }

        private sealed class FakeUndoScope
        {
            internal int Closed;
            internal Func<string, IDisposable> Open => _ => new FakeUndo(this);
        }

        private sealed class Fixture
        {
            internal readonly FakeRunStore Store = new FakeRunStore();
            internal readonly FakeEditorState Editor = new FakeEditorState();
            internal readonly FakeClock Clock = new FakeClock();
            internal readonly List<RegisteredOperation> Operations =
                new List<RegisteredOperation>();
            internal readonly Dictionary<string, IOperation> Ops =
                new Dictionary<string, IOperation>(StringComparer.Ordinal);
            internal readonly FakeRequirements Requirements = new FakeRequirements();
            internal readonly FakeUndoScope Undo = new FakeUndoScope();
            internal bool OpWeaveBusy;
            internal Func<Result<CoordinatorRunLock>> AcquireLock = () =>
                Result<CoordinatorRunLock>.Failure(
                    ErrorCodes.Create(ErrorCodes.OW_RUN_002, "not wired"));

            private RunCoordinator? _coordinator;
            private RunLoop? _loop;

            internal RunCoordinator? CoordinatorCreated => _coordinator;

            internal RunCoordinator Coordinator => _coordinator ??= new RunCoordinator(
                Store,
                (runId, plan, document, actor) => Store.CreateRun(runId, plan, document, actor),
                Editor,
                Clock,
                () => Snapshot(),
                AcquireLock,
                Session);

            internal RunLoop Loop => _loop ??= new RunLoop(
                Coordinator,
                Clock,
                Editor,
                DescriptorTestFixtures.CreateRegistry(),
                Snapshot(),
                Resolve,
                Requirements,
                Undo.Open,
                () => OpWeaveBusy,
                captureEnvironment: DescriptorTestFixtures.CaptureCurrentEnvironment);

            internal RegistrySnapshot Snapshot() =>
                new RegistrySnapshot(
                    "reg_01J00000000000000000000000",
                    new string('f', 64),
                    Operations,
                    DescriptorTestFixtures.CreateRegistry(),
                    Array.Empty<RegistryChange>(),
                    Array.Empty<TypeRegistryFailure>());

            private Result<IOperation> Resolve(PlanStep step) =>
                Ops.TryGetValue(step.OperationId, out var op)
                    ? Result<IOperation>.Success(op)
                    : Result<IOperation>.Failure(ErrorCodes.Create(
                        ErrorCodes.OW_RUN_011,
                        "The step's Operation cannot be resolved.",
                        nodeId: step.NodeId));

            internal void Register(IOperation op, char hashSeed)
            {
                Ops[op.Descriptor.Id] = op;
                Operations.Add(new RegisteredOperation(
                    op.Descriptor, OperationOrigin.Custom, "Example.Operations",
                    null, new string(hashSeed, 64), new string((char)(hashSeed + 1), 64)));
            }
        }

        /// <summary>
        /// A Waitable that waits forever: every Poll hands back the same
        /// token, so the step stays Waiting until the test's flags change —
        /// the busy-period behaviour is what's under test, not the wait's
        /// completion.
        /// </summary>
        private sealed class HoldingWaitable : IOperation
        {
            public OperationDescriptor Descriptor { get; } = Op
                .Define("test.gate.holding", 1)
                .Summary("Waits forever.")
                .Output("done", "core.Bool")
                .Effects(EffectNames.Read)
                .Idempotency(Idempotency.Idempotent)
                .Build()
                with { ExecutionMode = ExecutionMode.Waitable };

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(), Json("{}"));

            public StepResult Execute(StepContext ctx) =>
                StepResult.Waiting(Json("\"hold\""), "gate_wait", 1);

            public StepResult Poll(StepContext ctx) =>
                StepResult.Waiting(Json("\"hold\""), "gate_wait", 1);

            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                new ReconcileResult.Unknown("This fixture never reconciles.");

            public void Cancel(StepContext ctx)
            {
            }
        }

        // ── Plan/doc builders ───────────────────────────────────────────────

        private static PlanStep Step(
            int index, string nodeId, string operationId, char hashSeed,
            IReadOnlyDictionary<string, InputSource>? inputs = null,
            IReadOnlyDictionary<string, string>? outputTypes = null) =>
            new PlanStep(
                index, nodeId, operationId, 1,
                new string(hashSeed, 64), new string((char)(hashSeed + 1), 64),
                inputs ?? new Dictionary<string, InputSource>(),
                outputTypes ?? new Dictionary<string, string>(),
                new Dictionary<string, int> { ["next"] = -1 },
                Array.Empty<string>(),
                30, new RetryPolicy(), Idempotency.Idempotent);

        private static CompiledPlan Plan(PlanStep[] steps)
        {
            var hashInput = Json(
                "{\"canonicalJsonVersion\":1,\"environmentIdentifiers\":{}," +
                "\"executionInputs\":{},\"requiredEffects\":[]," +
                "\"resolvedWorkflow\":{\"id\":\"" + WorkflowId + "\"},\"retry\":[]," +
                "\"steps\":[],\"timeouts\":[],\"transitions\":[]," +
                "\"usedCodecFingerprints\":[],\"usedOperationFingerprints\":[]," +
                "\"usedTypeFingerprints\":[]}");
            return new CompiledPlan(
                "plan_01J00000000000000000000000",
                new string('a', 64), WorkflowId, new string('b', 64), new string('c', 64),
                Json("{}"),
                steps,
                Array.Empty<PlanOutput>(),
                Array.Empty<string>(), new List<ApprovalRequirement>(),
                Array.Empty<PlanSourceMapEntry>(), hashInput);
        }

        private static WorkflowDocument Doc(params string[] nodeIds)
        {
            var nodes = new List<NodeData>();
            foreach (var id in nodeIds)
            {
                nodes.Add(new NodeData { Id = id, Operation = "test.gate.holding", Version = 1 });
            }
            var created = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = WorkflowId,
                Nodes = nodes,
                ControlEdges = new List<ControlEdge>(),
            });
            Assert.IsTrue(created.Ok, "WorkflowDocument.Create failed.");
            return created.Value!;
        }

        private static string AcceptRun(Fixture fixture, CompiledPlan plan)
        {
            var accepted = fixture.Coordinator.Accept(
                plan, Doc("n1"), ActorKind.Agent, new AcceptOptions(null, false));
            Assert.IsTrue(accepted.Ok, "acceptance failed");
            return accepted.Value!.RunId;
        }

        private static JsonValue Json(string text)
        {
            var parsed = JsonValue.Parse(text);
            Assert.IsTrue(parsed.Ok, $"Fixture JSON was rejected: {text}");
            return parsed.Value!;
        }

        private static List<JournalRecord> RecordsOfType(
            Fixture fixture, JournalRecordType type) =>
            fixture.Store.Appended.FindAll(record => record.Type == type);

        private static JObject DataOf(JournalRecord record) =>
            (JObject)record.Data.ToToken();
    }
}
