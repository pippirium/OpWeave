#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// [Core] tests for the SPEC §D9 typed child boundary
    /// (local:T-W1.6-10:child-boundary): the ports a <c>core.subworkflow</c>
    /// node takes from its child, the refusals with their codes and locations,
    /// and one snapshot of each child per compilation.
    /// </summary>
    internal sealed class SubworkflowBoundaryTests
    {
        private const string ChildPath = "Assets/Child.opweave.json";
        private const string PathParameter = "$.nodes[2].parameters.workflowPath";

        // ── Fixtures ────────────────────────────────────────────────────────────

        private sealed class UnityShapesProvider : ITypeProvider
        {
            public IEnumerable<TypeDefinition> GetTypes() => UnityShapeTypes.All;
        }

        private sealed class NoTypeProbe : IStaticTypeProbe
        {
            public bool TypeExists(string typeName) => false;
        }

        // Preflight and the execution members throw: no test here may reach them.
        private sealed class CompileOnlyOperation : IOperation
        {
            internal CompileOnlyOperation(OperationDescriptor descriptor) => Descriptor = descriptor;

            public OperationDescriptor Descriptor { get; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) => throw new NotSupportedException();
            public StepResult Execute(StepContext ctx) => throw new NotSupportedException();
            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        private sealed class ChildFiles : IChildWorkflowSource
        {
            internal readonly Dictionary<string, string> Files =
                new Dictionary<string, string>(StringComparer.Ordinal);
            internal readonly List<string> Reads = new List<string>();
            internal Action? AfterRead;

            // "/./" is the second spelling of a file the shared-snapshot test needs.
            public Result<ChildWorkflowText> Read(string workflowPath)
            {
                Reads.Add(workflowPath);
                var path = workflowPath.Replace("/./", "/");
                if (!Files.TryGetValue(path, out var json))
                {
                    return Result<ChildWorkflowText>.Failure(ErrorCodes.Create(
                        ErrorCodes.OW_STORE_001, "No file at that path."));
                }
                AfterRead?.Invoke();
                return Result<ChildWorkflowText>.Success(new ChildWorkflowText(path, json));
            }
        }

        private static readonly ITypeRegistry s_types = TypeRegistryBuilder.Build(new[]
        {
            new TypeProviderCandidate(
                CoreTypeProvider.ProviderId, new CoreTypeProvider(), OperationOrigin.Standard),
            new TypeProviderCandidate(
                "opweave.unity-shapes", new UnityShapesProvider(), OperationOrigin.Standard),
        }).Registry;

        private static OperationDescriptor SubworkflowDescriptor() =>
            Op.Define("core.subworkflow", 1)
                .Summary("Reference a child workflow.")
                .Input("workflowPath", "unity.AssetPath", required: true,
                    c => c.ConstantOnly().Pattern(@"\.opweave\.json\z"))
                .Build();

        private static OperationDescriptor[] LeafDescriptors() => new[]
        {
            Op.Define("core.start", 1).Summary("Workflow entry point.").Build(),
            Op.Define("example.source", 1)
                .Summary("Produce values.")
                .Output("text", "core.String")
                .Output("gameObject", "unity.GameObjectRef")
                .Build(),
            Op.Define("example.component_add", 1)
                .Summary("Add a component.")
                .Input("target", "unity.GameObjectRef", required: true)
                .Input("componentType", "unity.TypeName", required: true)
                .Input("note", "core.String", required: false)
                .Input("weight", "core.Float", required: false)
                .Input("fixedId", "core.String", required: false, c => c.ConstantOnly())
                .Output("component", "unity.ComponentRef<unity.Component>")
                .Build() with
                {
                    OutputRefinement = new TypeRefinement(
                        "componentType", "component", "unity.ComponentRef<{0}>"),
                },
            Op.Define("example.animator_consumer", 1)
                .Summary("Consume an Animator component.")
                .Input("component", "unity.ComponentRef<unity.Animator>", required: true)
                .Build(),
        };

        private static RegistrySnapshot Snapshot(IEnumerable<OperationDescriptor> descriptors) =>
            RegistrySnapshotBuilder.Build(
                descriptors.Select(d => new OperationCandidate(
                    d,
                    OperationOrigin.Standard,
                    "Acme.Editor",
                    "Assets/Acme/Operation.cs",
                    new string('a', 64),
                    HasPollImplementation: true,
                    Implementation: new CompileOnlyOperation(d))).ToArray(),
                s_types);

        private static readonly RegistrySnapshot s_snapshot =
            Snapshot(LeafDescriptors().Append(SubworkflowDescriptor()));

        // start → add, whose Animator output is the child's only output.
        private static JObject Child() => JObject.Parse(@"{
            'schemaVersion': '1.0',
            'id': 'example.child',
            'inputs': [
                { 'id': 'target', 'type': 'unity.GameObjectRef', 'required': true },
                { 'id': 'note', 'type': 'core.String', 'required': false },
                { 'id': 'weight', 'type': 'core.Float', 'required': false, 'default': 1 }],
            'outputs': [
                { 'id': 'animator', 'from': { 'node': 'add', 'port': 'component' } }],
            'nodes': [
                { 'id': 'start', 'operation': 'core.start', 'version': 1 },
                { 'id': 'add', 'operation': 'example.component_add', 'version': 1,
                  'parameters': { 'componentType': 'UnityEngine.Animator' } }],
            'controlEdges': [{ 'from': 'start', 'to': 'add' }],
            'inputBindings': [
                { 'fromInput': 'target', 'to': { 'node': 'add', 'port': 'target' } },
                { 'fromInput': 'note', 'to': { 'node': 'add', 'port': 'note' } },
                { 'fromInput': 'weight', 'to': { 'node': 'add', 'port': 'weight' } }]
        }");

        // start → source → sub → use: an edge and a constant feed the child, and
        // use accepts nothing but the refined Animator output.
        private static JObject Parent() => JObject.Parse(@"{
            'schemaVersion': '1.0',
            'id': 'example.parent',
            'inputs': [
                { 'id': 'maybeTarget', 'type': 'unity.GameObjectRef', 'required': false },
                { 'id': 'path', 'type': 'unity.AssetPath', 'required': false }],
            'outputs': [
                { 'id': 'result', 'from': { 'node': 'sub', 'port': 'animator' } }],
            'nodes': [
                { 'id': 'start', 'operation': 'core.start', 'version': 1 },
                { 'id': 'source', 'operation': 'example.source', 'version': 1 },
                { 'id': 'sub', 'operation': 'core.subworkflow', 'version': 1,
                  'parameters': { 'workflowPath': 'Assets/Child.opweave.json', 'note': 'hello' } },
                { 'id': 'use', 'operation': 'example.animator_consumer', 'version': 1 }],
            'controlEdges': [
                { 'from': 'start', 'to': 'source' },
                { 'from': 'source', 'to': 'sub' },
                { 'from': 'sub', 'to': 'use' }],
            'dataEdges': [
                { 'from': { 'node': 'source', 'port': 'gameObject' },
                  'to': { 'node': 'sub', 'port': 'target' } },
                { 'from': { 'node': 'sub', 'port': 'animator' },
                  'to': { 'node': 'use', 'port': 'component' } }],
            'inputBindings': []
        }");

        private static JObject Parameters(JObject parent) =>
            (JObject)parent["nodes"]![2]!["parameters"]!;

        private static JObject Edge(string from, string fromPort, string to, string toPort) =>
            new JObject
            {
                ["from"] = new JObject { ["node"] = from, ["port"] = fromPort },
                ["to"] = new JObject { ["node"] = to, ["port"] = toPort },
            };

        private static JObject Binding(string input, string node, string port) => new JObject
        {
            ["fromInput"] = input,
            ["to"] = new JObject { ["node"] = node, ["port"] = port },
        };

        private static ChildFiles Files(JObject child) =>
            new ChildFiles { Files = { [ChildPath] = child.ToString() } };

        private static WorkflowCompiler Compiler(
            IChildWorkflowSource? children, RegistrySnapshot? snapshot = null) =>
            new WorkflowCompiler(
                snapshot ?? s_snapshot,
                (nodeId, parameters, _) => new OperationContractFixtures.Static(nodeId, parameters),
                new NoTypeProbe(),
                new PlanProvenanceFixtures.Stub(),
                dryRunContextFactory: null,
                dryRunEditorState: null,
                dryRunIsMainThread: null,
                childWorkflows: children);

        private static ValidationReport Validate(
            WorkflowCompiler compiler,
            JObject workflow,
            string? inputs = null,
            ValidationMode mode = ValidationMode.Static)
        {
            var read = WorkflowSerializer.Read(workflow.ToString());
            Assert.IsTrue(read.Ok, Describe(read.Diagnostics));
            return compiler.Validate(new ValidationRequest(
                read.Value!,
                inputs is null ? null : JsonValue.Parse(inputs).Value,
                mode,
                ActorKind.Agent));
        }

        private static ValidationReport Validate(JObject parent, JObject child, string? inputs = null) =>
            Validate(Compiler(Files(child)), parent, inputs);

        private static string Describe(IEnumerable<Diagnostic> diagnostics) =>
            string.Join("\n", diagnostics.Select(
                d => $"{d.Code} {d.NodeId}.{d.Port} {d.JsonPath}: {d.Message} [{d.Hint}]"));

        private static void AssertAccepted(ValidationReport report)
        {
            Assert.IsEmpty(Describe(report.Errors.Concat(report.Warnings)));
            Assert.IsTrue(report.Ok);
            Assert.IsNotNull(report.Plan);
        }

        private static Diagnostic AssertOnlyError(
            ValidationReport report, string code, string? node, string? port, string jsonPath)
        {
            Assert.AreEqual(1, report.Errors.Count, Describe(report.Errors));
            Assert.IsFalse(report.Ok);
            Assert.IsNull(report.Plan);
            var error = report.Errors[0];
            Assert.AreEqual(
                $"{code} {node}.{port} {jsonPath}",
                $"{error.Code} {error.NodeId}.{error.Port} {error.JsonPath}",
                Describe(report.Errors));
            return error;
        }

        // ── The projected ports ─────────────────────────────────────────────────

        [Test]
        public void ChildPorts_AcceptEveryKindOfSupplier_AndPublishTheRefinedOutputType()
        {
            AssertAccepted(Validate(Parent(), Child()));

            var bound = Parent();
            ((JArray)bound["dataEdges"]!).RemoveAt(0);
            ((JArray)bound["inputBindings"]!).Add(Binding("maybeTarget", "sub", "target"));
            AssertAccepted(Validate(bound, Child()));

            // The declared output type of example.component_add is Component; only
            // the child's constant componentType makes it an Animator.
            var renderer = Child();
            renderer["nodes"]![1]!["parameters"]!["componentType"] = "UnityEngine.MeshRenderer";
            AssertOnlyError(
                Validate(Parent(), renderer),
                ErrorCodes.OW_TYPE_002, "use", "component", "$.dataEdges[1]");
        }

        [Test]
        public void ResolvedChild_ExposesItsDeclaredPorts()
        {
            var child = Child();
            child["inputs"]![1]!["default"] = "hi";
            child["inputs"]![1]!["description"] = "Shown to the author.";
            var resolver = new ChildWorkflowResolver(Files(child), s_types, document =>
            {
                var context = new ValidationContext(new ValidationRequest(
                    document, null, ValidationMode.Static, ActorKind.Agent));
                new ResolveStage(s_snapshot, s_types).Run(context);
                new DataBindingValidationPhase(s_snapshot, s_types).Run(context);
                return context;
            });

            var resolved = resolver.Resolve(ChildPath);

            Assert.IsTrue(resolved.Ok, Describe(resolved.Diagnostics));
            string Port(PortDescriptor port) =>
                $"{port.Name}:{port.Type} {port.Required} {port.Default?.CanonicalText} {port.Description}";
            Assert.AreEqual(
                new[]
                {
                    "target:unity.GameObjectRef True  ",
                    "note:core.String False \"hi\" Shown to the author.",
                    // The written 1 in the core.Float normal form.
                    "weight:core.Float False 1e0 ",
                },
                resolved.Value!.Inputs.Select(Port));
            Assert.AreEqual(
                new[] { "animator:unity.ComponentRef<unity.Animator> False  " },
                resolved.Value.Outputs.Select(Port));
        }

        [Test]
        public void RequiredChildInput_IsSatisfiedByItsDefault_AndRefusedWithoutASupplier()
        {
            var parent = Parent();
            Parameters(parent).Remove("note");
            var child = Child();
            child["inputs"]![1]!["required"] = true;

            AssertOnlyError(
                Validate(parent, child), ErrorCodes.OW_VAL_005, "sub", "note", "$.nodes[2]");

            child["inputs"]![1]!["default"] = "from the child";
            AssertAccepted(Validate(parent, child));
        }

        private static IEnumerable<TestCaseData> MismatchedParents()
        {
            TestCaseData Case(
                string name, Action<JObject> change, string code, string port, string path) =>
                new TestCaseData(change, code, port, path).SetName("MismatchedParent_" + name);

            yield return Case(
                "UnknownParameter", p => Parameters(p)["nope"] = 1,
                "OW-OP-005", "nope", "$.nodes[2].parameters.nope");
            yield return Case(
                "UnknownEdgeTarget",
                p => ((JArray)p["dataEdges"]!).Add(Edge("source", "text", "sub", "nope")),
                "OW-OP-005", "nope", "$.dataEdges[2].to.port");
            yield return Case(
                "UnknownEdgeSource", p => p["dataEdges"]![1]!["from"]!["port"] = "nope",
                "OW-OP-005", "nope", "$.dataEdges[1].from.port");
            yield return Case(
                "UnknownBindingTarget",
                p => ((JArray)p["inputBindings"]!).Add(Binding("path", "sub", "nope")),
                "OW-OP-005", "nope", "$.inputBindings[0].to.port");
            yield return Case(
                "UnknownWorkflowOutput", p => p["outputs"]![0]!["from"]!["port"] = "nope",
                "OW-OP-005", "nope", "$.outputs[0].from.port");
            yield return Case(
                "EdgeType", p => p["dataEdges"]![0]!["from"]!["port"] = "text",
                "OW-TYPE-002", "target", "$.dataEdges[0]");
            yield return Case(
                "ConstantType", p => Parameters(p)["note"] = 1,
                "OW-TYPE-003", "note", "$.nodes[2].parameters.note");
            yield return Case(
                "ExplicitNull", p => Parameters(p)["note"] = null,
                "OW-TYPE-003", "note", "$.nodes[2].parameters.note");
            yield return Case(
                "TwoSuppliers",
                p => ((JArray)p["inputBindings"]!).Add(Binding("maybeTarget", "sub", "target")),
                "OW-VAL-006", "target", "$.dataEdges[0]");
        }

        [TestCaseSource(nameof(MismatchedParents))]
        public void MismatchedParent_IsRefusedByTheExistingCode(
            Action<JObject> change, string code, string port, string path)
        {
            var parent = Parent();
            change(parent);

            AssertOnlyError(Validate(parent, Child()), code, "sub", port, path);
        }

        // ── Missing: a bound parent input without a value ───────────────────────

        [TestCase(false)]
        [TestCase(true)]
        public void RequiredChildInput_BoundToAnEmptyParentInput_IsOwVal005OnceInputsAreKnown(
            bool childHasDefault)
        {
            var parent = Parent();
            Parameters(parent).Remove("note");
            ((JArray)parent["inputs"]!).Add(new JObject
            {
                ["id"] = "maybeNote", ["type"] = "core.String", ["required"] = false,
            });
            ((JArray)parent["inputBindings"]!).Add(Binding("maybeNote", "sub", "note"));
            var child = Child();
            child["inputs"]![1]!["required"] = true;
            if (childHasDefault)
            {
                child["inputs"]![1]!["default"] = "from the child";
            }

            AssertAccepted(Validate(parent, child));
            AssertAccepted(Validate(parent, child, "{\"maybeNote\":\"given\"}"));
            AssertOnlyError(
                Validate(parent, child, "{}"),
                ErrorCodes.OW_VAL_005, "sub", "note", "$.inputBindings[0]");

            child["inputs"]![1]!["required"] = false;
            AssertAccepted(Validate(parent, child, "{}"));
        }

        // The child's own required inputs are not the execution inputs' business.
        [Test]
        public void ExecutionInputs_AreCheckedAgainstTheParentOnly()
        {
            var report = Validate(Parent(), Child(), "{\"target\":1}");

            Assert.IsTrue(report.Ok, Describe(report.Errors));
            Assert.AreEqual(
                "OW-VAL-014 $.inputs.target",
                string.Join(";", report.Warnings.Select(d => d.Code + " " + d.JsonPath)));
        }

        // ── workflowPath ────────────────────────────────────────────────────────

        [TestCase("Child.opweave.json", "OW-TYPE-003")]
        [TestCase("/Assets/Child.opweave.json", "OW-TYPE-003")]
        [TestCase("../Assets/Child.opweave.json", "OW-TYPE-003")]
        [TestCase("Assets/Child.json", "OW-OP-006")]
        [TestCase("Assets/Child.opweave.json\n", "OW-OP-006")]
        [TestCase("Assets//Child.opweave.json", "OW-VAL-016")]
        [TestCase("Assets/../Assets/Child.opweave.json", "OW-VAL-016")]
        [TestCase("Assets/Sub\\..\\Child.opweave.json", "OW-VAL-016")]
        [TestCase("Assets/Missing.opweave.json", "OW-VAL-016")]
        public void UnusableWorkflowPath_IsTheOnlyFinding(string path, string code)
        {
            var parent = Parent();
            Parameters(parent)["workflowPath"] = path;

            AssertOnlyError(Validate(parent, Child()), code, "sub", "workflowPath", PathParameter);
        }

        [Test]
        public void ReadFailure_IsOwVal016WithTheReasonInTheHint()
        {
            var error = AssertOnlyError(
                Validate(Compiler(new ChildFiles()), Parent()),
                ErrorCodes.OW_VAL_016, "sub", "workflowPath", PathParameter);

            StringAssert.Contains(ChildPath, error.Message);
            Assert.AreEqual("No file at that path.", error.Hint);
        }

        // With no constant path the child's ports are unknown, so the parent's
        // other connections to the node are not called nonexistent.
        [TestCase(null, "OW-VAL-005", "$.nodes[2]")]
        [TestCase("binding", "OW-OP-006", "$.inputBindings[0]")]
        [TestCase("edge", "OW-OP-006", "$.dataEdges[2]")]
        public void WorkflowPath_MustBeAConstant(string? supplier, string code, string path)
        {
            var parent = Parent();
            Parameters(parent).Remove("workflowPath");
            if (supplier == "binding")
            {
                ((JArray)parent["inputBindings"]!).Add(Binding("path", "sub", "workflowPath"));
            }
            else if (supplier == "edge")
            {
                ((JArray)parent["dataEdges"]!).Add(Edge("source", "text", "sub", "workflowPath"));
            }

            var report = Validate(parent, Child());

            // example.source yields core.String, so the edge is also mistyped.
            Assert.AreEqual(
                supplier == "edge"
                    ? $"{code} {path};OW-TYPE-002 {path}"
                    : $"{code} {path}",
                string.Join(";", report.Errors.Select(d => d.Code + " " + d.JsonPath)),
                Describe(report.Errors));
            Assert.IsTrue(report.Errors.All(d => d.NodeId == "sub" && d.Port == "workflowPath"));
            Assert.IsNull(report.Plan);
        }

        // ── Invalid children ────────────────────────────────────────────────────

        private static IEnumerable<TestCaseData> InvalidChildren()
        {
            TestCaseData Case(string name, Action<JObject> change, string code, string childPath) =>
                new TestCaseData(change, code, childPath).SetName("InvalidChild_" + name);

            yield return Case(
                "SchemaVersion", c => c["schemaVersion"] = "9.0",
                "OW-WF-002", "$.schemaVersion");
            yield return Case(
                "UnknownOperation", c => c["nodes"]![1]!["operation"] = "example.missing",
                "OW-OP-001", "$.nodes[1].operation");
            yield return Case(
                "ParameterType", c => c["nodes"]![1]!["parameters"]!["componentType"] = 1,
                "OW-TYPE-003", "$.nodes[1].parameters.componentType");
            yield return Case(
                "MissingRequiredInput", c => ((JArray)c["inputBindings"]!).RemoveAt(0),
                "OW-VAL-005", "$.nodes[1]");
            yield return Case(
                "ConstantOnlyBinding",
                c => c["inputBindings"]![1]!["to"]!["port"] = "fixedId",
                "OW-OP-006", "$.inputBindings[1]");
            yield return Case(
                "UnknownOutputPort", c => c["outputs"]![0]!["from"]!["port"] = "nope",
                "OW-OP-005", "$.outputs[0].from.port");
            yield return Case(
                "UnboundInputOfUnknownType",
                c => ((JArray)c["inputs"]!).Add(new JObject
                {
                    ["id"] = "extra", ["type"] = "acme.Missing", ["required"] = false,
                }),
                "OW-TYPE-001", "$.inputs[3].type");
            yield return Case(
                "UnreachableNode", c => ((JArray)c["controlEdges"]!).Clear(),
                "OW-VAL-002", "$.nodes[1]");
            yield return Case(
                "NestedSubworkflow",
                c =>
                {
                    ((JArray)c["nodes"]!).Add(new JObject
                    {
                        ["id"] = "again",
                        ["operation"] = "core.subworkflow",
                        ["version"] = 1,
                        ["parameters"] = new JObject { ["workflowPath"] = ChildPath },
                    });
                    ((JArray)c["controlEdges"]!).Add(
                        new JObject { ["from"] = "add", ["to"] = "again" });
                },
                "OW-VAL-017", "$.nodes[2].operation");
            yield return Case(
                "InputNamedWorkflowPath",
                c => ((JArray)c["inputs"]!).Add(new JObject
                {
                    ["id"] = "workflowPath", ["type"] = "core.String", ["required"] = false,
                }),
                "OW-VAL-017", "$.inputs[3].id");
        }

        [TestCaseSource(nameof(InvalidChildren))]
        public void InvalidChild_KeepsItsCodeAndNamesTheChildLocation(
            Action<JObject> change, string code, string childPath)
        {
            var child = Child();
            change(child);
            var files = Files(child);

            var error = AssertOnlyError(
                Validate(Compiler(files), Parent()), code, "sub", "workflowPath", PathParameter);

            StringAssert.StartsWith($"In child workflow '{ChildPath}' at {childPath}.", error.Hint);
            Assert.AreEqual(1, files.Reads.Count, "a child is never read through another child");
        }

        [Test]
        public void ChildWarnings_ReachTheParentWithoutRefusingIt()
        {
            var child = Child();
            child["surprise"] = 1;

            var report = Validate(Parent(), child);

            Assert.IsTrue(report.Ok, Describe(report.Errors));
            Assert.AreEqual(1, report.Warnings.Count, Describe(report.Warnings));
            Assert.AreEqual(ErrorCodes.OW_WF_006, report.Warnings[0].Code);
            Assert.AreEqual("sub", report.Warnings[0].NodeId);
            StringAssert.StartsWith(
                $"In child workflow '{ChildPath}' at $.surprise.", report.Warnings[0].Hint);
        }

        // ── One snapshot per compilation ────────────────────────────────────────

        private static JObject WithSecondReference(string path)
        {
            var parent = Parent();
            var again = (JObject)parent["nodes"]![2]!.DeepClone();
            again["id"] = "again";
            again["parameters"]!["workflowPath"] = path;
            ((JArray)parent["nodes"]!).Add(again);
            ((JArray)parent["controlEdges"]!).Add(new JObject { ["from"] = "use", ["to"] = "again" });
            ((JArray)parent["dataEdges"]!).Add(Edge("source", "gameObject", "again", "target"));
            return parent;
        }

        [Test]
        public void RepeatedReference_ReadsTheChildOnce()
        {
            var files = Files(Child());

            AssertAccepted(Validate(Compiler(files), WithSecondReference(ChildPath)));

            Assert.AreEqual(new[] { ChildPath }, files.Reads);
        }

        // A second spelling has to be read to learn that it is the same file; the
        // content that read returned must still not mix into the compilation.
        [Test]
        public void AnotherSpellingOfTheSameFile_UsesTheFirstSnapshot()
        {
            var files = Files(Child());
            files.AfterRead = () => files.Files[ChildPath] = "not JSON";

            AssertAccepted(
                Validate(Compiler(files), WithSecondReference("Assets/./Child.opweave.json")));

            Assert.AreEqual(2, files.Reads.Count);
        }

        [Test]
        public void ChangedChild_IsUsedByTheNextCompilationWithoutAParentEdit()
        {
            var files = Files(Child());
            var compiler = Compiler(files);
            AssertAccepted(Validate(compiler, Parent()));

            var renamed = Child();
            renamed["outputs"]![0]!["id"] = "component";
            files.Files[ChildPath] = renamed.ToString();

            var errors = Validate(compiler, Parent()).Errors;
            Assert.AreEqual(
                "OW-OP-005 $.dataEdges[1].from.port",
                string.Join(";", errors.Select(d => d.Code + " " + d.JsonPath)));
        }

        // ── Hosts and workflows without a child ─────────────────────────────────

        [TestCase(ValidationMode.Static)]
        [TestCase(ValidationMode.DryRun)]
        public void HostWithoutAChildReader_RefusesEveryReference(ValidationMode mode)
        {
            var report = Validate(Compiler(null), Parent(), mode: mode);

            AssertOnlyError(
                report, ErrorCodes.OW_VAL_016, "sub", "workflowPath", PathParameter);
        }

        [Test]
        public void WorkflowWithoutASubworkflow_CompilesToTheSamePlan()
        {
            var standalone = Child();
            var files = new ChildFiles();

            var before = Validate(Compiler(null, Snapshot(LeafDescriptors())), standalone);
            var after = Validate(Compiler(files), standalone);

            Assert.IsNotNull(before.Plan, Describe(before.Errors));
            Assert.AreEqual(before.Plan!.PlanHash, after.Plan!.PlanHash);
            Assert.IsEmpty(files.Reads);
        }
    }
}
