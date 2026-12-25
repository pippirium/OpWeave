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
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// [Core] tests for linking child workflows into one flat Plan (SPEC §D9
    /// items 6–10, local:T-W1.6-11:linked-plan). The yardstick is the same steps
    /// written into the parent by hand: only the step ids and the SourceMap may
    /// differ.
    /// </summary>
    internal sealed class LinkedPlanTests
    {
        private const string ChildPath = "Assets/Child.opweave.json";
        private const string OtherPath = "Assets/Other.opweave.json";

        // ── Operations ──────────────────────────────────────────────────────────

        private sealed class UnityShapesProvider : ITypeProvider
        {
            public IEnumerable<TypeDefinition> GetTypes() => UnityShapeTypes.All;
        }

        private static readonly ITypeRegistry s_types = TypeRegistryBuilder.Build(new[]
        {
            new TypeProviderCandidate(
                CoreTypeProvider.ProviderId, new CoreTypeProvider(), OperationOrigin.Standard),
            new TypeProviderCandidate(
                "opweave.unity-shapes", new UnityShapesProvider(), OperationOrigin.Standard),
        }).Registry;

        private sealed class TestOperation : IOperation
        {
            internal Func<StaticContext, Diagnostic?>? OnStatic;
            internal Func<StepContext, Diagnostic?>? OnPreflight;
            internal Action<string>? OnExecute;
            internal Action? OnCancel;

            internal TestOperation(OperationDescriptor descriptor) => Descriptor = descriptor;

            public OperationDescriptor Descriptor { get; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                List(OnStatic?.Invoke(ctx));

            public PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    List(OnPreflight?.Invoke(ctx)),
                    new[] { new PlannedChange("", "create", Descriptor.Id, EffectNames.AssetCreate) },
                    Json("{}"));

            // Passes its texts on, and leaves a log entry and a change behind.
            public StepResult Execute(StepContext ctx)
            {
                OnExecute?.Invoke(Texts(ctx));
                return Descriptor.ExecutionMode == ExecutionMode.Waitable
                    ? StepResult.Waiting(Json("{}"), "waiting", 1)
                    : Finish(ctx);
            }

            public StepResult Poll(StepContext ctx) => Finish(ctx);

            private StepResult Finish(StepContext ctx)
            {
                foreach (var output in Descriptor.Outputs)
                {
                    ctx.SetOutput(output.Name, Texts(ctx) + "+");
                }
                ctx.Log.Write(Severity.Info, "ran " + Descriptor.Id);
                ctx.Changes.Created(new ChangeTarget("asset", "Assets/A.txt"), undoable: false);
                return StepResult.Succeeded();
            }

            private string Texts(StepContext ctx) => string.Join("/", Descriptor.Inputs
                .Where(input => input.Type == "core.String" && ctx.IsPresent(input.Name))
                .Select(input => ctx.Get<string>(input.Name)));

            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx) => OnCancel?.Invoke();

            private static IReadOnlyList<Diagnostic> List(Diagnostic? diagnostic) =>
                diagnostic is null ? Array.Empty<Diagnostic>() : new[] { diagnostic };
        }

        private static IEnumerable<OperationDescriptor> Descriptors()
        {
            OperationDescriptor Plain(string id, params string[] effects) =>
                Op.Define(id, 1).Summary(id).Effects(effects).Build();

            yield return Plain("core.start") with { Idempotency = Idempotency.Idempotent };
            yield return Op.Define("core.subworkflow", 1)
                .Summary("Reference a child workflow.")
                .Input("workflowPath", "unity.AssetPath", required: true,
                    c => c.ConstantOnly().Pattern(@"\.opweave\.json\z"))
                .Build();
            foreach (var id in new[] { "example.text", "example.echo" })
            {
                yield return Op.Define(id, 1)
                    .Summary("Pass a text on.")
                    .Input("text", "core.String", required: false, @default: Json("\"leaf default\""))
                    .Output("text", "core.String")
                    .Effects(EffectNames.AssetCreate)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();
            }
            yield return Op.Define("example.join", 1)
                .Summary("Wait once, then pass two texts on.")
                .Input("previous", "core.String", required: true)
                .Input("text", "core.String", required: false)
                .Output("text", "core.String")
                .Effects(EffectNames.AssetCreate)
                .Idempotency(Idempotency.Idempotent)
                .Build() with { ExecutionMode = ExecutionMode.Waitable };
            yield return Op.Define("example.save", 1)
                .Summary("Write to a path the Descriptor defaults outside the allowed ones.")
                .Input("path", "unity.AssetPath", required: false,
                    @default: Json("\"Packages/a.txt\""))
                .Effects(EffectNames.AssetCreate)
                .Requires("path_writable", "path")
                .Build();
            yield return Op.Define("example.work", 1)
                .Summary("Need an approval and carry a retry contract.")
                .Input("name", "core.String", required: true)
                .Input("text", "core.String", required: false)
                .Input("amount", "core.Float", required: false, c => c.Min(0).Max(10))
                .Input("mode", "core.String", required: false, c => c.Enum("fast", "slow"))
                .Input("path", "unity.AssetPath", required: false)
                .Output("text", "core.String")
                .Effects(EffectNames.AssetDelete)
                .Idempotency(Idempotency.Reconcilable)
                .Requires("path_writable", "path")
                .Build() with
                {
                    DefaultRetry = new RetryPolicy(MaxAttempts: 3),
                    DefaultTimeoutSeconds = 42,
                };
            yield return Op.Define("example.component_use", 1)
                .Summary("Use any component.")
                .Input("component", "unity.ComponentRef<unity.Component>", required: true)
                .Build();
            yield return Op.Define("example.component_add", 1)
                .Summary("Add a component.")
                .Input("componentType", "unity.TypeName", required: true)
                .Output("component", "unity.ComponentRef<unity.Component>")
                .Requires("type_exists", "componentType")
                .Build() with
                {
                    OutputRefinement = new TypeRefinement(
                        "componentType", "component", "unity.ComponentRef<{0}>"),
                };
            yield return Plain("example.generate", EffectNames.CodeTemplate);
            yield return Plain("unity.script.compile", EffectNames.Compile);
            yield return Plain("unity.prefab.open_contents", EffectNames.AssetModify);
            yield return Plain("unity.prefab.save_contents", EffectNames.AssetModify);
        }

        // ── One compiler per test ───────────────────────────────────────────────

        private sealed class ChildFiles : IChildWorkflowSource
        {
            internal readonly Dictionary<string, JObject> Files =
                new Dictionary<string, JObject>(StringComparer.Ordinal);
            internal int Reads;

            public Result<ChildWorkflowText> Read(string workflowPath)
            {
                Reads++;
                return Files.TryGetValue(workflowPath, out var file)
                    ? Result<ChildWorkflowText>.Success(
                        new ChildWorkflowText(workflowPath, file.ToString()))
                    : Result<ChildWorkflowText>.Failure(ErrorCodes.Create(
                        ErrorCodes.OW_STORE_001, "No file at that path."));
            }
        }

        private sealed class TypeProbe : IStaticTypeProbe
        {
            public bool TypeExists(string typeName) =>
                typeName.StartsWith("UnityEngine.", StringComparison.Ordinal);
        }

        private sealed class EditMode : IEditorState
        {
            public bool IsEditMode => true;
            public bool IsCompiling => false;
            public bool IsUpdating => false;
        }

        private Dictionary<string, TestOperation> _operations = null!;
        private RegistrySnapshot _snapshot = null!;
        private ChildFiles _children = null!;
        private List<DryRunStepRequest> _preflights = null!;

        [SetUp]
        public void SetUp()
        {
            _operations = Descriptors().ToDictionary(d => d.Id, d => new TestOperation(d));
            _snapshot = RegistrySnapshotBuilder.Build(
                _operations.Values.Select(operation => new OperationCandidate(
                    operation.Descriptor, OperationOrigin.Standard, "Acme.Editor",
                    "Assets/Acme/Operation.cs", new string('a', 64),
                    HasPollImplementation: true, Implementation: operation)).ToArray(),
                s_types);
            _children = new ChildFiles();
            _preflights = new List<DryRunStepRequest>();
        }

        private ValidationReport Validate(
            JObject workflow, string? inputs = null, bool dryRun = false,
            Func<ActorKind, IPermissionPolicy>? policyFor = null)
        {
            var compiler = new WorkflowCompiler(
                _snapshot,
                (nodeId, parameters, _) => new OperationContractFixtures.Static(nodeId, parameters),
                new TypeProbe(),
                new PlanProvenanceFixtures.Stub(),
                dryRunContextFactory: request =>
                {
                    _preflights.Add(request);
                    return new JsonStepContext(
                        request.Inputs,
                        new StepChangeRecorder(request.StepIndex, request.NodeId),
                        new StepLogSink(
                            "dryrun", request.StepIndex,
                            (_, _, _, _) => Result<Unit>.Success(Unit.Value)),
                        pendingProducers: request.PendingProducers);
                },
                dryRunEditorState: new EditMode(),
                dryRunIsMainThread: () => true,
                policyFor: policyFor,
                childWorkflows: _children);
            return compiler.Validate(new ValidationRequest(
                Document(workflow),
                inputs is null ? null : Json(inputs),
                dryRun ? ValidationMode.DryRun : ValidationMode.Static,
                ActorKind.Agent));
        }

        private CompiledPlan Plan(JObject workflow, string? inputs = null, bool dryRun = false)
        {
            var report = Validate(workflow, inputs, dryRun);
            Assert.IsEmpty(Describe(report.Errors.Concat(report.Warnings)));
            Assert.IsNotNull(report.Plan);
            return report.Plan!;
        }

        private static WorkflowDocument Document(JObject workflow)
        {
            var read = WorkflowSerializer.Read(workflow.ToString());
            Assert.IsTrue(read.Ok, Describe(read.Diagnostics));
            return read.Value!;
        }

        private static JsonValue Json(string text) => JsonValue.Parse(text).Value!;

        private static string Describe(IEnumerable<Diagnostic> diagnostics) =>
            string.Join("\n", diagnostics.Select(
                d => $"{d.Code} {d.NodeId}.{d.Port} {d.JsonPath}: {d.Message} [{d.Hint}]"));

        private static string Where(IEnumerable<Diagnostic> diagnostics) =>
            string.Join("; ", diagnostics.Select(
                d => $"{d.Code} {d.NodeId}.{d.Port} {d.JsonPath}"));

        private static string[] StepIds(CompiledPlan plan) =>
            plan.Steps.Select(step => step.NodeId).ToArray();

        // ── Workflow builders ───────────────────────────────────────────────────

        // start and the given nodes in one line of control flow.
        private static JObject Flow(string id, params JObject[] nodes)
        {
            var all = nodes.Prepend(Node("start", "core.start")).ToArray();
            return new JObject
            {
                ["schemaVersion"] = "1.0",
                ["id"] = id,
                ["inputs"] = new JArray(),
                ["outputs"] = new JArray(),
                ["nodes"] = new JArray(all),
                ["controlEdges"] = new JArray(all.Zip(all.Skip(1), (from, to) =>
                    new JObject { ["from"] = from["id"], ["to"] = to["id"] })),
                ["dataEdges"] = new JArray(),
                ["inputBindings"] = new JArray(),
            };
        }

        private static JObject Node(
            string id, string operation, string? parameters = null, string? policy = null)
        {
            var node = new JObject { ["id"] = id, ["operation"] = operation, ["version"] = 1 };
            if (parameters is not null)
            {
                node["parameters"] = JObject.Parse(parameters);
            }
            if (policy is not null)
            {
                node["policy"] = JObject.Parse(policy);
            }
            return node;
        }

        private static JObject Sub(string id, string path = ChildPath, string parameters = "{}")
        {
            var node = Node(id, "core.subworkflow", parameters);
            node["parameters"]!["workflowPath"] = path;
            return node;
        }

        private static JObject Add(JObject flow, string member, params JObject[] items)
        {
            foreach (var item in items)
            {
                ((JArray)flow[member]!).Add(item);
            }
            return flow;
        }

        private static JObject Input(
            string id, string type = "core.String", bool required = false, JToken? @default = null)
        {
            var input = new JObject { ["id"] = id, ["type"] = type, ["required"] = required };
            if (@default is not null)
            {
                input["default"] = @default;
            }
            return input;
        }

        private static JObject Port(string port)
        {
            var parts = port.Split('.');
            return new JObject { ["node"] = parts[0], ["port"] = parts[1] };
        }

        private static JObject Output(string id, string from) =>
            new JObject { ["id"] = id, ["from"] = Port(from) };

        private static JObject Edge(string from, string to) =>
            new JObject { ["from"] = Port(from), ["to"] = Port(to) };

        private static JObject Bind(string input, string to) =>
            new JObject { ["fromInput"] = input, ["to"] = Port(to) };

        // A child whose only node takes text from the child input "text" and
        // yields it as the output "result".
        private static JObject TextChild(string? @default = null, string leaf = "say") =>
            Add(Add(Add(
                    Flow("example.child", Node(leaf, "example.text")),
                    "inputs", Input("text", @default: @default is null ? null : new JValue(@default))),
                "inputBindings", Bind("text", leaf + ".text")),
                "outputs", Output("result", leaf + ".text"));

        // ── The same steps, linked and written by hand ──────────────────────────

        // One child with a policy, a label, an inner edge and a default, fed by an
        // edge, a binding and a constant. The hand-written twin names its steps
        // sub_first and sub_second.
        private (JObject Linked, JObject ByHand) Twins()
        {
            var first = Node(
                "first", "example.work", "{'mode': 'fast'}",
                policy: "{'timeoutSeconds': 7, 'maxAttempts': 5}");
            var second = Node("second", "example.work", "{'name': 'fixed'}");
            second["label"] = "Second";
            _children.Files[ChildPath] = Add(Add(Add(Add(
                    Flow("example.child", first, second, Node("idle", "example.text")),
                    "inputs",
                    Input("text"), Input("name", required: true), Input("amount", "core.Float")),
                "inputBindings",
                    Bind("text", "first.text"), Bind("name", "first.name"),
                    Bind("amount", "second.amount")),
                "dataEdges", Edge("first.text", "second.text")),
                "outputs", Output("result", "second.text"));

            JObject Parent(params JObject[] middle) => Add(
                Flow(
                    "example.parent",
                    middle
                        .Prepend(Node("make", "example.text", "{'text': 'made'}"))
                        .Append(Node("after", "example.work", "{'name': 'after'}"))
                        .ToArray()),
                "inputs", Input("title", required: true), Input("unused", @default: "x"));

            var linked = Add(Add(Add(
                    Parent(Sub("sub", parameters: "{'amount': 4}")),
                    "dataEdges", Edge("make.text", "sub.text"), Edge("sub.result", "after.text")),
                "inputBindings", Bind("title", "sub.name")),
                "outputs", Output("made", "make.text"), Output("result", "sub.result"));

            JObject Renamed(JObject node)
            {
                var copy = (JObject)node.DeepClone();
                copy["id"] = "sub_" + (string)copy["id"]!;
                return copy;
            }
            var middleOfTwin = new[] { first, second, Node("idle", "example.text") }
                .Select(Renamed).ToArray();
            ((JObject)middleOfTwin[1]["parameters"]!)["amount"] = 4;
            var byHand = Add(Add(Add(
                    Parent(middleOfTwin),
                    "dataEdges",
                    Edge("make.text", "sub_first.text"),
                    Edge("sub_first.text", "sub_second.text"),
                    Edge("sub_second.text", "after.text")),
                "inputBindings", Bind("title", "sub_first.name")),
                "outputs", Output("made", "make.text"), Output("result", "sub_second.text"));
            return (linked, byHand);
        }

        private static string Unlinked(string text) => text.Replace("sub/", "sub_");

        [Test]
        public void LinkedPlan_DiffersFromTheHandWrittenOneOnlyInStepIdsAndSourceMap()
        {
            var (linkedFlow, byHandFlow) = Twins();

            var linked = Plan(linkedFlow, "{\"title\":\"T\"}");
            var byHand = Plan(byHandFlow, "{\"title\":\"T\"}");

            Assert.AreEqual(
                new[] { "start", "make", "sub/first", "sub/second", "sub/idle", "after" },
                StepIds(linked));
            // The whole execution meaning: steps, sources, transitions, retry,
            // timeouts, effects, approvals and fingerprints.
            Assert.AreEqual(
                byHand.PlanHashInput.CanonicalText, Unlinked(linked.PlanHashInput.CanonicalText));
            Assert.AreEqual(byHand.Outputs, linked.Outputs);
            Assert.AreEqual(byHand.Effects, linked.Effects);
            Assert.AreEqual(
                byHand.Approvals,
                linked.Approvals.Select(a => a with { NodeId = Unlinked(a.NodeId) }));
            Assert.AreEqual(byHand.Inputs, linked.Inputs);
            Assert.AreEqual(byHand.EffectiveInputs, linked.EffectiveInputs);
            Assert.AreEqual(1, linked.FormatVersion);

            // Guards against both sides being empty in the same way.
            Assert.AreEqual(
                new[] { "sub/first", "sub/second", "after" },
                linked.Approvals.Select(a => a.NodeId));
            Assert.AreEqual((7, 5), (linked.Steps[2].TimeoutSeconds, linked.Steps[2].Retry.MaxAttempts));
            Assert.AreEqual((42, 3), (linked.Steps[3].TimeoutSeconds, linked.Steps[3].Retry.MaxAttempts));

            Assert.AreEqual(
                new[]
                {
                    new PlanSourceMapEntry(2, ChildPath + "#first"),
                    new PlanSourceMapEntry(3, ChildPath + "#second"),
                    new PlanSourceMapEntry(4, ChildPath + "#idle"),
                },
                linked.SourceMap);
            Assert.IsEmpty(byHand.SourceMap);
            Assert.AreEqual(Document(linkedFlow).Canonical.WorkflowHash, linked.WorkflowHash);
        }

        [Test]
        public void DryRun_GivesEveryStepTheSameViewAsTheHandWrittenOne()
        {
            static string View(DryRunStepRequest request) => Unlinked(string.Join(" ",
                request.StepIndex,
                request.NodeId,
                string.Join(",", request.Inputs.Select(
                    p => p.Key + "=" + (p.Value.IsPresent ? p.Value.Value!.CanonicalText : "-"))),
                string.Join(",", request.InputTypes.Select(p => p.Key + ":" + p.Value)),
                string.Join(",", request.OutputTypes.Select(p => p.Key + ":" + p.Value)),
                string.Join(",", request.PendingProducers.Select(p => p.Key + "<" + p.Value)),
                "after " + string.Join(",", request.PrecedingSteps.Select(p => p.NodeId))));
            var (linkedFlow, byHandFlow) = Twins();

            var linked = Validate(linkedFlow, "{\"title\":\"T\"}", dryRun: true);
            var linkedViews = _preflights.Select(View).ToArray();
            _preflights.Clear();
            var byHand = Validate(byHandFlow, "{\"title\":\"T\"}", dryRun: true);

            Assert.IsTrue(linked.Ok, Describe(linked.Errors));
            Assert.AreEqual(_preflights.Select(View), linkedViews);
            Assert.AreEqual(6, linkedViews.Length);
            StringAssert.EndsWith("after start,make,sub_first,sub_second,sub_idle", linkedViews[5]);
            Assert.AreEqual(
                byHand.PlannedChanges,
                linked.PlannedChanges!.Select(c => c with { NodeId = Unlinked(c.NodeId) }));
            Assert.AreEqual("sub/first", linked.PlannedChanges![2].NodeId);
        }

        // ── What a child input hands on ─────────────────────────────────────────

        private static IEnumerable<TestCaseData> Suppliers()
        {
            TestCaseData Case(
                string name, string? childDefault, Action<JObject> supply, InputSource expected) =>
                new TestCaseData(childDefault, supply, expected).SetName("ChildInput_" + name);

            yield return Case(
                "Edge", "child", f => Add(f, "dataEdges", Edge("make.text", "sub.text")),
                new FromStep(1, "text"));
            yield return Case(
                "ParentInputWithItsOwnDefault", "child",
                f => Add(f, "inputBindings", Bind("text", "sub.text")), new FromInput("text"));
            yield return Case(
                "ParentInputWithoutAValue", "child",
                f => Add(f, "inputBindings", Bind("empty", "sub.text")), new FromInput("empty"));
            yield return Case(
                "Constant", "child", f => f["nodes"]![2]!["parameters"]!["text"] = "given",
                new Constant(Json("\"given\"")));
            yield return Case(
                "ChildDefault", "child", _ => { }, new Default(Json("\"child\"")));
            // The leaf port has a Descriptor default, but the child connected it.
            yield return Case("Nothing", null, _ => { }, new Missing());
        }

        [TestCaseSource(nameof(Suppliers))]
        public void ChildInput_HandsOnExactlyWhatTheParentSupplied(
            string? childDefault, Action<JObject> supply, InputSource expected)
        {
            _children.Files[ChildPath] = TextChild(childDefault);
            var parent = Add(
                Flow(
                    "example.parent", Node("make", "example.text"), Sub("sub"),
                    Node("after", "example.text")),
                "inputs", Input("text", @default: "parent"), Input("empty"));
            Add(parent, "inputBindings", Bind("text", "after.text"));
            supply(parent);

            var plan = Plan(parent, "{}", dryRun: true);
            var reloaded = PlanJsonCodec.Read(PlanJsonCodec.Write(plan)).Plan!;

            foreach (var candidate in new[] { plan, reloaded })
            {
                Assert.AreEqual(expected, candidate.Steps[2].Inputs["text"]);
                Assert.AreEqual(new FromInput("text"), candidate.Steps[3].Inputs["text"]);
                Assert.AreEqual("{\"text\":\"parent\"}", candidate.EffectiveInputs.CanonicalText);
            }
            Assert.AreEqual(expected is not Missing, _preflights[2].InputTypes.ContainsKey("text"));
            var seen = _preflights[2].Inputs["text"];
            Assert.AreEqual(
                expected switch
                {
                    Constant constant => constant.Value.CanonicalText,
                    Default @default => @default.Value.CanonicalText,
                    FromInput { InputId: "text" } => "\"parent\"",
                    _ => null,
                },
                seen.IsPresent ? seen.Value!.CanonicalText : null);
        }

        // A Descriptor default the step never uses must not refuse the workflow.
        [Test]
        public void EmptyPort_IsNotCheckedByItsDescriptorDefault()
        {
            var child = _children.Files[ChildPath] = Add(Add(
                    Flow("example.child", Node("save", "example.save")),
                    "inputs", Input("path", "unity.AssetPath")),
                "inputBindings", Bind("path", "save.path"));
            var parent = Flow("example.parent", Sub("sub"));

            Assert.AreEqual(new Missing(), Plan(parent).Steps[1].Inputs["path"]);

            ((JArray)child["inputBindings"]!).Clear();
            AssertRejected(
                Validate(parent),
                "OW-PERM-002 sub.workflowPath $.nodes[1].parameters.workflowPath", "$.nodes[1]");
        }

        // Only the parent's constant tells which component the child adds.
        [Test]
        public void ConstantFromTheParent_RefinesTheOutputTypeOnBothSidesOfTheBoundary()
        {
            var use = Node("use", "example.component_use");
            var child = _children.Files[ChildPath] = Add(Add(Add(
                    Flow("example.child", Node("add", "example.component_add"), use),
                    "inputs", Input("componentType", "unity.TypeName", required: true)),
                "inputBindings", Bind("componentType", "add.componentType")),
                "outputs", Output("component", "add.component"));
            Add(child, "dataEdges", Edge("add.component", "use.component"));
            JObject Parent(string type) => Add(
                Flow("example.parent", Sub("sub", parameters: $"{{'componentType': '{type}'}}"), use),
                "dataEdges", Edge("sub.component", "use.component"));

            Assert.AreEqual(
                "unity.ComponentRef<unity.Animator>",
                Plan(Parent("UnityEngine.Animator")).Steps[1].OutputTypes["component"]);

            // A class nobody knows to be a component fits no component port, as in
            // a hand-written workflow.
            var report = Validate(Parent("Acme.Unknown"));
            Assert.AreEqual(
                "OW-TYPE-002 sub.workflowPath $.nodes[1].parameters.workflowPath; " +
                    "OW-UNITY-006 sub.componentType $.nodes[1].parameters.componentType; " +
                    "OW-TYPE-002 use.component $.dataEdges[0]",
                Where(report.Errors));
            StringAssert.StartsWith(
                $"In child workflow '{ChildPath}' at $.dataEdges[0].", report.Errors[0].Hint);
        }

        // ── Shapes ──────────────────────────────────────────────────────────────

        [Test]
        public void StartOnlyChild_LeavesNoStepBehind()
        {
            _children.Files[ChildPath] = Flow("example.child");

            var between = Plan(Flow("example.parent", Sub("sub"), Node("after", "example.text")));
            Assert.AreEqual(new[] { "start", "after" }, StepIds(between));
            Assert.AreEqual(1, between.Steps[0].Transitions["next"]);

            var last = Plan(Flow("example.parent", Sub("sub")));
            Assert.AreEqual(new[] { "start" }, StepIds(last));
            Assert.AreEqual(PlanBuilder.EndTransition, last.Steps[0].Transitions["next"]);
            Assert.IsEmpty(last.SourceMap);
        }

        [Test]
        public void ChildrenChain_AndOneChildServesSeveralNodesAndParents()
        {
            _children.Files[ChildPath] = TextChild();
            _children.Files[OtherPath] = TextChild(leaf: "tell");
            var parent = Add(
                Flow(
                    "example.parent", Sub("one", parameters: "{'text': 'a'}"), Sub("two", OtherPath),
                    Sub("three")),
                "outputs", Output("result", "three.result"));
            Add(parent, "dataEdges",
                Edge("one.result", "two.text"), Edge("two.result", "three.text"));

            var plan = Plan(parent);

            Assert.AreEqual(new[] { "start", "one/say", "two/tell", "three/say" }, StepIds(plan));
            Assert.AreEqual(
                new InputSource[]
                {
                    new Constant(Json("\"a\"")), new FromStep(1, "text"), new FromStep(2, "text"),
                },
                plan.Steps.Skip(1).Select(step => step.Inputs["text"]));
            Assert.AreEqual(new[] { new PlanOutput("result", 3, "text") }, plan.Outputs);
            Assert.AreEqual(
                new[] { "1 " + ChildPath + "#say", "2 " + OtherPath + "#tell", "3 " + ChildPath + "#say" },
                plan.SourceMap.Select(entry => entry.StepIndex + " " + entry.SourcePath));

            var another = Plan(Flow("example.another", Sub("only", parameters: "{'text': 'b'}")));
            Assert.AreEqual(new Constant(Json("\"b\"")), another.Steps[1].Inputs["text"]);
        }

        [Test]
        public void StepLimit_CountsTheLinkedSteps()
        {
            JObject Leaves(int count) => Flow(
                "example.child",
                Enumerable.Range(0, count).Select(i => Node("n" + i, "example.text")).ToArray());
            var parent = Flow("example.parent", Sub("one"), Sub("two", OtherPath));
            _children.Files[ChildPath] = Leaves(100);
            _children.Files[OtherPath] = Leaves(99);

            Assert.AreEqual(200, Plan(parent).Steps.Count);

            _children.Files[OtherPath] = Leaves(100);
            var report = Validate(parent, dryRun: true);

            Assert.AreEqual("OW-VAL-010 . ", Where(report.Errors), Describe(report.Errors));
            StringAssert.Contains("201", report.Errors[0].Message);
            StringAssert.Contains("child workflows", report.Errors[0].Hint);
            Assert.IsNull(report.Plan);
        }

        // ── planHash ────────────────────────────────────────────────────────────

        private static IEnumerable<TestCaseData> ChildEdits()
        {
            TestCaseData Case(string name, bool changes, string path, JToken value) =>
                new TestCaseData(changes, path, value).SetName("ChildEdit_" + name);

            yield return Case("InputDefault", true, "inputs[0].default", "other");
            yield return Case(
                "LeafPolicy", true, "nodes[1].policy", new JObject { ["maxAttempts"] = 2 });
            yield return Case(
                "LeafOperation", true, "nodes[1].operation", "example.echo");
            yield return Case(
                "Layout", false, "layout",
                JObject.Parse("{'nodes': {'say': {'x': 5, 'y': 6}}, 'notes': []}"));
            yield return Case("Title", false, "title", "New title");
            yield return Case("Description", false, "inputs[0].description", "New description.");
        }

        [TestCaseSource(nameof(ChildEdits))]
        public void ChildEdit_ChangesThePlanHashOnlyWhenTheExecutionChanges(
            bool changes, string path, JToken value)
        {
            var parent = Flow("example.parent", Sub("sub"));
            var child = _children.Files[ChildPath] = TextChild("child");
            var before = Plan(parent);

            var dot = path.LastIndexOf('.');
            child.SelectToken(path.Substring(0, Math.Max(dot, 0)))![path.Substring(dot + 1)] = value;
            var after = Plan(parent);

            Assert.AreEqual(changes, before.PlanHash != after.PlanHash);
            Assert.AreEqual(before.WorkflowHash, after.WorkflowHash, "the parent did not change");
        }

        [Test]
        public void ExecutionInput_ReachesThePlanHashThroughTheChild()
        {
            _children.Files[ChildPath] = TextChild();
            var parent = Add(Add(
                    Flow("example.parent", Sub("sub")), "inputs", Input("text")),
                "inputBindings", Bind("text", "sub.text"));

            Assert.AreNotEqual(
                Plan(parent, "{\"text\":\"a\"}").PlanHash, Plan(parent, "{\"text\":\"b\"}").PlanHash);
        }

        // ── Findings that only the linked whole has ─────────────────────────────

        private void AssertRejected(
            ValidationReport report, string where, string? childLocation, string path = ChildPath)
        {
            Assert.AreEqual(where, Where(report.Errors), Describe(report.Errors));
            Assert.IsFalse(report.Ok);
            Assert.IsNull(report.Plan);
            if (childLocation is not null)
            {
                StringAssert.StartsWith(
                    $"In child workflow '{path}' at {childLocation}.", report.Errors[0].Hint);
            }
        }

        // The child input is optional without a default, but its text reaches a
        // required port.
        private JObject NameChildAndParent()
        {
            _children.Files[ChildPath] = Add(Add(
                    Flow("example.child", Node("work", "example.work")), "inputs", Input("name")),
                "inputBindings", Bind("name", "work.name"));
            return Add(Flow("example.parent", Sub("sub")), "inputs", Input("maybe"));
        }

        [TestCase(null)]
        [TestCase("{}")]
        public void RequiredPortBehindAnUnsuppliedChildInput_IsRefusedFromTheDocumentAlone(
            string? inputs) =>
            AssertRejected(
                Validate(NameChildAndParent(), inputs),
                "OW-VAL-005 sub.name $.nodes[1]", "$.inputBindings[0]");

        [Test]
        public void RequiredPortBehindAnEmptyParentInput_IsRefusedOnceInputsAreKnown()
        {
            var parent = Add(NameChildAndParent(), "inputBindings", Bind("maybe", "sub.name"));

            Assert.IsTrue(Validate(parent).Ok);
            Assert.IsTrue(Validate(parent, "{\"maybe\":\"given\"}").Ok);
            AssertRejected(
                Validate(parent, "{}"),
                "OW-VAL-005 sub.name $.inputBindings[0]", "$.inputBindings[0]");
        }

        // The child declares port as an input of the given type and binds it.
        private JObject ParentOfBoundPort(
            string port, string type, JToken? @default, string parameters)
        {
            _children.Files[ChildPath] = Add(Add(
                    Flow("example.child", Node("work", "example.work", "{'name': 'n'}")),
                    "inputs", Input("other"), Input(port, type, @default: @default)),
                "inputBindings", Bind(port, "work." + port));
            return Flow(
                "example.parent", Node("make", "example.text"), Sub("sub", parameters: parameters));
        }

        [TestCase("mode", "core.String", "\"medium\"", "OW-OP-006")]
        [TestCase("amount", "core.Float", "11", "OW-OP-006")]
        [TestCase("path", "unity.AssetPath", "\"Packages/a.txt\"", "OW-PERM-002")]
        public void ValueOutsideTheLeafPortsBounds_IsRefusedWhereItWasWritten(
            string port, string type, string value, string code)
        {
            AssertRejected(
                Validate(ParentOfBoundPort(port, type, null, $"{{'{port}': {value}}}")),
                $"{code} sub.{port} $.nodes[2].parameters.{port}", "$.inputBindings[0]");

            AssertRejected(
                Validate(ParentOfBoundPort(port, type, JToken.Parse(value), "{}")),
                $"{code} sub.workflowPath $.nodes[2].parameters.workflowPath",
                "$.inputs[1].default");
        }

        [Test]
        public void StaticCheck_SeesTheLinkedValuesAndIsReportedOnce()
        {
            _operations["example.text"].OnStatic = ctx =>
            {
                var text = ctx.Parameters["text"];
                return text.IsPresent && text.Value!.CanonicalText == "\"bad\""
                    ? ErrorCodes.Create(ErrorCodes.OW_OP_006, "Bad text.", port: "text")
                    : ErrorCodes.Create(ErrorCodes.OW_VAL_014, "Always.") with { NodeId = ctx.NodeId };
            };
            _children.Files[ChildPath] = TextChild();
            var parent = Flow(
                "example.parent", Node("make", "example.text"),
                Sub("sub", parameters: "{'text': 'good'}"));

            var good = Validate(parent);
            Assert.IsTrue(good.Ok, Describe(good.Errors));
            Assert.AreEqual(
                "OW-VAL-014 make. ; OW-VAL-014 sub.workflowPath $.nodes[2].parameters.workflowPath",
                Where(good.Warnings));

            parent["nodes"]![2]!["parameters"]!["text"] = "bad";
            AssertRejected(
                Validate(parent), "OW-OP-006 sub.text $.nodes[2].parameters.text",
                "$.inputBindings[0]");
        }

        [Test]
        public void PreflightFinding_NamesTheNodeTheAuthorCanEdit()
        {
            _operations["example.text"].OnPreflight = ctx =>
                ErrorCodes.Create(ErrorCodes.OW_UNITY_001, "Not there.", port: "text");
            _children.Files[ChildPath] = TextChild();
            var parent = Flow("example.parent", Sub("sub", parameters: "{'text': 'x'}"));

            AssertRejected(
                Validate(parent, dryRun: true),
                "OW-UNITY-001 sub.text $.nodes[1].parameters.text", "$.inputBindings[0]");

            ((JArray)_children.Files[ChildPath]["inputBindings"]!).Clear();
            AssertRejected(
                Validate(parent, dryRun: true),
                "OW-UNITY-001 sub.workflowPath $.nodes[1].parameters.workflowPath",
                "$.nodes[1], port 'text'");
        }

        private sealed class DenyDelete : IPermissionPolicy
        {
            public PolicyActor Actor => PolicyActor.Agent;
            public bool DestructiveRequiresAsk => true;
            public PermissionLevel LevelFor(string effect) =>
                effect == EffectNames.AssetDelete ? PermissionLevel.Deny : PermissionLevel.Allow;
        }

        [Test]
        public void DeniedLeafEffect_RefusesTheParent()
        {
            _children.Files[ChildPath] =
                Flow("example.child", Node("work", "example.work", "{'name': 'n'}"));

            AssertRejected(
                Validate(
                    Flow("example.parent", Sub("sub")), policyFor: _ => new DenyDelete()),
                "OW-PERM-001 sub.workflowPath $.nodes[1].parameters.workflowPath", "$.nodes[1]");
        }

        // ── Order rules across the boundary ─────────────────────────────────────

        private static JObject One(string operation) =>
            Flow("example.child", Node("only", operation));

        [Test]
        public void PrefabEdit_SpansChildrenAndRefusesACompileInBetween()
        {
            const string open = "unity.prefab.open_contents";
            const string save = "unity.prefab.save_contents";
            const string compile = "unity.script.compile";
            _children.Files[ChildPath] = One(open);
            _children.Files[OtherPath] = One(save);

            Plan(Flow(
                "example.parent", Sub("open"), Node("edit", "example.text"), Sub("save", OtherPath)));

            AssertRejected(
                Validate(Flow(
                    "example.parent", Sub("open"), Node("compile", compile), Sub("save", OtherPath))),
                "OW-VAL-012 compile. $.nodes[2]", null);

            _children.Files[ChildPath] = One(compile);
            AssertRejected(
                Validate(Flow(
                    "example.parent", Node("open", open), Sub("compile"), Node("save", save))),
                "OW-VAL-012 compile.workflowPath $.nodes[2].parameters.workflowPath", "$.nodes[1]");
        }

        [Test]
        public void GeneratedType_NeedsACompileEvenWhenAChildGeneratesIt()
        {
            // Two steps, so the later parent nodes move away from their own index.
            _children.Files[ChildPath] = Flow(
                "example.child", Node("only", "example.generate"), Node("more", "example.text"));
            _children.Files[OtherPath] = One("unity.script.compile");
            var use = Node("use", "example.component_add", "{'componentType': 'Acme.Generated'}");

            Assert.AreEqual(
                "OW-VAL-013 use. $.nodes[2]; OW-VAL-015 use.componentType $.nodes[2].parameters.componentType",
                Where(Validate(Flow("example.parent", Sub("generate"), use)).Warnings));

            Assert.AreEqual(
                "OW-VAL-015 use.componentType $.nodes[3].parameters.componentType",
                Where(Validate(Flow(
                    "example.parent", Sub("generate"), Sub("compile", OtherPath), use)).Warnings));

            // Nothing generated the type.
            AssertRejected(
                Validate(Flow("example.parent", Sub("compile", OtherPath), use)),
                "OW-UNITY-006 use.componentType $.nodes[2].parameters.componentType", null);
        }

        // ── Stored Plans and Runs ───────────────────────────────────────────────

        private string? _root;

        private string Root()
        {
            _root = Path.Combine(
                Path.GetTempPath(), "OpWeave.LinkedPlan." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            return _root;
        }

        [TearDown]
        public void TearDown()
        {
            if (_root is not null)
            {
                Directory.Delete(_root, recursive: true);
                _root = null;
            }
        }

        [TestCase(null)]
        [TestCase(ChildPath + "#say")]
        [TestCase("sub/say")]
        public void StoredPlan_ReloadsAsWritten_AndAnEditedOneIsRefused(string? edited)
        {
            _children.Files[ChildPath] = TextChild("child");
            var parent = Add(Flow("example.parent", Sub("sub")), "outputs", Output("r", "sub.result"));
            var plan = Plan(parent);
            var root = Root();
            var store = new FileRunStore(root, "session");
            var runId = Identifiers.NewRunId();
            Assert.IsTrue(store.CreateRun(runId, plan, Document(parent)).Ok);
            var file = Path.Combine(root, "Runs", runId, "plan.json");
            var text = File.ReadAllText(file);
            if (edited is not null)
            {
                StringAssert.Contains(edited, text);
                File.WriteAllText(file, text.Replace(edited, edited + "2"));
            }

            var loaded = store.Load(runId);

            if (edited is null)
            {
                Assert.IsTrue(loaded.Ok, Describe(loaded.Diagnostics));
                Assert.AreEqual(text, PlanJsonCodec.Write(loaded.Value!.Plan!));
                Assert.AreEqual(plan.SourceMap, loaded.Value.Plan!.SourceMap);
                return;
            }
            Assert.AreEqual(RunState.NeedsReview, loaded.Value!.State);
            StringAssert.Contains(ErrorCodes.OW_STORE_002, Describe(loaded.Diagnostics));
        }

        private sealed class Clock : IClock
        {
            public DateTimeOffset UtcNow { get; internal set; } =
                new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        }

        private sealed class AllSatisfied : IRequirementEvaluator
        {
            public RequirementEvaluation Evaluate(Requirement requirement, StepContext context) =>
                RequirementEvaluation.Satisfied();
        }

        private sealed class NoUndo : IDisposable
        {
            public void Dispose()
            {
            }
        }

        [Test]
        public void LinkedPlan_RunsStepByStepAndRecordsTheChildStepIds()
        {
            _children.Files[ChildPath] = TextChild("child");
            var parent = Add(Add(
                    Flow("example.parent", Sub("one"), Sub("two")),
                    "dataEdges", Edge("one.result", "two.text")),
                "outputs", Output("result", "two.result"));
            var plan = Plan(parent);
            var root = Root();
            var store = new FileRunStore(root, "session");
            using var coordinator = new RunCoordinator(
                store, (id, p, document, actor) => store.CreateRun(id, p, document, actor),
                new EditMode(), new Clock(), () => _snapshot,
                () => CoordinatorRunLock.TryAcquire(root), "session");
            var loop = new RunLoop(
                coordinator, new Clock(), new EditMode(), s_types, _snapshot,
                step => Result<IOperation>.Success(_operations[step.OperationId]),
                new AllSatisfied(), _ => new NoUndo(), () => false,
                () => Result<PlanEnvironment>.Success(PlanProvenanceFixtures.Environment));

            var accepted = coordinator.Accept(
                plan, Document(parent), ActorKind.Agent, new AcceptOptions(null, false));
            Assert.IsTrue(accepted.Ok, Describe(accepted.Diagnostics));
            for (var tick = 0;
                tick < 10 && coordinator.StateOf(accepted.Value!.RunId) != RunState.Succeeded;
                tick++)
            {
                var ticked = loop.Tick();
                Assert.IsTrue(ticked.Ok, Describe(ticked.Diagnostics));
            }

            var run = store.Load(accepted.Value!.RunId);
            Assert.IsTrue(run.Ok, Describe(run.Diagnostics));
            Assert.AreEqual(RunState.Succeeded, run.Value!.State);
            Assert.AreEqual("{\"result\":\"child++\"}", run.Value.Outputs!.CanonicalText);
            Assert.AreEqual(
                new[] { "start", "one/say", "two/say" },
                run.Value.Steps
                    .Where(step => step.Changes is not null)
                    .SelectMany(step => step.Changes!.ToToken())
                    .Select(change => (string?)change["nodeId"]));
            Assert.AreEqual(
                2,
                File.ReadLines(Path.Combine(root, "Runs", accepted.Value!.RunId, "journal.ndjson"))
                    .Count(line => line.Contains("ran example.text")));
        }

        // ── Runs that fail, are cancelled or are interrupted ────────────────────

        // Steps: start, one/say, two/join, after. The parent and the second child
        // both name an input "text", each with its own default.
        private JObject Chain()
        {
            _children.Files[ChildPath] = TextChild();
            _children.Files[OtherPath] = Add(Add(Add(
                    Flow("example.other", Node("join", "example.join")),
                    "inputs",
                    Input("previous", required: true), Input("text", @default: "child")),
                "inputBindings", Bind("previous", "join.previous"), Bind("text", "join.text")),
                "outputs", Output("result", "join.text"));
            return Add(Add(Add(Add(
                    Flow(
                        "example.parent", Sub("one"), Sub("two", OtherPath),
                        Node("after", "example.echo")),
                    "inputs", Input("text", @default: "parent")),
                "inputBindings", Bind("text", "one.text"), Bind("text", "after.text")),
                "dataEdges", Edge("one.result", "two.previous")),
                "outputs", Output("result", "two.result"), Output("last", "after.text"));
        }

        // The Runner of one Editor session.
        private sealed class Session : IDisposable
        {
            private readonly Clock _clock = new Clock();
            private readonly RunCoordinator _coordinator;
            private readonly RunLoop _loop;
            internal readonly FileRunStore Store;

            internal Session(
                string root, string id, RegistrySnapshot snapshot,
                IReadOnlyDictionary<string, TestOperation> operations,
                Action<StepContextRequest>? onStep = null)
            {
                Store = new FileRunStore(root, id);
                _coordinator = new RunCoordinator(
                    Store, (run, p, document, actor) => Store.CreateRun(run, p, document, actor),
                    new EditMode(), _clock, () => snapshot,
                    () => CoordinatorRunLock.TryAcquire(root), id);
                _loop = new RunLoop(
                    _coordinator, _clock, new EditMode(), s_types, snapshot,
                    step => Result<IOperation>.Success(operations[step.OperationId]),
                    new AllSatisfied(), _ => new NoUndo(), () => false,
                    () => Result<PlanEnvironment>.Success(PlanProvenanceFixtures.Environment),
                    stepContextFactory: request =>
                    {
                        onStep?.Invoke(request);
                        return new JsonStepContext(
                            request.Inputs, request.Changes, request.Log, request.ResumeToken,
                            resources: request.Resources);
                    });
            }

            internal string Accept(CompiledPlan plan, WorkflowDocument parent) =>
                Value(_coordinator.Accept(
                    plan, parent, ActorKind.Agent, new AcceptOptions(null, false))).RunId;

            internal void Resume(string runId) => Value(_loop.Resume(runId));

            internal void Cancel(string runId) => Value(_coordinator.Cancel(runId, "stop"));

            // Ticks until the Run ends, or a step waits if asked to stop there.
            internal void Run(string runId, bool untilWaiting = false)
            {
                for (var tick = 0; tick < 10 && !Store.Load(runId).Value!.Ended; tick++)
                {
                    _clock.UtcNow += TimeSpan.FromSeconds(1);
                    Value(_loop.Tick());
                    if (untilWaiting &&
                        Store.Load(runId).Value!.Steps.Any(s => s.State == StepState.Waiting))
                    {
                        return;
                    }
                }
            }

            private static T Value<T>(Result<T> result)
            {
                Assert.IsTrue(result.Ok, Describe(result.Diagnostics));
                return result.Value!;
            }

            public void Dispose() => _coordinator.Dispose();
        }

        // The effect of each step, in order.
        private static readonly string[] s_chainEffects =
        {
            "core.start:", "example.text:parent", "example.join:parent+/child",
            "example.echo:parent",
        };

        private static IEnumerable<TestCaseData> Endings()
        {
            const string first =
                "run_accepted; run_started; step_started 0; step_succeeded 0; step_started 1; ";
            const string second = first + "step_succeeded 1; step_started 2; ";
            // executed counts the steps that act at all.
            TestCaseData Case(
                string name, string? failing, bool cancel, int executed, string journal) =>
                new TestCaseData(failing, cancel, executed, journal).SetName("LinkedRun_" + name);

            yield return Case("Completes", null, false, 4,
                second + "step_waiting 2; step_succeeded 2; step_started 3; step_succeeded 3; " +
                "run_finished succeeded");
            yield return Case("FailsInTheFirstChild", "example.text", false, 2,
                first + "step_failed 1 OW-RUN-006; step_skipped 2; step_skipped 3; " +
                "run_finished failed OW-RUN-006");
            yield return Case("FailsInTheSecondChild", "example.join", false, 3,
                second + "step_failed 2 OW-RUN-006; step_skipped 3; " +
                "run_finished failed OW-RUN-006");
            yield return Case("IsCancelledWhileAChildStepWaits", null, true, 3,
                second + "step_waiting 2; cancel_requested; step_cancelled 2; step_skipped 3; " +
                "run_finished cancelled OW-RUN-005");
        }

        // One journal record as "type step state code".
        private static string Record(string line)
        {
            var record = JObject.Parse(line);
            var data = record["data"] as JObject;
            return string.Join(" ", new[]
            {
                record["type"], record["step"], data?["state"],
                data?["error"] ?? data?["summary"]?["code"],
            }.Where(part => part is JValue { Value: not null }));
        }

        // The Run is interrupted after every record in turn. However it goes on,
        // its journal must read like the uninterrupted one, and a step whose
        // result or wait is on record must not act again.
        [TestCaseSource(nameof(Endings))]
        public void LinkedRun_EndsTheSameWayFromEveryJournalRecord(
            string? failing, bool cancel, int executed, string expectedJournal)
        {
            var root = Root();
            var lockFile = Path.Combine(root, "lock.json");
            var effects = new List<string>();
            var owners = new HashSet<string?>();
            foreach (var operation in _operations.Values)
            {
                var id = operation.Descriptor.Id;
                operation.OnExecute = texts =>
                {
                    effects.Add(id + ":" + texts);
                    owners.Add((string?)JObject.Parse(File.ReadAllText(lockFile))["runId"]);
                    if (id == failing)
                    {
                        throw new InvalidOperationException("The child step fails.");
                    }
                };
                operation.OnCancel = () => effects.Add("cancel " + id);
            }
            var parent = Chain();
            var plan = Plan(parent);
            string runId;
            using (var session = new Session(root, "session", _snapshot, _operations))
            {
                runId = session.Accept(plan, Document(parent));
                // From here on the saved children no longer match the Plan.
                _children.Files.Remove(ChildPath);
                _children.Files[OtherPath]["inputs"]![1]!["default"] = "edited";
                _children.Reads = 0;
                if (cancel)
                {
                    session.Run(runId, untilWaiting: true);
                    session.Cancel(runId);
                }
                session.Run(runId);
            }
            var planFile = Path.Combine(root, "Runs", runId, "plan.json");
            var planBytes = File.ReadAllBytes(planFile);
            var journalFile = Path.Combine(root, "Runs", runId, "journal.ndjson");
            var journal = File.ReadAllLines(journalFile);
            var cancelled = cancel ? new[] { "cancel example.join" } : Array.Empty<string>();

            void AssertEnded(string interrupted, IEnumerable<string> expectedEffects)
            {
                var text = File.ReadAllText(journalFile);
                var records = File.ReadLines(journalFile).Skip(1).Select(Record)
                    .Where(r => r.Split(' ')[0] is not ("log" or "step_progress" or "run_resumed"))
                    .ToList();
                // A step that had only started starts once more.
                var story = records.Where((record, i) =>
                    i == 0 || record != records[i - 1] || !record.StartsWith("step_started "));
                Assert.AreEqual(expectedJournal, string.Join("; ", story), interrupted);
                Assert.AreEqual(expectedEffects, effects, interrupted);
                Assert.AreEqual(planBytes, File.ReadAllBytes(planFile), interrupted);
                StringAssert.DoesNotContain("\"frame\"", text);
                StringAssert.DoesNotContain("\"iteration\"", text);
                Assert.AreEqual("", File.ReadAllText(lockFile), interrupted);
            }

            AssertEnded("never", s_chainEffects.Take(executed).Concat(cancelled));

            // A cancel that never reached the journal is not there to be obeyed.
            var firstCut = cancel
                ? Array.FindIndex(journal, line => line.Contains("\"cancel_requested\"")) : 1;
            for (var cut = firstCut; cut < journal.Length; cut++)
            {
                var kept = journal.Take(cut + 1).ToArray();
                File.WriteAllText(journalFile, string.Join("\n", kept) + "\n");
                effects.Clear();
                using (var session = new Session(root, "session" + cut, _snapshot, _operations))
                {
                    session.Resume(runId);
                    session.Run(runId);
                }

                var records = kept.Skip(1).Select(Record).ToArray();
                bool OnRecord(int step) => records.Any(r =>
                    r.StartsWith("step_succeeded " + step) || r.StartsWith("step_failed " + step) ||
                    r.StartsWith("step_waiting " + step));
                AssertEnded(
                    "after record " + cut + ": " + records.Last(),
                    s_chainEffects.Take(executed).Where((_, step) => !OnRecord(step))
                        .Concat(records.Contains("step_cancelled 2")
                            ? Array.Empty<string>() : cancelled));
            }

            Assert.AreEqual(new[] { runId }, owners, "the Run lock names this Run at every step");
            Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(root, "Runs")).Length);
            Assert.AreEqual(
                1, JObject.Parse(File.ReadAllText(Path.Combine(root, "index.json")))["runs"]!.Count());

            Assert.AreEqual(0, _children.Reads);
            // Reading the children again would have refused or changed the Run.
            AssertRejected(
                Validate(parent), "OW-VAL-016 one.workflowPath $.nodes[1].parameters.workflowPath",
                null);
            _children.Files[ChildPath] = TextChild();
            Assert.AreEqual(new Default(Json("\"edited\"")), Plan(parent).Steps[2].Inputs["text"]);
        }

        // SPEC §0.6 SG-06: a port fed by a workflow input has the declared type of
        // that input. The Unity step context cannot read a port without a type.
        [TestCase(false)]
        [TestCase(true)]
        public void WorkflowInputPort_KeepsItsTypeAfterAResume(bool linked)
        {
            _children.Files[ChildPath] = TextChild();
            var parent = Add(Add(
                    Flow(
                        "example.parent", linked ? Sub("one") : Node("one", "example.text"),
                        Node("after", "example.echo")),
                    "inputs", Input("text", @default: "parent")),
                "inputBindings", Bind("text", "one.text"), Bind("text", "after.text"));
            var root = Root();
            var types = new SortedDictionary<int, string>();
            void Note(StepContextRequest request) => types[request.Step.Index] =
                request.InputTypes.TryGetValue("text", out var type) ? type : "none";
            string runId;
            using (var session = new Session(root, "session", _snapshot, _operations, Note))
            {
                runId = session.Accept(Plan(parent), Document(parent));
                session.Run(runId);
            }
            Assert.AreEqual(new[] { "none", "core.String", "core.String" }, types.Values);

            var journalFile = Path.Combine(root, "Runs", runId, "journal.ndjson");
            var journal = File.ReadAllLines(journalFile);
            var cut = Array.FindIndex(journal, line => Record(line) == "step_succeeded 1");
            File.WriteAllText(journalFile, string.Join("\n", journal.Take(cut + 1)) + "\n");
            types.Clear();
            using (var session = new Session(root, "session2", _snapshot, _operations, Note))
            {
                session.Resume(runId);
                session.Run(runId);
            }

            Assert.AreEqual(new[] { "core.String" }, types.Values);
        }
    }
}
