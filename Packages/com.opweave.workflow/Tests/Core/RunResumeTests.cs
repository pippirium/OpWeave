#nullable enable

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
using OpWeave.Core.Recovery;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// [Core] tests for the SPEC §F4 resume driver of T-W1.8-08
    /// (local:T-W1.8-08:core-resume): the Runner state and the §E5
    /// ValueStore are rebuilt purely from the journal — the last
    /// state-changing step record decides (StepSucceeded → Transitions,
    /// StepWaiting → Poll on a fresh Operation instance from the
    /// resumeToken alone, a decided retry → Running at the recorded
    /// attempt after not-before, a bare StepStarted → the single §F5
    /// table) — while every uncertain journal ends NeedsReview and no
    /// completed step ever re-runs. The suite drives the SPEC §F2 test 2
    /// replay check, the §C2 test 2 resumeToken-only Poll, the §N.4
    /// test 2 reordered-Transitions Plan and the fresh-loop reload
    /// fixtures: an interrupted finish releases a Run resource exactly
    /// once (a), a retry backoff resumes at the recorded attempt after
    /// not-before (b), a resumed step uses the restored Run resource and
    /// it is released once (c), and a resumed Waiting keeps its
    /// journaled deadline (d, SPEC §E6 item 1). Fixtures use a real
    /// <see cref="FileRunStore"/> over a temp root, a real
    /// <see cref="CoordinatorRunLock"/> and dummy Operations; journal
    /// truncation simulates the interruption. The same sources run under
    /// dotnet and Unity Mono.
    /// </summary>
    internal sealed class RunResumeTests
    {
        private const string Session = "session-resume-test";
        private const string Session2 = "session-resume-test-2";
        private const string WorkflowId = "example.resume";

        private string _root = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(
                Path.GetTempPath(), "OpWeave.Resume." + Guid.NewGuid().ToString("N"));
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

        /// <summary>
        /// The deterministic per-Tick monotonic timer (T-W1.8-10): every
        /// Elapsed read advances by the fixture-set amount — drives the
        /// §E3 tick budget independently of real time, so a JIT, GC or
        /// Editor stall can no longer leave a Tick's steps unstarted.
        /// </summary>
        private sealed class FakeMonotonicTimer : IMonotonicTimer
        {
            private readonly int _advancePerReadMs;
            private TimeSpan _elapsed;

            internal FakeMonotonicTimer(int advancePerReadMs) =>
                _advancePerReadMs = advancePerReadMs;

            public TimeSpan Elapsed
            {
                get
                {
                    _elapsed += TimeSpan.FromMilliseconds(_advancePerReadMs);
                    return _elapsed;
                }
            }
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
        /// is the post-reload world of the interruption tests.</summary>
        private sealed class Fixture
        {
            private readonly string _root;
            internal readonly FileRunStore Store;
            internal readonly FakeClock Clock;
            internal readonly FakeEditorState Editor;
            internal readonly List<RegisteredOperation> Operations =
                new List<RegisteredOperation>();
            internal readonly Dictionary<string, Func<IOperation>> OpFactories =
                new Dictionary<string, Func<IOperation>>(StringComparer.Ordinal);
            internal readonly List<RunResource> Released = new List<RunResource>();
            internal readonly List<string> Events = new List<string>();
            internal readonly RunCoordinator Coordinator;
            internal Func<Result<PlanEnvironment>> CaptureEnvironment =
                DescriptorTestFixtures.CaptureCurrentEnvironment;
            private RunLoop? _loop;

            /// <summary>
            /// Added to every Elapsed read of the fake monotonic timer the
            /// RunLoop creates for a Tick — 0 keeps the §E3 tick budget
            /// deterministic (T-W1.8-10).
            /// </summary>
            internal int MonotonicAdvancePerReadMs;

            /// <summary>The static input types of the step context built last
            /// (SPEC §0.6 SG-06).</summary>
            internal IReadOnlyDictionary<string, string> InputTypes =
                new Dictionary<string, string>();

            // The Loop binds its operation snapshot at construction — lazily,
            // after the fixture's Operations are registered (a Reload-style
            // rebuild resolves from the registry then in force).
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
                captureEnvironment: CaptureEnvironment,
                monotonicTimerFactory: () =>
                    new FakeMonotonicTimer(MonotonicAdvancePerReadMs),
                releaseResource: (_, resource) =>
                {
                    Released.Add(resource);
                    return Result<Unit>.Success(Unit.Value);
                },
                stepContextFactory: request =>
                {
                    InputTypes = request.InputTypes;
                    return new JsonStepContext(
                        request.Inputs, request.Changes, request.Log, request.ResumeToken,
                        resources: request.Resources);
                });

            private RunRecoveryEngine? _engine;

            // The SPEC §F4 startup pass over this session's Runner objects —
            // the production caller of the resume driver the decided-cancelled
            // corrections must be reachable through (F-R1-1). Its lock source
            // is the real OS acquisition and the handle-held exclusion proves
            // the recorded owner's end (SPEC §E2 item 3), like the Unity
            // wiring.
            internal RunRecoveryEngine Engine => _engine ??= new RunRecoveryEngine(
                Coordinator,
                Loop,
                Store,
                () => CoordinatorRunLock.TryAcquire(_root),
                () => true);

            internal Fixture(string root, string session, FakeClock clock, FakeEditorState editor)
            {
                _root = root;
                Clock = clock;
                Editor = editor;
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

            // Every resolve mints a NEW instance — the SPEC §C2 items 3–4
            // contract: no step state survives outside the resumeToken.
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
        /// sets its <c>mark</c> output; Idempotency is parameterized.</summary>
        private sealed class MarkerOperation : OpBase
        {
            private readonly List<string> _events;
            private readonly string _id;
            private readonly string _mark;

            internal MarkerOperation(
                string id, List<string> events, Idempotency? idempotency = null,
                string? mark = null)
            {
                _id = id;
                _events = events;
                _mark = mark ?? "done:" + id;
                Descriptor = Op.Define(id, 1)
                    .Summary("Marks execution order.")
                    .Output("mark", "core.String")
                    .Effects(EffectNames.Read)
                    .Idempotency(idempotency ?? Idempotency.Idempotent)
                    .Build();
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                _events.Add("execute:" + _id);
                ctx.SetOutput("mark", _mark);
                return StepResult.Succeeded();
            }
        }

        /// <summary>A Reconcilable whose Reconcile verdict is scripted —
        /// counts the calls and captures the snapshot it was given.</summary>
        private sealed class ReconcilingOperation : OpBase
        {
            private readonly ReconcileResult _verdict;
            private readonly string _id;
            private readonly List<string> _events;

            internal ReconcilingOperation(
                string id, List<string> events, ReconcileResult verdict)
            {
                _id = id;
                _events = events;
                _verdict = verdict;
                Descriptor = Op.Define(id, 1)
                    .Summary("Reconciles with a scripted verdict.")
                    .Output("mark", "core.String")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Reconcilable)
                    .Build();
            }

            public override OperationDescriptor Descriptor { get; }
            internal int ReconcileCalls;
            internal JsonValue? SeenSnapshot;

            public override StepResult Execute(StepContext ctx)
            {
                _events.Add("execute:" + _id);
                ctx.SetOutput("mark", "done:" + _id);
                return StepResult.Succeeded();
            }

            public override ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot)
            {
                ReconcileCalls++;
                SeenSnapshot = snapshot;
                return _verdict;
            }
        }

        /// <summary>A Waitable that completes after a fixed number of
        /// polls: Execute and every poll but the last return Waiting with
        /// a counter resumeToken; the last sets its output. Each Poll
        /// records the resumeToken it saw — the SPEC §C2 test 2 evidence
        /// that a fresh instance resumes from the token alone.</summary>
        private sealed class WaitOnceOperation : OpBase
        {
            private readonly List<JsonValue?> _seenTokens;

            internal WaitOnceOperation(string id, List<JsonValue?> seenTokens, int polls = 2)
            {
                _seenTokens = seenTokens;
                Descriptor = Op.Define(id, 1)
                    .Summary("Waits, then completes from the resumeToken.")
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
                var tick = (int?)ctx.ResumeToken?.ToToken()["tick"] ?? 0;
                if (tick < 1)
                {
                    return StepResult.Waiting(
                        Json("{\"tick\":" + (tick + 1) + "}"), "waiting", 10);
                }
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }
        }

        /// <summary>A Waitable that reads its input in Execute and in the one
        /// Poll that completes it — the workflow-input-default resume
        /// fixture.</summary>
        private sealed class InputWaitOperation : OpBase
        {
            private readonly List<string> _seen;

            internal InputWaitOperation(string id, List<string> seen)
            {
                _seen = seen;
                Descriptor = Op.Define(id, 1)
                    .Summary("Waits, reading its input on every call.")
                    .Input("name", "core.String", required: true)
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build()
                    with { ExecutionMode = ExecutionMode.Waitable };
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                _seen.Add("execute:" + ctx.Get<string>("name"));
                return StepResult.Waiting(Json("\"t0\""), "waiting", 10);
            }

            public override StepResult Poll(StepContext ctx)
            {
                _seen.Add("poll:" + ctx.Get<string>("name"));
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }
        }

        /// <summary>A Waitable that notes the static type and the value of
        /// every input port on each call. Its port types are wider than the
        /// workflow inputs bound to them.</summary>
        private sealed class BoundInputsOperation : OpBase
        {
            private readonly Fixture _fixture;

            internal BoundInputsOperation(Fixture fixture)
            {
                _fixture = fixture;
                Descriptor = Op.Define("test.rs.bound", 1)
                    .Summary("Notes its input ports on every call.")
                    .Input("given", "core.String", required: true)
                    .Input("fallback", "core.Float", required: true)
                    .Input("omitted", "core.String", required: false)
                    .Input("target", "unity.ObjectRef", required: true)
                    .Input("payload", "core.Json", required: true)
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build()
                    with { ExecutionMode = ExecutionMode.Waitable };
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                Note("execute", ctx);
                return StepResult.Waiting(Json("\"t0\""), "waiting", 10);
            }

            public override StepResult Poll(StepContext ctx)
            {
                Note("poll", ctx);
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }

            public override void Cancel(StepContext ctx) => Note("cancel", ctx);

            private void Note(string call, StepContext ctx) =>
                _fixture.Events.Add(string.Join("\n  ", Descriptor.Inputs.Select(port =>
                    port.Name + ": " +
                    (_fixture.InputTypes.TryGetValue(port.Name, out var type) ? type : "no type") +
                    " = " +
                    (ctx.IsPresent(port.Name)
                        ? ctx.Get<JsonValue>(port.Name).CanonicalText
                        : "missing")).Prepend(call)));
        }

        /// <summary>A Waitable that never completes on its own — the
        /// journaled-deadline expiry fixture; counts Cancel calls.</summary>
        private sealed class ForeverWaitableOperation : OpBase
        {
            internal ForeverWaitableOperation(string id)
            {
                Descriptor = Op.Define(id, 1)
                    .Summary("Waits forever.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build()
                    with { ExecutionMode = ExecutionMode.Waitable };
            }

            public override OperationDescriptor Descriptor { get; }
            internal int CancelCalls;

            public override StepResult Execute(StepContext ctx) =>
                StepResult.Waiting(Json("\"t0\""), "waiting", 10);

            public override StepResult Poll(StepContext ctx) =>
                StepResult.Waiting(Json("\"t1\""), "waiting", 10);

            public override void Cancel(StepContext ctx) => CancelCalls++;
        }

        /// <summary>An Immediate that fails retryable a fixed number of
        /// times before succeeding — the retry-backoff resume fixture.</summary>
        private sealed class FlakyOperation : OpBase
        {
            private readonly int _failures;
            private readonly List<string> _events;
            private readonly string _id;

            internal FlakyOperation(string id, List<string> events, int failures)
            {
                _id = id;
                _events = events;
                _failures = failures;
                Descriptor = Op.Define(id, 1)
                    .Summary("Fails, then succeeds.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public override OperationDescriptor Descriptor { get; }
            internal int ExecuteCalls;

            public override StepResult Execute(StepContext ctx)
            {
                ExecuteCalls++;
                if (ExecuteCalls <= _failures)
                {
                    return StepResult.Failed(ErrorCodes.Create(
                        ErrorCodes.OW_UNITY_008, "A transient failure.", retryable: true));
                }
                _events.Add("execute:" + _id);
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }
        }

        /// <summary>Immediate that acquires one Run resource then
        /// succeeds — the interrupted-finish release fixture (a).</summary>
        private sealed class ResourceMarkerOperation : OpBase
        {
            private readonly string _id;

            internal ResourceMarkerOperation(string id)
            {
                _id = id;
                Descriptor = Op.Define(id, 1)
                    .Summary("Acquires a Run resource.")
                    .Output("mark", "core.String")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                ((IRunResourceRegistry)ctx).Acquire(
                    "editing_contents", Json("{\"guid\":\"" + _id + "\"}"));
                ctx.SetOutput("mark", "done:" + _id);
                return StepResult.Succeeded();
            }
        }

        /// <summary>A Waitable that acquires a Run resource in Execute
        /// then waits; the resumed Poll RELEASES it through the restored
        /// resource registry — the outstanding-resource resume fixture (c).</summary>
        private sealed class ResourceWaitableOperation : OpBase
        {
            private readonly string _id;
            private readonly List<string> _events;

            internal ResourceWaitableOperation(string id, List<string> events)
            {
                _id = id;
                _events = events;
                Descriptor = Op.Define(id, 1)
                    .Summary("Holds a Run resource while waiting.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build()
                    with { ExecutionMode = ExecutionMode.Waitable };
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                ((IRunResourceRegistry)ctx).Acquire(
                    "editing_contents", Json("{\"guid\":\"" + _id + "\"}"));
                return StepResult.Waiting(Json("\"t0\""), "holding", 10);
            }

            public override StepResult Poll(StepContext ctx)
            {
                // The restored entry proves usable: releasing it through
                // the registry journals the single resource_released.
                ((IRunResourceRegistry)ctx).Release(
                    "editing_contents", Json("{\"guid\":\"" + _id + "\"}"));
                _events.Add("released:" + _id);
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }
        }

        /// <summary>A Reconcilable Immediate whose first
        /// <paramref name="failures"/> Execute calls — counted across
        /// instances, since the factory mints a new one per resolve —
        /// fail retryable and whose Reconcile dequeues a shared scripted
        /// verdict: the review-retry recovery fixture, where durable
        /// failure and verdict state outlive a session.</summary>
        private sealed class ScriptFailReconcilingOperation : OpBase
        {
            private readonly int[] _calls;
            private readonly int _failures;
            private readonly Queue<ReconcileResult> _verdicts;

            internal ScriptFailReconcilingOperation(
                string id, int[] calls, int failures, Queue<ReconcileResult> verdicts)
            {
                _calls = calls;
                _failures = failures;
                _verdicts = verdicts;
                Descriptor = Op.Define(id, 1)
                    .Summary("Fails retryable, then succeeds.")
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Reconcilable)
                    .Build();
            }

            public override OperationDescriptor Descriptor { get; }

            public override StepResult Execute(StepContext ctx)
            {
                _calls[0]++;
                if (_calls[0] <= _failures)
                {
                    return StepResult.Failed(ErrorCodes.Create(
                        ErrorCodes.OW_UNITY_008, "A transient failure.", retryable: true));
                }
                ctx.SetOutput("done", true);
                return StepResult.Succeeded();
            }

            public override ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                _verdicts.Count == 0
                    ? new ReconcileResult.Unknown("No scripted verdict left.")
                    : _verdicts.Dequeue();
        }

        // ── Plan builders ───────────────────────────────────────────────

        private static PlanStep Step(
            int index, string nodeId, string operationId, char hashSeed,
            IReadOnlyDictionary<string, InputSource>? inputs = null,
            IReadOnlyDictionary<string, string>? outputTypes = null,
            IReadOnlyDictionary<string, int>? transitions = null,
            int timeoutSeconds = 30,
            RetryPolicy? retry = null,
            Idempotency? idempotency = null) =>
            new PlanStep(
                index, nodeId, operationId, 1,
                new string(hashSeed, 64), new string((char)(hashSeed + 1), 64),
                inputs ?? new Dictionary<string, InputSource>(),
                outputTypes ?? new Dictionary<string, string>(),
                transitions ?? new Dictionary<string, int> { ["next"] = -1 },
                Array.Empty<string>(),
                timeoutSeconds, retry ?? new RetryPolicy(),
                idempotency ?? OpWeave.Core.Operations.Idempotency.Idempotent);

        private static JObject EnvironmentJson()
        {
            var environment = DescriptorTestFixtures.CurrentEnvironment.ToPlanHashInputObject();
            return environment;
        }

        // A fully revalidatable Plan for the real FileRunStore: the §D0.1
        // planHashInput is built by the same PlanHashInputParts the
        // compiler uses and planHash is its real SHA-256.
        private static CompiledPlan Plan(
            PlanStep[] steps,
            PlanOutput[]? outputs = null,
            JsonValue? inputs = null,
            ApprovalRequirement[]? approvals = null,
            JObject? environment = null,
            JArray? declaredInputs = null)
        {
            var stepList = new List<PlanStep>(steps);
            var inputsValue = inputs ?? Json("{}");
            declaredInputs ??= new JArray();
            var approvalList = approvals ?? Array.Empty<ApprovalRequirement>();
            var hashInput = JsonValue.From(new JObject
            {
                ["canonicalJsonVersion"] = 1,
                ["resolvedWorkflow"] = new JObject
                {
                    ["id"] = WorkflowId,
                    ["inputs"] = declaredInputs,
                    ["outputs"] = new JArray(),
                },
                ["executionInputs"] = PlanHashInputParts.ExecutionInputs(
                    declaredInputs.Select(input => (string)input["id"]!).ToArray(),
                    inputsValue.ToToken()),
                ["steps"] = PlanHashInputParts.Steps(stepList),
                ["transitions"] = PlanHashInputParts.Transitions(stepList),
                ["retry"] = PlanHashInputParts.Retry(stepList),
                ["timeouts"] = PlanHashInputParts.Timeouts(stepList),
                ["requiredEffects"] = PlanHashInputParts.RequiredEffects(
                    stepList, approvalList),
                ["usedOperationFingerprints"] =
                    PlanHashInputParts.OperationFingerprints(stepList),
                ["usedTypeFingerprints"] = new JArray(),
                ["usedCodecFingerprints"] = new JArray(),
                ["environmentIdentifiers"] = environment ?? EnvironmentJson(),
            });
            return new CompiledPlan(
                "plan_01J00000000000000000000000",
                CanonicalJson.Sha256(hashInput.ToToken()),
                WorkflowId, new string('b', 64), new string('c', 64),
                inputsValue,
                steps,
                outputs ?? Array.Empty<PlanOutput>(),
                Array.Empty<string>(), new List<ApprovalRequirement>(approvalList),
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

        private static string AcceptRun(
            Fixture fixture, CompiledPlan plan, WorkflowDocument? document = null)
        {
            var accepted = fixture.Coordinator.Accept(
                plan, document ?? Doc("n1", "n2", "n3"), ActorKind.Agent,
                new AcceptOptions(null, false));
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

        /// <summary>The interruption point: the journal is truncated back
        /// to the header plus <paramref name="records"/> record lines —
        /// every later record never reached disk.</summary>
        private static void TruncateJournal(Fixture fixture, string runId, int records)
        {
            fixture.Store.FlushPending();
            var journal = JournalPath(fixture, runId);
            var lines = File.ReadAllLines(journal);
            File.WriteAllLines(journal, lines.Take(1 + records));
        }

        private static List<JournalRecord> RecordsOfType(
            List<JournalRecord> records, JournalRecordType type) =>
            records.FindAll(record => record.Type == type);

        // Reads the journal back into decoded records for assertions.
        private static List<JournalRecord> JournalRecords(Fixture fixture, string runId) =>
            DecodeRecords(File.ReadAllLines(JournalPath(fixture, runId)));

        // Decodes the record lines of a journal image (header at index 0) —
        // used both for the on-disk journal and for an in-memory prefix a
        // boundary sweep is about to interrupt at.
        private static List<JournalRecord> DecodeRecords(IReadOnlyList<string> lines)
        {
            var records = new List<JournalRecord>();
            for (var i = 1; i < lines.Count; i++)
            {
                var read = JournalCodec.ReadRecord(lines[i], i);
                if (read.Status == JournalLineStatus.Decoded)
                {
                    records.Add(read.Record!);
                }
            }
            return records;
        }

        // The startup-pass entry point the production Runner host calls:
        // SPEC §F4 item 1's RecoverAtStartup — never a direct Loop.Resume,
        // which is what made the F-R1-1 corrections reachable only in tests.
        private static RunRecoveryReport Recover(Fixture fixture)
        {
            var recovered = fixture.Engine.RecoverAtStartup(null);
            Assert.IsTrue(
                recovered.Ok,
                "the recovery pass failed: " +
                string.Join("; ", recovered.Diagnostics.Select(
                    d => d is null ? "<null>" : d.Code + " " + d.Message)));
            return recovered.Value!;
        }

        // The raw journal image: byte identity is the proof a later
        // recovery pass appended nothing.
        private static byte[] JournalBytes(Fixture fixture, string runId)
        {
            fixture.Store.FlushPending();
            return File.ReadAllBytes(JournalPath(fixture, runId));
        }

        // Records a lock.json owner exactly as an abnormal end leaves it: the
        // OS handle is dropped (the exclusion frees), the record survives.
        private static void WriteResidue(Fixture fixture, string runId, string session)
        {
            var acquired = CoordinatorRunLock.TryAcquire(fixture.StoreRoot);
            Assert.IsTrue(acquired.Ok, "the probe could not hold the exclusion.");
            var held = acquired.Value!;
            Assert.IsTrue(
                held.WriteState(RunLockState.AcquiredNow(runId, session)).Ok,
                "the probe could not record lock.json.");
            held.Dispose();
        }

        // Empties lock.json the way an orderly Run end does (SPEC §E2
        // item 3): the record an abnormal end left behind is gone while a
        // journal stays unfinished — the torn hand-over that lets the
        // startup pass arbitrate on the journals alone.
        private static void EmptyRecordedLockState(Fixture fixture)
        {
            var acquired = CoordinatorRunLock.TryAcquire(fixture.StoreRoot);
            Assert.IsTrue(acquired.Ok, "the probe could not hold the exclusion.");
            Assert.IsTrue(
                acquired.Value!.Release().Ok,
                "the probe could not empty lock.json.");
        }

        // The runId and editorSessionId lock.json currently records — the
        // owner the §F4 item 6 hand-over re-recorded for this session.
        private static void AssertLockJsonNames(
            Fixture fixture, string runId, string session)
        {
            var path = Path.Combine(fixture.StoreRoot, CoordinatorRunLock.StateFileName);
            var parsed = CanonicalJson.Parse(File.ReadAllText(path));
            Assert.IsTrue(parsed.Ok, "lock.json is not readable JSON.");
            var document = (JObject)parsed.Value!;
            Assert.AreEqual(runId, (string?)document["runId"]);
            Assert.AreEqual(session, (string?)document["editorSessionId"]);
        }

        // The runId lock.json currently names, or null when the file is
        // absent or empty (the orderly end's zero-length record).
        private static string? LockJsonRunId(Fixture fixture)
        {
            var path = Path.Combine(fixture.StoreRoot, CoordinatorRunLock.StateFileName);
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                return null;
            }
            var parsed = CanonicalJson.Parse(File.ReadAllText(path));
            Assert.IsTrue(parsed.Ok, "lock.json is not readable JSON.");
            return (string?)((JObject)parsed.Value!)["runId"];
        }

        // The snapshot a RELOAD sees — always a fresh FileRunStore over the
        // on-disk journal; a store instance that appended the records keeps
        // its own fold cache and would hide a truncation.
        private RunSnapshot Load(string runId)
        {
            var loaded = new FileRunStore(_root, "reload-check").Load(runId);
            Assert.IsTrue(loaded.Ok, "Load failed.");
            return loaded.Value!;
        }

        // ── T-W1.8-10: the fixture's Tick budget follows the injected timer ──

        // The Unity 6000.0 intermittent failure this remediation removes:
        // with the production StopwatchMonotonicTimer a >50 ms real-time
        // stall inside the first Tick ended it after only part of the
        // reordered §N.4 chain ran, and the "execute:" order assertion
        // saw a partial sequence. The fake timer makes the same budget
        // states deterministic — an exhausted Tick starts nothing, an
        // unspent Tick drives the whole chain — so per-Tick progress no
        // longer depends on wall-clock time.
        [Test]
        public void TickProgressFollowsTheInjectedMonotonicTimer()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.tk.s0", live.Events), 'd');
            live.Register(() => new MarkerOperation("test.tk.s1", live.Events), 'e');
            live.Register(() => new MarkerOperation("test.tk.s2", live.Events), 'c');
            var steps = new[]
            {
                Step(0, "n1", "test.tk.s0", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 2 }),
                Step(1, "n2", "test.tk.s1", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
                Step(2, "n3", "test.tk.s2", 'c',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
            };
            var runId = AcceptRun(live, Plan(steps));

            // An exhausted budget defers every pending step — the failure
            // mode the real timer produced intermittently.
            live.MonotonicAdvancePerReadMs = RunLoop.DefaultTickBudgetMs;
            Ticks(live, 1);
            var stalled = Load(runId);
            Assert.AreEqual(RunState.Running, stalled.State);
            Assert.AreEqual(
                0, stalled.Steps.Count,
                "an exhausted Tick leaves every step without a journal record");
            Assert.AreEqual(0, live.Events.Count, "no Operation ran in the Tick");

            // A fresh Tick whose timer stays under the budget drives the
            // whole §N.4 test 2 chain, whatever real time passed while
            // the Run was alive.
            live.MonotonicAdvancePerReadMs = 0;
            Ticks(live, 1);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(
                new[] { "execute:test.tk.s0", "execute:test.tk.s2", "execute:test.tk.s1" },
                live.Events.Where(e => e.StartsWith("execute:")).ToArray());
        }

        // ── SPEC §F2 test 2 + §F4 item 5: replay equals the live state ──

        [Test]
        public void ReplayEqualsLiveStateAndResumeContinuesAfterSuccess()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.rs.m1", live.Events), 'd');
            live.Register(() => new MarkerOperation("test.rs.m2", live.Events), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.rs.m2", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            // Interrupt after step_succeeded(0): accepted, started,
            // started(0), succeeded(0) — 4 records.
            Ticks(live, 1);
            TruncateJournal(live, runId, 4);
            var before = Load(runId);
            Assert.AreEqual(RunState.Running, before.State);
            Assert.AreEqual(1, before.Steps.Count);
            Assert.AreEqual(StepState.Succeeded, before.Steps[0].State);
            Assert.AreEqual(
                "done:test.rs.m1",
                before.Steps[0].Outputs!.ToToken()["mark"]!.Value<string>());
            Assert.AreEqual(0, before.LastStepIndex);
            Assert.IsFalse(before.Ended);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.rs.m1", fresh.Events), 'd');
            fresh.Register(() => new MarkerOperation("test.rs.m2", fresh.Events), 'e');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok, "resume failed");
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 3);

            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.IsTrue(after.Ended);
            // The succeeded step was never re-run; step 1 ran exactly once.
            Assert.IsFalse(
                fresh.Events.Contains("execute:test.rs.m1"),
                "the completed step re-ran after resume");
            Assert.AreEqual(1, fresh.Events.Count(e => e == "execute:test.rs.m2"));
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.RunResumed).Count);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.StepStarted)
                    .Count(r => r.Step == 0),
                "only the pre-interruption step_started exists — no re-execution");
        }

        // ── §C2 test 2: Poll resumes on a fresh instance from the token ──

        [Test]
        public void ResumeWaitingPollsFreshInstanceWithResumeTokenOnly_EnvironmentAllMatch()
        {
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            live.Register(() => new WaitOnceOperation("test.rs.wait", seen), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.wait", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    timeoutSeconds: 600),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // Execute -> StepWaiting{token {"tick":0}}
            var before = Load(runId);
            Assert.AreEqual(StepState.Waiting, before.Steps[0].State);
            Assert.AreEqual(
                "{\"tick\":0}", before.Steps[0].ResumeToken!.CanonicalText);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new WaitOnceOperation("test.rs.wait", seen), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 1);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 3);

            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            // A fresh instance saw exactly the journaled token — and only
            // the token (never the dropped step state).
            Assert.GreaterOrEqual(seen.Count, 1);
            Assert.AreEqual("{\"tick\":0}", seen[0]!.CanonicalText);
        }

        // SPEC §A6 / §E5: a step bound to an omitted workflow input reads the
        // same declared default before the reload and after it — the resumed
        // Poll gets it from the stored plan.json, not from session state.
        [Test]
        public void ResumeWaitingStepReadsTheSameWorkflowInputDefault()
        {
            var seen = new List<string>();
            var live = NewFixture();
            live.Register(() => new InputWaitOperation("test.rs.input", seen), 'd');
            var steps = new[]
            {
                new PlanStep(
                    0, "n1", "test.rs.input", 1, new string('d', 64), new string('e', 64),
                    new Dictionary<string, InputSource> { ["name"] = new FromInput("who") },
                    new Dictionary<string, string> { ["done"] = "core.Bool" },
                    new Dictionary<string, int> { ["next"] = -1 },
                    Array.Empty<string>(),
                    600, new RetryPolicy(), Idempotency.Idempotent),
            };
            var declared = new JArray
            {
                new JObject
                {
                    ["default"] = "default-name",
                    ["id"] = "who",
                    ["required"] = true,
                    ["type"] = "core.String",
                },
            };
            var runId = AcceptRun(live, Plan(steps, declaredInputs: declared));
            Ticks(live, 1);
            Assert.AreEqual(StepState.Waiting, Load(runId).Steps[0].State);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new InputWaitOperation("test.rs.input", seen), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 3);

            Assert.AreEqual(RunState.Succeeded, Load(runId).State);
            Assert.That(seen, Is.EqualTo(new[]
            {
                "execute:default-name", "poll:default-name",
            }));
        }

        // ── SPEC §0.6 SG-06: workflow-input types outlive the session ────

        private const string LiveRoot =
            "{\"handle\":-99,\"kind\":\"gameObject\",\"path\":\"/Root\"}";
        private const string StaleRoot = "{\"kind\":\"gameObject\",\"path\":\"/Root\"}";

        // The second step reads an execution input, a declared default, an
        // optional input nobody supplied, a Ref with a session key and the same
        // Ref as opaque JSON.
        private static string AcceptBoundInputsRun(
            Fixture fixture, params ApprovalRequirement[] approvals)
        {
            var document = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = WorkflowId,
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "n1", Operation = "test.rs.m1", Version = 1 },
                    new NodeData { Id = "n2", Operation = "test.rs.bound", Version = 1 },
                },
                ControlEdges = new List<ControlEdge> { new ControlEdge("n1", "n2") },
                Inputs = new List<WorkflowInput>
                {
                    new WorkflowInput("path", "unity.AssetPath", Required: true),
                    new WorkflowInput("count", "core.Int", Required: false, Json("7")),
                    new WorkflowInput("note", "core.String", Required: false),
                    new WorkflowInput("root", "unity.GameObjectRef", Required: true),
                    new WorkflowInput("data", "core.Json", Required: true),
                },
            }).Value!;
            var steps = new[]
            {
                Step(0, "n1", "test.rs.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.rs.bound", 'e',
                    inputs: new Dictionary<string, InputSource>
                    {
                        ["given"] = new FromInput("path"),
                        ["fallback"] = new FromInput("count"),
                        ["omitted"] = new FromInput("note"),
                        ["target"] = new FromInput("root"),
                        ["payload"] = new FromInput("data"),
                    },
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    timeoutSeconds: 600),
            };
            return AcceptRun(
                fixture,
                Plan(
                    steps,
                    inputs: Json(
                        "{\"path\":\"Assets/A.txt\",\"root\":" + LiveRoot +
                        ",\"data\":" + LiveRoot + "}"),
                    approvals: approvals,
                    declaredInputs: (JArray)document.Canonical.ToToken()["inputs"]!),
                document);
        }

        private static string BoundInputsCall(string call, string root) =>
            call +
            "\n  given: unity.AssetPath = \"Assets/A.txt\"" +
            "\n  fallback: core.Int = 7" +
            "\n  omitted: core.String = missing" +
            "\n  target: unity.GameObjectRef = " + root +
            "\n  payload: core.Json = " + LiveRoot;

        private Fixture BoundInputsSession(string session)
        {
            var fixture = NewFixture(session);
            fixture.Register(() => new MarkerOperation("test.rs.m1", new List<string>()), 'd');
            fixture.Register(() => new BoundInputsOperation(fixture), 'e');
            return fixture;
        }

        // The journal keeps 1 record of an accepted Run, 4 up to the end of the
        // first step and 6 up to the wait of the second.
        [TestCase(1, Session, LiveRoot, "execute", "poll", TestName = "BoundInputs_AfterAReloadOfAQueuedRun")]
        [TestCase(1, Session2, StaleRoot, "execute", "poll", TestName = "BoundInputs_AfterARestartOfAQueuedRun")]
        [TestCase(4, Session, LiveRoot, "execute", "poll", TestName = "BoundInputs_AfterAReloadBeforeTheStep")]
        [TestCase(4, Session2, StaleRoot, "execute", "poll", TestName = "BoundInputs_AfterARestartBeforeTheStep")]
        [TestCase(6, Session, LiveRoot, "poll", TestName = "BoundInputs_AfterAReloadOfTheWaitingStep")]
        [TestCase(6, Session2, StaleRoot, "poll", TestName = "BoundInputs_AfterARestartOfTheWaitingStep")]
        public void ResumedStepReadsItsWorkflowInputsLikeAnUninterruptedOne(
            int records, string session, string root, params string[] calls)
        {
            var live = BoundInputsSession(Session);
            var runId = AcceptBoundInputsRun(live);
            Ticks(live, 1);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(live, 2);
            Assert.AreEqual(RunState.Succeeded, Load(runId).State);
            Assert.AreEqual(
                new[] { BoundInputsCall("execute", LiveRoot), BoundInputsCall("poll", LiveRoot) },
                live.Events);
            TruncateJournal(live, runId, records);
            live.Coordinator.Dispose();

            var fresh = BoundInputsSession(session);
            Assert.IsTrue(fresh.Loop.Resume(runId).Ok, "resume failed");
            Ticks(fresh, 1);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 2);

            Assert.AreEqual(RunState.Succeeded, Load(runId).State);
            Assert.AreEqual(calls.Select(call => BoundInputsCall(call, root)), fresh.Events);
        }

        [Test]
        public void BoundInputs_AfterARestartOfARunWaitingForApproval()
        {
            var live = BoundInputsSession(Session);
            var runId = AcceptBoundInputsRun(
                live, new ApprovalRequirement("n2", "file_write", "test.rs.bound v1"));
            live.Coordinator.Dispose();

            var fresh = BoundInputsSession(Session2);
            Assert.AreEqual(RunState.AwaitingApproval, fresh.Loop.Resume(runId).Value!.State);
            Assert.IsTrue(fresh.Coordinator.Approve(runId, "human reviewer").Ok);
            Ticks(fresh, 1);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 2);

            Assert.AreEqual(RunState.Succeeded, Load(runId).State);
            Assert.AreEqual(
                new[] { BoundInputsCall("execute", StaleRoot), BoundInputsCall("poll", StaleRoot) },
                fresh.Events);
        }

        [TestCase(Session, LiveRoot, TestName = "BoundInputs_CancelAfterAReload")]
        [TestCase(Session2, StaleRoot, TestName = "BoundInputs_CancelAfterARestart")]
        public void CancelAfterAResumeReadsTheWorkflowInputs(string session, string root)
        {
            var live = BoundInputsSession(Session);
            var runId = AcceptBoundInputsRun(live);
            Ticks(live, 1);
            Assert.AreEqual(StepState.Waiting, Load(runId).Steps[1].State);
            live.Coordinator.Dispose();

            var fresh = BoundInputsSession(session);
            Assert.IsTrue(fresh.Loop.Resume(runId).Ok, "resume failed");
            Assert.IsTrue(fresh.Coordinator.Cancel(runId, "stop it").Ok);
            Ticks(fresh, 1);

            Assert.AreEqual(RunState.Cancelled, Load(runId).State);
            Assert.AreEqual(new[] { BoundInputsCall("cancel", root) }, fresh.Events);
        }

        // ── SPEC §F4 item 2 (2026-12-07): recovery environment gate ─────

        private static string AcceptWaitingRun(
            Fixture fixture, List<JsonValue?> seen, JObject environment)
        {
            fixture.Register(() => new WaitOnceOperation("test.env.wait", seen), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.env.wait", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    timeoutSeconds: 600),
            };
            var runId = AcceptRun(fixture, Plan(steps, environment: environment));
            Ticks(fixture, 1);
            Assert.AreEqual(StepState.Waiting, fixture.Store.Load(runId).Value!.Steps[0].State);
            fixture.Coordinator.Dispose();
            return runId;
        }

        private static void AssertEnvironmentNeedsReview(
            Fixture fresh, string runId, Result<RunHandle> resumed, string code)
        {
            Assert.IsTrue(resumed.Ok, "the recovery decision is reported, not a hard failure");
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
            Assert.IsTrue(
                resumed.Diagnostics.Any(d => d.Code == code && d.Severity == Severity.Error),
                "expected " + code + " in the recovery diagnostics");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                0, RecordsOfType(journal, JournalRecordType.RunResumed).Count,
                "the environment gate precedes run_resumed");
            Assert.AreEqual(RunState.NeedsReview, fresh.Store.Load(runId).Value!.State);
        }

        [Test]
        [TestCase("unityVersion")]
        [TestCase("editorOS")]
        [TestCase("activeBuildTarget")]
        [TestCase("scriptingBackend")]
        [TestCase("apiCompatibilityLevel")]
        [TestCase("scriptingDefineSymbols")]
        public void RecoveryEnvironmentSingleKeyMismatchIsNeedsReviewAndDrivesNothing(string key)
        {
            var environment = EnvironmentJson();
            if (key == "scriptingDefineSymbols")
            {
                environment[key] = new JArray("MUTATED_DEFINE");
            }
            else
            {
                environment[key] = "mutated-" + key;
            }
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            var runId = AcceptWaitingRun(live, seen, environment);

            var fresh = NewFixture(Session2);
            var pollSeen = new List<JsonValue?>();
            fresh.Register(() => new WaitOnceOperation("test.env.wait", pollSeen), 'd');
            var resumed = fresh.Loop.Resume(runId);

            AssertEnvironmentNeedsReview(fresh, runId, resumed, ErrorCodes.OW_RUN_015);
            Assert.AreEqual(0, pollSeen.Count, "Poll is never driven after an environment mismatch");
        }

        [Test]
        public void RecoveryEnvironmentMismatchAppliesThroughAutomaticRecoveryPass()
        {
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            var runId = AcceptWaitingRun(live, seen, environment);

            var fresh = NewFixture(Session2);
            var pollSeen = new List<JsonValue?>();
            fresh.Register(() => new WaitOnceOperation("test.env.wait", pollSeen), 'd');
            var report = Recover(fresh);

            var result = report.Runs.Single(r => r.RunId == runId);
            Assert.AreEqual(RunRecoveryOutcome.NeedsReview, result.Outcome);
            Assert.AreEqual(RunState.NeedsReview, result.State);
            Assert.AreEqual(RunState.NeedsReview, fresh.Store.Load(runId).Value!.State);
            Assert.AreEqual(0, pollSeen.Count, "the automatic pass drives no Poll either");
            Assert.AreEqual(
                0, RecordsOfType(JournalRecords(fresh, runId), JournalRecordType.RunResumed).Count);
        }

        [Test]
        public void RecoveryEnvironmentCaptureFailureIsRun015AndDrivesNothing()
        {
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            var runId = AcceptWaitingRun(live, seen, EnvironmentJson());

            var fresh = NewFixture(Session2);
            var pollSeen = new List<JsonValue?>();
            fresh.Register(() => new WaitOnceOperation("test.env.wait", pollSeen), 'd');
            fresh.CaptureEnvironment = () => Result<PlanEnvironment>.Failure(
                ErrorCodes.Create(ErrorCodes.OW_OP_020, "capture failed in the fixture"));
            var resumed = fresh.Loop.Resume(runId);

            AssertEnvironmentNeedsReview(fresh, runId, resumed, ErrorCodes.OW_RUN_015);
            Assert.IsFalse(
                resumed.Diagnostics.Any(d => d.Code == ErrorCodes.OW_OP_020),
                "recovery capture failure is OW-RUN-015, not the new-Plan OW-OP-020");
            Assert.AreEqual(0, pollSeen.Count, "Poll is never driven when capture fails");
        }

        // A persisted inactive Run: accepted but never ticked, so its journal
        // ends at run_accepted in Queued — or AwaitingApproval when the Plan
        // carries an approval. The post-reload fixture registers the same
        // descriptor hash, but the marker events prove whether Execute ran.
        private static string AcceptInactiveEnvironmentRun(
            Fixture fixture, List<string> events, JObject environment, bool requiresApproval)
        {
            const string operationId = "test.env.start";
            fixture.Register(() => new MarkerOperation(operationId, events), 'd');
            var steps = new[]
            {
                Step(0, "n1", operationId, 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = requiresApproval
                ? new[] { new ApprovalRequirement("n1", "file_write", operationId + " v1") }
                : null;
            var runId = AcceptRun(fixture, Plan(
                steps, approvals: approvals, environment: environment));
            var expected = requiresApproval ? RunState.AwaitingApproval : RunState.Queued;
            Assert.AreEqual(expected, fixture.Store.Load(runId).Value!.State);
            fixture.Coordinator.Dispose();
            return runId;
        }

        private static void AssertInactiveEnvironmentNeedsReview(
            Fixture fresh, string runId, Result<Unit> tick, string code, List<string> events)
        {
            Assert.IsTrue(tick.Ok, "the start gate reports the recovery decision on the Tick");
            Assert.IsTrue(
                tick.Diagnostics.Any(d => d.Code == code && d.Severity == Severity.Error),
                "expected " + code + " in the start-gate diagnostics");
            Assert.AreEqual(RunState.NeedsReview, fresh.Store.Load(runId).Value!.State);
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.RunStarted).Count,
                "a mismatched recovered inactive Run never reaches run_started automatically");
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.RunResumed).Count);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.StepStarted).Count,
                "the environment gate precedes every step-driving record");
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.RunFinished).Count,
                "NeedsReview is retained for the human decision, not finished automatically");
            var review = RecordsOfType(journal, JournalRecordType.StepNeedsReview).Single();
            Assert.AreEqual(0, review.Step, "the pre-start review names the first Plan step");
            Assert.IsNull(review.Attempt,
                "the rejected automatic start had no executed attempt");
            Assert.AreEqual(code, (string)review.Data.ToToken()["error"]!);
            Assert.AreEqual(0, events.Count, "no Operation Execute is invoked");
        }

        [Test]
        public void QueuedRecoveryEnvironmentMismatchIsNeedsReviewBeforeStart()
        {
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, environment, requiresApproval: false);

            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            var report = Recover(fresh);
            var recovered = report.Runs.Single(r => r.RunId == runId);
            Assert.AreEqual(RunRecoveryOutcome.Reattached, recovered.Outcome);
            Assert.AreEqual(RunState.Queued, recovered.State,
                "reattachment itself still writes no start or review record");

            var tick = fresh.Loop.Tick();

            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, tick, ErrorCodes.OW_RUN_015, freshEvents);
            Ticks(fresh, 1);
            Assert.AreEqual(
                1, RecordsOfType(JournalRecords(fresh, runId), JournalRecordType.StepNeedsReview).Count,
                "the retained active review blocks the start gate, so the record is written exactly once");
        }

        [Test]
        public void QueuedRecoveryEnvironmentMismatchPrecedesFingerprintCancellation()
        {
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, environment, requiresApproval: false);

            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            // The Registry fingerprint gate would cancel this head (the Plan
            // recorded the 'd' descriptor hash). The strict recovery
            // comparison is evaluated first, so its mismatch is the
            // OW-RUN-015 review rather than an automatic cancellation.
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'x');
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);

            var tick = fresh.Loop.Tick();

            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, tick, ErrorCodes.OW_RUN_015, freshEvents);
            Assert.IsFalse(
                tick.Diagnostics.Any(d => d.Code == ErrorCodes.OW_RUN_011),
                "the fingerprint cancellation never pre-empts the strict environment outcome");
        }

        [Test]
        public void QueuedRecoveryEnvironmentCaptureFailureIsRun015BeforeStart()
        {
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, EnvironmentJson(), requiresApproval: false);

            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            fresh.CaptureEnvironment = () => Result<PlanEnvironment>.Failure(
                ErrorCodes.Create(ErrorCodes.OW_OP_020, "capture failed in the fixture"));
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            Assert.AreEqual(RunState.Queued, reattached.Value!.State,
                "the inactive reattachment is only adoption; enforcement happens before start");

            var tick = fresh.Loop.Tick();

            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, tick, ErrorCodes.OW_RUN_015, freshEvents);
            Assert.IsFalse(
                tick.Diagnostics.Any(d => d.Code == ErrorCodes.OW_OP_020),
                "recovery capture inability is OW-RUN-015, not the new-Plan OW-OP-020");
        }

        [Test]
        public void AwaitingApprovalRecoveryEnvironmentMismatchIsNotWaivedByApproval()
        {
            var environment = EnvironmentJson();
            environment["editorOS"] = "mutated-editorOS";
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, environment, requiresApproval: true);

            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            Assert.AreEqual(RunState.AwaitingApproval, reattached.Value!.State);
            var approved = fresh.Coordinator.Approve(runId, "human reviewer");
            Assert.IsTrue(approved.Ok, "the human approval decision itself remains available");
            Assert.AreEqual(RunState.Queued, approved.Value!.State);
            Assert.AreEqual(0, freshEvents.Count, "approval alone drives nothing");

            var tick = fresh.Loop.Tick();

            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, tick, ErrorCodes.OW_RUN_015, freshEvents);
            Assert.AreEqual(
                1, RecordsOfType(JournalRecords(fresh, runId), JournalRecordType.ApprovalGranted).Count,
                "the human approval is preserved even though it is not an environment waiver");
        }

        [Test]
        public void AwaitingApprovalRecoveryEnvironmentCaptureFailureIsNotWaivedByApproval()
        {
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, EnvironmentJson(), requiresApproval: true);

            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            fresh.CaptureEnvironment = () => Result<PlanEnvironment>.Failure(
                ErrorCodes.Create(ErrorCodes.OW_OP_020, "capture failed in the fixture"));
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            var approved = fresh.Coordinator.Approve(runId, "human reviewer");
            Assert.IsTrue(approved.Ok);

            var tick = fresh.Loop.Tick();

            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, tick, ErrorCodes.OW_RUN_015, freshEvents);
        }

        [Test]
        public void ZeroStepRecoveredInactivePlanFailsClosedWithoutStartOrInventedReview()
        {
            // A valid product workflow always has core.start, so this is only
            // the corrupt/adversarial artifact edge. v1 has no step position
            // able to carry step_needs_review here; the documented decision
            // is fail-closed/no record, never an invented zero-step contract.
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var live = NewFixture();
            var runId = AcceptRun(live, Plan(
                Array.Empty<PlanStep>(), environment: environment));
            Assert.AreEqual(RunState.Queued, live.Store.Load(runId).Value!.State);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            Assert.AreEqual(RunState.Queued, reattached.Value!.State);
            var tick = fresh.Loop.Tick();

            Assert.IsTrue(tick.Ok);
            Assert.IsTrue(tick.Diagnostics.Any(d => d.Code == ErrorCodes.OW_STORE_002));
            Assert.AreEqual(RunState.Queued, fresh.Store.Load(runId).Value!.State,
                "the corrupt zero-step artifact neither starts nor fabricates a review state");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.RunStarted).Count);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.StepNeedsReview).Count);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.StepStarted).Count);
        }

        [Test]
        public void QueuedRecoveryEnvironmentMatchStartsNormally()
        {
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, EnvironmentJson(), requiresApproval: false);

            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            Assert.AreEqual(RunState.Queued, reattached.Value!.State);

            Ticks(fresh, 1);

            Assert.AreEqual(RunState.Succeeded, fresh.Store.Load(runId).Value!.State);
            Assert.AreEqual(1, freshEvents.Count, "a matching recovered Queued Run starts normally");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.RunStarted).Count);
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.StepStarted).Count);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.StepNeedsReview).Count);
        }

        [Test]
        public void InactiveEnvironmentReviewRetryStepIsHumanAuthorityToStart()
        {
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, environment, requiresApproval: false);
            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            var firstTick = fresh.Loop.Tick();
            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, firstTick, ErrorCodes.OW_RUN_015, freshEvents);

            var resolved = fresh.Coordinator.ResolveReview(runId, ReviewDecision.RetryStep);
            Assert.IsTrue(resolved.Ok);
            Assert.AreEqual(RunState.Running, resolved.Value!.State);
            Ticks(fresh, 1);

            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.RunStarted).Count,
                "the human retry decision writes the owed first start before the step");
            var started = RecordsOfType(journal, JournalRecordType.StepStarted).Single();
            Assert.AreEqual(1, started.Attempt,
                "the retried pre-start review enters as its first real attempt");
            Assert.AreEqual(1, freshEvents.Count, "the human decision may drive the step");
            Assert.AreEqual(RunState.Succeeded, fresh.Store.Load(runId).Value!.State);
        }

        [Test]
        public void InactiveEnvironmentReviewRetryStepSurvivesAnotherReloadBeforeStart()
        {
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, environment, requiresApproval: false);
            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            var firstTick = fresh.Loop.Tick();
            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, firstTick, ErrorCodes.OW_RUN_015, freshEvents);
            // Dispose drops only the OS handle, like an Editor shutdown: the
            // journaled pre-start review and its lock.json owner record are
            // what the next session must reconstruct.
            fresh.Coordinator.Dispose();

            var reloadedEvents = new List<string>();
            var reloaded = NewFixture("session-resume-test-3");
            reloaded.Register(() => new MarkerOperation(operationId, reloadedEvents), 'd');
            var report = Recover(reloaded);
            var recovered = report.Runs.Single(r => r.RunId == runId);
            Assert.AreEqual(RunRecoveryOutcome.NeedsReview, recovered.Outcome,
                "the journaled review is re-attached for the human decision, not resumed");
            Assert.AreEqual(RunState.NeedsReview, recovered.State);
            var resolved = reloaded.Coordinator.ResolveReview(runId, ReviewDecision.RetryStep);
            Assert.IsTrue(resolved.Ok);
            Ticks(reloaded, 1);

            var journal = JournalRecords(reloaded, runId);
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.RunStarted).Count,
                "the reloaded coordinator still knows the pre-start review owes run_started");
            Assert.AreEqual(1, reloadedEvents.Count);
            Assert.AreEqual(RunState.Succeeded, reloaded.Store.Load(runId).Value!.State);
        }

        [Test]
        public void InactiveEnvironmentReviewRetryBeforeReloadStartsWithoutRunResumed()
        {
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, environment, requiresApproval: false);
            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            var firstTick = fresh.Loop.Tick();
            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, firstTick, ErrorCodes.OW_RUN_015, freshEvents);
            var resolved = fresh.Coordinator.ResolveReview(runId, ReviewDecision.RetryStep);
            Assert.IsTrue(resolved.Ok);
            // The human decision is durable but no Tick has re-armed it when
            // this session disappears. Recovery must honor that decision —
            // not re-litigate the environment and not fabricate a resume of
            // a Run that never started.
            fresh.Coordinator.Dispose();

            var reloadedEvents = new List<string>();
            var reloaded = NewFixture("session-resume-test-3");
            reloaded.Register(() => new MarkerOperation(operationId, reloadedEvents), 'd');
            var report = Recover(reloaded);
            var recovered = report.Runs.Single(r => r.RunId == runId);
            Assert.AreEqual(RunState.Running, recovered.State);
            Ticks(reloaded, 1);

            var journal = JournalRecords(reloaded, runId);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.RunResumed).Count,
                "a pre-start human retry is not a resume");
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.RunStarted).Count,
                "the owed first start is written before the retried step");
            var started = RecordsOfType(journal, JournalRecordType.StepStarted).Single();
            Assert.AreEqual(1, started.Attempt);
            Assert.AreEqual(1, reloadedEvents.Count);
            Assert.AreEqual(RunState.Succeeded, reloaded.Store.Load(runId).Value!.State);
        }

        [Test]
        public void InactiveEnvironmentReviewAbortCancelsWithoutAStart()
        {
            var environment = EnvironmentJson();
            environment["unityVersion"] = "mutated-unityVersion";
            var liveEvents = new List<string>();
            var live = NewFixture();
            var runId = AcceptInactiveEnvironmentRun(
                live, liveEvents, environment, requiresApproval: false);
            var freshEvents = new List<string>();
            var fresh = NewFixture(Session2);
            const string operationId = "test.env.start";
            fresh.Register(() => new MarkerOperation(operationId, freshEvents), 'd');
            var reattached = fresh.Loop.Resume(runId);
            Assert.IsTrue(reattached.Ok);
            var firstTick = fresh.Loop.Tick();
            AssertInactiveEnvironmentNeedsReview(
                fresh, runId, firstTick, ErrorCodes.OW_RUN_015, freshEvents);

            var resolved = fresh.Coordinator.ResolveReview(runId, ReviewDecision.Abort);
            Assert.IsTrue(resolved.Ok);
            Assert.AreEqual(RunState.Cancelled, resolved.Value!.State);

            var snapshot = fresh.Store.Load(runId).Value!;
            Assert.AreEqual(RunState.Cancelled, snapshot.State);
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.RunStarted).Count);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.StepStarted).Count);
            Assert.AreEqual(0, RecordsOfType(journal, JournalRecordType.StepCancelled).Count,
                "there is no executed attempt to cancel");
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.StepSkipped).Count,
                "the never-started reviewed step closes as unreached");
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.RunFinished).Count);
            Assert.AreEqual(0, freshEvents.Count);
        }

        [Test]
        public void RecoveryEnvironmentDefineOrderAndDuplicatesNormalizeBeforeComparison()
        {
            var environment = EnvironmentJson();
            environment["scriptingDefineSymbols"] = new JArray("ALPHA", "ZETA");
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            var runId = AcceptWaitingRun(live, seen, environment);

            var fresh = NewFixture(Session2);
            var pollSeen = new List<JsonValue?>();
            fresh.Register(() => new WaitOnceOperation("test.env.wait", pollSeen), 'd');
            fresh.CaptureEnvironment = () => Result<PlanEnvironment>.Success(
                new PlanEnvironment(
                    "6000.0.0f1", "windows", "windows", "mono", "netstandard2.1",
                    new[] { "ZETA", "ALPHA", "ALPHA" }));
            var resumed = fresh.Loop.Resume(runId);

            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State,
                "the normalized current define set matches the persisted normalized set");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(1, RecordsOfType(journal, JournalRecordType.RunResumed).Count);
        }

        // ── §E6 item 1 (fixture d): the journaled deadline is kept ──────

        [Test]
        public void ResumeWaitingKeepsJournaledDeadline()
        {
            var live = NewFixture();
            live.Register(() => new ForeverWaitableOperation("test.rs.forever"), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.forever", 'd', timeoutSeconds: 30),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            var before = Load(runId);
            var deadline = before.Steps[0].Deadline;
            Assert.IsNotNull(deadline, "the deadline is journaled");
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            var op = new ForeverWaitableOperation("test.rs.forever");
            fresh.Register(() => op, 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Ticks(fresh, 2);
            Assert.AreEqual(RunState.Running, Load(runId).State);
            Assert.AreEqual(0, op.CancelCalls, "Cancel before the journaled deadline");

            // The deadline was step-start + 30 s, journaled — advancing
            // PAST it expires the wait; a reload must never reset it.
            _clock.Advance(TimeSpan.FromSeconds(31));
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Failed, after.State);
            Assert.AreEqual(1, op.CancelCalls, "Cancel exactly once on expiry");
            var journal = JournalRecords(fresh, runId);
            var failed = RecordsOfType(journal, JournalRecordType.StepFailed);
            Assert.IsTrue(failed.Count > 0);
            Assert.IsTrue(
                ((JObject)failed.Last().Data.ToToken())["error"]!
                    .Value<string>() == "OW-RUN-004");
        }

        // ── Fixture (b): a decided retry resumes after not-before ───────

        [Test]
        public void ResumeRetryBackoffPreservesAttemptAndNotBefore()
        {
            var live = NewFixture();
            live.Register(() => new FlakyOperation("test.rs.flaky", live.Events, 1), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.flaky", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    retry: new RetryPolicy(3, 60_000, 2.0, 60_000)),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // attempt 1 fails retryable -> step_failed{retry{2, notBefore}}
            var before = Load(runId);
            Assert.AreEqual(StepState.Running, before.Steps[0].State);
            Assert.AreEqual(2, before.Steps[0].Attempt);
            Assert.IsNotNull(before.Steps[0].RetryNotBefore);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            var op = new FlakyOperation("test.rs.flaky", fresh.Events, 0);
            fresh.Register(() => op, 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 2);
            Assert.AreEqual(0, op.ExecuteCalls, "the retry fired before not-before");

            _clock.Advance(TimeSpan.FromSeconds(61));
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(1, op.ExecuteCalls);
            var journal = JournalRecords(fresh, runId);
            // The resumed attempt ran at attempt 2 — the journaled value.
            var restarted = RecordsOfType(journal, JournalRecordType.StepStarted);
            Assert.AreEqual(2, restarted.Last().Attempt);
        }

        // ── Fixture (a): interrupted finish releases the resource once ──

        [Test]
        public void ResumeInterruptedFinishReleasesResourceOnce()
        {
            var live = NewFixture();
            live.Register(() => new ResourceMarkerOperation("test.rs.res"), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.res", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            // Interrupt between resource_acquired and Run end: drop the
            // release and the terminal record — 5 records remain
            // (accepted, started, started, acquired, succeeded).
            TruncateJournal(live, runId, 5);
            var before = Load(runId);
            Assert.AreEqual(1, before.OpenResources.Count);
            Assert.IsFalse(before.Ended);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new ResourceMarkerOperation("test.rs.res"), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(0, after.OpenResources.Count);
            Assert.AreEqual(1, fresh.Released.Count, "released exactly once");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.ResourceReleased).Count);
        }

        // ── Fixture (c): the resumed step uses the restored resource ────

        [Test]
        public void ResumeWaitingStepUsesRestoredResourceReleasedOnce()
        {
            var live = NewFixture();
            live.Register(() => new ResourceWaitableOperation("test.rs.resw", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.resw", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // Execute: acquire + StepWaiting — resource outstanding
            var before = Load(runId);
            Assert.AreEqual(1, before.OpenResources.Count);
            Assert.AreEqual(StepState.Waiting, before.Steps[0].State);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new ResourceWaitableOperation("test.rs.resw", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(0, after.OpenResources.Count);
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.ResourceReleased).Count,
                "the restored resource was released exactly once");
            // The resumed step released it through the registry itself —
            // the release seam never double-released.
            Assert.AreEqual(0, fresh.Released.Count);
            Assert.IsTrue(fresh.Events.Contains("released:test.rs.resw"));
        }

        // ── §F5: StepStarted-only branches ──────────────────────────────

        [Test]
        public void ResumeStartedOnlyIdempotentReexecutes()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.rs.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            TruncateJournal(live, runId, 3); // step_started(0) is last
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.rs.m1", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(1, fresh.Events.Count(e => e == "execute:test.rs.m1"));
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(2, RecordsOfType(journal, JournalRecordType.StepStarted).Last().Attempt);
        }

        [Test]
        public void ResumeStartedOnlyUnsafeIsNeedsReview()
        {
            var live = NewFixture();
            live.Register(
                () => new MarkerOperation(
                    "test.rs.unsafe", live.Events, Idempotency.Unsafe),
                'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.unsafe", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    idempotency: Idempotency.Unsafe),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            TruncateJournal(live, runId, 3); // StepStarted only
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new MarkerOperation(
                    "test.rs.unsafe", fresh.Events, Idempotency.Unsafe),
                'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
            Ticks(fresh, 2);
            var after = Load(runId);
            Assert.AreEqual(RunState.NeedsReview, after.State);
            Assert.AreEqual(StepState.NeedsReview, after.Steps[0].State);
            Assert.AreEqual(
                0, fresh.Events.Count(e => e == "execute:test.rs.unsafe"),
                "an Unsafe step is never re-executed");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                0, RecordsOfType(journal, JournalRecordType.RunResumed).Count);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.StepNeedsReview).Count);
        }

        [Test]
        public void ResumeStartedOnlyReconcileUnknownIsNeedsReview()
        {
            var live = NewFixture();
            live.Register(
                () => new ReconcilingOperation(
                    "test.rs.rec", live.Events,
                    new ReconcileResult.Unknown("cannot prove")),
                'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.rec", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    idempotency: Idempotency.Reconcilable),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            TruncateJournal(live, runId, 3);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new ReconcilingOperation(
                    "test.rs.rec", fresh.Events,
                    new ReconcileResult.Unknown("cannot prove")),
                'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
            var after = Load(runId);
            Assert.AreEqual(RunState.NeedsReview, after.State);
            Assert.AreEqual(0, fresh.Events.Count(e => e == "execute:test.rs.rec"));
        }

        [Test]
        public void ResumeStartedOnlyReconcileCompletedAdoptsOutputs()
        {
            var live = NewFixture();
            live.Register(
                () => new ReconcilingOperation(
                    "test.rs.rec", live.Events, new ReconcileResult.NotApplied()),
                'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.rec", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    idempotency: Idempotency.Reconcilable),
                Step(1, "n2", "test.rs.tail", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            live.Register(() => new MarkerOperation("test.rs.tail", live.Events), 'e');
            Ticks(live, 1);
            TruncateJournal(live, runId, 3); // step_started(0) only
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new ReconcilingOperation(
                    "test.rs.rec", fresh.Events,
                    new ReconcileResult.Completed(
                        new Dictionary<string, JsonValue> { ["mark"] = Json("\"adopted\"") })),
                'd');
            fresh.Register(() => new MarkerOperation("test.rs.tail", fresh.Events), 'e');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            // Reconcile's proven outputs were adopted — never re-executed.
            Assert.AreEqual(
                0, fresh.Events.Count(e => e == "execute:test.rs.rec"));
            Assert.AreEqual(
                "adopted",
                after.Steps[0].Outputs!.ToToken()["mark"]!.Value<string>());
            var journal = JournalRecords(fresh, runId);
            var succeeded = RecordsOfType(journal, JournalRecordType.StepSucceeded);
            Assert.IsTrue(
                ((JObject)succeeded.First().Data.ToToken())["reconciled"]!
                    .Value<bool>());
        }

        [Test]
        public void ResumeStartedOnlyReconcileNotAppliedReexecutes()
        {
            var live = NewFixture();
            live.Register(
                () => new ReconcilingOperation(
                    "test.rs.rec", live.Events, new ReconcileResult.NotApplied()),
                'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.rec", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    idempotency: Idempotency.Reconcilable),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            TruncateJournal(live, runId, 3); // step_started(0) only
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            var op = new ReconcilingOperation(
                "test.rs.rec", fresh.Events, new ReconcileResult.NotApplied());
            fresh.Register(() => op, 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            // NotApplied is not adoption: the §F5 consult ran once with the
            // journaled Preflight snapshot and the step re-executed
            // exactly once.
            Assert.AreEqual(1, op.ReconcileCalls);
            Assert.AreEqual("{}", op.SeenSnapshot!.CanonicalText);
            Assert.AreEqual(
                1, fresh.Events.Count(e => e == "execute:test.rs.rec"));
            Assert.AreEqual(
                "done:test.rs.rec",
                after.Steps[0].Outputs!.ToToken()["mark"]!.Value<string>());
            var journal = JournalRecords(fresh, runId);
            // A fresh step_started{attempt:2} is the write-ahead record of
            // the re-execution — journaled before the attempt's first side
            // effect (the outputs its step_succeeded persists).
            var restartedAt = journal.FindIndex(
                r => r.Type == JournalRecordType.StepStarted && r.Attempt == 2);
            var succeededAt = journal.FindIndex(
                r => r.Type == JournalRecordType.StepSucceeded);
            Assert.GreaterOrEqual(
                restartedAt, 0, "the re-execution journaled a fresh step_started");
            Assert.GreaterOrEqual(succeededAt, 0);
            Assert.Less(
                restartedAt, succeededAt,
                "the fresh step_started precedes the re-execution's side effect");
        }

        // ── §N.4 test 2: Transitions drive, never index + 1 ─────────────

        [Test]
        public void ResumeFollowsReorderedTransitionsTable()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.rs.s0", live.Events), 'd');
            live.Register(() => new MarkerOperation("test.rs.s1", live.Events), 'e');
            live.Register(() => new MarkerOperation("test.rs.s2", live.Events), 'c');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.s0", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 2 }),
                Step(1, "n2", "test.rs.s1", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
                Step(2, "n3", "test.rs.s2", 'c',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // s0 -> s2 -> s1 per the table, never index + 1
            Assert.AreEqual(
                new[] { "execute:test.rs.s0", "execute:test.rs.s2", "execute:test.rs.s1" },
                live.Events.Where(e => e.StartsWith("execute:")).ToArray());
            // Interrupt after step_succeeded(2): records accepted, started,
            // started(0), succeeded(0), started(2), succeeded(2).
            TruncateJournal(live, runId, 6);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.rs.s0", fresh.Events), 'd');
            fresh.Register(() => new MarkerOperation("test.rs.s1", fresh.Events), 'e');
            fresh.Register(() => new MarkerOperation("test.rs.s2", fresh.Events), 'c');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Ticks(fresh, 3);
            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            // The table sent step 2 -> step 1; nothing else ran.
            Assert.AreEqual(
                new[] { "execute:test.rs.s1" },
                fresh.Events.Where(e => e.StartsWith("execute:")).ToArray());
        }

        // ── Store-surfaced NeedsReview cases (§F0/§F2) ─────────────────

        [Test]
        public void ResumeMiddleCorruptionIsNeedsReview()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.rs.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            live.Coordinator.Dispose();

            // Corrupt a MIDDLE journal line — not the droppable tail.
            var journal = JournalPath(live, runId);
            var lines = File.ReadAllLines(journal);
            lines[2] = "{\"definitely\":\"not a record\"}";
            File.WriteAllLines(journal, lines);

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.rs.m1", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
            Assert.AreEqual(
                0, fresh.Events.Count(e => e == "execute:test.rs.m1"),
                "no automatic re-execution on corruption");
        }

        [Test]
        public void ResumeUnknownFormatVersionIsNeedsReview()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.rs.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            live.Coordinator.Dispose();

            var journal = JournalPath(live, runId);
            var lines = File.ReadAllLines(journal);
            var header = (JObject)JObject.Parse(lines[0]);
            header["formatVersion"] = 99;
            lines[0] = header.ToString(Newtonsoft.Json.Formatting.None);
            File.WriteAllLines(journal, lines);

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.rs.m1", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
        }

        [Test]
        public void ResumeUninterpretableRequiredRecordIsNeedsReview()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.rs.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            TruncateJournal(live, runId, 3);
            // A required record the fold cannot interpret (malformed
            // retry member) — journaled with a valid crc so the store
            // decodes it and the fold must refuse it (SPEC §F0).
            var line = JournalCodec.WriteRecord(
                new JournalRecord(
                    4, "2026-11-08T00:00:00.000Z", Session,
                    JournalRecordType.StepFailed, 0, null,
                    JsonValue.From(
                        JObject.Parse("{\"error\":\"OW-UNITY-008\",\"retry\":{\"nextAttempt\":\"x\"}}"))));
            File.AppendAllLines(JournalPath(live, runId), new[] { line });
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.rs.m1", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
            Assert.AreEqual(0, fresh.Events.Count(e => e == "execute:test.rs.m1"));
        }

        // ── Fresh-loop reload: pending cancel processed after resume ────

        [Test]
        public void ResumeProcessesJournaledCancelNextTick()
        {
            var live = NewFixture();
            live.Register(() => new ForeverWaitableOperation("test.rs.forever"), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.forever", 'd'),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            var cancelled = live.Coordinator.Cancel(runId, "stop it");
            Assert.IsTrue(cancelled.Ok);
            var before = Load(runId);
            Assert.IsTrue(before.CancelPending);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            var op = new ForeverWaitableOperation("test.rs.forever");
            fresh.Register(() => op, 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 2);
            var after = Load(runId);
            Assert.AreEqual(RunState.Cancelled, after.State);
            Assert.AreEqual(1, op.CancelCalls, "the restored Waiting step was cancelled once");
        }

        // ── Fresh-loop reload: interrupted failure finish completes ─────

        [Test]
        public void ResumeInterruptedFailureFinishCompletesFailed()
        {
            var live = NewFixture();
            live.Register(() => new FlakyOperation("test.rs.flaky", live.Events, 9), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.flaky", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // terminal step_failed (MaxAttempts=1), crash before finish
            TruncateJournal(live, runId, 4);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            fresh.Register(() => new FlakyOperation("test.rs.flaky", fresh.Events, 9), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            var after = Load(runId);
            Assert.AreEqual(RunState.Failed, after.State);
            Assert.IsTrue(after.Ended);
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                0, RecordsOfType(journal, JournalRecordType.RunResumed).Count,
                "an interrupted finish is completed, not resumed");
            Assert.AreEqual(
                0, fresh.Events.Count(e => e == "execute:test.rs.flaky"),
                "the failed step never re-ran");
        }

        // ── Fresh-loop reload: a suspended Run behind the Editor gate ──

        // SPEC §F4/§E3 item 4: a suspended Run adopted while the gate is
        // still blocked has no rebuilt projection; the resume that clears
        // the gate must rebuild and evaluate the journal BEFORE the Run
        // may transition to Running — never drive an empty projection
        // that re-executes completed steps and loses the step position.
        [Test]
        public void ResumeSuspendedBehindGateRebuildsBeforeRunning()
        {
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sg.m1", live.Events), 'd');
            live.Register(() => new WaitOnceOperation("test.sg.wait", seen), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.sg.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.sg.wait", 'e',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    timeoutSeconds: 600),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // step 0 succeeds; step 1 goes Waiting
            _editor.IsEditMode = false;
            Ticks(live, 1); // the head-of-Tick gate suspends the Run
            var before = Load(runId);
            Assert.AreEqual(RunState.Suspended, before.State);
            Assert.AreEqual(StepState.Waiting, before.Steps[1].State);
            live.Coordinator.Dispose();

            // The next session resumes with the gate still blocked: the
            // Run is adopted Suspended — nothing is journaled, rebuilt or
            // driven while the gate holds.
            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sg.m1", fresh.Events), 'd');
            fresh.Register(() => new WaitOnceOperation("test.sg.wait", seen), 'e');
            var blocked = fresh.Loop.Resume(runId);
            Assert.IsTrue(blocked.Ok);
            Assert.AreEqual(RunState.Suspended, blocked.Value!.State);
            Ticks(fresh, 1);
            Assert.AreEqual(RunState.Suspended, Load(runId).State);
            Assert.AreEqual(
                0,
                RecordsOfType(JournalRecords(fresh, runId), JournalRecordType.RunResumed)
                    .Count,
                "a blocked resume journals nothing");

            _editor.IsEditMode = true;
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 1);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 3);

            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(
                0, fresh.Events.Count(e => e == "execute:test.sg.m1"),
                "the completed step re-ran after the gate cleared");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1,
                RecordsOfType(journal, JournalRecordType.StepStarted).Count(r => r.Step == 0),
                "step 0's journaled success stands — the position comes from the journal");
            Assert.AreEqual(
                1,
                RecordsOfType(journal, JournalRecordType.StepStarted).Count(r => r.Step == 1),
                "the Waiting step resumed through Poll — never re-executed");
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.RunResumed).Count);
            Assert.AreEqual("{\"tick\":0}", seen[0]!.CanonicalText);
            Assert.AreEqual(StepState.Succeeded, after.Steps[1].State);
        }

        // A suspended Run whose last step record is a bare StepStarted —
        // the crash window between the write-ahead record and the
        // suspended attempt's outcome: the §F5 consult still decides at
        // the delayed resume, so an Unsafe step ends NeedsReview and is
        // never executed.
        [Test]
        public void ResumeSuspendedStartedOnlyUnsafeDecidesNeedsReview()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.su.m1", live.Events), 'd');
            live.Register(
                () => new MarkerOperation(
                    "test.su.unsafe", live.Events, Idempotency.Unsafe), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.su.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.su.unsafe", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    idempotency: Idempotency.Unsafe),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            // Interruption shape: step 1's StepStarted is its last record
            // and the Run is Suspended — keep the prefix through
            // step_started(1) (accepted, run_started, started(0),
            // succeeded(0), started(1)) and append the run_suspended the
            // event-time path (SPEC §1.4) would journal in the window.
            TruncateJournal(live, runId, 5);
            File.AppendAllLines(
                JournalPath(live, runId),
                new[]
                {
                    JournalCodec.WriteRecord(new JournalRecord(
                        6, "2026-11-08T00:00:01.000Z", Session,
                        JournalRecordType.RunSuspended, null, null,
                        JsonValue.From(JObject.Parse("{\"reason\":\"play_mode\"}")))),
                });
            live.Coordinator.Dispose();

            _editor.IsEditMode = false;
            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.su.m1", fresh.Events), 'd');
            fresh.Register(
                () => new MarkerOperation(
                    "test.su.unsafe", fresh.Events, Idempotency.Unsafe), 'e');
            var blocked = fresh.Loop.Resume(runId);
            Assert.IsTrue(blocked.Ok);
            Assert.AreEqual(RunState.Suspended, blocked.Value!.State);

            _editor.IsEditMode = true;
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
            Ticks(fresh, 2);

            var after = Load(runId);
            Assert.AreEqual(RunState.NeedsReview, after.State);
            Assert.AreEqual(StepState.Succeeded, after.Steps[0].State);
            Assert.AreEqual(StepState.NeedsReview, after.Steps[1].State);
            Assert.AreEqual(
                0,
                fresh.Events.Count(e => e.StartsWith("execute:", StringComparison.Ordinal)),
                "no step re-executed — the Unsafe consult decided first");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.StepNeedsReview).Count);
            Assert.AreEqual(
                0, RecordsOfType(journal, JournalRecordType.RunResumed).Count,
                "the §F5 verdict precedes run_resumed — the Run never resumed");
        }

        // The same suspended started-only shape with a Reconcilable
        // step: the §F5 consult decides uniformly for every outcome —
        // a Completed verdict adopts the proven outputs while the Run
        // still stands Suspended, and that successful adoption is a
        // successful recovery decision: run_resumed is journaled once,
        // the Run transitions to Running once and continues to the next
        // step in the same flow — never parked for a second Resume.
        [Test]
        public void ResumeSuspendedStartedOnlyReconcileCompletedAdoptsAndContinues()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sa.m1", live.Events), 'd');
            live.Register(
                () => new ReconcilingOperation(
                    "test.sa.rec", live.Events, new ReconcileResult.NotApplied()), 'e');
            live.Register(() => new MarkerOperation("test.sa.tail", live.Events), 'a');
            var steps = new[]
            {
                Step(0, "n1", "test.sa.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.sa.rec", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 2 },
                    idempotency: Idempotency.Reconcilable),
                Step(2, "n3", "test.sa.tail", 'a',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 3);
            // The same interruption shape as the Unsafe case: the
            // started-only step 1 is last and the Run is Suspended.
            TruncateJournal(live, runId, 5);
            File.AppendAllLines(
                JournalPath(live, runId),
                new[]
                {
                    JournalCodec.WriteRecord(new JournalRecord(
                        6, "2026-11-08T00:00:01.000Z", Session,
                        JournalRecordType.RunSuspended, null, null,
                        JsonValue.From(JObject.Parse("{\"reason\":\"play_mode\"}")))),
                });
            live.Coordinator.Dispose();

            _editor.IsEditMode = false;
            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sa.m1", fresh.Events), 'd');
            var rec = new ReconcilingOperation(
                "test.sa.rec", fresh.Events,
                new ReconcileResult.Completed(
                    new Dictionary<string, JsonValue> { ["mark"] = Json("\"adopted\"") }));
            fresh.Register(() => rec, 'e');
            fresh.Register(() => new MarkerOperation("test.sa.tail", fresh.Events), 'a');
            var blocked = fresh.Loop.Resume(runId);
            Assert.IsTrue(blocked.Ok);
            Assert.AreEqual(RunState.Suspended, blocked.Value!.State);
            Assert.AreEqual(
                6, JournalRecords(fresh, runId).Count,
                "a blocked resume journals nothing");

            _editor.IsEditMode = true;
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(
                RunState.Running, resumed.Value!.State,
                "the successful adoption resumed the Run — no second Resume");
            Ticks(fresh, 3);

            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(1, rec.ReconcileCalls, "the §F5 consult ran once");
            Assert.AreEqual(
                0, fresh.Events.Count(e => e == "execute:test.sa.rec"),
                "the adopted step never re-executed");
            Assert.AreEqual(
                "adopted",
                after.Steps[1].Outputs!.ToToken()["mark"]!.Value<string>());
            Assert.AreEqual(
                1, fresh.Events.Count(e => e == "execute:test.sa.tail"),
                "the Run continued to the next step in the same flow");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.RunResumed).Count,
                "run_resumed journaled exactly once");
            var adoptedSuccess = RecordsOfType(journal, JournalRecordType.StepSucceeded)
                .First(r => r.Step == 1);
            Assert.IsTrue(
                ((JObject)adoptedSuccess.Data.ToToken())["reconciled"]!.Value<bool>());
        }

        // The Reconcile -> NotApplied row of the same shape: the §F5
        // consult allows re-execution, the cleared resume journals
        // run_resumed and transitions to Running, and the step
        // re-executes exactly once — at the journaled attempt + 1 —
        // after the transition.
        [Test]
        public void ResumeSuspendedStartedOnlyReconcileNotAppliedReexecutesOnce()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sb.m1", live.Events), 'd');
            live.Register(
                () => new ReconcilingOperation(
                    "test.sb.rec", live.Events, new ReconcileResult.NotApplied()), 'e');
            live.Register(() => new MarkerOperation("test.sb.tail", live.Events), 'a');
            var steps = new[]
            {
                Step(0, "n1", "test.sb.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.sb.rec", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 2 },
                    idempotency: Idempotency.Reconcilable),
                Step(2, "n3", "test.sb.tail", 'a',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 3);
            TruncateJournal(live, runId, 5);
            File.AppendAllLines(
                JournalPath(live, runId),
                new[]
                {
                    JournalCodec.WriteRecord(new JournalRecord(
                        6, "2026-11-08T00:00:01.000Z", Session,
                        JournalRecordType.RunSuspended, null, null,
                        JsonValue.From(JObject.Parse("{\"reason\":\"play_mode\"}")))),
                });
            live.Coordinator.Dispose();

            _editor.IsEditMode = false;
            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sb.m1", fresh.Events), 'd');
            var rec = new ReconcilingOperation(
                "test.sb.rec", fresh.Events, new ReconcileResult.NotApplied());
            fresh.Register(() => rec, 'e');
            fresh.Register(() => new MarkerOperation("test.sb.tail", fresh.Events), 'a');
            var blocked = fresh.Loop.Resume(runId);
            Assert.IsTrue(blocked.Ok);
            Assert.AreEqual(RunState.Suspended, blocked.Value!.State);
            Assert.AreEqual(
                6, JournalRecords(fresh, runId).Count,
                "a blocked resume journals nothing");

            _editor.IsEditMode = true;
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 3);

            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(1, rec.ReconcileCalls, "the §F5 consult ran once");
            Assert.AreEqual(
                1, fresh.Events.Count(e => e == "execute:test.sb.rec"),
                "the step re-executed exactly once after the transition");
            Assert.AreEqual(
                1, fresh.Events.Count(e => e == "execute:test.sb.tail"));
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.RunResumed).Count);
            var resumedAt = journal.FindIndex(
                r => r.Type == JournalRecordType.RunResumed);
            var restartedAt = journal.FindIndex(
                r => r.Type == JournalRecordType.StepStarted && r.Attempt == 2);
            Assert.GreaterOrEqual(restartedAt, 0);
            Assert.Less(
                resumedAt, restartedAt,
                "the re-execution followed the journaled run_resumed — attempt + 1");
        }

        // The Reconcile -> Unknown row: uncertain evidence is never an
        // automatic outcome — the suspended Run goes NeedsReview on the
        // cleared resume, no run_resumed is journaled and nothing
        // executes.
        [Test]
        public void ResumeSuspendedStartedOnlyReconcileUnknownIsNeedsReview()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sc.m1", live.Events), 'd');
            live.Register(
                () => new ReconcilingOperation(
                    "test.sc.rec", live.Events, new ReconcileResult.NotApplied()), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.sc.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.sc.rec", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    idempotency: Idempotency.Reconcilable),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 2);
            TruncateJournal(live, runId, 5);
            File.AppendAllLines(
                JournalPath(live, runId),
                new[]
                {
                    JournalCodec.WriteRecord(new JournalRecord(
                        6, "2026-11-08T00:00:01.000Z", Session,
                        JournalRecordType.RunSuspended, null, null,
                        JsonValue.From(JObject.Parse("{\"reason\":\"play_mode\"}")))),
                });
            live.Coordinator.Dispose();

            _editor.IsEditMode = false;
            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sc.m1", fresh.Events), 'd');
            var rec = new ReconcilingOperation(
                "test.sc.rec", fresh.Events,
                new ReconcileResult.Unknown("cannot prove"));
            fresh.Register(() => rec, 'e');
            var blocked = fresh.Loop.Resume(runId);
            Assert.IsTrue(blocked.Ok);
            Assert.AreEqual(RunState.Suspended, blocked.Value!.State);

            _editor.IsEditMode = true;
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.NeedsReview, resumed.Value!.State);
            Ticks(fresh, 2);

            var after = Load(runId);
            Assert.AreEqual(RunState.NeedsReview, after.State);
            Assert.AreEqual(StepState.NeedsReview, after.Steps[1].State);
            Assert.AreEqual(1, rec.ReconcileCalls, "the §F5 consult ran once");
            Assert.AreEqual(
                0, fresh.Events.Count(e => e.StartsWith("execute:", StringComparison.Ordinal)),
                "uncertain evidence never re-executes");
            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.StepNeedsReview).Count);
            Assert.AreEqual(
                0, RecordsOfType(journal, JournalRecordType.RunResumed).Count,
                "a NeedsReview verdict means the Run never resumed");
        }

        // The Reconcile -> Completed row whose adopted outputs fail
        // validation: the recovery decision is still a resume, so
        // run_resumed and the Suspended -> Running transition are
        // journaled BEFORE the adopted success is applied — the failed
        // validation then ends the Run through the normal Running ->
        // Failed finish (SPEC §E1 has no Suspended -> Failed pair):
        // step_failed carries the step's OW-RUN-007, every still-Pending
        // step is journaled step_skipped, the held Run resource is
        // released exactly once and the exclusion is freed.
        [Test]
        public void ResumeSuspendedStartedOnlyReconcileCompletedInvalidOutputsFailsRun()
        {
            var live = NewFixture();
            live.Register(() => new ResourceMarkerOperation("test.sd.res"), 'd');
            live.Register(
                () => new ReconcilingOperation(
                    "test.sd.rec", live.Events, new ReconcileResult.NotApplied()), 'e');
            live.Register(() => new MarkerOperation("test.sd.tail", live.Events), 'a');
            var steps = new[]
            {
                Step(0, "n1", "test.sd.res", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.sd.rec", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 2 },
                    idempotency: Idempotency.Reconcilable),
                Step(2, "n3", "test.sd.tail", 'a',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 3);
            // The suspended started-only shape, plus step 0's still-open
            // Run resource: accepted, run_started, started(0),
            // resource_acquired, succeeded(0), started(1).
            TruncateJournal(live, runId, 6);
            File.AppendAllLines(
                JournalPath(live, runId),
                new[]
                {
                    JournalCodec.WriteRecord(new JournalRecord(
                        7, "2026-11-08T00:00:01.000Z", Session,
                        JournalRecordType.RunSuspended, null, null,
                        JsonValue.From(JObject.Parse("{\"reason\":\"play_mode\"}")))),
                });
            live.Coordinator.Dispose();

            _editor.IsEditMode = false;
            var fresh = NewFixture(Session2);
            fresh.Register(() => new ResourceMarkerOperation("test.sd.res"), 'd');
            var rec = new ReconcilingOperation(
                "test.sd.rec", fresh.Events,
                // The verdict proves completion but restores no value
                // for the declared "mark" port — Collect fails
                // OW-RUN-007.
                new ReconcileResult.Completed(new Dictionary<string, JsonValue>()));
            fresh.Register(() => rec, 'e');
            fresh.Register(() => new MarkerOperation("test.sd.tail", fresh.Events), 'a');
            var blocked = fresh.Loop.Resume(runId);
            Assert.IsTrue(blocked.Ok);
            Assert.AreEqual(RunState.Suspended, blocked.Value!.State);

            _editor.IsEditMode = true;
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(
                RunState.Failed, resumed.Value!.State,
                "the resume journaled run_resumed, then the failed adoption ended the Run");

            var after = Load(runId);
            Assert.AreEqual(RunState.Failed, after.State);
            Assert.IsTrue(after.Ended);
            Assert.AreEqual(1, rec.ReconcileCalls, "the §F5 consult ran once");
            Assert.AreEqual(
                0, fresh.Events.Count(e => e.StartsWith("execute:", StringComparison.Ordinal)),
                "no step re-executed");
            var journal = JournalRecords(fresh, runId);
            var resumedAt = journal.FindIndex(
                r => r.Type == JournalRecordType.RunResumed);
            var failedAt = journal.FindIndex(
                r => r.Type == JournalRecordType.StepFailed && r.Step == 1);
            Assert.GreaterOrEqual(resumedAt, 0);
            Assert.GreaterOrEqual(failedAt, 0);
            Assert.Less(
                resumedAt, failedAt,
                "run_resumed is journaled before the failed adoption's step_failed");
            Assert.AreEqual(
                "OW-RUN-007",
                ((JObject)journal[failedAt].Data.ToToken())["error"]!.Value<string>(),
                "step_failed carries the output-validation code");
            Assert.AreEqual(
                1,
                RecordsOfType(journal, JournalRecordType.StepSkipped).Count(r => r.Step == 2),
                "the still-Pending tail step is journaled step_skipped");
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var finishedData = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("failed", finishedData["state"]!.Value<string>());
            Assert.AreEqual(
                "OW-RUN-007",
                ((JObject)finishedData["summary"]!)["code"]!.Value<string>(),
                "run_finished{failed} carries the step's error code");
            Assert.AreEqual(
                1, fresh.Released.Count,
                "the open Run resource was released exactly once");
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.ResourceReleased).Count);
            var reacquired = CoordinatorRunLock.TryAcquire(_root);
            Assert.IsTrue(
                reacquired.Ok && reacquired.Value is not null,
                "the exclusion is released");
            reacquired.Value!.Dispose();
        }

        // ── Fresh-loop reload: a pending review retry survives the crash ──

        // SPEC §E1/§F4: review_resolved{retry_step} is durable — a crash
        // before the next Tick restores the parked NeedsReview projection
        // so the retried step re-enters E4 step 1 through
        // ResumeReviewedStep at attempt + 1 (the pending decision
        // consumed), exactly like the uninterrupted path — never a bare
        // ExecuteStep at the journaled attempt.
        [Test]
        public void ResumeAfterReviewRetryDecisionRearmsAtNextAttempt()
        {
            var calls = new[] { 0 };
            var verdicts = new Queue<ReconcileResult>(new ReconcileResult[]
            {
                new ReconcileResult.Unknown("State cannot be proven."),
                new ReconcileResult.NotApplied(),
            });
            var live = NewFixture();
            live.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.rr.review", calls, 2, verdicts), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.rr.review", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    retry: new RetryPolicy(MaxAttempts: 3, InitialBackoffMs: 500),
                    idempotency: Idempotency.Reconcilable),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // attempt 1 fails retryable; Reconcile Unknown -> needs_review
            var needsReview = Load(runId);
            Assert.AreEqual(RunState.NeedsReview, needsReview.State);
            Assert.AreEqual(StepState.NeedsReview, needsReview.Steps[0].State);
            Assert.AreEqual(1, needsReview.Steps[0].Attempt);

            var resolved = live.Coordinator.ResolveReview(runId, ReviewDecision.RetryStep);
            Assert.IsTrue(resolved.Ok);
            Assert.AreEqual(RunState.Running, resolved.Value!.State);
            // The interruption boundary: review_resolved{retry_step} is
            // journaled but the re-arm's own step_started never ran.
            live.Coordinator.Dispose();

            var boundary = Load(runId);
            Assert.AreEqual(RunState.Running, boundary.State);
            Assert.AreEqual(0, boundary.ReviewRetryStep);
            Assert.AreEqual(StepState.NeedsReview, boundary.Steps[0].State);

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.rr.review", calls, 2, verdicts), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 1); // re-arms attempt 2 -> fails -> scheduled retry
            _clock.Advance(TimeSpan.FromSeconds(2));
            Ticks(fresh, 3);

            var after = Load(runId);
            Assert.AreEqual(RunState.Succeeded, after.State);
            Assert.AreEqual(
                3, calls[0], "one Execute per attempt — the reviewed step ran once");
            var journal = JournalRecords(fresh, runId);
            var started = RecordsOfType(journal, JournalRecordType.StepStarted);
            Assert.AreEqual(
                new int?[] { 1, 2, 3 },
                started.Select(r => r.Attempt).ToArray(),
                "the retried attempt runs at attempt + 1 — never the journaled attempt");
            var failed = RecordsOfType(journal, JournalRecordType.StepFailed);
            Assert.AreEqual(1, failed.Count);
            Assert.AreEqual(
                3,
                ((JObject)((JObject)failed[0].Data.ToToken())["retry"]!)["nextAttempt"]!
                    .Value<int>(),
                "retry accounting continues from the re-armed attempt");
            var succeeded = RecordsOfType(journal, JournalRecordType.StepSucceeded);
            Assert.AreEqual(3, succeeded.Last().Attempt);
        }

        // ── Interruption sweep: resume at every journal boundary ────────

        [Test]
        public void ResumeAtEveryJournalBoundary()
        {
            // One live run to completion captures the journal shape:
            // accepted, started, started(0), succeeded(0), started(1),
            // succeeded(1), finished — every prefix is a valid
            // interruption point.
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.rs.m1", live.Events), 'd');
            live.Register(() => new MarkerOperation("test.rs.m2", live.Events), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.rs.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.rs.m2", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 3);
            // The live replay SPEC §F4 item 5 requires every resumed run
            // to reproduce — captured before any cut.
            var liveState = Load(runId);
            Assert.AreEqual(RunState.Succeeded, liveState.State);
            var journal = JournalPath(live, runId);
            var original = File.ReadAllLines(journal);
            var total = original.Length - 1; // minus header
            live.Coordinator.Dispose();

            for (var cut = 1; cut <= total; cut++)
            {
                var prefix = original.Take(1 + cut).ToArray();
                File.WriteAllLines(journal, prefix);
                var prefixRecords = DecodeRecords(prefix);
                var fresh = NewFixture(Session2 + cut);
                fresh.Register(() => new MarkerOperation("test.rs.m1", fresh.Events), 'd');
                fresh.Register(() => new MarkerOperation("test.rs.m2", fresh.Events), 'e');
                var resumed = fresh.Loop.Resume(runId);
                Assert.IsTrue(resumed.Ok, $"resume at record {cut} failed");
                Ticks(fresh, 5);
                var after = Load(runId);
                // The resumed run ends in the live run's outcome...
                Assert.AreEqual(
                    liveState.State, after.State, $"run outcome at record {cut}");
                Assert.AreEqual(
                    liveState.Ended, after.Ended, $"run end at record {cut}");
                Assert.AreEqual(
                    liveState.Steps.Count, after.Steps.Count,
                    $"journaled steps at record {cut}");
                foreach (var liveStep in liveState.Steps)
                {
                    var i = liveStep.Index;
                    // ...and the journal prefix alone fixes each step's
                    // §F5 outcome: a step whose step_succeeded the prefix
                    // already carries never re-runs; every other step the
                    // live run executed runs exactly once — a
                    // bare-StepStarted cut included, whose single
                    // re-execution is journaled at attempt + 1.
                    var stepRecords = prefixRecords.FindAll(r => r.Step == i);
                    var succeededInPrefix = stepRecords.Exists(
                        r => r.Type == JournalRecordType.StepSucceeded);
                    var bareStarted = !succeededInPrefix
                        && stepRecords.Count > 0
                        && stepRecords[stepRecords.Count - 1].Type
                            == JournalRecordType.StepStarted;
                    Assert.AreEqual(
                        succeededInPrefix ? 0 : 1,
                        fresh.Events.Count(
                            e => e == "execute:" + steps[i].OperationId),
                        $"step {i} executions at record {cut}");
                    var afterStep = after.Steps.First(s => s.Index == i);
                    Assert.AreEqual(
                        liveStep.State, afterStep.State,
                        $"step {i} state at record {cut}");
                    Assert.AreEqual(
                        liveStep.Attempt + (bareStarted ? 1 : 0),
                        afterStep.Attempt,
                        $"step {i} attempt at record {cut}");
                    Assert.AreEqual(
                        liveStep.Outputs?.CanonicalText,
                        afterStep.Outputs?.CanonicalText,
                        $"step {i} outputs at record {cut}");
                }
                fresh.Coordinator.Dispose();
            }
        }

        // ── T-W1.8-11: cancelled-end completeness after interruption ───

        // A queued Run's cancelled finish interrupted between its
        // step_skipped records and the terminal record leaves durable
        // skips — the recovered Run's re-driven cancel never journals a
        // second step_skipped for an index the journal already closed
        // (SPEC §E1: Pending -> Skipped at Run end, exactly once).
        [Test]
        public void RecoveredQueuedCancelNeverDuplicatesJournaledSkips()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.dc.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.dc.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.dc.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Assert.IsTrue(live.Coordinator.Cancel(runId, "not needed").Ok);
            Ticks(live, 1); // the cancelled end: skips both steps, run_finished
            var liveJournal = JournalRecords(live, runId);
            Assert.AreEqual(
                2, RecordsOfType(liveJournal, JournalRecordType.StepSkipped).Count);

            // The interruption point: run_accepted, cancel_requested and
            // the first step's journaled skip — the rest never reached
            // disk.
            TruncateJournal(live, runId, 3);
            live.Coordinator.Dispose();
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Queued, boundary.State);
            Assert.IsTrue(boundary.CancelPending);
            Assert.AreEqual(StepState.Skipped, boundary.Steps[0].State);

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.dc.m1", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Queued, resumed.Value!.State);
            Ticks(fresh, 1);

            var journal = JournalRecords(fresh, runId);
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(
                2, skipped.Count,
                "each step's skip is journaled exactly once — never repeated");
            Assert.AreEqual(
                new int?[] { 0, 1 },
                skipped.Select(r => r.Step).ToArray());
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);
        }

        // An approval-wait invalidation interrupted between its
        // step_skipped records and the terminal record leaves durable
        // skips under an AwaitingApproval journal — the Registry still
        // mismatches after reload, so the §E2 item 5 invalidation
        // re-drives and must never append a second step_skipped for an
        // index the journal already closed.
        [Test]
        public void RecoveredAwaitingInvalidationNeverDuplicatesJournaledSkips()
        {
            var live = NewFixture();
            var opId = "test.iv.gone";
            live.Register(() => new MarkerOperation(opId, live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", opId, 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", opId, 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", opId + " v1"),
            };
            var runId = AcceptRun(live, Plan(steps, approvals: approvals));
            Assert.AreEqual(RunState.AwaitingApproval, Load(runId).State);
            // The used Operation leaves the Registry between acceptance
            // and the next sweep — the §E2 item 5 invalidation cancels
            // the wait.
            live.Operations.Clear();
            Ticks(live, 1);
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);
            var liveJournal = JournalRecords(live, runId);
            Assert.AreEqual(
                2, RecordsOfType(liveJournal, JournalRecordType.StepSkipped).Count);

            // The interruption point: the first journaled skip survives;
            // the rest never reached disk.
            TruncateJournal(live, runId, 2);
            live.Coordinator.Dispose();
            Assert.AreEqual(RunState.AwaitingApproval, Load(runId).State);

            // The Registry still mismatches — the invalidation re-drives.
            var fresh = NewFixture(Session2);
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.AwaitingApproval, resumed.Value!.State);
            Ticks(fresh, 1);

            var journal = JournalRecords(fresh, runId);
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(
                2, skipped.Count,
                "each step's skip is journaled exactly once — never repeated");
            Assert.AreEqual(
                new int?[] { 0, 1 },
                skipped.Select(r => r.Step).ToArray());
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual("OW-RUN-011", (string?)data["summary"]?["code"]);
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);
        }

        // A review_resolved{abort} interrupted before its step
        // consequences leaves the reviewed step journaled NeedsReview
        // under a decided cancelled Run — the recovery finish completes
        // the §E0 NeedsReview -> Cancelled record: no step is left
        // non-terminal under a terminal Run.
        [Test]
        public void ResumeInterruptedReviewAbortJournalsStepCancelled()
        {
            var calls = new[] { 0 };
            var verdicts = new Queue<ReconcileResult>(new ReconcileResult[]
            {
                new ReconcileResult.Unknown("State cannot be proven."),
            });
            var live = NewFixture();
            live.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.ia.review", calls, 1, verdicts), 'd');
            live.Register(() => new MarkerOperation("test.ia.m2", live.Events), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.ia.review", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 },
                    retry: new RetryPolicy(MaxAttempts: 3, InitialBackoffMs: 500),
                    idempotency: Idempotency.Reconcilable),
                Step(1, "n2", "test.ia.m2", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // attempt 1 fails retryable; Reconcile Unknown -> needs_review
            Assert.AreEqual(RunState.NeedsReview, Load(runId).State);

            var aborted = live.Coordinator.ResolveReview(runId, ReviewDecision.Abort);
            Assert.IsTrue(aborted.Ok);
            var liveJournal = JournalRecords(live, runId);
            Assert.AreEqual(
                1, RecordsOfType(liveJournal, JournalRecordType.StepCancelled).Count,
                "the live abort journals the reviewed step's cancel");

            // The interruption point: the abort decision is durable but
            // its step consequences never reached disk — run_accepted,
            // run_started, step_started, step_needs_review,
            // review_resolved.
            TruncateJournal(live, runId, 5);
            live.Coordinator.Dispose();
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.AreEqual(1, boundary.Steps.Count);
            Assert.AreEqual(StepState.NeedsReview, boundary.Steps[0].State);

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.ia.review", calls, 1, verdicts), 'd');
            fresh.Register(() => new MarkerOperation("test.ia.m2", fresh.Events), 'e');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(
                RunState.Cancelled, resumed.Value!.State,
                "the completed end reports its terminal state");

            var journal = JournalRecords(fresh, runId);
            var cancelled = RecordsOfType(journal, JournalRecordType.StepCancelled);
            Assert.AreEqual(
                1, cancelled.Count,
                "the reviewed step's NeedsReview -> Cancelled record is completed once");
            Assert.AreEqual(0, cancelled[0].Step);
            Assert.AreEqual(1, cancelled[0].Attempt);
            Assert.AreEqual(
                "aborted", (string?)((JObject)cancelled[0].Data.ToToken())["reason"]);
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(1, skipped.Count);
            Assert.AreEqual(1, skipped[0].Step);
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual("OW-RUN-005", (string?)data["summary"]?["code"]);
            var after = Load(runId);
            Assert.AreEqual(StepState.Cancelled, after.Steps[0].State);
            Assert.AreEqual(StepState.Skipped, after.Steps[1].State);
        }

        // An approval_rejected decision interrupted before the terminal
        // record completes through the §F4 driver with the REJECTION's
        // own diagnostic — OW-PERM-003 — never a generic OW-RUN-005 the
        // journal never decided.
        [Test]
        public void ResumeRejectedApprovalEndCarriesPerm003Summary()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.ar.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.ar.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", "test.ar.m1 v1"),
            };
            var runId = AcceptRun(live, Plan(steps, approvals: approvals));
            Assert.AreEqual(RunState.AwaitingApproval, Load(runId).State);
            var rejected = live.Coordinator.Reject(runId, "osUser", "denied");
            Assert.IsTrue(rejected.Ok);
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);

            // The interruption point: the rejection is durable but the
            // step skip and the terminal record never reached disk —
            // run_accepted, approval_rejected.
            TruncateJournal(live, runId, 2);
            live.Coordinator.Dispose();
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.ar.m1", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Cancelled, resumed.Value!.State);

            var journal = JournalRecords(fresh, runId);
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(
                1, skipped.Count, "the Pending step's skip is journaled once");
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual(
                "OW-PERM-003", (string?)data["summary"]?["code"],
                "the terminal summary is the rejection's diagnostic");
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);
        }

        // A review_resolved{abort} interrupted one record later than the
        // case above's sibling — after the reviewed step's step_cancelled
        // reached disk but before the terminal record — leaves a cancelled
        // fold whose steps are all non-Skipped survivors of a started Run:
        // the recovered finish must still read the abort's own diagnostic,
        // OW-RUN-005, never the OW-PERM-003 an approval_rejected-only
        // journal carries. The discriminating durable fact is the started
        // Run, not the step's current state: approval_rejected is journaled
        // only before run_started, while a review abort requires one.
        [Test]
        public void ResumeInterruptedReviewAbortWithJournaledStepCancelCarriesRun005()
        {
            var calls = new[] { 0 };
            var verdicts = new Queue<ReconcileResult>(new ReconcileResult[]
            {
                new ReconcileResult.Unknown("State cannot be proven."),
            });
            var live = NewFixture();
            live.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.ac.review", calls, 1, verdicts), 'd');
            live.Register(() => new MarkerOperation("test.ac.m2", live.Events), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.ac.review", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 },
                    retry: new RetryPolicy(MaxAttempts: 3, InitialBackoffMs: 500),
                    idempotency: Idempotency.Reconcilable),
                Step(1, "n2", "test.ac.m2", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // attempt 1 fails retryable; Reconcile Unknown -> needs_review
            Assert.AreEqual(RunState.NeedsReview, Load(runId).State);
            var aborted = live.Coordinator.ResolveReview(runId, ReviewDecision.Abort);
            Assert.IsTrue(aborted.Ok);
            var liveJournal = JournalRecords(live, runId);
            Assert.AreEqual(
                1, RecordsOfType(liveJournal, JournalRecordType.StepCancelled).Count);

            // The interruption point: the abort AND its step consequence
            // are durable — run_accepted, run_started, step_started,
            // step_needs_review, review_resolved, step_cancelled — the
            // pending step's skip and the terminal record never reached
            // disk.
            TruncateJournal(live, runId, 6);
            live.Coordinator.Dispose();
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.AreEqual(
                StepState.Cancelled, boundary.Steps[0].State,
                "the reviewed step's cancel is durable — no NeedsReview step remains");

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.ac.review", calls, 1, verdicts), 'd');
            fresh.Register(() => new MarkerOperation("test.ac.m2", fresh.Events), 'e');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Cancelled, resumed.Value!.State);

            var journal = JournalRecords(fresh, runId);
            var cancelled = RecordsOfType(journal, JournalRecordType.StepCancelled);
            Assert.AreEqual(
                1, cancelled.Count,
                "the journaled cancel is never journaled a second time");
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(1, skipped.Count);
            Assert.AreEqual(1, skipped[0].Step);
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual(
                "OW-RUN-005", (string?)data["summary"]?["code"],
                "a started Run's cancelled end is the abort's diagnostic — " +
                "an approval rejection could never follow run_started");
            var after = Load(runId);
            Assert.AreEqual(StepState.Cancelled, after.Steps[0].State);
            Assert.AreEqual(StepState.Skipped, after.Steps[1].State);
        }

        // The rejection half of the same discrimination: an approval_rejected
        // interrupted after its step_skipped reached disk but before the
        // terminal record leaves the all-Skipped cancelled fold only a
        // pre-start journal can produce — the recovered finish keeps the
        // rejection's own OW-PERM-003.
        [Test]
        public void ResumeInterruptedApprovalRejectWithJournaledSkipKeepsPerm003()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.as.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.as.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", "test.as.m1 v1"),
            };
            var runId = AcceptRun(live, Plan(steps, approvals: approvals));
            Assert.AreEqual(RunState.AwaitingApproval, Load(runId).State);
            var rejected = live.Coordinator.Reject(runId, "osUser", "denied");
            Assert.IsTrue(rejected.Ok);
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);

            // The interruption point: the rejection and the Pending step's
            // skip are durable — run_accepted, approval_rejected,
            // step_skipped — the terminal record never reached disk.
            TruncateJournal(live, runId, 3);
            live.Coordinator.Dispose();
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.AreEqual(
                StepState.Skipped, boundary.Steps[0].State,
                "the all-Skipped cancelled fold only a pre-start journal produces");

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.as.m1", fresh.Events), 'd');
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Cancelled, resumed.Value!.State);

            var journal = JournalRecords(fresh, runId);
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual(
                "OW-PERM-003", (string?)data["summary"]?["code"],
                "the terminal summary is the rejection's diagnostic");
            Assert.AreEqual(RunState.Cancelled, Load(runId).State);
        }

        // SPEC §E6 item 2 + §F4: a cancel journaled while the Run is
        // Suspended stays pending through recovery and is consumed on
        // the first Tick after the resumed Run stands Running — the
        // restored Waiting step is cancelled exactly once and never
        // re-polled.
        [Test]
        public void ResumeSuspendedWithJournaledCancelProcessesItAfterResume()
        {
            var live = NewFixture();
            live.Register(() => new ForeverWaitableOperation("test.sc.wait"), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.sc.wait", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    timeoutSeconds: 600),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // the step goes Waiting
            _editor.IsEditMode = false;
            Ticks(live, 1); // the head-of-Tick gate suspends the Run
            Assert.AreEqual(RunState.Suspended, Load(runId).State);
            Assert.IsTrue(live.Coordinator.Cancel(runId, "stop it").Ok);
            Assert.IsTrue(Load(runId).CancelPending);
            live.Coordinator.Dispose();

            var fresh = NewFixture(Session2);
            var op = new ForeverWaitableOperation("test.sc.wait");
            fresh.Register(() => op, 'd');
            _editor.IsEditMode = true;
            var resumed = fresh.Loop.Resume(runId);
            Assert.IsTrue(resumed.Ok);
            Assert.AreEqual(RunState.Running, resumed.Value!.State);
            Ticks(fresh, 2);

            var after = Load(runId);
            Assert.AreEqual(RunState.Cancelled, after.State);
            Assert.AreEqual(
                1, op.CancelCalls, "the restored Waiting step was cancelled once");
            var journal = JournalRecords(fresh, runId);
            var cancelled = RecordsOfType(journal, JournalRecordType.StepCancelled);
            Assert.AreEqual(1, cancelled.Count);
            Assert.AreEqual(0, cancelled[0].Step);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.RunFinished).Count);
        }

        // ── F-R1-1: the decided-cancelled finish through the real §F4 ────
        // ── startup pass (RecoverAtStartup), never a direct Loop.Resume ──

        // An approval_rejected decision interrupted before its step records
        // and the terminal record leaves a journal that folds Cancelled with
        // run_finished still missing. The startup pass enumerates it, the
        // existing adopt-and-finish path completes it exactly once with the
        // rejection's own OW-PERM-003 — and a second pass finds the Run
        // ended and appends nothing.
        [Test]
        public void StartupPassCompletesInterruptedApprovalRejectWithPerm003()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sp.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.sp.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", "test.sp.m1 v1"),
            };
            var runId = AcceptRun(live, Plan(steps, approvals: approvals));
            Assert.AreEqual(RunState.AwaitingApproval, Load(runId).State);
            Assert.IsTrue(live.Coordinator.Reject(runId, "osUser", "denied").Ok);

            // The interruption point: run_accepted, approval_rejected — the
            // step skip and the terminal record never reached disk.
            TruncateJournal(live, runId, 2);
            live.Coordinator.Dispose();
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.IsFalse(boundary.Ended);

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sp.m1", fresh.Events), 'd');
            var report = Recover(fresh);

            Assert.IsTrue(report.ExclusionHeld);
            Assert.AreEqual(1, report.Runs.Count);
            Assert.AreEqual(runId, report.Runs[0].RunId);
            Assert.AreEqual(RunRecoveryOutcome.Resumed, report.Runs[0].Outcome);
            Assert.AreEqual(RunState.Cancelled, report.Runs[0].State);

            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                0, RecordsOfType(journal, JournalRecordType.RunResumed).Count,
                "the decided end completes without a run_resumed");
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.ApprovalRejected).Count,
                "the journaled decision is never re-appended");
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(1, skipped.Count);
            Assert.AreEqual(0, skipped[0].Step);
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual(
                "OW-PERM-003", (string?)data["summary"]?["code"],
                "the terminal summary is the rejection's diagnostic");
            Assert.IsTrue(Load(runId).Ended);

            // A second startup pass — a new session again — finds the Run
            // ended and appends nothing.
            var bytes = JournalBytes(fresh, runId);
            var again = Recover(NewFixture("session-resume-test-3"));
            Assert.AreEqual(0, again.Runs.Count);
            Assert.AreEqual(
                bytes, JournalBytes(fresh, runId),
                "a second recovery pass appends nothing to an ended Run");
        }

        // A review_resolved{abort} interrupted before its step consequences
        // leaves the reviewed step journaled NeedsReview under a decided
        // cancelled Run — and the abandoned lock.json record still naming it.
        // The record is no stale residue (the journal's end marker is
        // missing): the pass takes the Run over and completes the §E0
        // NeedsReview -> Cancelled record, the Pending step's skip and the
        // terminal record with the abort's OW-RUN-005.
        [Test]
        public void StartupPassCompletesInterruptedReviewAbortWithRun005()
        {
            var calls = new[] { 0 };
            var verdicts = new Queue<ReconcileResult>(new ReconcileResult[]
            {
                new ReconcileResult.Unknown("State cannot be proven."),
            });
            var live = NewFixture();
            live.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.sq.review", calls, 1, verdicts), 'd');
            live.Register(() => new MarkerOperation("test.sq.m2", live.Events), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.sq.review", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 },
                    retry: new RetryPolicy(MaxAttempts: 3, InitialBackoffMs: 500),
                    idempotency: Idempotency.Reconcilable),
                Step(1, "n2", "test.sq.m2", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1); // attempt 1 fails retryable; Reconcile Unknown -> needs_review
            Assert.AreEqual(RunState.NeedsReview, Load(runId).State);
            Assert.IsTrue(
                live.Coordinator.ResolveReview(runId, ReviewDecision.Abort).Ok);

            // The interruption point: the abort decision is durable but its
            // step consequences never reached disk — run_accepted,
            // run_started, step_started, step_needs_review, review_resolved.
            // The real crash between review_resolved and run_finished also
            // leaves the exclusion's owner record behind (the orderly end's
            // release never ran); the live path here already emptied it, so
            // it is written back exactly as the crash leaves it.
            TruncateJournal(live, runId, 5);
            live.Coordinator.Dispose();
            WriteResidue(live, runId, Session);
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.IsFalse(boundary.Ended);
            Assert.AreEqual(
                runId, LockJsonRunId(live),
                "the abandoned lock.json names the interrupted Run");

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.sq.review", calls, 1, verdicts), 'd');
            fresh.Register(() => new MarkerOperation("test.sq.m2", fresh.Events), 'e');
            var report = Recover(fresh);

            Assert.IsTrue(report.ExclusionHeld);
            Assert.AreEqual(1, report.Runs.Count);
            Assert.AreEqual(runId, report.Runs[0].RunId);
            Assert.AreEqual(RunRecoveryOutcome.Resumed, report.Runs[0].Outcome);
            Assert.AreEqual(RunState.Cancelled, report.Runs[0].State);

            var journal = JournalRecords(fresh, runId);
            var cancelled = RecordsOfType(journal, JournalRecordType.StepCancelled);
            Assert.AreEqual(1, cancelled.Count);
            Assert.AreEqual(0, cancelled[0].Step);
            Assert.AreEqual(1, cancelled[0].Attempt);
            Assert.AreEqual(
                "aborted", (string?)((JObject)cancelled[0].Data.ToToken())["reason"]);
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(1, skipped.Count);
            Assert.AreEqual(1, skipped[0].Step);
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual(
                "OW-RUN-005", (string?)data["summary"]?["code"],
                "a started Run's cancelled end is the abort's diagnostic");
            Assert.IsTrue(Load(runId).Ended);
            Assert.IsNull(
                LockJsonRunId(fresh),
                "the orderly end emptied the record the takeover consumed");

            var bytes = JournalBytes(fresh, runId);
            var again = Recover(NewFixture("session-resume-test-3"));
            Assert.AreEqual(0, again.Runs.Count);
            Assert.AreEqual(bytes, JournalBytes(fresh, runId));
        }

        // The same abort interrupted one record later — after the reviewed
        // step's step_cancelled reached disk but before the terminal
        // record — completes through the startup pass with the same
        // OW-RUN-005 and never a second step_cancelled.
        [Test]
        public void StartupPassCompletesInterruptedReviewAbortAfterJournaledStepCancel()
        {
            var calls = new[] { 0 };
            var verdicts = new Queue<ReconcileResult>(new ReconcileResult[]
            {
                new ReconcileResult.Unknown("State cannot be proven."),
            });
            var live = NewFixture();
            live.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.st.review", calls, 1, verdicts), 'd');
            live.Register(() => new MarkerOperation("test.st.m2", live.Events), 'e');
            var steps = new[]
            {
                Step(0, "n1", "test.st.review", 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 },
                    retry: new RetryPolicy(MaxAttempts: 3, InitialBackoffMs: 500),
                    idempotency: Idempotency.Reconcilable),
                Step(1, "n2", "test.st.m2", 'e',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var runId = AcceptRun(live, Plan(steps));
            Ticks(live, 1);
            Assert.AreEqual(RunState.NeedsReview, Load(runId).State);
            Assert.IsTrue(
                live.Coordinator.ResolveReview(runId, ReviewDecision.Abort).Ok);

            // The interruption point: the abort AND its step consequence are
            // durable — run_accepted, run_started, step_started,
            // step_needs_review, review_resolved, step_cancelled — the
            // Pending step's skip and the terminal record never reached disk.
            TruncateJournal(live, runId, 6);
            live.Coordinator.Dispose();
            WriteResidue(live, runId, Session);
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.IsFalse(boundary.Ended);
            Assert.AreEqual(
                StepState.Cancelled, boundary.Steps[0].State,
                "the reviewed step's cancel is durable — no NeedsReview step remains");

            var fresh = NewFixture(Session2);
            fresh.Register(
                () => new ScriptFailReconcilingOperation(
                    "test.st.review", calls, 1, verdicts), 'd');
            fresh.Register(() => new MarkerOperation("test.st.m2", fresh.Events), 'e');
            var report = Recover(fresh);

            Assert.IsTrue(report.ExclusionHeld);
            Assert.AreEqual(1, report.Runs.Count);
            Assert.AreEqual(runId, report.Runs[0].RunId);
            Assert.AreEqual(RunRecoveryOutcome.Resumed, report.Runs[0].Outcome);
            Assert.AreEqual(RunState.Cancelled, report.Runs[0].State);

            var journal = JournalRecords(fresh, runId);
            Assert.AreEqual(
                1, RecordsOfType(journal, JournalRecordType.StepCancelled).Count,
                "the journaled cancel is never journaled a second time");
            var skipped = RecordsOfType(journal, JournalRecordType.StepSkipped);
            Assert.AreEqual(1, skipped.Count);
            Assert.AreEqual(1, skipped[0].Step);
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual(
                "OW-RUN-005", (string?)data["summary"]?["code"]);
            Assert.IsTrue(Load(runId).Ended);

            var bytes = JournalBytes(fresh, runId);
            var again = Recover(NewFixture("session-resume-test-3"));
            Assert.AreEqual(0, again.Runs.Count);
            Assert.AreEqual(bytes, JournalBytes(fresh, runId));
        }

        // A Run whose cancelled end IS fully recorded — run_finished folded
        // — is finished: the pass leaves it untouched, unreported and
        // byte-identical.
        [Test]
        public void StartupPassLeavesAnEndedCancelledRunUntouched()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.su.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.su.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", "test.su.m1 v1"),
            };
            var runId = AcceptRun(live, Plan(steps, approvals: approvals));
            Assert.IsTrue(live.Coordinator.Reject(runId, "osUser", "denied").Ok);
            live.Coordinator.Dispose();
            var boundary = Load(runId);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.IsTrue(boundary.Ended);
            var before = JournalBytes(live, runId);

            var fresh = NewFixture(Session2);
            var report = Recover(fresh);

            Assert.IsTrue(report.ExclusionHeld);
            Assert.AreEqual(
                0, report.Runs.Count,
                "an ended terminal Run is not re-attached, reported or re-journaled");
            Assert.AreEqual(0, report.Diagnostics.Count);
            Assert.AreEqual(before, JournalBytes(fresh, runId));
        }

        // A lock.json record naming an unended cancelled Run is not stale
        // residue — the journal's end marker is missing, so the folded
        // Cancelled state proves nothing. The pass takes the recorded Run
        // over (never releases the record on the false premise) and the
        // orderly completion empties lock.json itself.
        [Test]
        public void StartupPassTakesOverAnUnendedCancelledRecordedRun()
        {
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sv.m1", live.Events), 'd');
            var steps = new[]
            {
                Step(0, "n1", "test.sv.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", "test.sv.m1 v1"),
            };
            var runId = AcceptRun(live, Plan(steps, approvals: approvals));
            Assert.IsTrue(live.Coordinator.Reject(runId, "osUser", "denied").Ok);
            TruncateJournal(live, runId, 2);
            live.Coordinator.Dispose();
            Assert.IsFalse(Load(runId).Ended);

            // The residue the crash left: the unended cancelled Run is the
            // recorded owner.
            WriteResidue(live, runId, Session);
            Assert.AreEqual(runId, LockJsonRunId(live));

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sv.m1", fresh.Events), 'd');
            var report = Recover(fresh);

            Assert.IsTrue(report.ExclusionHeld);
            Assert.AreEqual(1, report.Runs.Count);
            Assert.AreEqual(runId, report.Runs[0].RunId);
            Assert.AreEqual(RunRecoveryOutcome.Resumed, report.Runs[0].Outcome);
            Assert.AreEqual(RunState.Cancelled, report.Runs[0].State);

            var journal = JournalRecords(fresh, runId);
            var finished = RecordsOfType(journal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual("OW-PERM-003", (string?)data["summary"]?["code"]);
            Assert.IsTrue(Load(runId).Ended);
            Assert.IsNull(
                LockJsonRunId(fresh),
                "the orderly end emptied lock.json — the record was never" +
                " released as stale while the Run was unfinished");
        }

        // ── F-R3-1: an unended approval_rejected Run never held the ─────
        // ── exclusion — it must not count as a mutating claimant ───────

        // The r3 regression the primary review caught: an unended
        // approval_rejected Run was folded into the mutating set, so a
        // legitimately Running Run — started while the first one waited
        // AwaitingApproval, which holds no exclusion — tripped the §E2
        // item 2 contradiction arm and ended NeedsReview instead of being
        // taken over. With no lock.json record the pass must still take
        // the single mutating Run over and resume it, while the
        // never-started cancelled Run is completed exactly once through
        // the same inactive re-attach machinery.
        [Test]
        public void StartupPassResumesRunningRunBesideInterruptedApprovalReject()
        {
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sw.m1", live.Events), 'd');
            live.Register(() => new WaitOnceOperation("test.sw.wait", seen), 'e');
            var awaitingSteps = new[]
            {
                Step(0, "n1", "test.sw.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", "test.sw.m1 v1"),
            };
            var rejected = AcceptRun(live, Plan(awaitingSteps, approvals: approvals));
            Assert.AreEqual(RunState.AwaitingApproval, Load(rejected).State);

            // Run B starts while A waits — AwaitingApproval holds no
            // exclusion, so B legitimately takes coordinator.lock and
            // reaches Running with its wait journaled.
            var runningSteps = new[]
            {
                Step(0, "n1", "test.sw.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.sw.wait", 'e',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var running = AcceptRun(live, Plan(runningSteps));
            Ticks(live, 1);
            Assert.AreEqual(RunState.Running, Load(running).State);
            Assert.AreEqual(StepState.Waiting, Load(running).Steps[1].State);

            // A's rejection is journaled while B runs; the crash lands
            // before the finish's step records and terminal record —
            // run_accepted, approval_rejected.
            Assert.IsTrue(live.Coordinator.Reject(rejected, "osUser", "denied").Ok);
            TruncateJournal(live, rejected, 2);
            live.Coordinator.Dispose();
            var boundary = Load(rejected);
            Assert.AreEqual(RunState.Cancelled, boundary.State);
            Assert.IsFalse(boundary.Ended);

            // The torn hand-over leaves no lock.json record — the pass
            // arbitrates on the journals alone.
            EmptyRecordedLockState(live);

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sw.m1", fresh.Events), 'd');
            fresh.Register(() => new WaitOnceOperation("test.sw.wait", seen), 'e');
            var report = Recover(fresh);

            Assert.IsTrue(report.ExclusionHeld);
            Assert.AreEqual(2, report.Runs.Count);
            var rejectedResult = report.Runs.First(r => r.RunId == rejected);
            var runningResult = report.Runs.First(r => r.RunId == running);
            Assert.AreEqual(RunRecoveryOutcome.Resumed, rejectedResult.Outcome);
            Assert.AreEqual(RunState.Cancelled, rejectedResult.State);
            Assert.AreEqual(
                RunRecoveryOutcome.Resumed, runningResult.Outcome,
                "the Running Run is taken over and resumed — never NeedsReview");
            Assert.AreEqual(RunState.Running, runningResult.State);

            // A completed exactly once with the rejection's own
            // diagnostic — the same records the live path writes.
            var rejectedJournal = JournalRecords(fresh, rejected);
            Assert.AreEqual(
                1, RecordsOfType(rejectedJournal, JournalRecordType.ApprovalRejected).Count,
                "the journaled decision is never re-appended");
            Assert.AreEqual(
                1, RecordsOfType(rejectedJournal, JournalRecordType.StepSkipped).Count);
            Assert.AreEqual(
                0, RecordsOfType(rejectedJournal, JournalRecordType.RunResumed).Count);
            var finished = RecordsOfType(rejectedJournal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual("OW-PERM-003", (string?)data["summary"]?["code"]);
            Assert.IsTrue(Load(rejected).Ended);

            // B resumed through §F4 item 6 — run_resumed once, the
            // exclusion re-recorded for this session — and continues by
            // polling the journaled wait to its terminal end.
            var runningJournal = JournalRecords(fresh, running);
            Assert.AreEqual(
                1, RecordsOfType(runningJournal, JournalRecordType.RunResumed).Count);
            Assert.AreEqual(RunState.Running, fresh.Coordinator.StateOf(running));
            Assert.IsTrue(
                fresh.Coordinator.HoldsRunLock(running),
                "the hand-over keeps the exclusion held (SPEC §F4 item 6)");
            AssertLockJsonNames(fresh, running, Session2);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 1);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 1);
            Assert.AreEqual(RunState.Succeeded, Load(running).State);
            Assert.AreEqual(
                "{\"tick\":0}", seen[0]!.CanonicalText,
                "the wait resumed by polling a fresh instance from the token alone");
        }

        // The same pair with the crash's real residue: lock.json names
        // the Running Run — the owner record arbitrates the takeover it
        // always arbitrated, and the never-started cancelled Run still
        // completes beside it. Before the correction the record's own Run
        // was taken over and then put back into the mutating set by the
        // contradiction arm, ending both Runs NeedsReview.
        [Test]
        public void StartupPassResumesRecordedRunningRunBesideInterruptedApprovalReject()
        {
            var seen = new List<JsonValue?>();
            var live = NewFixture();
            live.Register(() => new MarkerOperation("test.sx.m1", live.Events), 'd');
            live.Register(() => new WaitOnceOperation("test.sx.wait", seen), 'e');
            var awaitingSteps = new[]
            {
                Step(0, "n1", "test.sx.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" }),
            };
            var approvals = new[]
            {
                new ApprovalRequirement("n1", "file_write", "test.sx.m1 v1"),
            };
            var rejected = AcceptRun(live, Plan(awaitingSteps, approvals: approvals));
            Assert.AreEqual(RunState.AwaitingApproval, Load(rejected).State);

            var runningSteps = new[]
            {
                Step(0, "n1", "test.sx.m1", 'd',
                    outputTypes: new Dictionary<string, string> { ["mark"] = "core.String" },
                    transitions: new Dictionary<string, int> { ["next"] = 1 }),
                Step(1, "n2", "test.sx.wait", 'e',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" }),
            };
            var running = AcceptRun(live, Plan(runningSteps));
            Ticks(live, 1);
            Assert.AreEqual(RunState.Running, Load(running).State);

            Assert.IsTrue(live.Coordinator.Reject(rejected, "osUser", "denied").Ok);
            TruncateJournal(live, rejected, 2);

            // The real crash shape: the OS handle drops while lock.json
            // still names the Run that legitimately held the exclusion.
            live.Coordinator.Dispose();
            Assert.AreEqual(
                running, LockJsonRunId(live),
                "the abandoned lock.json names the Running Run");
            Assert.IsFalse(Load(rejected).Ended);

            var fresh = NewFixture(Session2);
            fresh.Register(() => new MarkerOperation("test.sx.m1", fresh.Events), 'd');
            fresh.Register(() => new WaitOnceOperation("test.sx.wait", seen), 'e');
            var report = Recover(fresh);

            Assert.IsTrue(report.ExclusionHeld);
            Assert.AreEqual(2, report.Runs.Count);
            var rejectedResult = report.Runs.First(r => r.RunId == rejected);
            var runningResult = report.Runs.First(r => r.RunId == running);
            Assert.AreEqual(RunRecoveryOutcome.Resumed, rejectedResult.Outcome);
            Assert.AreEqual(RunState.Cancelled, rejectedResult.State);
            Assert.AreEqual(
                RunRecoveryOutcome.Resumed, runningResult.Outcome,
                "the recorded Running Run is taken over — never NeedsReview");
            Assert.AreEqual(RunState.Running, runningResult.State);

            var rejectedJournal = JournalRecords(fresh, rejected);
            Assert.AreEqual(
                1, RecordsOfType(rejectedJournal, JournalRecordType.StepSkipped).Count);
            var finished = RecordsOfType(rejectedJournal, JournalRecordType.RunFinished);
            Assert.AreEqual(1, finished.Count);
            var data = (JObject)finished[0].Data.ToToken();
            Assert.AreEqual("cancelled", (string?)data["state"]);
            Assert.AreEqual("OW-PERM-003", (string?)data["summary"]?["code"]);
            Assert.IsTrue(Load(rejected).Ended);

            var runningJournal = JournalRecords(fresh, running);
            Assert.AreEqual(
                1, RecordsOfType(runningJournal, JournalRecordType.RunResumed).Count);
            Assert.AreEqual(RunState.Running, fresh.Coordinator.StateOf(running));
            Assert.IsTrue(fresh.Coordinator.HoldsRunLock(running));
            AssertLockJsonNames(fresh, running, Session2);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 1);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Ticks(fresh, 1);
            Assert.AreEqual(RunState.Succeeded, Load(running).State);
            Assert.AreEqual("{\"tick\":0}", seen[0]!.CanonicalText);
        }
    }
}
