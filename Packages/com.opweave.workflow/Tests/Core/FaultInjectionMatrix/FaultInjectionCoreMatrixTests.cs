#nullable enable

// T-W4.6-14 [Core] tests: the dotnet/Unity-Mono rows of the generic
// fault-injection matrix (local:T-W4.6-14:fault-matrix-core). The
// harness-supported fault points that need no Unity world — torn journal
// appends, truncation to step_started, cache-write corruption of the
// regenerable state.json, and the unknown-required-record negative
// control — are driven through the real FileRunStore + RunCoordinator +
// RunLoop + RunRecoveryEngine stack, the same projection a Unity session
// rebuilds. Each cell is proven under both restart modes the Core layer
// can express: a fresh fixture on the same session id (the domain-reload
// boundary — in-memory projections die, the session survives) and a
// fresh fixture on a new session id (the Editor-restart journal
// staleness). Fixture ops are an Idempotent marker (whose execute count
// is the no-duplicate proof) and an Idempotent Waitable that parks every
// Run mid-flight at step_waiting, so each injection lands on the same
// durable journal shape the Editor suites cut. The verdict vocabulary is
// the manifest's: reexecute, resume, needs-review — never a false
// Completed, never a duplicated mutation.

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
    internal sealed class FaultInjectionCoreMatrixTests
    {
        private const string Session1 = "session-fault-matrix-1";
        private const string Session2 = "session-fault-matrix-2";
        private const string WorkflowId = "example.fault.matrix";
        private const string Ts = "2026-11-06T00:00:00.000Z";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private string _root = null!;
        private readonly List<Fixture> _fixtures = new List<Fixture>();

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(
                Path.GetTempPath(), "OpWeave.FaultMatrix." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var fixture in _fixtures)
            {
                fixture.Coordinator.Dispose();
            }
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        // ── Fixtures ────────────────────────────────────────────────────

        private sealed class FakeEditorState : IEditorState
        {
            public bool IsEditMode { get; set; } = true;
            public bool IsCompiling { get; set; }
            public bool IsUpdating { get; set; }
        }

        private sealed class FakeClock : IClock
        {
            private DateTimeOffset _now =
                new DateTimeOffset(2026, 11, 8, 0, 0, 0, TimeSpan.Zero);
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

        /// <summary>One session: the real store/coordinator/loop/engine
        /// stack over the shared root. A fresh Fixture on the same root is
        /// the world after the previous session died — same session id for
        /// the domain-reload boundary, a new one for Editor restart.</summary>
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
            internal bool GateOpen;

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
                () => false,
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

        private Fixture NewFixture(string session)
        {
            var fixture = new Fixture(_root, session);
            _fixtures.Add(fixture);
            RegisterOperations(fixture);
            return fixture;
        }

        private static void RegisterOperations(Fixture fixture)
        {
            fixture.Register(
                () => new MarkOperation("test.fi.mark", fixture.Events), 'd');
            fixture.Register(
                () => new GateWaitOperation("test.fi.wait", fixture), 'e');
        }

        // ── Fixture operations ──────────────────────────────────────────

        private abstract class OpBase : IOperation
        {
            public abstract OperationDescriptor Descriptor { get; }
            public virtual IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();
            public virtual PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(), Json("{}"));
            public abstract StepResult Execute(StepContext ctx);
            public virtual StepResult Poll(StepContext ctx) =>
                throw new NotSupportedException("Immediate operations are never polled.");
            public virtual ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                new ReconcileResult.Unknown("This fixture never reconciles.");
            public virtual void Cancel(StepContext ctx)
            {
            }
        }

        /// <summary>Idempotent marker: every Execute logs one event — the
        /// no-duplicate proof of the reexecute verdict.</summary>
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

        /// <summary>Idempotent Waitable: stays Waiting until the fixture's
        /// gate opens, then its Poll finishes. A session that dies while
        /// it parks leaves the real mid-flight journal shape — and the
        /// resumed Run must continue by polling, never re-executing.</summary>
        private sealed class GateWaitOperation : OpBase
        {
            private readonly Fixture _fixture;
            private readonly string _id;

            internal GateWaitOperation(string id, Fixture fixture)
            {
                _id = id;
                _fixture = fixture;
                Descriptor = Op.Define(id, 1)
                    .Summary("Waits for the test gate.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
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
                if (!_fixture.GateOpen)
                {
                    return StepResult.Waiting(Json("\"gate\""), "gate");
                }
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }
        }

        // ── Plans, accept, park ─────────────────────────────────────────

        private static PlanStep Step(
            int index, string nodeId, string operationId, char hashSeed,
            string outputPort, string outputType,
            IReadOnlyDictionary<string, int>? transitions = null) =>
            new PlanStep(
                index, nodeId, operationId, 1,
                new string(hashSeed, 64), new string((char)(hashSeed + 1), 64),
                new Dictionary<string, InputSource>(),
                new Dictionary<string, string> { [outputPort] = outputType },
                transitions ?? new Dictionary<string, int> { ["next"] = -1 },
                Array.Empty<string>(),
                30, new RetryPolicy(), Idempotency.Idempotent);

        private static CompiledPlan Plan(IReadOnlyList<PlanStep> steps)
        {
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
                ["requiredEffects"] = PlanHashInputParts.RequiredEffects(
                    steps, approvals),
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

        // mark -> wait: one tick leaves the Run parked mid-flight — mark
        // executed once, the wait journaled.
        private static CompiledPlan MarkWaitPlan() => Plan(new[]
        {
            Step(0, "n1", "test.fi.mark", 'd', "mark", "core.String",
                new Dictionary<string, int> { ["next"] = 1 }),
            Step(1, "n2", "test.fi.wait", 'e', "done", "core.Bool"),
        });

        private static WorkflowDocument Doc()
        {
            var created = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = WorkflowId,
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "n1", Operation = "test.fi.mark", Version = 1 },
                    new NodeData { Id = "n2", Operation = "test.fi.wait", Version = 1 },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("n1", "n2"),
                },
            });
            Assert.IsTrue(created.Ok, "WorkflowDocument.Create failed.");
            return created.Value!;
        }

        private static string AcceptRun(Fixture fixture)
        {
            var accepted = fixture.Coordinator.Accept(
                MarkWaitPlan(), Doc(), ActorKind.Agent,
                new AcceptOptions(null, false));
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

        // Accept [mark -> wait] and tick until the wait journales: the
        // Run is parked mid-flight — mark's step_succeeded{0} and the
        // wait's step_waiting{1} are the durable tail.
        private static string Park(Fixture fixture)
        {
            var runId = AcceptRun(fixture);
            for (var i = 0; i < 8; i++)
            {
                Tick(fixture);
                var lines = JournalLines(fixture, runId);
                if (lines.Length != 0 &&
                    lines[lines.Length - 1].Contains("\"type\":\"step_waiting\""))
                {
                    Assert.AreEqual(
                        RunState.Running, fixture.Coordinator.StateOf(runId));
                    return runId;
                }
                Assert.AreEqual(
                    RunState.Running, fixture.Coordinator.StateOf(runId),
                    "the Run left Running without parking: " +
                    string.Join(" | ", lines));
            }
            Assert.Fail("the Run never reached step_waiting: " +
                string.Join(" | ", JournalLines(fixture, runId)));
            return runId;
        }

        // ── Injection seam ──────────────────────────────────────────────

        private static string JournalPath(Fixture fixture, string runId) =>
            Path.Combine(fixture.Root, "Runs", runId, "journal.ndjson");

        private static string[] JournalLines(Fixture fixture, string runId)
        {
            fixture.Store.FlushPending();
            return File.ReadAllLines(JournalPath(fixture, runId));
        }

        private static string RunDir(Fixture fixture, string runId) =>
            Path.Combine(fixture.Root, "Runs", runId);

        // Cut the journal at the line index: a clean truncation is the
        // process dying between record writes.
        private static void CutJournal(Fixture fixture, string runId, int keepLines)
        {
            var lines = JournalLines(fixture, runId);
            File.WriteAllText(
                JournalPath(fixture, runId),
                string.Join("\n", lines.Take(keepLines)) + "\n", Utf8);
        }

        private static int IndexOfLine(string[] lines, string contains)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(contains))
                {
                    return i;
                }
            }
            Assert.Fail("no journal line contains " + contains + ": " +
                string.Join(" | ", lines));
            return -1;
        }

        // The bare step_started{0} durable tail of a mid-Execute death.
        private static void CutToStarted(Fixture fixture, string runId)
        {
            var lines = JournalLines(fixture, runId);
            CutJournal(fixture, runId,
                IndexOfLine(lines, "\"type\":\"step_started\"") + 1);
        }

        // A torn final line: the §F3 reader drops it with OW-STORE-002.
        private static void TornTail(Fixture fixture, string runId)
        {
            fixture.Store.FlushPending();
            File.AppendAllText(
                JournalPath(fixture, runId),
                "{\"seq\":999,\"ts\":\"" + Ts + "\",\"session\":\"" +
                Session1 + "\",\"type\":\"step_succeeded\",\"step\":1,\"attem",
                Utf8);
        }

        // A checksum-valid record of an unknown required type — the §F2
        // "unknown required record" row that must end NeedsReview.
        private static void UnknownRequiredRecord(Fixture fixture, string runId)
        {
            fixture.Store.FlushPending();
            var lines = JournalLines(fixture, runId);
            var env = new JObject
            {
                ["seq"] = lines.Length,
                ["ts"] = Ts,
                ["session"] = Session1,
                ["type"] = "future_state_change",
                ["required"] = true,
                ["data"] = new JObject(),
            };
            env["crc"] = LineCrc(env);
            File.AppendAllText(
                JournalPath(fixture, runId),
                CanonicalJson.Serialize(env) + "\n", Utf8);
        }

        private static string LineCrc(JObject envelope)
        {
            var clone = (JObject)envelope.DeepClone();
            clone.Remove("crc");
            return Crc32.ToLowerHex(
                Crc32.Compute(Utf8.GetBytes(CanonicalJson.Serialize(clone))));
        }

        private static void CorruptStateJson(Fixture fixture, string runId)
        {
            var path = Path.Combine(RunDir(fixture, runId), "state.json");
            Assert.IsTrue(File.Exists(path), "no state.json to corrupt");
            File.WriteAllText(
                path, "{\"version\":1,\"notTheFold\":\"torn\"}", Utf8);
        }

        // ── Recovery + verdict assertions ───────────────────────────────

        // The dead session's fixture is disposed — the OS exclusion drops
        // exactly as a crash leaves it — and a fresh session folds the
        // journals. sameSession shares the session id (domain reload);
        // !sameSession mints a new one (Editor restart).
        private (Fixture fixture, RunRecoveryReport report) Recover(
            string runId, bool sameSession)
        {
            var fixture = NewFixture(sameSession ? Session1 : Session2);
            var recovered = fixture.Engine.RecoverAtStartup(null);
            Assert.IsTrue(recovered.Ok, "recovery failed: " +
                Describe(recovered.Diagnostics));
            return (fixture, recovered.Value!);
        }

        private static RunRecoveryResult ResultOf(
            RunRecoveryReport report, string runId)
        {
            var found = report.Runs.FirstOrDefault(r => r.RunId == runId);
            Assert.IsNotNull(found, "the report does not mention " + runId);
            return found!;
        }

        // Drive the resumed Run to terminal: open the gate first so the
        // parked wait can finish.
        private static RunState RunUntilTerminal(Fixture fixture, string runId)
        {
            fixture.GateOpen = true;
            for (var i = 0; i < 8; i++)
            {
                Tick(fixture);
                var state = fixture.Coordinator.StateOf(runId);
                if (state == RunState.Succeeded || state == RunState.Failed ||
                    state == RunState.Cancelled)
                {
                    return state.Value;
                }
            }
            Assert.Fail("the Run never ended; state: " +
                fixture.Coordinator.StateOf(runId));
            return RunState.Failed;
        }

        // reexecute: run_resumed journaled, the mark op runs its second
        // (and only its second) Execute, step_succeeded{0} lands exactly
        // once, and the Run finishes — never a duplicate mutation.
        private static void AssertReexecuted(
            Fixture before, Fixture after, string runId)
        {
            var lines = JournalLines(after, runId);
            Assert.IsTrue(
                lines.Any(l => l.Contains("\"type\":\"run_resumed\"")),
                "the verdict is resume-and-re-execute: " +
                string.Join(" | ", lines));
            Assert.AreEqual(RunState.Succeeded, RunUntilTerminal(after, runId));
            lines = JournalLines(after, runId);
            Assert.AreEqual(1,
                lines.Count(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0")),
                "the recovered step must reach step_succeeded exactly once");
            Assert.AreEqual(2,
                before.Events.Count(e => e == "execute:test.fi.mark") +
                after.Events.Count(e => e == "execute:test.fi.mark"),
                "mark executed exactly twice across the boundary — one " +
                "execution, one re-execution; never a duplicate");
        }

        // resume: run_resumed journaled, the wait's Poll continues it and
        // the mark op never re-executes — the journaled outcome stands.
        private static void AssertResumed(
            Fixture before, Fixture after, string runId)
        {
            var lines = JournalLines(after, runId);
            Assert.IsTrue(
                lines.Any(l => l.Contains("\"type\":\"run_resumed\"")),
                "the verdict is resume: " +
                string.Join(" | ", lines));
            Assert.AreEqual(RunState.Succeeded, RunUntilTerminal(after, runId));
            Assert.AreEqual(1,
                before.Events.Count(e => e == "execute:test.fi.mark") +
                after.Events.Count(e => e == "execute:test.fi.mark"),
                "a resumed Run never re-executes the finished step");
            Assert.IsTrue(
                after.Events.Any(e => e == "poll:test.fi.wait"),
                "the journaled wait resumes by polling");
        }

        // needs-review: the recovery pass classifies the Run, journals
        // nothing resumable, and the Run never advances — the no-false-
        // Completed proof.
        private static void AssertNeedsReview(
            Fixture after, string runId, RunRecoveryReport report)
        {
            var result = ResultOf(report, runId);
            Assert.AreEqual(RunRecoveryOutcome.NeedsReview, result.Outcome,
                "the unverifiable Run must be reported NeedsReview");
            var lines = JournalLines(after, runId);
            Assert.IsFalse(
                lines.Any(l => l.Contains("\"type\":\"run_resumed\"")),
                "a review-needed Run never resumes");
            Assert.IsFalse(
                lines.Any(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0") &&
                    l.Contains("\"reconciled\":true")),
                "never a false Completed: no reconciled success is journaled");
        }

        // ── The matrix rows ─────────────────────────────────────────────
        // Each [TestCase] names the restart mode — the fixture pairing is
        // the boundary the recovery pass crosses.

        private Fixture ArrangeParked(out string runId)
        {
            var fixture = NewFixture(Session1);
            runId = Park(fixture);
            return fixture;
        }

        private Fixture ArrangeAccepted(out string runId)
        {
            var fixture = NewFixture(Session1);
            runId = AcceptRun(fixture);
            fixture.Store.FlushPending();
            return fixture;
        }

        // The session dies: disposing the coordinator drops the OS
        // exclusion exactly as a crash leaves it.
        private void Kill(Fixture fixture)
        {
            fixture.Coordinator.Dispose();
            _fixtures.Remove(fixture);
        }

        // preflight: the durable journal ends before the first step
        // record — the Run resumes or re-attaches and the step executes
        // exactly once.
        [TestCase(true)]
        [TestCase(false)]
        public void Preflight_ResumesAndExecutesOnce(bool sameSession)
        {
            var before = ArrangeAccepted(out var runId);
            Kill(before);
            var (after, report) = Recover(runId, sameSession);
            var result = ResultOf(report, runId);
            Assert.That(result.Outcome,
                Is.EqualTo(RunRecoveryOutcome.Resumed)
                    .Or.EqualTo(RunRecoveryOutcome.Reattached),
                "an accepted Run is never review-flagged");
            Assert.AreEqual(RunState.Succeeded, RunUntilTerminal(after, runId));
            Assert.AreEqual(1,
                after.Events.Count(e => e == "execute:test.fi.mark"),
                "the step that never journaled runs exactly once");
        }

        // journal-append: a torn final line is dropped (OW-STORE-002) and
        // the intact tail resumes — the parked wait continues by polling.
        [TestCase(true)]
        [TestCase(false)]
        public void JournalAppend_TornTailDropped_RunResumes(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            TornTail(before, runId);
            Kill(before);
            var (after, _) = Recover(runId, sameSession);
            AssertResumed(before, after, runId);
        }

        // pre-mutation: the durable tail is a bare step_started{0} — the
        // Idempotent marker re-executes exactly once.
        [TestCase(true)]
        [TestCase(false)]
        public void PreMutation_StepStartedTail_ReexecutesOnce(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            CutToStarted(before, runId);
            Kill(before);
            var (after, _) = Recover(runId, sameSession);
            AssertReexecuted(before, after, runId);
        }

        // outcome-publish: the step_succeeded record was mid-write when
        // the process died — the §F3 reader drops the torn line, the bare
        // step_started tail re-executes exactly once.
        [TestCase(true)]
        [TestCase(false)]
        public void OutcomePublish_TornSucceeded_ReexecutesOnce(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            var lines = JournalLines(before, runId);
            // Keep everything before the step_succeeded record, then leave
            // its torn write at the tail.
            CutJournal(before, runId,
                IndexOfLine(lines, "\"type\":\"step_succeeded\""));
            TornTail(before, runId);
            Kill(before);
            var (after, _) = Recover(runId, sameSession);
            AssertReexecuted(before, after, runId);
        }

        // post-mutation for the Waitable: the durable tail is the recorded
        // step_waiting — recovery resumes the Poll, never re-executes.
        [TestCase(true)]
        [TestCase(false)]
        public void PostMutation_WaitingTail_ResumesPolling(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            Kill(before);
            var (after, _) = Recover(runId, sameSession);
            AssertResumed(before, after, runId);
        }

        // cache-write: a torn or missing state.json is a regenerable cache
        // — the journal still decides, the Run resumes without
        // re-executing.
        [TestCase(true)]
        [TestCase(false)]
        public void CacheWrite_TornStateJson_RebuildsAndResumes(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            CorruptStateJson(before, runId);
            Kill(before);
            var (after, _) = Recover(runId, sameSession);
            AssertResumed(before, after, runId);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CacheWrite_MissingStateJson_RebuildsAndResumes(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            File.Delete(Path.Combine(RunDir(before, runId), "state.json"));
            Kill(before);
            var (after, _) = Recover(runId, sameSession);
            AssertResumed(before, after, runId);
        }

        // domain-reload: the same-session boundary — in-memory
        // projections die, the session survives, the journaled wait
        // resumes; nothing re-executes or duplicates.
        [Test]
        public void DomainReload_SameSession_ResumesPolling()
        {
            var before = ArrangeParked(out var runId);
            Kill(before);
            var (after, _) = Recover(runId, sameSession: true);
            AssertResumed(before, after, runId);
        }

        // The negative control: an unknown required journal record means
        // the state cannot be trusted — NeedsReview, never a false
        // Completed, never a resume.
        [TestCase(true)]
        [TestCase(false)]
        public void UnknownRequiredRecord_NeedsReview(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            UnknownRequiredRecord(before, runId);
            Kill(before);
            var (after, report) = Recover(runId, sameSession);
            AssertNeedsReview(after, runId, report);
        }

        // A Run whose journal is gone entirely is never silently
        // completed: the pass reports it and journals nothing resumable.
        [TestCase(true)]
        [TestCase(false)]
        public void MissingJournal_NeverFalseCompleted(bool sameSession)
        {
            var before = ArrangeParked(out var runId);
            File.Delete(JournalPath(before, runId));
            Kill(before);
            var (after, _) = Recover(runId, sameSession);
            var lines = File.Exists(JournalPath(after, runId))
                ? JournalLines(after, runId)
                : Array.Empty<string>();
            Assert.IsFalse(
                lines.Any(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0") &&
                    l.Contains("\"reconciled\":true")),
                "a journal-less Run is never adopted Completed");
            Assert.IsFalse(
                lines.Any(l => l.Contains("\"type\":\"run_resumed\"")),
                "a journal-less Run never resumes");
            Assert.AreEqual(0,
                after.Events.Count(e => e == "execute:test.fi.mark"),
                "a journal-less Run never re-executes");
        }

        // ── Plumbing ────────────────────────────────────────────────────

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
