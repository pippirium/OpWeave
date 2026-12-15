#nullable enable

// T-W4.6-12 [Core] tests: the exact-version compatibility matrix's
// resume-token refusal rows (SPEC §C2 items 4–5 and 9, §E4 step 6, §F2
// StepWaiting re-record, §F4 item 5). A resumed wait drives Poll on a
// fresh Operation instance from the journaled resumeToken alone. A
// foreign-shaped but otherwise complete StepWaiting payload the
// resuming Operation refuses is an Operation exception that ends the
// step OW-RUN-006 and the Run Failed. The same sources run under
// dotnet and Unity Mono; the exact-version matrix runs them on Unity
// 6000.0.67f1.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// [Core] matrix rows of T-W4.6-12
    /// (local:T-W4.6-12:execution-recovery-matrix-67): the journaled
    /// resumeToken is the only state a resumed Poll may see, and the
    /// runner never interprets the Operation's refusal of it. A
    /// foreign-shaped but otherwise complete token surfaces as the
    /// Operation's exception — OW-RUN-006 on the step, the Run Failed,
    /// the sibling step Skipped — exactly once and without a NeedsReview
    /// detour.
    /// </summary>
    internal sealed class Compat67TokenRefusalTests
    {
        private const string Session = "session-compat67-test";
        private const string Session2 = "session-compat67-test-2";
        private const string WorkflowId = "example.compat67";

        private string _root = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(
                Path.GetTempPath(), "OpWeave.Compat67." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var fixture in _fixtures)
            {
                fixture.Coordinator.Dispose();
            }
            PreserveRunStoreArtifacts();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        // Ticket acceptance needs inspectable raw run/journal artifacts. The
        // tests themselves still use a disposable temp store; the serialized
        // Unity helper points OPWEAVE_COMPAT67_ARTIFACT_ROOT at its output
        // directory, in which case the store is copied there before cleanup.
        // A malformed artifact root or copy failure fails the test rather
        // than silently losing the evidence the run record promises.
        private void PreserveRunStoreArtifacts()
        {
            var artifactRoot = Environment.GetEnvironmentVariable(
                "OPWEAVE_COMPAT67_ARTIFACT_ROOT");
            if (string.IsNullOrEmpty(artifactRoot) || !Directory.Exists(_root))
            {
                return;
            }
            if (!Path.IsPathRooted(artifactRoot))
            {
                throw new InvalidOperationException(
                    "OPWEAVE_COMPAT67_ARTIFACT_ROOT is not an absolute path.");
            }
            var testName = TestContext.CurrentContext.Test.Name;
            var invalid = Path.GetInvalidFileNameChars();
            var chars = testName.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            var destination = Path.Combine(artifactRoot, new string(chars));
            CopyDirectory(_root, destination);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
            {
                File.Copy(
                    file, Path.Combine(destination, Path.GetFileName(file)),
                    overwrite: false);
            }
            foreach (var directory in Directory.GetDirectories(source))
            {
                CopyDirectory(
                    directory,
                    Path.Combine(destination, Path.GetFileName(directory)));
            }
        }

        private readonly List<Fixture> _fixtures = new List<Fixture>();
        private readonly FakeClock _clock = new FakeClock();
        private readonly FakeEditorState _editor = new FakeEditorState();

        private Fixture NewFixture(string session = Session)
        {
            var fixture = new Fixture(_root, session, _clock, _editor);
            _fixtures.Add(fixture);
            return fixture;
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

        private sealed class FakeMonotonicTimer : IMonotonicTimer
        {
            public TimeSpan Elapsed => TimeSpan.Zero;
        }

        private sealed class FakeRequirements : IRequirementEvaluator
        {
            public RequirementEvaluation Evaluate(Requirement requirement, StepContext context) =>
                RequirementEvaluation.Satisfied();
        }

        private sealed class UndoScope : IDisposable
        {
            public void Dispose()
            {
            }
        }

        /// <summary>A real store/coordinator/loop stack over the shared
        /// root — one "Editor session": a fresh Fixture on the same root
        /// is the post-restart world the matrix resumes into.</summary>
        private sealed class Fixture
        {
            private readonly string _root;
            private readonly FakeClock _clock;
            private readonly FakeEditorState _editor;
            internal readonly FileRunStore Store;
            internal readonly List<RegisteredOperation> Operations =
                new List<RegisteredOperation>();
            internal readonly Dictionary<string, Func<IOperation>> OpFactories =
                new Dictionary<string, Func<IOperation>>(StringComparer.Ordinal);
            internal readonly List<string> Events = new List<string>();
            internal readonly RunCoordinator Coordinator;
            private RunLoop? _loop;

            internal RunLoop Loop => _loop ??= new RunLoop(
                Coordinator,
                _clock,
                _editor,
                DescriptorTestFixtures.CreateRegistry(),
                Snapshot(),
                Resolve,
                new FakeRequirements(),
                _ => new UndoScope(),
                () => false,
                DescriptorTestFixtures.CaptureCurrentEnvironment,
                monotonicTimerFactory: () => new FakeMonotonicTimer(),
                releaseResource: (_, _) =>
                    Result<Unit>.Success(Unit.Value));

            internal Fixture(string root, string session, FakeClock clock, FakeEditorState editor)
            {
                _root = root;
                _clock = clock;
                _editor = editor;
                Store = new FileRunStore(root, session);
                Coordinator = new RunCoordinator(
                    Store,
                    (runId, plan, document, actor) =>
                        Store.CreateRun(runId, plan, document, actor),
                    editor,
                    clock,
                    () => Snapshot(),
                    () => CoordinatorRunLock.TryAcquire(_root),
                    session);
            }

            internal string StoreRoot => _root;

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
                    null, new string(hashSeed, 64), new string((char)(hashSeed + 1), 64)));
            }
        }

        private static JsonValue Json(string text)
        {
            var parsed = JsonValue.Parse(text);
            Assert.IsTrue(parsed.Ok, $"Fixture JSON was rejected: {text}");
            return parsed.Value!;
        }

        // ── Dummy operations ────────────────────────────────────────────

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

        /// <summary>Immediate marker: logs <c>execute:&lt;id&gt;</c> and
        /// sets its <c>mark</c> output — the sibling step the refused
        /// wait must leave Skipped.</summary>
        private sealed class MarkerOperation : OpBase
        {
            private readonly List<string> _events;
            private readonly string _id;

            internal MarkerOperation(string id, List<string> events)
            {
                _id = id;
                _events = events;
                Descriptor = Op.Define(id, 1)
                    .Summary("Marks execution order.")
                    .Output("mark", "core.String")
                    .Effects(EffectNames.Read)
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

        /// <summary>A Waitable whose Poll enforces the §G4 refusal
        /// contract on its resumeToken: only the exact token shape it
        /// itself writes — <c>{"tick": &lt;int&gt;}</c> — is honored. A
        /// null token is ArgumentNullException and any other shape is
        /// ArgumentException, the same refusal the wait conditions give
        /// a foreign or malformed token; the runner must surface it as
        /// OW-RUN-006 rather than misjudge it. Every Poll records the
        /// token it saw.</summary>
        private sealed class TokenGuardingOperation : OpBase
        {
            private readonly List<JsonValue?> _seenTokens;

            internal TokenGuardingOperation(string id, List<JsonValue?> seenTokens)
            {
                _seenTokens = seenTokens;
                Descriptor = Op.Define(id, 1)
                    .Summary("Waits, refusing any resumeToken it did not write.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build()
                    with { ExecutionMode = ExecutionMode.Waitable };
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx) =>
                StepResult.Waiting(Json("{\"tick\":0}"), "waiting", 10);

            public override StepResult Poll(StepContext ctx)
            {
                _seenTokens.Add(ctx.ResumeToken);
                if (ctx.ResumeToken is null)
                {
                    throw new ArgumentNullException("resumeToken");
                }
                if (ctx.ResumeToken.ToToken() is not JObject token ||
                    token["tick"] is not JValue { Type: JTokenType.Integer })
                {
                    throw new ArgumentException(
                        "The journaled resumeToken is not one this Operation wrote.");
                }
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }
        }

        // ── Plan builders ───────────────────────────────────────────────

        private static PlanStep Step(
            int index, string nodeId, string operationId, char hashSeed,
            IReadOnlyDictionary<string, string>? outputTypes = null,
            IReadOnlyDictionary<string, int>? transitions = null,
            int timeoutSeconds = 30) =>
            new PlanStep(
                index, nodeId, operationId, 1,
                new string(hashSeed, 64), new string((char)(hashSeed + 1), 64),
                new Dictionary<string, InputSource>(),
                outputTypes ?? new Dictionary<string, string>(),
                transitions ?? new Dictionary<string, int> { ["next"] = -1 },
                Array.Empty<string>(),
                timeoutSeconds, new RetryPolicy(),
                OpWeave.Core.Operations.Idempotency.Idempotent);

        // The fully revalidatable Plan of the sibling suites: planHash is
        // the real SHA-256 over the same PlanHashInputParts the compiler
        // uses, so the real FileRunStore accepts the Run.
        private static CompiledPlan Plan(PlanStep[] steps)
        {
            var stepList = new List<PlanStep>(steps);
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
                ["steps"] = PlanHashInputParts.Steps(stepList),
                ["transitions"] = PlanHashInputParts.Transitions(stepList),
                ["retry"] = PlanHashInputParts.Retry(stepList),
                ["timeouts"] = PlanHashInputParts.Timeouts(stepList),
                ["requiredEffects"] = PlanHashInputParts.RequiredEffects(
                    stepList, Array.Empty<ApprovalRequirement>()),
                ["usedOperationFingerprints"] =
                    PlanHashInputParts.OperationFingerprints(stepList),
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
                inputsValue,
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
                nodes.Add(new NodeData { Id = id, Operation = "test.dummy", Version = 1 });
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
                plan, Doc("n1", "n2"), ActorKind.Agent, new AcceptOptions(null, false));
            Assert.IsTrue(accepted.Ok, "acceptance failed");
            return accepted.Value!.RunId;
        }

        private static void Ticks(Fixture fixture, int count)
        {
            for (var i = 0; i < count; i++)
            {
                Assert.IsTrue(fixture.Loop.Tick().Ok, $"Tick {i} failed.");
            }
        }

        private static string JournalPath(Fixture fixture, string runId) =>
            Path.Combine(fixture.StoreRoot, "Runs", runId, "journal.ndjson");

        private static List<JournalRecord> RecordsOfType(
            List<JournalRecord> records, JournalRecordType type) =>
            records.FindAll(record => record.Type == type);

        private static List<JournalRecord> JournalRecords(Fixture fixture, string runId)
        {
            var records = new List<JournalRecord>();
            var lines = File.ReadAllLines(JournalPath(fixture, runId));
            for (var i = 1; i < lines.Length; i++)
            {
                var read = JournalCodec.ReadRecord(lines[i], i);
                if (read.Status == JournalLineStatus.Decoded)
                {
                    records.Add(read.Record!);
                }
            }
            return records;
        }

        private RunSnapshot Load(string runId)
        {
            var loaded = new FileRunStore(_root, "reload-check").Load(runId);
            Assert.IsTrue(loaded.Ok, "Load failed.");
            return loaded.Value!;
        }

        private static JObject LastStepWaitingData(Fixture fixture, string runId) =>
            (JObject)RecordsOfType(
                JournalRecords(fixture, runId), JournalRecordType.StepWaiting)
                .Last().Data.ToToken();

        // The interrupted session's last durable act: a second
        // StepWaiting for the same step and attempt — the §F2
        // attempt-durability re-record shape — carrying the data payload
        // the scenario needs. The envelope and CRC are written by the
        // real store, so only the data semantics vary.
        private static void AppendStepWaitingData(
            Fixture fixture, string runId, JsonValue data)
        {
            var last = RecordsOfType(
                JournalRecords(fixture, runId), JournalRecordType.StepWaiting).Last();
            var appended = fixture.Store.Append(
                runId,
                new JournalRecord(
                    last.Seq + 1, last.Ts, last.Session,
                    JournalRecordType.StepWaiting, last.Step, last.Attempt, data),
                Durability.Flushed);
            Assert.IsTrue(appended.Ok, "the crafted StepWaiting could not be appended.");
        }

        // ── Matrix rows ─────────────────────────────────────────────────

        // A journaled resumeToken whose shape the resuming Operation
        // never wrote is refused like any §G4 foreign token — the
        // refusal is the Operation's own exception, so the runner ends
        // the step OW-RUN-006 and the Run Failed. Never a silent success
        // and never NeedsReview: the journal left exactly one
        // unambiguous Waiting step.
        [Test]
        public void ResumePollRefusedForeignToken_FailsOwRun006()
        {
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            live.Register(() => new TokenGuardingOperation("test.cr.wait", seen), 'd');
            live.Register(() => new MarkerOperation("test.cr.mark", live.Events), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.cr.wait", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 },
                    timeoutSeconds: 600),
                Step(1, "n2", "test.cr.mark", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // Execute -> StepWaiting{resumeToken {"tick":0}}
            // The persisted re-record a foreign writer left: complete §F2
            // payload, latest foreign resumeToken and the ORIGINAL deadline
            // preserved byte-for-byte (a re-record never extends the wait).
            var foreignData = LastStepWaitingData(live, runId);
            foreignData["resumeToken"] = JObject.Parse("{\"v\":1}");
            AppendStepWaitingData(live, runId, JsonValue.From(foreignData));

            var before = Load(runId);
            Assert.AreEqual(StepState.Waiting, before.Steps[0].State);
            Assert.AreEqual("{\"v\":1}", before.Steps[0].ResumeToken!.CanonicalText);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new TokenGuardingOperation("test.cr.wait", seen), 'd');
            fresh.Register(() => new MarkerOperation("test.cr.mark", fresh.Events), 'e');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok, "resume failed");
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 1);

            var after = Load(runId);
            Assert.AreEqual(RunState.Failed, after.State);
            Assert.AreEqual(StepState.Failed, after.Steps[0].State);
            Assert.AreEqual("OW-RUN-006", after.Steps[0].FailureCode);
            Assert.AreEqual(
                StepState.Skipped, after.Steps[1].State,
                "the sibling step is Skipped once the refused wait fails the Run");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                0, RecordsOfType(journal, JournalRecordType.StepNeedsReview).Count,
                "a refused token is never reinterpreted as NeedsReview");
            var failed = RecordsOfType(journal, JournalRecordType.StepFailed);
            Assert.AreEqual(1, failed.Count);
            Assert.AreEqual("OW-RUN-006", (string?)failed[0].Data.ToToken()["error"]);
            Assert.AreEqual(
                "{\"v\":1}", seen.Last()!.CanonicalText,
                "Poll saw exactly the journaled foreign token — nothing re-invented it");
            Assert.AreEqual(
                0, fresh.Events.Count(e => e == "execute:test.cr.mark"),
                "the sibling step never ran");
        }

    }
}
