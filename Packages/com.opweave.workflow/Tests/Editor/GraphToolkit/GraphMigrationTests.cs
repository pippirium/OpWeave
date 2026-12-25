#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-25 GTK migration tests (SPEC §A7, §H7 item 3): preview is read-only,
// Apply is revision-checked and one Undo record, publication remains the
// explicit JSON save, and the pending overlay preserves migrated non-owned
// state without overwriting unrelated external metadata edits.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Migration;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class GraphMigrationTests
    {
        private const string TempDir = "Assets/GraphJsonConversionTests";
        private const string TempPath = TempDir + "/graph." + OpWeaveGraph.AssetExtension;
        private const string JsonRelative = "Temp/GraphMigrationTests/workflow.opweave.json";

        private class FixtureOperation : IOperation
        {
            internal FixtureOperation(OperationDescriptor descriptor) => Descriptor = descriptor;
            public OperationDescriptor Descriptor { get; }
            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) => Array.Empty<Diagnostic>();
            public PreflightResult Preflight(StepContext ctx) => throw new NotSupportedException();
            public StepResult Execute(StepContext ctx) => throw new NotSupportedException();
            public StepResult Poll(StepContext ctx) => throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) => throw new NotSupportedException();
            public void Cancel(StepContext ctx) => throw new NotSupportedException();
        }

        private sealed class MigratingOperation : FixtureOperation, IOperationMigration, IOperationMigrationPortRenames
        {
            internal MigratingOperation(OperationDescriptor descriptor) : base(descriptor) { }
            public int FromVersion => 1;
            public IReadOnlyList<OperationPortRename> PortRenames => Array.Empty<OperationPortRename>();
            public void Migrate(JObject node)
            {
                node["parameters"] = new JObject { ["input"] = "migrated" };
            }
        }

        private sealed class ChainMigratingOperation : FixtureOperation, IOperationMigration, IOperationMigrationPortRenames
        {
            private readonly string _fromParameter;
            private readonly string _toParameter;

            internal ChainMigratingOperation(
                OperationDescriptor descriptor,
                int fromVersion,
                IReadOnlyList<OperationPortRename> portRenames,
                string fromParameter,
                string toParameter) : base(descriptor)
            {
                FromVersion = fromVersion;
                PortRenames = portRenames;
                _fromParameter = fromParameter;
                _toParameter = toParameter;
            }

            public int FromVersion { get; }
            public IReadOnlyList<OperationPortRename> PortRenames { get; }
            public void Migrate(JObject node)
            {
                var parameters = node["parameters"] as JObject ?? new JObject();
                parameters[_toParameter] = parameters[_fromParameter]?.DeepClone();
                parameters.Remove(_fromParameter);
                node["parameters"] = parameters;
            }
        }

        private static RegisteredOperation Registered(IOperation operation, char seed) =>
            new RegisteredOperation(
                operation.Descriptor, OperationOrigin.Custom, "OpWeave.UnityAdapter.Tests",
                null, new string(seed, 64), new string((char)(seed + 1), 64))
            { Implementation = operation };

        private static RegistrySnapshot MigrationSnapshot(bool requiredInput = false)
        {
            var v1Descriptor = Op.Define("test.migration.op", 1).Summary("v1")
                .Input("input", "core.String", required: false)
                .Output("result", "core.String");
            var v2Descriptor = Op.Define("test.migration.op", 2).Summary("v2")
                .Input("input", "core.String", required: false)
                .Output("result", "core.String");
            if (requiredInput)
            {
                v1Descriptor.Input("unsatisfied", "core.String", required: true);
                v2Descriptor.Input("unsatisfied", "core.String", required: true);
            }
            var v1 = new FixtureOperation(v1Descriptor.Build());
            var v2 = new MigratingOperation(v2Descriptor.Build());
            var start = new FixtureOperation(
                Op.Define("core.start", 1).Summary("workflow entry").Build());
            return new RegistrySnapshot(
                "reg_01J00000000000000000000000", new string('f', 64),
                new[] { Registered(v1, 'a'), Registered(v2, 'c'), Registered(start, 'e') },
                TypeRegistryBuilder.Build(new[]
                {
                    new TypeProviderCandidate(
                        CoreTypeProvider.ProviderId, new CoreTypeProvider(), OperationOrigin.Standard),
                }).Registry,
                Array.Empty<RegistryChange>(), Array.Empty<TypeRegistryFailure>());
        }

        private static RegistrySnapshot PortMigrationSnapshot()
        {
            var v1 = new FixtureOperation(
                Op.Define("test.migration.chain", 1).Summary("chain v1")
                    .Input("oldIn", "core.Json", required: false)
                    .Input("oldParam", "core.Json", required: false)
                    .Output("oldOut", "core.Json").Build());
            var v2 = new ChainMigratingOperation(
                Op.Define("test.migration.chain", 2).Summary("chain v2")
                    .Input("midIn", "core.Json", required: false)
                    .Input("midParam", "core.Json", required: false)
                    .Output("midOut", "core.Json").Build(),
                1,
                new[]
                {
                    new OperationPortRename(OperationPortKind.Input, "oldIn", "midIn"),
                    new OperationPortRename(OperationPortKind.Input, "oldParam", "midParam"),
                    new OperationPortRename(OperationPortKind.Output, "oldOut", "midOut"),
                },
                "oldParam", "midParam");
            var v3 = new ChainMigratingOperation(
                Op.Define("test.migration.chain", 3).Summary("chain v3")
                    .Input("newIn", "core.Json", required: false)
                    .Input("newParam", "core.Json", required: false)
                    .Output("newOut", "core.Json").Build(),
                2,
                new[]
                {
                    new OperationPortRename(OperationPortKind.Input, "midIn", "newIn"),
                    new OperationPortRename(OperationPortKind.Input, "midParam", "newParam"),
                    new OperationPortRename(OperationPortKind.Output, "midOut", "newOut"),
                },
                "midParam", "newParam");
            var start = new FixtureOperation(
                Op.Define("core.start", 1).Summary("workflow entry").Build());
            return new RegistrySnapshot(
                "reg_01J00000000000000000000001", new string('0', 64),
                new[]
                {
                    Registered(v1, 'a'), Registered(v2, 'c'), Registered(v3, 'e'),
                    Registered(start, '0'),
                },
                TypeRegistryBuilder.Build(new[]
                {
                    new TypeProviderCandidate(
                        CoreTypeProvider.ProviderId, new CoreTypeProvider(), OperationOrigin.Standard),
                }).Registry,
                Array.Empty<RegistryChange>(), Array.Empty<TypeRegistryFailure>());
        }

        private const string Source = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""migration.fixture"",
  ""title"": ""original title"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""op"", ""operation"": ""test.migration.op"", ""version"": 1,
      ""parameters"": { ""input"": ""original"" } }
  ],
  ""controlEdges"": [ { ""from"": ""start"", ""to"": ""op"" } ],
  ""layout"": { ""nodes"": {
    ""start"": { ""x"": 0.0, ""y"": 0.0 },
    ""op"": { ""x"": 0.0, ""y"": 0.0 }
  }, ""notes"": [] }
}";

        private const string RequiredInputSource = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""migration.fixture.required-input"",
  ""title"": ""required input source"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""op"", ""operation"": ""test.migration.op"", ""version"": 1 }
  ],
  ""controlEdges"": [ { ""from"": ""start"", ""to"": ""op"" } ],
  ""layout"": { ""nodes"": {
    ""start"": { ""x"": 0.0, ""y"": 0.0 },
    ""op"": { ""x"": 0.0, ""y"": 0.0 }
  }, ""notes"": [] }
}";

        // A canonical graph with two operation nodes and one output variable
        // node. It lets tests add a wire the exporter intentionally ignores:
        // an Output-kind variable node's output side feeding an operation input.
        private const string DecorativeSource = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""migration.fixture.decorative"",
  ""title"": ""decorative source"",
  ""outputs"": [
    { ""id"": ""out"", ""from"": { ""node"": ""producer"", ""port"": ""result"" } }
  ],
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""producer"", ""operation"": ""test.migration.op"", ""version"": 1 },
    { ""id"": ""consumer"", ""operation"": ""test.migration.op"", ""version"": 1 }
  ],
  ""controlEdges"": [
    { ""from"": ""start"", ""to"": ""producer"" },
    { ""from"": ""producer"", ""to"": ""consumer"" }
  ],
  ""layout"": { ""nodes"": {
    ""start"": { ""x"": 0.0, ""y"": 0.0 },
    ""producer"": { ""x"": 0.0, ""y"": 0.0 },
    ""consumer"": { ""x"": 0.0, ""y"": 0.0 }
  }, ""notes"": [] }
}";

        // A canonical graph with one workflow input and one output. GTK's
        // exact 6000.5 creation path places both variables in its default
        // blackboard section even though no user-created group exists; these
        // tests pin that ordinary migratable shape separately from custom
        // grouping or user-arranged display order.
        private const string VariableSource = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""migration.fixture.variables"",
  ""title"": ""variable source"",
  ""inputs"": [
    { ""id"": ""wfIn"", ""type"": ""core.Json"", ""required"": false }
  ],
  ""outputs"": [
    { ""id"": ""out"", ""from"": { ""node"": ""op"", ""port"": ""result"" } }
  ],
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""op"", ""operation"": ""test.migration.op"", ""version"": 1 }
  ],
  ""controlEdges"": [ { ""from"": ""start"", ""to"": ""op"" } ],
  ""inputBindings"": [
    { ""fromInput"": ""wfIn"", ""to"": { ""node"": ""op"", ""port"": ""input"" } }
  ],
  ""layout"": { ""nodes"": {
    ""start"": { ""x"": 0.0, ""y"": 0.0 },
    ""op"": { ""x"": 0.0, ""y"": 0.0 }
  }, ""notes"": [] }
}";

        // A two-step operation chain with real input/output port renames and
        // a parameter rename at every step. It exercises the complete diff
        // rather than merely the ordered migration metadata.
        private const string ChainSource = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""migration.fixture.chain"",
  ""inputs"": [
    { ""id"": ""wfIn"", ""type"": ""core.Json"", ""required"": false }
  ],
  ""outputs"": [
    { ""id"": ""out"", ""from"": { ""node"": ""op"", ""port"": ""oldOut"" } }
  ],
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""op"", ""operation"": ""test.migration.chain"", ""version"": 1,
      ""parameters"": { ""oldParam"": ""original"" } }
  ],
  ""controlEdges"": [ { ""from"": ""start"", ""to"": ""op"" } ],
  ""inputBindings"": [
    { ""fromInput"": ""wfIn"", ""to"": { ""node"": ""op"", ""port"": ""oldIn"" } }
  ],
  ""layout"": { ""nodes"": {
    ""start"": { ""x"": 0.0, ""y"": 0.0 },
    ""op"": { ""x"": 0.0, ""y"": 0.0 }
  }, ""notes"": [] }
}";

        private Func<RegistrySnapshot?>? _previousSnapshot;
        private Func<Result<RunPolicyEnvironment>?>? _previousPolicyEnvironment;
        private Func<IReadOnlyList<IWorkflowMigration>>? _previousMigrations;
        private string _jsonPath = null!;

        [SetUp]
        public void SetUp()
        {
            _previousSnapshot = GraphToolkitRegistry.SnapshotSource;
            var snapshot = MigrationSnapshot();
            GraphToolkitRegistry.SnapshotSource = () => snapshot;
            _previousMigrations = GraphMigrationService.WorkflowMigrations;
            GraphMigrationService.WorkflowMigrations = () => Array.Empty<IWorkflowMigration>();
            _previousPolicyEnvironment = GraphLiveValidation.PolicyEnvironment;
            GraphLiveValidation.PolicyEnvironment = () =>
                Result<RunPolicyEnvironment>.Success(
                    new RunPolicyEnvironment(OpWeaveSettings.Default));
            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            _jsonPath = Path.Combine(projectRoot, JsonRelative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(_jsonPath)!);
        }

        [TearDown]
        public void TearDown()
        {
            if (_previousSnapshot is not null) GraphToolkitRegistry.SnapshotSource = _previousSnapshot;
            if (_previousMigrations is not null) GraphMigrationService.WorkflowMigrations = _previousMigrations;
            if (_previousPolicyEnvironment is not null) GraphLiveValidation.PolicyEnvironment = _previousPolicyEnvironment;
            if (AssetDatabase.LoadMainAssetAtPath(TempPath) is not null) AssetDatabase.DeleteAsset(TempPath);
            if (AssetDatabase.IsValidFolder(TempDir)) AssetDatabase.DeleteAsset(TempDir);
            var dir = Path.GetDirectoryName(_jsonPath);
            if (dir is not null && Directory.Exists(dir)) Directory.Delete(dir, true);
            Undo.ClearAll();
        }

        [Test]
        public void CanonicalImportProof_NoVariables_IsNonEmptyStableAndCaptureAvailable()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                AssertCanonicalProofNonEmptyStableAndCaptureAvailable(graph, Source);
            });
        }

        [Test]
        public void CanonicalImportProof_DefaultSectionInputOutputVariables_IsNonEmptyStableAndCaptureAvailable()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, VariableSource);
                AssertCanonicalProofNonEmptyStableAndCaptureAvailable(graph, VariableSource);

                var variables = graph.GetVariables().OrderBy(v => v.Name).ToList();
                Assert.AreEqual(2, variables.Count);
                foreach (var variable in variables)
                {
                    var parent = VariableParentGroup(variable);
                    Assert.IsTrue(TypeOrBaseNamed(parent.GetType(), "Unity.GraphToolkit.Editor.SectionModel"),
                        "exact GTK creation must place an ungrouped imported variable in its default section, not leave ParentGroup null and not treat it as a custom group");
                }
                CollectionAssert.AreEqual(
                    new[] { "wfIn", "out" },
                    graph.GetVariables().Select(v => v.Name).ToArray(),
                    "creation order is the document input/output creation order");
                CollectionAssert.AreEqual(
                    graph.GetVariables().Select(v => v.Name).ToArray(),
                    graph.GetVariables(SortMethod.Display).Select(v => v.Name).ToArray(),
                    "the canonical creation order and blackboard display order initially agree but remain separately fingerprinted states");
            });
        }

        [Test]
        public void GtkPortType_IsReferenceEnumerationAndEncodesDeterministically()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var port = graph.GetNodes().OfType<StartNode>().Single().GetOutputPorts().Single();
                var property = port.GetType().GetProperty("PortType",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.IsNotNull(property, "the exact GTK port implementation must expose PortType");
                var portType = property!.GetValue(port);
                Assert.IsNotNull(portType, "a normal GTK port must have a port type");
                Assert.IsFalse(portType is Enum,
                    "exact Unity 6000.5 PortType is a GTK Enumeration reference object, not System.Enum");
                Assert.IsTrue(TypeOrBaseNamed(portType!.GetType(), "Unity.GraphToolkit.Enumeration"),
                    "the exact PortType object must derive from Unity.GraphToolkit.Enumeration");

                var first = EncodeInspectableValue(portType);
                var second = EncodeInspectableValue(portType);
                Assert.AreEqual(first, second, "GTK Enumeration encoding must be deterministic");
                StringAssert.StartsWith("gtkEnumeration:", first);
                StringAssert.Contains("\"id\":", first);
                StringAssert.Contains("\"name\":", first);
                StringAssert.Contains(portType.GetType().FullName ?? portType.GetType().Name, first);

                var lookalike = new EnumerationShapedButNotGtk();
                Assert.IsFalse(TryEncodeInspectableValue(lookalike, out _),
                    "an Id/Name lookalike outside the exact GTK Enumeration hierarchy must not be accepted");
            });
        }

        private sealed class EnumerationShapedButNotGtk
        {
            public int Id => 1;
            public string Name => "Default";
        }

        [Test]
        public void Apply_BlackboardDisplayOrderEditAfterPreview_IsRefusedAndDoesNotMutate()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, VariableSource);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var output = graph.GetVariables().Single(v => v.Name == "out");
                MoveBlackboardItemToFront(output);
                CollectionAssert.AreEqual(
                    new[] { "out", "wfIn" },
                    graph.GetVariables(SortMethod.Display).Select(v => v.Name).ToArray(),
                    "the exact GTK blackboard move must alter display order without altering creation order");

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_PreexistingBlackboardDisplayOrder_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, VariableSource);
                MoveBlackboardItemToFront(graph.GetVariables().Single(v => v.Name == "out"));

                AssertExportMatchesSourceExactly(graph, VariableSource);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingCustomGroupedVariable_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, VariableSource);
                var output = graph.GetVariables().Single(v => v.Name == "out");
                var defaultSection = VariableParentGroup(output);
                var customGroup = CreateBlackboardGroup(graph, "custom variables", defaultSection);
                InsertBlackboardItem(customGroup, output, 0);
                Assert.AreSame(customGroup, VariableParentGroup(output),
                    "the exact GTK move must put the variable into the custom group");

                AssertExportMatchesSourceExactly(graph, VariableSource);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingHiddenVariableFlags_AreRefusedEvenThoughExportIgnoresThem()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, VariableSource);
                var variable = graph.GetVariables().Single(v => v.Name == "wfIn");
                var property = variable.GetType().GetProperty("VariableFlags",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.IsNotNull(property, "the exact GTK variable implementation must expose VariableFlags");
                SetImplementationProperty(variable, "VariableFlags",
                    Enum.Parse(property!.PropertyType, "Hidden"));

                AssertExportMatchesSourceExactly(graph, VariableSource);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Apply_UserElementColorEditAfterPreview_IsRefusedAndDoesNotMutate()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var defaultColor = node.DefaultColor;
                var userColor = new Color(0.9f, 0.1f, 0.7f, 1f);
                Assert.IsFalse(userColor == defaultColor,
                    "the regression color must be outside exact GTK approximate equality with DefaultColor");
                AssertDistinctSerializedColorBytes(userColor, defaultColor,
                    "the regression color must also be byte-distinct from the public DefaultColor");
                SetNodeElementColor(node, userColor);
                Assert.AreEqual(defaultColor, node.DefaultColor,
                    "the exact GTK SetColor path must not rewrite the separate public DefaultColor");
                Assert.AreEqual(userColor, ElementColorEffectiveColor(node),
                    "the exact GTK SetColor path must make the user color effective");
                AssertSameSerializedColorBytes(userColor, ElementColorSerializedColor(node),
                    "the exact GTK SetColor path must write the user color bytes into the serialized color field");
                Assert.IsTrue(ElementColorHasUserColor(node),
                    "the exact GTK SetColor path must mark the serialized ElementColor as user-assigned");
                Assert.IsTrue(ElementColorSerializedHasUserColor(node),
                    "the exact GTK SetColor path must mark the serialized user-color flag");

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.AreEqual(1, node.version,
                    "the refused Apply must leave the color-edited node untouched");
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Apply_ConstantDefaultFarApartElementColorResetRoundTripAfterPreview_RestoresFingerprintAndApplies()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var initialSerializedColor = ElementColorSerializedColor(node);
                var defaultColor = node.DefaultColor;
                AssertSameSerializedColorBytes(defaultColor, initialSerializedColor,
                    "the canonical exact-GTK node fixture must start with hidden serialized color bytes equal to DefaultColor; otherwise this exact-restoration test is vacuous");
                var canonicalFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var canonicalReason);
                Assert.AreEqual("", canonicalReason);
                Assert.AreEqual(graph.canonicalImportFingerprint, canonicalFingerprint);
                var userColor = new Color(0.9f, 0.1f, 0.7f, 1f);
                Assert.IsFalse(userColor == defaultColor,
                    "the round trip must stay outside exact GTK approximate equality with the constant default");
                AssertDistinctSerializedColorBytes(userColor, defaultColor,
                    "the round trip user color must also be byte-distinct from the constant default");
                SetNodeElementColor(node, userColor);
                Assert.IsTrue(ElementColorHasUserColor(node));
                Assert.IsTrue(ElementColorSerializedHasUserColor(node));
                AssertSameSerializedColorBytes(userColor, ElementColorSerializedColor(node),
                    "the far-apart user color bytes must be written before reset");
                var userColorFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var userColorReason);
                Assert.AreEqual("", userColorReason);
                Assert.AreNotEqual(canonicalFingerprint, userColorFingerprint,
                    "the visible user color must alter the destructible-state fingerprint before reset");

                // Exact 6000.5.11f1 ResetElementColorCommand reaches this same
                // SetColor(DefaultColor) mutation after checking HasUserColor.
                // Command dispatch and undo integration are not exercised here.
                // This fixture deliberately keeps DefaultColor constant and
                // uses a far-apart user color, so approximate Color equality
                // cannot skip the write. The byte-distinct approximately equal
                // edge is a separate contract and must not be inferred here.
                SetNodeElementColor(node, defaultColor);

                Assert.IsFalse(ElementColorHasUserColor(node),
                    "assigning DefaultColor through the reset mutation path clears the public user-color state in this fixture");
                Assert.IsFalse(ElementColorSerializedHasUserColor(node),
                    "assigning DefaultColor through the reset mutation path clears the serialized user-color state in this fixture");
                AssertSameSerializedColorBytes(defaultColor, ElementColorSerializedColor(node),
                    "because this fixture's prior user color is approximately unequal to DefaultColor, exact 6000.5.11f1 SetColor writes the assigned default bytes");
                AssertSameSerializedColorBytes(initialSerializedColor, ElementColorSerializedColor(node),
                    "in this constant-default/far-apart canonical fixture the reset-path write restores the complete serialized color state");
                Assert.AreEqual(defaultColor, ElementColorEffectiveColor(node));
                var resetFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var resetReason);
                Assert.AreEqual("", resetReason);
                Assert.AreEqual(canonicalFingerprint, resetFingerprint,
                    "the exact reset-path write restores every fingerprinted color byte in this fixture");

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Applied, result.Status, result.Message);
                Assert.AreEqual(2, graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version,
                    "the exact-restored fingerprint satisfies the implemented Apply content guard in this fixture");
                Assert.IsFalse(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_DirectSetColorNearDefaultAfterUserColor_LeavesHiddenSerializedBytesAndIsRefused()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var defaultColor = node.DefaultColor;
                AssertSameSerializedColorBytes(defaultColor, ElementColorSerializedColor(node),
                    "the canonical exact-GTK node fixture must start with serialized color bytes equal to DefaultColor");
                Assert.IsFalse(ElementColorHasUserColor(node));
                Assert.IsFalse(ElementColorSerializedHasUserColor(node));
                var canonicalFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var canonicalReason);
                Assert.AreEqual("", canonicalReason);
                Assert.AreEqual(graph.canonicalImportFingerprint, canonicalFingerprint);
                var userColor = new Color(0.9f, 0.1f, 0.7f, 1f);
                Assert.IsFalse(userColor == defaultColor,
                    "the first color must be far enough apart that the later near-default assignment is written");
                AssertDistinctSerializedColorBytes(userColor, defaultColor,
                    "the first color must be byte-distinct from DefaultColor");
                SetNodeElementColor(node, userColor);
                Assert.IsTrue(ElementColorHasUserColor(node));
                Assert.IsTrue(ElementColorSerializedHasUserColor(node));
                AssertSameSerializedColorBytes(userColor, ElementColorSerializedColor(node),
                    "the far-apart user color must be written before the near-default assignment");
                var nearDefaultColor = ByteDistinctApproximatelyEqualColor(defaultColor);
                Assert.IsTrue(nearDefaultColor == defaultColor,
                    "the near-default oracle must be inside exact GTK approximate equality with DefaultColor");
                AssertDistinctSerializedColorBytes(nearDefaultColor, defaultColor,
                    "the near-default oracle must be byte-distinct from DefaultColor");
                Assert.IsFalse(userColor == nearDefaultColor,
                    "the existing far-apart bytes must compare unequal to the near-default assignment so exact GTK SetColor writes it");

                // Direct SetColor is the model mutation exact IL shows
                // ChangeElementColorCommand reaches. Command dispatch and undo
                // integration are separate mandatory Unity evidence; this
                // oracle pins only the approximate-equality state transition.
                SetNodeElementColor(node, nearDefaultColor);

                Assert.IsFalse(ElementColorHasUserColor(node),
                    "a color approximately equal to DefaultColor clears the public user-color state");
                Assert.IsFalse(ElementColorSerializedHasUserColor(node),
                    "a color approximately equal to DefaultColor clears the serialized user-color state");
                AssertSameSerializedColorBytes(nearDefaultColor, ElementColorSerializedColor(node),
                    "because the prior far-apart bytes compare unequal, the assigned near-default bytes are written");
                AssertDistinctSerializedColorBytes(defaultColor, ElementColorSerializedColor(node),
                    "the written near-default bytes must remain byte-distinct from DefaultColor");
                Assert.AreEqual(defaultColor, ElementColorEffectiveColor(node),
                    "effective color hides those byte-distinct serialized bytes after the user-color flag clears");
                var hiddenFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var hiddenReason);
                Assert.AreEqual("", hiddenReason);
                Assert.AreNotEqual(canonicalFingerprint, hiddenFingerprint,
                    "byte-distinct hidden serialized color bytes must not bypass the exact destructible-state fingerprint");

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Apply_MutableDefaultResetSetColorPathAfterPreview_LeavesApproximateHiddenBytesAndRefuses()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var originalDefaultColor = node.DefaultColor;
                var canonicalFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var canonicalReason);
                Assert.AreEqual("", canonicalReason);
                Assert.AreEqual(graph.canonicalImportFingerprint, canonicalFingerprint);
                var userColor = new Color(0.9f, 0.1f, 0.7f, 1f);
                Assert.IsFalse(userColor == originalDefaultColor,
                    "the user color must be a real far-apart override of the original default");
                AssertDistinctSerializedColorBytes(userColor, originalDefaultColor,
                    "the user color must be byte-distinct from the original default");
                SetNodeElementColor(node, userColor);
                Assert.IsTrue(ElementColorHasUserColor(node),
                    "the reset-equivalent mutation must start from the same HasUserColor precondition checked by the command");
                AssertSameSerializedColorBytes(userColor, ElementColorSerializedColor(node),
                    "the far-apart user color must be the existing serialized bytes before DefaultColor mutates");
                var nearUserDefaultColor = ByteDistinctApproximatelyEqualColor(userColor);
                Assert.IsTrue(nearUserDefaultColor == userColor,
                    "the mutated default must be inside exact GTK approximate equality with the retained user color");
                AssertDistinctSerializedColorBytes(nearUserDefaultColor, userColor,
                    "the mutated default must be byte-distinct from the retained user color");
                Assert.IsFalse(nearUserDefaultColor == originalDefaultColor,
                    "the mutated default must be a real change from the original default rather than another approximately equal spelling of it");
                node.DefaultColor = nearUserDefaultColor;
                AssertSameSerializedColorBytes(nearUserDefaultColor, node.DefaultColor,
                    "the fixture must mutate DefaultColor to the intended byte-distinct value");
                Assert.IsTrue(ElementColorHasUserColor(node),
                    "mutating DefaultColor must leave the pre-reset HasUserColor precondition intact");
                Assert.IsTrue(ElementColorSerializedHasUserColor(node),
                    "mutating DefaultColor must leave the serialized pre-reset user-color flag intact");

                // Exact 6000.5.11f1 ResetElementColorCommand checks
                // HasUserColor and then invokes SetColor(DefaultColor). This
                // direct mutation isolates the state transition; command
                // dispatch and undo integration remain separate mandatory
                // Unity evidence.
                SetNodeElementColor(node, node.DefaultColor);

                Assert.IsFalse(ElementColorHasUserColor(node),
                    "assigning the current DefaultColor clears the public user-color state");
                Assert.IsFalse(ElementColorSerializedHasUserColor(node),
                    "assigning the current DefaultColor clears the serialized user-color state");
                AssertSameSerializedColorBytes(userColor, ElementColorSerializedColor(node),
                    "approximate equality with the mutated DefaultColor skips the assigned-byte write and retains the prior user-color bytes");
                AssertDistinctSerializedColorBytes(node.DefaultColor, ElementColorSerializedColor(node),
                    "the retained serialized bytes must be byte-distinct from the mutated DefaultColor that was not written");
                Assert.AreEqual(node.DefaultColor, ElementColorEffectiveColor(node),
                    "effective color hides the retained bytes after the user-color flag clears");
                node.DefaultColor = originalDefaultColor;
                AssertSameSerializedColorBytes(originalDefaultColor, node.DefaultColor,
                    "restoring public DefaultColor isolates the hidden serialized bytes as the remaining difference");
                var restoredDefaultFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var restoredDefaultReason);
                Assert.AreEqual("", restoredDefaultReason);
                Assert.AreNotEqual(canonicalFingerprint, restoredDefaultFingerprint,
                    "retained hidden serialized bytes must prevent exact restoration after DefaultColor itself is restored");

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_PreexistingHiddenSerializedElementColorState_IsRefusedEvenThoughEffectiveColorMatches()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var canonicalFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var canonicalReason);
                Assert.AreEqual("", canonicalReason);
                var hiddenSerializedColor = new Color(0.2f, 0.8f, 0.4f, 1f);
                AssertDistinctSerializedColorBytes(hiddenSerializedColor, ElementColorSerializedColor(node),
                    "the constructed serialized-state oracle must be byte-distinct from the canonical hidden bytes");
                SetElementColorSerializedColor(node, hiddenSerializedColor);
                var hiddenFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var hiddenReason);
                Assert.AreEqual("", hiddenReason);
                Assert.AreNotEqual(canonicalFingerprint, hiddenFingerprint,
                    "the serialized color field must participate in the fingerprint even when HasUserColor is false");
                Assert.IsFalse(ElementColorHasUserColor(node),
                    "the constructed serialized-state oracle keeps the public no-user-color flag");
                Assert.IsFalse(ElementColorSerializedHasUserColor(node),
                    "the constructed serialized-state oracle keeps the serialized no-user-color flag");
                AssertSameSerializedColorBytes(hiddenSerializedColor, ElementColorSerializedColor(node),
                    "the test oracle must mutate the real serialized color bytes");
                Assert.AreEqual(node.DefaultColor, ElementColorEffectiveColor(node),
                    "exact GTK effective color hides the serialized color while HasUserColor is false");

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void InspectableColorEncoding_UsesCanonicalIeeeBitsForSignedZeroOneUlpAndNaNPayloads()
        {
            var positiveZero = new Color(0f, 1f, 0.5f, 0.25f);
            var negativeZero = positiveZero;
            negativeZero.r = FloatFromBits(0x80000000u);
            var oneUlpAboveZero = positiveZero;
            oneUlpAboveZero.r = FloatFromBits(0x00000001u);
            var quietNaN = positiveZero;
            quietNaN.r = FloatFromBits(0x7fc00000u);
            var payloadNaN = positiveZero;
            payloadNaN.r = FloatFromBits(0x7fc00001u);
            var negativePayloadNaN = positiveZero;
            negativePayloadNaN.r = FloatFromBits(0xffc00001u);

            Assert.AreEqual(0x80000000u, FloatBits(negativeZero.r),
                "the bit-construction oracle must produce negative zero exactly");
            Assert.AreEqual(0x00000001u, FloatBits(oneUlpAboveZero.r),
                "the bit-construction oracle must produce the smallest positive binary32 subnormal exactly");
            Assert.AreEqual(0x7fc00000u, FloatBits(quietNaN.r),
                "the bit-construction oracle must preserve the quiet NaN bit pattern");
            Assert.AreEqual(0x7fc00001u, FloatBits(payloadNaN.r),
                "the bit-construction oracle must preserve a distinct NaN payload bit");
            Assert.AreEqual(0xffc00001u, FloatBits(negativePayloadNaN.r),
                "the bit-construction oracle must preserve the NaN sign bit");

            Assert.AreEqual("Color:bits:00000000,3f800000,3f000000,3e800000",
                EncodeInspectableValue(positiveZero),
                "the baseline color encoding must be canonical lowercase binary32 bit hexadecimal");
            Assert.AreEqual("Color:bits:80000000,3f800000,3f000000,3e800000",
                EncodeInspectableValue(negativeZero),
                "negative zero must encode as its exact sign-bit pattern, not numeric zero text");
            Assert.AreEqual("Color:bits:00000001,3f800000,3f000000,3e800000",
                EncodeInspectableValue(oneUlpAboveZero),
                "the smallest positive subnormal must encode as its exact one-ULP bit pattern");
            Assert.AreEqual("Color:bits:7fc00000,3f800000,3f000000,3e800000",
                EncodeInspectableValue(quietNaN),
                "a quiet NaN must encode as its exact bit pattern rather than the text NaN");
            Assert.AreEqual("Color:bits:7fc00001,3f800000,3f000000,3e800000",
                EncodeInspectableValue(payloadNaN),
                "a distinct NaN payload must encode as its exact bit pattern");
            Assert.AreEqual("Color:bits:ffc00001,3f800000,3f000000,3e800000",
                EncodeInspectableValue(negativePayloadNaN),
                "the NaN sign bit must participate in the exact encoding");

            Assert.AreNotEqual(EncodeInspectableValue(positiveZero), EncodeInspectableValue(negativeZero),
                "signed-zero bit states must not collapse in the fingerprint encoding");
            Assert.AreNotEqual(EncodeInspectableValue(positiveZero), EncodeInspectableValue(oneUlpAboveZero),
                "one-ULP bit states must not collapse in the fingerprint encoding");
            Assert.AreNotEqual(EncodeInspectableValue(quietNaN), EncodeInspectableValue(payloadNaN),
                "NaN payload bit states must not collapse in the fingerprint encoding");
            Assert.AreNotEqual(EncodeInspectableValue(payloadNaN), EncodeInspectableValue(negativePayloadNaN),
                "NaN sign bit states must not collapse in the fingerprint encoding");
        }

        [Test]
        public void Apply_DirectSetColorSignedZeroNearDefaultAfterUserColor_IsFingerprintedAndRefused()
        {
            AssertDirectSetColorNearDefaultHiddenBitsAreRefused(0x80000000u, "signed-zero");
        }

        [Test]
        public void Apply_DirectSetColorOneUlpNearDefaultAfterUserColor_IsFingerprintedAndRefused()
        {
            AssertDirectSetColorNearDefaultHiddenBitsAreRefused(0x00000001u, "one-ULP");
        }

        // Direct SetColor is the model mutation exact IL shows
        // ChangeElementColorCommand reaches; command dispatch and undo remain
        // separate mandatory Unity evidence. This helper covers the precise
        // signed-zero/one-ULP bypass shape: a far-apart prior color makes the
        // setter write the new bytes, while approximate equality with the
        // zero-containing default clears the user-color flag and hides them.
        private void AssertDirectSetColorNearDefaultHiddenBitsAreRefused(
            uint replacementBits,
            string edgeName)
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var defaultColor = node.DefaultColor;
                AssertSameSerializedColorBytes(defaultColor, ElementColorSerializedColor(node),
                    "the canonical exact-GTK node fixture must start with serialized color bytes equal to DefaultColor");
                var zeroComponentIndex = PositiveZeroComponentIndex(defaultColor);
                var canonicalFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var canonicalReason);
                Assert.AreEqual("", canonicalReason);
                Assert.AreEqual(graph.canonicalImportFingerprint, canonicalFingerprint);

                var userColor = new Color(0.9f, 0.1f, 0.7f, 1f);
                Assert.IsFalse(userColor == defaultColor,
                    "the first color must be far enough apart that the precision-edge assignment is written");
                AssertDistinctSerializedColorBytes(userColor, defaultColor,
                    "the first color must be byte-distinct from DefaultColor");
                SetNodeElementColor(node, userColor);
                Assert.IsTrue(ElementColorHasUserColor(node));
                AssertSameSerializedColorBytes(userColor, ElementColorSerializedColor(node),
                    "the far-apart user color must be written before the precision-edge assignment");

                var nearDefaultColor = defaultColor;
                SetColorComponent(ref nearDefaultColor, zeroComponentIndex, FloatFromBits(replacementBits));
                Assert.AreEqual(replacementBits,
                    FloatBits(ColorComponent(nearDefaultColor, zeroComponentIndex)),
                    "the " + edgeName + " oracle must construct the intended component bits exactly");
                AssertDistinctSerializedColorBytes(nearDefaultColor, defaultColor,
                    "the " + edgeName + " oracle must be byte-distinct from DefaultColor");
                Assert.IsTrue(nearDefaultColor == defaultColor,
                    "the " + edgeName + " oracle must remain inside exact GTK approximate equality with the zero-containing DefaultColor");
                Assert.IsFalse(userColor == nearDefaultColor,
                    "the existing far-apart bytes must compare unequal to the " + edgeName + " assignment so exact GTK SetColor writes it");

                SetNodeElementColor(node, nearDefaultColor);

                Assert.IsFalse(ElementColorHasUserColor(node),
                    "the " + edgeName + " color is approximately equal to DefaultColor and must clear the public user-color state");
                Assert.IsFalse(ElementColorSerializedHasUserColor(node),
                    "the " + edgeName + " color is approximately equal to DefaultColor and must clear the serialized user-color state");
                AssertSameSerializedColorBytes(nearDefaultColor, ElementColorSerializedColor(node),
                    "because the prior far-apart bytes compare unequal, exact GTK SetColor must write the " + edgeName + " bytes");
                Assert.AreEqual(defaultColor, ElementColorEffectiveColor(node),
                    "effective color hides those precision-edge bytes after the user-color flag clears");
                var hiddenFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var hiddenReason);
                Assert.AreEqual("", hiddenReason);
                Assert.AreNotEqual(canonicalFingerprint, hiddenFingerprint,
                    edgeName + " hidden serialized color bits must not bypass the byte-exact destructible-state fingerprint");
                AssertExportMatchesSourceExactly(graph, Source);

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.AreEqual(1, node.version,
                    "the refused Apply must leave the precision-edge color state untouched");
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_PreexistingHiddenSerializedElementColorNaNPayloadBits_AreFingerprintedSeparately()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var canonicalFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var canonicalReason);
                Assert.AreEqual("", canonicalReason);
                var canonicalColor = ElementColorSerializedColor(node);
                var zeroComponentIndex = PositiveZeroComponentIndex(canonicalColor);
                var quietNaNColor = canonicalColor;
                SetColorComponent(ref quietNaNColor, zeroComponentIndex, FloatFromBits(0x7fc00000u));
                var payloadNaNColor = canonicalColor;
                SetColorComponent(ref payloadNaNColor, zeroComponentIndex, FloatFromBits(0x7fc00001u));
                Assert.AreEqual(0x7fc00000u,
                    FloatBits(ColorComponent(quietNaNColor, zeroComponentIndex)),
                    "the quiet-NaN oracle must construct its exact component bits");
                Assert.AreEqual(0x7fc00001u,
                    FloatBits(ColorComponent(payloadNaNColor, zeroComponentIndex)),
                    "the payload-NaN oracle must construct its exact component bits");
                AssertDistinctSerializedColorBytes(quietNaNColor, payloadNaNColor,
                    "the two NaN payload states must be byte-distinct");

                // This is an in-memory foreign/legacy-state precision oracle.
                // It does not prove Unity asset serialization preserves every
                // NaN payload across save/reload; that persistence question
                // remains mandatory real-Unity evidence.
                SetElementColorSerializedColor(node, quietNaNColor);
                var quietNaNFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var quietNaNReason);
                Assert.AreEqual("", quietNaNReason);
                Assert.AreNotEqual(canonicalFingerprint, quietNaNFingerprint,
                    "a hidden quiet-NaN state must differ from the canonical zero state");
                SetElementColorSerializedColor(node, payloadNaNColor);
                var payloadNaNFingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(
                    graph, out var payloadNaNReason);
                Assert.AreEqual("", payloadNaNReason);
                Assert.AreNotEqual(quietNaNFingerprint, payloadNaNFingerprint,
                    "distinct hidden NaN payload bits must produce distinct destructible-state fingerprints");
                Assert.AreNotEqual(canonicalFingerprint, payloadNaNFingerprint,
                    "a hidden payload-NaN state must differ from the canonical zero state");
                Assert.IsFalse(ElementColorHasUserColor(node),
                    "the direct serialized-state oracle keeps the public no-user-color flag");
                Assert.AreEqual(node.DefaultColor, ElementColorEffectiveColor(node),
                    "effective color still hides the serialized NaN state while HasUserColor is false");

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void PreviewThenCancel_LeavesGraphFileAndBaselineUnchanged()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var nodesBefore = graph.GetNodes().Count();
                var bytesBefore = File.ReadAllBytes(_jsonPath);
                var workflowHashBefore = graph.syncedWorkflowHash;
                var bytesHashBefore = graph.syncedBytesHash;
                var created = GraphMigrationService.CreatePreview(graph);
                Assert.IsNotNull(created.Session, created.Message);
                Assert.AreEqual(WorkflowMigrationPreviewStatus.Ready, created.Session!.Preview.Status);
                Assert.IsTrue(created.Session.BufferCanApply, created.Session.BufferBlockedReason());
                Assert.AreEqual(nodesBefore, graph.GetNodes().Count());
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
                CollectionAssert.AreEqual(bytesBefore, File.ReadAllBytes(_jsonPath));
                Assert.AreEqual(workflowHashBefore, graph.syncedWorkflowHash);
                Assert.AreEqual(bytesHashBefore, graph.syncedBytesHash);
            });
        }

        [Test]
        public void PreviewWindow_OpenThenClose_LeavesGraphFileBaselineAndBufferUnchanged()
        {
            RequireGraphicsDevice("the migration preview editor window requires a graphics device");
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var bytesBefore = File.ReadAllBytes(_jsonPath);
                var workflowHashBefore = graph.syncedWorkflowHash;
                var bytesHashBefore = graph.syncedBytesHash;
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                var beforeCapture = GraphMigrationBufferGuard.CaptureBuffer(
                    graph, Source, session.Preview.SourceDocument);

                GraphMigrationPreviewWindow.Open(session);
                var window = EditorWindow.GetWindow<GraphMigrationPreviewWindow>();
                Assert.IsNotNull(window, "the migration preview window must open in the editor surface");
                window.Close();

                var afterCapture = GraphMigrationBufferGuard.CaptureBuffer(
                    graph, Source, session.Preview.SourceDocument);
                Assert.AreEqual(beforeCapture.StructuralFingerprint, afterCapture.StructuralFingerprint,
                    "opening and closing the real preview window is pure cancellation");
                CollectionAssert.AreEqual(bytesBefore, File.ReadAllBytes(_jsonPath));
                Assert.AreEqual(workflowHashBefore, graph.syncedWorkflowHash);
                Assert.AreEqual(bytesHashBefore, graph.syncedBytesHash);
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [UnityTest]
        public IEnumerator Apply_IsOneUndoableBufferEdit_AndDoesNotWriteOrMoveBaseline()
        {
            RequireGraphicsDevice("GTK undo of a structural graph migration is implemented through the open graph window's undo state");
            return GraphJsonConversionTests.WithGraphAsync(Body);

            IEnumerator Body(OpWeaveGraph graph)
            {
                WriteLinkedSource(graph);
                var graphWindow = OpenGraphWindowForCurrentAsset();
                var undoBindDeadline = EditorApplication.timeSinceStartup + 10.0;
                while (!WindowBackedUndoBound(graph, graphWindow, out var undoBinding))
                {
                    if (EditorApplication.timeSinceStartup >= undoBindDeadline)
                    {
                        Assert.Fail("the real GTK window never reached its window-backed undo binding: " + undoBinding);
                    }
                    yield return null;
                }
                yield return null;
                var bytesBefore = File.ReadAllBytes(_jsonPath);
                var workflowHashBefore = graph.syncedWorkflowHash;
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var beforeCapture = GraphMigrationBufferGuard.CaptureBuffer(
                    graph, Source, session.Preview.SourceDocument);
                Assert.IsTrue(beforeCapture.Available, "the pre-apply buffer must be inspectable");
                var beforeState = GraphMigrationBufferGuard.DestructibleStateForDiagnostics(
                    graph, out var beforeStateReason);
                Assert.AreEqual("", beforeStateReason);

                var applied = GraphMigrationService.Apply(session);
                Assert.AreEqual(GraphMigrationApplyStatus.Applied, applied.Status, applied.Message);
                var appliedCapture = GraphMigrationBufferGuard.CaptureBuffer(
                    graph, Source, session.Preview.SourceDocument);
                Assert.AreEqual(2, graph.GetNodes().Count());
                Assert.AreEqual(2, graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version);
                Assert.IsFalse(string.IsNullOrEmpty(graph.pendingMigrationJson));
                CollectionAssert.AreEqual(bytesBefore, File.ReadAllBytes(_jsonPath),
                    "Apply is a graph-buffer edit, never a JSON write");
                Assert.AreEqual(workflowHashBefore, graph.syncedWorkflowHash,
                    "Apply must not move the sync baseline");

                Undo.PerformUndo();
                yield return null;
                var restoredGraph = GraphDatabase.LoadGraph<OpWeaveGraph>(TempPath);
                Assert.IsNotNull(restoredGraph,
                    "the undo-restored graph must be read through the asset's current graph handle");
                var restoredCapture = GraphMigrationBufferGuard.CaptureBuffer(
                    restoredGraph!, Source, session.Preview.SourceDocument);
                var restoredState = GraphMigrationBufferGuard.DestructibleStateForDiagnostics(
                    restoredGraph!, out var restoredStateReason);
                Assert.AreEqual("", restoredStateReason);
                var undoStateDiff = WorkflowDocumentDiff.Compare(beforeState, restoredState);
                Assert.IsTrue(undoStateDiff.Compared && undoStateDiff.Changes.Count == 0,
                    "one-Undo destructible-state diff: " + undoStateDiff.ToSummaryJson());
                Assert.AreEqual(beforeCapture.StructuralFingerprint, restoredCapture.StructuralFingerprint,
                    "one Undo restores the complete inspectable pre-apply buffer: nodes, positions, wires, variables, constants, carriers, provenance, presentation and sync state");
                Assert.IsTrue(restoredCapture.Available, restoredCapture.UnavailableReason);
                Assert.IsTrue(restoredCapture.MatchesSource,
                    "the restored buffer is again the canonical previewed source");
                Assert.AreEqual(2, restoredGraph!.GetNodes().Count());
                Assert.AreEqual(1, restoredGraph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version,
                    "the same Undo restores the pre-migration operation version");
                Assert.IsTrue(string.IsNullOrEmpty(restoredGraph.pendingMigrationJson),
                    "the same Undo reverts the pending migration carrier");

                Undo.PerformRedo();
                yield return null;
                var redoneGraph = GraphDatabase.LoadGraph<OpWeaveGraph>(TempPath);
                Assert.IsNotNull(redoneGraph,
                    "the redo-restored graph must be read through the asset's current graph handle");
                var redoneCapture = GraphMigrationBufferGuard.CaptureBuffer(
                    redoneGraph!, Source, session.Preview.SourceDocument);
                Assert.AreEqual(appliedCapture.StructuralFingerprint, redoneCapture.StructuralFingerprint,
                    "Redo restores the complete inspectable post-apply buffer");
                Assert.AreEqual(2, redoneGraph!.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version,
                    "Redo reapplies the same single buffer edit");
                Assert.IsFalse(string.IsNullOrEmpty(redoneGraph.pendingMigrationJson),
                    "Redo restores the pending migration carrier with the buffer");
                graphWindow.Close();
            }
        }

        [Test]
        public void Apply_SourceRevisionChanged_IsStaleAndDoesNotMutate()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                File.WriteAllText(_jsonPath, Source.Replace("original title", "external title"));
                var beforeNodes = graph.GetNodes().Count();

                var result = GraphMigrationService.Apply(session);
                Assert.AreEqual(GraphMigrationApplyStatus.StaleSource, result.Status);
                Assert.AreEqual(beforeNodes, graph.GetNodes().Count());
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_ExactOperationMigrationDiff_AndValidationAreExposed()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                var preview = session.Preview;

                Assert.AreEqual(1, preview.OrderedChanges.Count);
                Assert.AreEqual(MigrationChangeKind.OperationVersion, preview.OrderedChanges[0].Kind);
                Assert.AreEqual("op", preview.OrderedChanges[0].NodeId);
                Assert.AreEqual("test.migration.op", preview.OrderedChanges[0].OperationId);
                Assert.AreEqual("1", preview.OrderedChanges[0].FromVersion);
                Assert.AreEqual("2", preview.OrderedChanges[0].ToVersion);
                var changes = preview.Diff!.Changes;
                Assert.AreEqual(2, changes.Count,
                    "the complete migration diff is exactly the operation version plus its parameter rewrite: " +
                    preview.Diff.ToSummaryJson());
                var version = changes.Single(c => c.Path == "$.nodes[op].version");
                Assert.AreEqual(DocumentChangeKind.Changed, version.Kind);
                Assert.AreEqual(1, version.From!.Value<int>());
                Assert.AreEqual(2, version.To!.Value<int>());
                var parameter = changes.Single(c => c.Path == "$.nodes[op].parameters[input]");
                Assert.AreEqual(DocumentChangeKind.Changed, parameter.Kind);
                Assert.AreEqual("original", parameter.From!.Value<string>());
                Assert.AreEqual("migrated", parameter.To!.Value<string>());
                Assert.IsFalse(preview.ValidationDiagnostics.Any(d => d.Severity == Severity.Error),
                    "the fixture migration validates positively: " +
                    string.Join("; ", preview.ValidationDiagnostics.Select(d => d.Code + " " + d.Message)));
                Assert.AreEqual("(no diagnostics)",
                    WorkflowMigrationPreviewText.RenderDiagnostics(preview.ValidationDiagnostics));

                Assert.AreEqual(GraphMigrationApplyStatus.Applied,
                    GraphMigrationService.Apply(session).Status);
                var sourceRead = WorkflowSerializer.Read(Source);
                var exported = GraphJsonConverter.Export(graph, sourceRead.Value!);
                Assert.IsTrue(exported.Ok, string.Join("; ", exported.Diagnostics.Select(d => d.Message)));
                Assert.AreEqual(0, exported.Diagnostics.Count,
                    "the post-apply export must be lossless for the exact comparison");
                var exportedToken = CanonicalJson.Parse(
                    WorkflowSerializer.Write(exported.Value!)).Value as JObject;
                Assert.IsNotNull(exportedToken);
                Assert.IsTrue(
                    GraphMigrationBufferGuard.SameWorkflowContent(preview.MigratedToken!, exportedToken!),
                    "the previewed migrated document and the actual post-apply exported document must be identical");
            });
        }

        [Test]
        public void Preview_PortRenameChainDiff_IsExactAndPostApplyExportMatchesPreview()
        {
            var snapshot = PortMigrationSnapshot();
            var priorSnapshot = GraphToolkitRegistry.SnapshotSource;
            GraphToolkitRegistry.SnapshotSource = () => snapshot;
            try
            {
                GraphJsonConversionTests.WithGraph(graph =>
                {
                    WriteLinkedSource(graph, ChainSource);
                    var session = GraphMigrationService.CreatePreview(graph).Session!;
                    var preview = session.Preview;

                    Assert.AreEqual(2, preview.OrderedChanges.Count,
                        "version 1 must migrate through two ordered operation steps");
                    Assert.AreEqual("1", preview.OrderedChanges[0].FromVersion);
                    Assert.AreEqual("2", preview.OrderedChanges[0].ToVersion);
                    Assert.AreEqual("2", preview.OrderedChanges[1].FromVersion);
                    Assert.AreEqual("3", preview.OrderedChanges[1].ToVersion);
                    Assert.IsTrue(preview.OrderedChanges.All(c =>
                        c.Kind == MigrationChangeKind.OperationVersion &&
                        c.NodeId == "op" && c.OperationId == "test.migration.chain"));

                    var changes = preview.Diff!.Changes;
                    Assert.AreEqual(6, changes.Count,
                        "the complete diff is version, parameter remove/add, input-binding remove/add " +
                        "and output reference rewrite: " + preview.Diff.ToSummaryJson());
                    var output = changes.Single(c => c.Path == "$.outputs[out].from");
                    Assert.AreEqual(DocumentChangeKind.Changed, output.Kind);
                    StringAssert.Contains("oldOut", output.From!.ToString(Newtonsoft.Json.Formatting.None));
                    StringAssert.Contains("newOut", output.To!.ToString(Newtonsoft.Json.Formatting.None));
                    var version = changes.Single(c => c.Path == "$.nodes[op].version");
                    Assert.AreEqual(DocumentChangeKind.Changed, version.Kind);
                    Assert.AreEqual(1, version.From!.Value<int>());
                    Assert.AreEqual(3, version.To!.Value<int>());
                    var removedParameter = changes.Single(c =>
                        c.Path == "$.nodes[op].parameters[oldParam]");
                    Assert.AreEqual(DocumentChangeKind.Removed, removedParameter.Kind);
                    Assert.AreEqual("original", removedParameter.From!.Value<string>());
                    var addedParameter = changes.Single(c =>
                        c.Path == "$.nodes[op].parameters[newParam]");
                    Assert.AreEqual(DocumentChangeKind.Added, addedParameter.Kind);
                    Assert.AreEqual("original", addedParameter.To!.Value<string>());
                    var removedBinding = changes.Single(c =>
                        c.Path == "$.inputBindings[wfIn->op.oldIn]");
                    Assert.AreEqual(DocumentChangeKind.Removed, removedBinding.Kind);
                    StringAssert.Contains("oldIn",
                        removedBinding.From!.ToString(Newtonsoft.Json.Formatting.None));
                    var addedBinding = changes.Single(c =>
                        c.Path == "$.inputBindings[wfIn->op.newIn]");
                    Assert.AreEqual(DocumentChangeKind.Added, addedBinding.Kind);
                    StringAssert.Contains("newIn",
                        addedBinding.To!.ToString(Newtonsoft.Json.Formatting.None));
                    Assert.IsFalse(preview.ValidationDiagnostics.Any(d => d.Severity == Severity.Error),
                        "the chained fixture migration validates positively: " +
                        string.Join("; ", preview.ValidationDiagnostics.Select(d => d.Code + " " + d.Message)));

                    Assert.AreEqual(GraphMigrationApplyStatus.Applied,
                        GraphMigrationService.Apply(session).Status);
                    var sourceRead = WorkflowSerializer.Read(ChainSource);
                    var exported = GraphJsonConverter.Export(graph, sourceRead.Value!);
                    Assert.IsTrue(exported.Ok, string.Join("; ", exported.Diagnostics.Select(d => d.Message)));
                    Assert.AreEqual(0, exported.Diagnostics.Count,
                        "the post-apply chained export must be lossless for the exact comparison");
                    var exportedToken = CanonicalJson.Parse(
                        WorkflowSerializer.Write(exported.Value!)).Value as JObject;
                    Assert.IsNotNull(exportedToken);
                    Assert.IsTrue(
                        GraphMigrationBufferGuard.SameWorkflowContent(preview.MigratedToken!, exportedToken!),
                        "the previewed chained migration and the actual post-apply exported document must be identical");
                });
            }
            finally
            {
                GraphToolkitRegistry.SnapshotSource = priorSnapshot;
            }
        }

        [Test]
        public void Apply_PreexistingUnsavedBufferEdit_IsRefusedAndDoesNotMutate()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var bytesBefore = File.ReadAllBytes(_jsonPath);
                graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version = 2;

                var created = GraphMigrationService.CreatePreview(graph);
                Assert.IsNotNull(created.Session, created.Message);
                Assert.AreEqual(WorkflowMigrationPreviewStatus.Ready, created.Session!.Preview.Status);
                Assert.IsFalse(created.Session.BufferCanApply);
                var result = GraphMigrationService.Apply(created.Session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("canonical imported representation", result.Message);
                Assert.AreEqual(2, graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version,
                    "the refused Apply must leave the user's buffer edit untouched");
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
                CollectionAssert.AreEqual(bytesBefore, File.ReadAllBytes(_jsonPath));
            });
        }

        [Test]
        public void Apply_BufferEditedAfterPreview_IsRefusedAndDoesNotMutate()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var bytesBefore = File.ReadAllBytes(_jsonPath);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version = 2;

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                Assert.AreEqual(2, graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version,
                    "the refused Apply must leave the post-preview edit untouched");
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
                CollectionAssert.AreEqual(bytesBefore, File.ReadAllBytes(_jsonPath));
            });
        }

        [Test]
        public void Apply_NonSemanticCarrierEditAfterPreview_IsRefusedByFingerprint()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").importToken = "edited";

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [TestCase("color")]
        [TestCase("title")]
        [TestCase("subtitle")]
        [TestCase("tooltip")]
        public void Apply_NodePresentationEditAfterPreview_IsRefusedAndDoesNotMutate(string property)
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                switch (property)
                {
                    case "color":
                        node.DefaultColor = new Color(0.25f, 0.5f, 0.75f, 1f);
                        break;
                    case "title":
                        node.Title = "edited title";
                        break;
                    case "subtitle":
                        node.Subtitle = "edited subtitle";
                        break;
                    case "tooltip":
                        node.Tooltip = "edited tooltip";
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(property));
                }

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.AreEqual(1, node.version,
                    "the refused Apply must leave the presentation-edited node untouched");
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [TestCase("Collapsed")]
        [TestCase("State")]
        public void Apply_NodeImplementationStateEditAfterPreview_IsRefusedAndDoesNotMutate(string property)
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var implementation = NodeImplementationObject(node);
                var reflected = implementation.GetType().GetProperty(property,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.IsNotNull(reflected, "the exact 6000.5 node implementation must expose " + property);
                object value = property == "Collapsed"
                    ? true
                    : Enum.Parse(reflected!.PropertyType, "Disabled");
                reflected!.SetValue(implementation, value);

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.AreEqual(1, node.version,
                    "the refused Apply must leave the implementation-edited node untouched");
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_PreexistingCollapsedNode_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                SetImplementationProperty(NodeImplementationObject(node), "Collapsed", true);

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Apply_VariableHiddenPresentationEditAfterPreview_IsRefusedAndDoesNotMutate()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, DecorativeSource);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var variable = graph.GetVariables().Single(v =>
                    v.VariableKind == VariableKind.Output && v.Name == "out");
                SetImplementationProperty(variable, "Tooltip", "edited hidden tooltip");

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_PreexistingVariableHiddenPresentation_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, DecorativeSource);
                var variable = graph.GetVariables().Single(v =>
                    v.VariableKind == VariableKind.Output && v.Name == "out");
                SetImplementationProperty(variable, "Tooltip", "pre-existing hidden tooltip");

                AssertExportMatchesSourceExactly(graph, DecorativeSource);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Apply_WireBubbleTextEditAfterPreview_IsRefusedAndDoesNotMutate()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                var start = graph.GetNodes().OfType<StartNode>().Single();
                var output = start.GetOutputPorts().Single();
                var wire = ConnectedWireObjects(output).Single();
                SetImplementationProperty(wire, "WireBubbleText", "user bubble");

                var result = GraphMigrationService.Apply(session);

                Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
                StringAssert.Contains("changed after the preview", result.Message);
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
            });
        }

        [Test]
        public void Preview_PreexistingWireBubbleText_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var start = graph.GetNodes().OfType<StartNode>().Single();
                var output = start.GetOutputPorts().Single();
                var wire = ConnectedWireObjects(output).Single();
                SetImplementationProperty(wire, "WireBubbleText", "pre-existing bubble");

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingNodePresentationState_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op")
                    .DefaultColor = new Color(0.25f, 0.5f, 0.75f, 1f);

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingLocalVariable_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                graph.CreateVariable(
                    "scratch", typeof(OwValue), new OwValue { json = "\"scratch\"" }, VariableKind.Local);

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingUnwiredConstant_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                graph.CreateConstantNode(
                    new Vector2(100f, 100f), typeof(OwValue), new OwValue { json = "\"scratch\"" });

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingConstantNodeRepresentation_IsRefusedEvenWhenSemanticallyIdentical()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var constant = graph.CreateConstantNode(
                    new Vector2(100f, 100f), typeof(OwValue), new OwValue { json = "\"original\"" });
                var operation = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                var constantOutput = constant.GetOutputPorts().Single();
                var input = operation.GetInputPortByName("input");
                Assert.IsNotNull(input);
                Assert.IsTrue(graph.Connect(constantOutput, input!),
                    "the test must create the constant-node representation of the same parameter");

                AssertExportMatchesSourceExactly(graph, Source);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingDecorativeOutputVariableWire_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, DecorativeSource);
                var outputVariable = graph.GetVariables().Single(v =>
                    v.VariableKind == VariableKind.Output && v.Name == "out");
                var variableNodes = new List<IVariableNode>();
                outputVariable.GetNodes(variableNodes);
                Assert.IsNotEmpty(variableNodes,
                    "the canonical import must create the first output-variable node");
                var duplicate = graph.AddVariableNode(outputVariable, new Vector2(500f, 100f)) as INode;
                Assert.IsNotNull(duplicate,
                    "the exact GTK API must create a second node for the same output variable");
                var producer = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "producer");
                var producerOutput = producer.GetOutputPortByName("result");
                Assert.IsNotNull(producerOutput);
                var duplicateInput = duplicate!.GetInputPorts().Single();
                Assert.IsTrue(graph.Connect(producerOutput!, duplicateInput),
                    "the test must create the decorative duplicate output-variable wire");

                AssertExportMatchesSourceExactly(graph, DecorativeSource);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void Preview_PreexistingUnwiredOutputVariableNode_IsRefusedEvenThoughExportIgnoresIt()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, DecorativeSource);
                var outputVariable = graph.GetVariables().Single(v =>
                    v.VariableKind == VariableKind.Output && v.Name == "out");
                graph.AddVariableNode(outputVariable, new Vector2(500f, 100f));

                AssertExportMatchesSourceExactly(graph, DecorativeSource);
                AssertPreviewRefusesNoncanonicalState(graph);
            });
        }

        [Test]
        public void ExplicitSaveAfterApply_PublishesMigrationAndPreservesExternalMetadata()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var originalRead = WorkflowSerializer.Read(Source);
                Assert.IsTrue(originalRead.Ok);
                GraphJsonSync.MarkSynced(
                    graph, JsonRelative, originalRead.Value!,
                    JsonSaveCoordinator.Sha256Hex(File.ReadAllBytes(_jsonPath)));
                var session = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.AreEqual(GraphMigrationApplyStatus.Applied,
                    GraphMigrationService.Apply(session).Status);

                // A metadata-only external edit must still merge: migration did
                // not touch title, so the overlay keeps this external value
                // while supplying the migrated operation version.
                File.WriteAllText(_jsonPath, Source.Replace("original title", "external title"));
                var saved = GraphJsonSync.Save(graph, null);
                Assert.AreEqual(GraphJsonSyncOutcome.Saved, saved.Outcome,
                    "save outcome: " + saved.Outcome);

                var written = WorkflowSerializer.Read(File.ReadAllText(_jsonPath));
                Assert.IsTrue(written.Ok, string.Join("; ", written.Diagnostics));
                Assert.AreEqual("1.0", written.Value!.SchemaVersion);
                Assert.AreEqual("external title", written.Value.Title);
                Assert.IsTrue(written.Value.Nodes.Any(n => n.Id == "op" && n.Version == 2));
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson),
                    "successful publication clears the pending migration overlay");
                Assert.AreEqual(
                    written.Value.Canonical.WorkflowHash,
                    graph.syncedWorkflowHash,
                    "only publication moves the sync baseline");

                // Publication clears the overlay without reimporting. That
                // deliberate baseline transition must not poison the canonical
                // buffer proof for the next migration cycle.
                var writtenText = File.ReadAllText(_jsonPath);
                var writtenToken = CanonicalJson.Parse(writtenText).Value as JObject;
                Assert.IsNotNull(writtenToken);
                var postSaveCapture = GraphMigrationBufferGuard.CaptureBuffer(
                    graph, writtenText, writtenToken!);
                Assert.IsTrue(postSaveCapture.Available, postSaveCapture.UnavailableReason);
                Assert.IsTrue(postSaveCapture.MatchesSource,
                    "the published buffer remains the canonical representation of the published source");
            });
        }

        [Test]
        public void Export_PendingOverlay_MergesNonOwnedMigrationAndExternalEditsMemberwise()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var originalToken = (JObject)CanonicalJson.Parse(Source).Value!.DeepClone();
                originalToken["description"] = "original description";
                originalToken["tags"] = new JArray("original-tag");
                originalToken["x-external"] = "original extension";
                var migratedToken = (JObject)originalToken.DeepClone();
                migratedToken["title"] = "migrated title";
                migratedToken["x-migration"] = "migration extension";
                graph.pendingMigrationJson = GraphMigrationOverlay.CreateCarrier(
                    originalToken, migratedToken, new string('a', 64));

                var currentToken = (JObject)originalToken.DeepClone();
                currentToken["description"] = "external description";
                currentToken["tags"] = new JArray("external-tag");
                currentToken["x-external"] = "external extension";
                var current = WorkflowSerializer.Read(CanonicalJson.Serialize(currentToken)).Value!;
                var export = GraphJsonConverter.Export(graph, current);

                Assert.IsTrue(export.Ok, string.Join("; ", export.Diagnostics.Select(d => d.Message)));
                Assert.IsFalse(export.Diagnostics.Any(d => d.Code == ErrorCodes.OW_UNITY_002));
                Assert.AreEqual("migrated title", export.Value!.Title,
                    "migration-only non-owned changes survive publication");
                Assert.AreEqual("external description", export.Value.Description,
                    "external edits to members migration did not touch are preserved");
                CollectionAssert.AreEqual(new[] { "external-tag" }, export.Value.Tags.ToArray());
                Assert.AreEqual("\"external extension\"",
                    export.Value.Extensions["x-external"].CanonicalText);
                Assert.AreEqual("\"migration extension\"",
                    export.Value.Extensions["x-migration"].CanonicalText);
            });
        }

        [Test]
        public void Export_ConflictingExternalExtension_RefusesNonExplicitOverwrite()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var originalToken = (JObject)CanonicalJson.Parse(Source).Value!.DeepClone();
                originalToken["x-shared"] = "original";
                var migratedToken = (JObject)originalToken.DeepClone();
                migratedToken["x-shared"] = "migrated";
                graph.pendingMigrationJson = GraphMigrationOverlay.CreateCarrier(
                    originalToken, migratedToken, new string('a', 64));

                var currentToken = (JObject)originalToken.DeepClone();
                currentToken["x-shared"] = "external";
                var current = WorkflowSerializer.Read(CanonicalJson.Serialize(currentToken)).Value!;
                var export = GraphJsonConverter.Export(graph, current);
                Assert.IsTrue(export.Diagnostics.Any(d => d.Code == ErrorCodes.OW_UNITY_002),
                    "an x-* member changed by both migration and an external edit conflicts");
            });
        }

        [Test]
        public void Export_ConflictingExternalMetadata_RefusesNonExplicitOverwrite()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var originalToken = (JObject)CanonicalJson.Parse(Source).Value!.DeepClone();
                var migratedToken = (JObject)originalToken.DeepClone();
                migratedToken["title"] = "migrated title";
                graph.pendingMigrationJson = GraphMigrationOverlay.CreateCarrier(
                    originalToken, migratedToken, new string('a', 64));

                var current = WorkflowSerializer.Read(
                    Source.Replace("original title", "external title")).Value!;
                var export = GraphJsonConverter.Export(graph, current);
                Assert.IsTrue(export.Ok);
                Assert.IsTrue(export.Diagnostics.Any(d => d.Code == ErrorCodes.OW_UNITY_002),
                    "member changed by both migration and an external edit refuses silent overwrite");
            });
        }

        private void WriteSource(string sourceText)
        {
            File.WriteAllText(_jsonPath, sourceText);
        }

        // A linked graph whose buffer is the exact canonical import of the
        // source document. Preview is allowed to inspect only this state: an
        // empty graph with a sync baseline, or a semantically equal graph with
        // extra GUI-only/noncanonical state, is not the previewed workflow and
        // Apply must refuse it.
        private void WriteLinkedSource(OpWeaveGraph graph) =>
            WriteLinkedSource(graph, Source);

        private void WriteLinkedSource(OpWeaveGraph graph, string sourceText)
        {
            WriteSource(sourceText);
            var read = WorkflowSerializer.Read(sourceText);
            Assert.IsTrue(read.Ok, string.Join("; ", read.Diagnostics.Select(d => d.Message)));
            GraphJsonConverter.Import(graph, read.Value!);
            GraphJsonSync.MarkSynced(
                graph, JsonRelative, read.Value!,
                JsonSaveCoordinator.Sha256Hex(File.ReadAllBytes(_jsonPath)));
            AssertCanonicalProofNonEmptyStableAndCaptureAvailable(graph, sourceText);
        }

        // Demonstrates that the state added by a focused test is invisible to
        // the semantic export before asserting that the canonical-buffer guard
        // nevertheless refuses it. Without the first assertion, a test could
        // pass merely because the fixture wire was classified semantically.
        private static void AssertExportMatchesSourceExactly(OpWeaveGraph graph, string sourceText)
        {
            var sourceRead = WorkflowSerializer.Read(sourceText);
            Assert.IsTrue(sourceRead.Ok, string.Join("; ", sourceRead.Diagnostics.Select(d => d.Message)));
            var export = GraphJsonConverter.Export(graph, sourceRead.Value!);
            Assert.IsTrue(export.Ok, string.Join("; ", export.Diagnostics.Select(d => d.Message)));
            Assert.AreEqual(0, export.Diagnostics.Count,
                "the semantic-equivalence setup must itself be lossless");
            var sourceToken = CanonicalJson.Parse(sourceText).Value as JObject;
            var exportedToken = CanonicalJson.Parse(
                WorkflowSerializer.Write(export.Value!)).Value as JObject;
            Assert.IsNotNull(sourceToken);
            Assert.IsNotNull(exportedToken);
            Assert.IsTrue(
                GraphMigrationBufferGuard.SameWorkflowContent(sourceToken!, exportedToken!),
                "the test fixture's added state must be invisible to semantic export");
        }

        // The tests intentionally inspect the exact Unity 6000.5 GTK
        // implementation for state the public INode/IPort/IVariable contracts
        // do not expose. This is not production behavior drifting into
        // internals: it is the regression proof that the guard sees the same
        // destructible user state. If Unity changes that implementation, the
        // production guard must fail closed and these tests must not silently
        // pass.
        private static object NodeImplementationObject(INode node)
        {
            if (node.GetType().GetProperty("Collapsed",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is not null)
            {
                return node;
            }
            for (var type = node.GetType(); type is not null; type = type.BaseType)
            {
                var field = type.GetField("m_Implementation",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (field?.GetValue(node) is { } implementation)
                {
                    return implementation;
                }
            }
            Assert.Fail("the exact GTK implementation object for the test node could not be inspected");
            throw new AssertionException("unreachable");
        }

        private static void SetImplementationProperty(
            object implementation,
            string propertyName,
            object value)
        {
            var property = implementation.GetType().GetProperty(propertyName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(property,
                "the exact GTK implementation must expose " + propertyName);
            Assert.IsNotNull(property!.SetMethod,
                "the exact GTK implementation must allow the test to mutate " + propertyName);
            property.SetMethod.Invoke(implementation, new[] { value });
        }

        private static List<object> ConnectedWireObjects(IPort port)
        {
            var method = port.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "GetConnectedWires" &&
                    m.GetParameters().Length == 0);
            Assert.IsNotNull(method, "the exact GTK port implementation must expose connected wires");
            var wires = method!.Invoke(port, null) as System.Collections.IEnumerable;
            Assert.IsNotNull(wires, "connected wire inspection must return an enumerable");
            return wires!.Cast<object>().ToList();
        }

        private static void AssertCanonicalProofNonEmptyStableAndCaptureAvailable(
            OpWeaveGraph graph,
            string sourceText)
        {
            if (string.IsNullOrEmpty(graph.canonicalImportFingerprint))
            {
                var stateMethod = typeof(GraphMigrationBufferGuard).GetMethod("FingerprintState",
                    BindingFlags.Static | BindingFlags.NonPublic);
                Assert.IsNotNull(stateMethod, "the production guard must expose its fingerprint seam to the exact-shape test");
                try
                {
                    stateMethod!.Invoke(null, new object?[] { graph, null });
                }
                catch (TargetInvocationException invocation) when (invocation.InnerException is not null)
                {
                    Assert.Fail("canonical fingerprint capture threw " +
                        invocation.InnerException.GetType().FullName + ": " +
                        invocation.InnerException.Message + "\n" + invocation.InnerException.StackTrace);
                }
            }
            var fingerprint = GraphMigrationBufferGuard.FingerprintDestructibleState(graph, out var reason);
            Assert.IsFalse(string.IsNullOrEmpty(graph.canonicalImportFingerprint),
                "canonical import must record a non-empty destructible-state proof on exact GTK; immediate recapture reason: " + reason);
            Assert.AreEqual("", reason, "the canonical graph must not contain unsupported implementation state");
            Assert.AreEqual(graph.canonicalImportFingerprint, fingerprint,
                "immediate recapture must reproduce the serialized canonical proof");
            var repeated = GraphMigrationBufferGuard.FingerprintDestructibleState(graph, out var repeatedReason);
            Assert.AreEqual("", repeatedReason);
            Assert.AreEqual(fingerprint, repeated, "fingerprint capture must be deterministic");
            var sourceDocument = CanonicalJson.Parse(sourceText).Value as JObject;
            Assert.IsNotNull(sourceDocument);
            var capture = GraphMigrationBufferGuard.CaptureBuffer(graph, sourceText, sourceDocument!);
            Assert.IsTrue(capture.Available, capture.UnavailableReason);
            var mismatchDetail = "";
            if (!capture.MatchesSource && capture.ExportedDocument is not null)
            {
                var diff = WorkflowDocumentDiff.Compare(sourceDocument!, capture.ExportedDocument);
                mismatchDetail = " Diff: " + string.Join("; ", diff.Changes.Take(12).Select(change =>
                    change.Category + "/" + change.Kind + " " + change.Path +
                    " from=" + (change.From?.ToString(Newtonsoft.Json.Formatting.None) ?? "<absent>") +
                    " to=" + (change.To?.ToString(Newtonsoft.Json.Formatting.None) ?? "<absent>"))) +
                    (diff.Changes.Count > 12 ? "; …" : "");
            }
            Assert.IsTrue(capture.MatchesSource,
                "the canonical import must exactly represent the previewed source" + mismatchDetail);
        }

        private static bool TypeOrBaseNamed(Type type, string fullName)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.FullName == fullName) return true;
            }
            return false;
        }

        private static bool TryEncodeInspectableValue(object value, out string encoded)
        {
            var method = typeof(GraphMigrationBufferGuard).GetMethod("TryEncodeInspectableValue",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "the production guard must expose its reflective encoding seam to the exact-shape test");
            var args = new object?[] { value, null };
            var result = method!.Invoke(null, args);
            encoded = (string)args[1]!;
            return result is bool encodedResult && encodedResult;
        }

        private static string EncodeInspectableValue(object value)
        {
            Assert.IsTrue(TryEncodeInspectableValue(value, out var encoded),
                "the inspectable test value must be encodable");
            return encoded;
        }

        private static object VariableParentGroup(IVariable variable)
        {
            var property = variable.GetType().GetProperty("ParentGroup",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(property, "the exact GTK variable implementation must expose ParentGroup");
            var parent = property!.GetValue(variable);
            Assert.IsNotNull(parent, "exact GTK creation places even ungrouped variables in the default section");
            return parent!;
        }

        private static object GraphImplementationObject(OpWeaveGraph graph)
        {
            for (var type = graph.GetType(); type is not null; type = type.BaseType)
            {
                var field = type.GetField("m_Implementation",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (field?.GetValue(graph) is { } implementation) return implementation;
            }
            Assert.Fail("the exact GTK graph implementation object could not be inspected");
            throw new AssertionException("unreachable");
        }

        private static object CreateBlackboardGroup(
            OpWeaveGraph graph,
            string title,
            object parentGroup)
        {
            var implementation = GraphImplementationObject(graph);
            var method = implementation.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "CreateGroup" && m.GetParameters().Length == 3);
            Assert.IsNotNull(method, "the exact GTK graph model must expose CreateGroup");
            var itemType = method!.GetParameters()[1].ParameterType.GetGenericArguments()[0];
            var emptyItems = Array.CreateInstance(itemType, 0);
            var group = method.Invoke(implementation, new object?[] { title, emptyItems, parentGroup });
            Assert.IsNotNull(group, "the exact GTK CreateGroup call must create the test group");
            InsertBlackboardItem(parentGroup, group!, 0);
            return group!;
        }

        private static void InsertBlackboardItem(object group, object item, int index)
        {
            var method = group.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "InsertItem" && m.GetParameters().Length == 2);
            Assert.IsNotNull(method, "the exact GTK group must expose InsertItem");
            method!.Invoke(group, new object?[] { item, index });
        }

        private static void MoveBlackboardItemToFront(IVariable variable)
        {
            var parent = VariableParentGroup(variable);
            var method = parent.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "MoveItemsAfter" && m.GetParameters().Length == 2);
            Assert.IsNotNull(method, "the exact GTK blackboard group must expose MoveItemsAfter");
            var itemType = method!.GetParameters()[0].ParameterType.GetGenericArguments()[0];
            var items = Array.CreateInstance(itemType, 1);
            items.SetValue(variable, 0);
            method.Invoke(parent, new object?[] { items, null });
        }

        private static void SetNodeElementColor(INode node, Color color)
        {
            var implementation = NodeImplementationObject(node);
            var method = implementation.GetType().GetMethod("SetColor",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "the exact GTK node implementation must expose SetColor");
            method!.Invoke(implementation, new object?[] { color });
        }

        private static object ElementColor(INode node)
        {
            var implementation = NodeImplementationObject(node);
            var property = implementation.GetType().GetProperty("ElementColor",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(property, "the exact GTK node implementation must expose ElementColor");
            return property!.GetValue(implementation)!;
        }

        private static bool ElementColorHasUserColor(INode node)
        {
            var elementColor = ElementColor(node);
            var property = elementColor.GetType().GetProperty("HasUserColor",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(property, "exact GTK ElementColor must expose HasUserColor");
            return (bool)property!.GetValue(elementColor)!;
        }

        private static Color ElementColorEffectiveColor(INode node)
        {
            var elementColor = ElementColor(node);
            var property = elementColor.GetType().GetProperty("Color",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(property, "exact GTK ElementColor must expose its effective Color property");
            return (Color)property!.GetValue(elementColor)!;
        }

        private static Color ElementColorSerializedColor(INode node)
        {
            var elementColor = ElementColor(node);
            var field = elementColor.GetType().GetField("m_Color",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "exact GTK ElementColor must expose its serialized color field to the regression oracle");
            return (Color)field!.GetValue(elementColor)!;
        }

        private static bool ElementColorSerializedHasUserColor(INode node)
        {
            var elementColor = ElementColor(node);
            var field = elementColor.GetType().GetField("m_HasUserColor",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "exact GTK ElementColor must expose its serialized user-color flag to the regression oracle");
            return (bool)field!.GetValue(elementColor)!;
        }

        private static bool SameSerializedColorBytes(Color first, Color second) =>
            BitConverter.GetBytes(first.r).SequenceEqual(BitConverter.GetBytes(second.r)) &&
            BitConverter.GetBytes(first.g).SequenceEqual(BitConverter.GetBytes(second.g)) &&
            BitConverter.GetBytes(first.b).SequenceEqual(BitConverter.GetBytes(second.b)) &&
            BitConverter.GetBytes(first.a).SequenceEqual(BitConverter.GetBytes(second.a));

        private static string SerializedColorByteText(Color color) =>
            BitConverter.ToString(BitConverter.GetBytes(color.r)) + "|" +
            BitConverter.ToString(BitConverter.GetBytes(color.g)) + "|" +
            BitConverter.ToString(BitConverter.GetBytes(color.b)) + "|" +
            BitConverter.ToString(BitConverter.GetBytes(color.a));

        // BitConverter uses the same host byte order for the unsigned integer
        // write and the Single read here, so the exact bit pattern survives on
        // either endianness. FloatBits then exposes that pattern in canonical
        // numeric bit order for assertions.
        private static float FloatFromBits(uint bits) =>
            BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);

        private static uint FloatBits(float value)
        {
            var bytes = BitConverter.GetBytes(value);
            return BitConverter.IsLittleEndian
                ? (uint)bytes[0] |
                    ((uint)bytes[1] << 8) |
                    ((uint)bytes[2] << 16) |
                    ((uint)bytes[3] << 24)
                : (uint)bytes[3] |
                    ((uint)bytes[2] << 8) |
                    ((uint)bytes[1] << 16) |
                    ((uint)bytes[0] << 24);
        }

        private static int PositiveZeroComponentIndex(Color color)
        {
            for (var componentIndex = 0; componentIndex < 4; componentIndex++)
            {
                if (FloatBits(ColorComponent(color, componentIndex)) == 0u)
                {
                    return componentIndex;
                }
            }
            Assert.Fail("the exact GTK color fixture must contain a positive-zero component for the signed-zero/one-ULP precision oracle");
            throw new AssertionException("unreachable");
        }

        private static void AssertSameSerializedColorBytes(Color expected, Color actual, string message)
        {
            Assert.IsTrue(SameSerializedColorBytes(expected, actual),
                message + " Expected bytes <" + SerializedColorByteText(expected) +
                "> but were <" + SerializedColorByteText(actual) + ">.");
        }

        private static void AssertDistinctSerializedColorBytes(Color first, Color second, string message)
        {
            Assert.IsFalse(SameSerializedColorBytes(first, second),
                message + " Both byte sequences were <" + SerializedColorByteText(first) + ">.");
        }

        // The offset is large enough to survive single-precision rounding for
        // ordinary normalized GTK colors while one component's squared delta
        // remains below the exact 6000.5.11f1 approximate-equality threshold.
        // Do not assume that arithmetic here: require both distinct serialized
        // bytes and the actual UnityEngine.Color equality operator before
        // using the candidate in an oracle.
        private static Color ByteDistinctApproximatelyEqualColor(Color color)
        {
            const float offsetMagnitude = 5e-6f;
            for (var componentIndex = 0; componentIndex < 4; componentIndex++)
            {
                var component = ColorComponent(color, componentIndex);
                var offset = component <= 0.5f ? offsetMagnitude : -offsetMagnitude;
                var candidate = color;
                SetColorComponent(ref candidate, componentIndex, component + offset);
                if (!SameSerializedColorBytes(color, candidate) && color == candidate)
                {
                    return candidate;
                }
            }
            Assert.Fail("the exact GTK color fixture must permit a byte-distinct approximately equal component perturbation");
            throw new AssertionException("unreachable");
        }

        private static float ColorComponent(Color color, int componentIndex) =>
            componentIndex switch
            {
                0 => color.r,
                1 => color.g,
                2 => color.b,
                3 => color.a,
                _ => throw new ArgumentOutOfRangeException(nameof(componentIndex)),
            };

        private static void SetColorComponent(ref Color color, int componentIndex, float value)
        {
            switch (componentIndex)
            {
                case 0:
                    color.r = value;
                    break;
                case 1:
                    color.g = value;
                    break;
                case 2:
                    color.b = value;
                    break;
                case 3:
                    color.a = value;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(componentIndex));
            }
        }

        // ElementColor is a struct nested in the node implementation's
        // serialized m_ElementColor field. Reading the property therefore
        // returns a copy; this oracle must write the complete mutated struct
        // back. The direct field write deliberately constructs foreign/legacy
        // serialized hidden state. It is not a model of the reset command:
        // exact 6000.5.11f1 reset uses SetColor(DefaultColor), whose write is
        // conditional on approximate Color equality rather than a categorical
        // byte-write guarantee.
        private static void SetElementColorSerializedColor(INode node, Color color)
        {
            var implementation = NodeImplementationObject(node);
            var elementColorField = RequiredInstanceField(
                implementation, "m_ElementColor", "node implementation");
            var elementColor = elementColorField.GetValue(implementation);
            Assert.IsNotNull(elementColor,
                "the exact GTK node implementation must contain an ElementColor value");
            var colorField = RequiredInstanceField(
                elementColor!, "m_Color", "ElementColor");
            var hasUserColorField = RequiredInstanceField(
                elementColor!, "m_HasUserColor", "ElementColor");
            colorField.SetValue(elementColor, color);
            hasUserColorField.SetValue(elementColor, false);
            elementColorField.SetValue(implementation, elementColor);
        }

        private static FieldInfo RequiredInstanceField(object source, string name, string owner)
        {
            for (var type = source.GetType(); type is not null; type = type.BaseType)
            {
                var field = type.GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field is not null)
                {
                    return field;
                }
            }
            Assert.Fail("the exact GTK " + owner + " must expose serialized field " + name);
            throw new AssertionException("unreachable");
        }

        [Test]
        public void CanonicalImportProof_SaveCopyReload_PreservesFingerprintAndBlackboardInverse()
        {
            const string copyPath = TempDir + "/canonical-reloaded." + OpWeaveGraph.AssetExtension;
            GraphJsonConversionTests.WithGraph(graph =>
            {
                try
                {
                    WriteLinkedSource(graph, VariableSource);
                    var expected = graph.canonicalImportFingerprint;
                    var beforeState = GraphMigrationBufferGuard.DestructibleStateForDiagnostics(
                        graph, out var beforeStateReason);
                    Assert.AreEqual("", beforeStateReason);
                    var sourceDocument = (JObject)CanonicalJson.Parse(VariableSource).Value!;
                    GraphDatabase.SaveGraph(graph);
                    AssetDatabase.DeleteAsset(copyPath);
                    Assert.IsTrue(AssetDatabase.CopyAsset(TempPath, copyPath));
                    AssetDatabase.ImportAsset(copyPath);
                    var reloaded = GraphDatabase.LoadGraph<OpWeaveGraph>(copyPath);
                    Assert.IsNotNull(reloaded);
                    Assert.AreNotSame(graph, reloaded);
                    Assert.AreEqual(expected, reloaded!.canonicalImportFingerprint,
                        "the canonical proof must survive a real save/copy/deserialization cycle");
                    var afterState = GraphMigrationBufferGuard.DestructibleStateForDiagnostics(
                        reloaded, out var afterStateReason);
                    Assert.AreEqual("", afterStateReason);
                    var stateDiff = WorkflowDocumentDiff.Compare(beforeState, afterState);
                    Assert.IsTrue(stateDiff.Compared && stateDiff.Changes.Count == 0,
                        "save/reload destructible-state diff: " + stateDiff.ToSummaryJson());
                    var capture = GraphMigrationBufferGuard.CaptureBuffer(reloaded, VariableSource, sourceDocument);
                    Assert.IsTrue(capture.Available, capture.UnavailableReason);
                    Assert.IsTrue(capture.MatchesSource);
                    foreach (var variable in reloaded.GetVariables())
                    {
                        Assert.IsTrue(TypeOrBaseNamed(VariableParentGroup(variable).GetType(),
                            "Unity.GraphToolkit.Editor.SectionModel"),
                            "the reloaded inverse parent must reconstruct the default blackboard section");
                    }
                    Debug.Log("OPWEAVE-W5325-EVIDENCE canonical-save-reload fingerprint=" + expected);
                }
                finally { AssetDatabase.DeleteAsset(copyPath); }
            });
        }

        [Test]
        public void HiddenForeignAndNanColorBytes_SaveCopyReload_AreAccountedAndRefuseApply()
        {
            const string copyPath = TempDir + "/color-reloaded." + OpWeaveGraph.AssetExtension;
            GraphJsonConversionTests.WithGraph(graph =>
            {
                try
                {
                    WriteLinkedSource(graph);
                    var node = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                    var foreign = new Color(
                        FloatFromBits(0xffc00101u), FloatFromBits(0x7f800101u),
                        FloatFromBits(0x00000001u), FloatFromBits(0x80000000u));
                    SetElementColorSerializedColor(node, foreign);
                    var before = ElementColorSerializedColor(node);
                    GraphDatabase.SaveGraph(graph);
                    AssetDatabase.DeleteAsset(copyPath);
                    Assert.IsTrue(AssetDatabase.CopyAsset(TempPath, copyPath));
                    AssetDatabase.ImportAsset(copyPath);
                    var reloaded = GraphDatabase.LoadGraph<OpWeaveGraph>(copyPath);
                    Assert.IsNotNull(reloaded);
                    var after = ElementColorSerializedColor(reloaded!.GetNodes()
                        .OfType<OperationNode>().Single(n => n.nodeId == "op"));
                    for (var i = 0; i < 2; i++)
                    {
                        var b = FloatBits(ColorComponent(before, i));
                        var a = FloatBits(ColorComponent(after, i));
                        Assert.IsTrue(a == b || a == (b | 0x00400000u) ||
                            a == 0x7fc00000u || a == 0xffc00000u,
                            "unaccounted NaN bit transition " + BitsText(b) + " -> " + BitsText(a));
                    }
                    Assert.AreEqual(FloatBits(before.b), FloatBits(after.b),
                        "the finite subnormal channel must survive exactly");
                    Assert.AreEqual(FloatBits(before.a), FloatBits(after.a),
                        "the signed-zero channel must survive exactly");
                    Debug.Log("OPWEAVE-W5325-EVIDENCE nan-color-save-reload before=" +
                        SerializedColorByteText(before) + " after=" + SerializedColorByteText(after));
                    AssertPreviewRefusesNoncanonicalState(reloaded);
                }
                finally { AssetDatabase.DeleteAsset(copyPath); }
            });
        }

        [Test]
        public void BlackboardNestedRenamedEmptyShape_SaveCopyReload_ReconstructsAndRefusesApply()
        {
            const string copyPath = TempDir + "/blackboard-reloaded." + OpWeaveGraph.AssetExtension;
            GraphJsonConversionTests.WithGraph(graph =>
            {
                try
                {
                    WriteLinkedSource(graph, VariableSource);
                    var output = graph.GetVariables().Single(v => v.Name == "out");
                    var outer = CreateBlackboardGroup(graph, "outer", VariableParentGroup(output));
                    var inner = CreateBlackboardGroup(graph, "inner", outer);
                    CreateBlackboardGroup(graph, "empty leaf", inner);
                    InvokeInstanceMethod(inner, "Rename", "renamed inner");
                    InsertBlackboardItem(inner, output, 0);
                    var before = GraphMigrationBufferGuard.FingerprintDestructibleState(graph, out var beforeReason);
                    Assert.AreEqual("", beforeReason);
                    var beforeState = GraphMigrationBufferGuard.DestructibleStateForDiagnostics(
                        graph, out var beforeStateReason);
                    Assert.AreEqual("", beforeStateReason);
                    GraphDatabase.SaveGraph(graph);
                    AssetDatabase.DeleteAsset(copyPath);
                    Assert.IsTrue(AssetDatabase.CopyAsset(TempPath, copyPath));
                    AssetDatabase.ImportAsset(copyPath);
                    var reloaded = GraphDatabase.LoadGraph<OpWeaveGraph>(copyPath);
                    Assert.IsNotNull(reloaded);
                    var reloadedOutput = reloaded!.GetVariables().Single(v => v.Name == "out");
                    var parent = VariableParentGroup(reloadedOutput);
                    Assert.AreEqual("renamed inner", ModelTitle(parent));
                    var grandparent = ModelProperty(parent, "ParentGroup");
                    Assert.AreEqual("outer", ModelTitle(grandparent));
                    Assert.IsTrue(GroupTreeContains(grandparent, "empty leaf"),
                        "the empty nested group must survive inverse reconstruction");
                    var after = GraphMigrationBufferGuard.FingerprintDestructibleState(reloaded, out var afterReason);
                    Assert.AreEqual("", afterReason);
                    var afterState = GraphMigrationBufferGuard.DestructibleStateForDiagnostics(
                        reloaded, out var afterStateReason);
                    Assert.AreEqual("", afterStateReason);
                    var stateDiff = WorkflowDocumentDiff.Compare(beforeState, afterState);
                    Assert.IsTrue(stateDiff.Compared && stateDiff.Changes.Count == 0,
                        "nested blackboard save/reload destructible-state diff: " + stateDiff.ToSummaryJson());
                    Assert.AreEqual(before, after,
                        "nested blackboard order/tree shape must fingerprint identically after reload");
                    AssertPreviewRefusesNoncanonicalState(reloaded);
                }
                finally { AssetDatabase.DeleteAsset(copyPath); }
            });
        }

        [Test]
        public void Preview_MalformedBlackboardInverse_AndGraphLevelResidue_AreRefusedFailClosed()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph, VariableSource);
                var output = graph.GetVariables().Single(v => v.Name == "out");
                var corrupt = CreateBlackboardGroup(graph, "corrupt", VariableParentGroup(output));
                var items = RequiredInstanceField(corrupt, "m_Items", "blackboard group")
                    .GetValue(corrupt) as System.Collections.IList;
                Assert.IsNotNull(items);
                items!.Add(output);
                AssertExportMatchesSourceExactly(graph, VariableSource);
                GraphMigrationBufferGuard.FingerprintDestructibleState(graph, out var inverseReason);
                StringAssert.Contains("parent-group inverse state is inconsistent", inverseReason,
                    "the malformed inverse tree itself must be a fail-closed fingerprint finding");
                AssertPreviewRefusesNoncanonicalState(graph, "cannot prove");
            });

            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var spawn = DefaultSpawnFlags(graph);
                InvokeGraphModelMethod(graph, "CreateStickyNote", 2,
                    new Rect(10f, 10f, 100f, 80f), spawn);
                AssertGraphLevelRefusalContains(graph, "sticky note");
            });
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var spawn = DefaultSpawnFlags(graph);
                InvokeGraphModelMethod(graph, "CreatePlacemat", 3,
                    new Rect(10f, 10f, 180f, 100f), new Hash128(), spawn);
                AssertGraphLevelRefusalContains(graph, "placemat");
            });
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var spawn = DefaultSpawnFlags(graph);
                InvokeGraphModelMethod(graph, "CreateGraphPortalDeclaration", 3,
                    "portal residue", new Hash128(), spawn);
                AssertGraphLevelRefusalContains(graph, "wire-portal declaration");
            });
        }

        [Test]
        public void PreviewWindowExactButtonHandlers_RealWindowCancelIsNeutralAndApplyAppliesOnce()
        {
            RequireGraphicsDevice("the migration preview editor window requires a graphics device");
            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                CloseMigrationPreviewWindows();
                var cancelSession = GraphMigrationService.CreatePreview(graph).Session!;
                GraphMigrationPreviewWindow.Open(cancelSession);
                var cancelWindow = Resources.FindObjectsOfTypeAll<GraphMigrationPreviewWindow>().Single();
                cancelWindow.CancelFromButton();
                Assert.IsFalse(EditorWindow.HasOpenInstances<GraphMigrationPreviewWindow>());
                Assert.AreEqual(1, graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version);
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));

                var applySession = GraphMigrationService.CreatePreview(graph).Session!;
                GraphMigrationPreviewWindow.Open(applySession);
                var applyWindow = Resources.FindObjectsOfTypeAll<GraphMigrationPreviewWindow>().Single();
                applyWindow.ApplyFromButton();
                Assert.IsFalse(EditorWindow.HasOpenInstances<GraphMigrationPreviewWindow>());
                Assert.AreEqual(2, graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op").version);
                Assert.IsFalse(string.IsNullOrEmpty(graph.pendingMigrationJson));
                Debug.Log("OPWEAVE-W5325-EVIDENCE preview-window-exact-handlers cancelNeutral=true applyInstalledOverlay=true");
            });
        }

        [Test]
        public void ValidationDiagnosticsRemainVisibleAndApplyAllowed_AndOrdinaryFlowsDoNotMigrate()
        {
            var prior = GraphToolkitRegistry.SnapshotSource;
            var required = MigrationSnapshot(requiredInput: true);
            GraphToolkitRegistry.SnapshotSource = () => required;
            try
            {
                GraphJsonConversionTests.WithGraph(graph =>
                {
                    WriteLinkedSource(graph, RequiredInputSource);
                    var session = GraphMigrationService.CreatePreview(graph).Session!;
                    Assert.IsTrue(session.Preview.CanApply, session.Preview.ApplyBlockedReason());
                    Assert.IsTrue(session.BufferCanApply, session.BufferBlockedReason());
                    Assert.IsNotEmpty(session.Preview.ValidationDiagnostics,
                        "this row requires ordinary validation diagnostics on the migrated document");
                    var rendered = WorkflowMigrationPreviewText.RenderDiagnostics(session.Preview.ValidationDiagnostics);
                    StringAssert.Contains("OW-", rendered);
                    Assert.AreEqual(GraphMigrationApplyStatus.Applied,
                        GraphMigrationService.Apply(session).Status,
                        "ordinary validation diagnostics must be visible without disabling explicit Apply");
                });
            }
            finally { if (prior is not null) GraphToolkitRegistry.SnapshotSource = prior; }

            GraphJsonConversionTests.WithGraph(graph =>
            {
                WriteLinkedSource(graph);
                var operation = graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == "op");
                GraphActions.Validate(graph);
                var saved = GraphJsonSync.Save(graph, null);
                Assert.AreEqual(GraphJsonSyncOutcome.Saved, saved.Outcome);
                Assert.AreEqual(1, operation.version,
                    "import, Validate and Save must not automatically migrate an operation");
                Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson));
                var savedText = File.ReadAllText(_jsonPath);
                var sourceModel = WorkflowSerializer.Read(Source);
                Assert.IsTrue(sourceModel.Ok);
                Assert.AreEqual(WorkflowSerializer.Write(sourceModel.Value!), savedText,
                    "Save may normalize formatting but must preserve the exact document content");
            });
        }

        private static object InvokeGraphModelMethod(
            OpWeaveGraph graph, string name, int parameterCount, params object?[] args)
        {
            var implementation = GraphImplementationObject(graph);
            var method = implementation.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameterCount);
            Assert.IsNotNull(method, "exact GTK graph model must expose " + name);
            var result = method!.Invoke(implementation, args);
            Assert.IsNotNull(result, name + " must create the requested test element");
            return result!;
        }

        private static object DefaultSpawnFlags(OpWeaveGraph graph)
        {
            var type = GraphImplementationObject(graph).GetType().Assembly
                .GetType("Unity.GraphToolkit.Editor.SpawnFlags");
            Assert.IsNotNull(type);
            return Activator.CreateInstance(type!)!;
        }


        private static object ReflectedMemberValue(object target, string name)
        {
            for (var type = target.GetType(); type is not null; type = type.BaseType)
            {
                var property = type.GetProperty(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (property is not null) return property.GetValue(target);
                var field = type.GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field is not null) return field.GetValue(target);
            }
            return null;
        }

        internal static bool WindowBackedUndoBound(
            OpWeaveGraph graph,
            EditorWindow window,
            out string detail)
        {
            object implementation = ReflectedMemberValue(graph, "m_Implementation");
            object graphTool = ReflectedMemberValue(window, "GraphTool");
            object toolState = graphTool is null ? null : ReflectedMemberValue(graphTool, "ToolState");
            object toolModel = toolState is null ? null : ReflectedMemberValue(toolState, "GraphModel");
            object graphView = ReflectedMemberValue(window, "GraphView");
            object viewGraphModel = graphView is null ? null : ReflectedMemberValue(graphView, "GraphModel");
            object undoState = graphTool is null ? null : ReflectedMemberValue(graphTool, "UndoState");
            var bound = ReferenceEquals(implementation, toolModel) &&
                graphView is not null &&
                ReferenceEquals(implementation, viewGraphModel) &&
                undoState is not null;
            detail = "window=" + window.GetType().FullName +
                " impl=" + (implementation?.GetType().FullName ?? "null") +
                " toolModelSame=" + ReferenceEquals(implementation, toolModel) +
                " viewNull=" + (graphView is null) +
                " viewModelSame=" + ReferenceEquals(implementation, viewGraphModel) +
                " undoState=" + (undoState is null ? "null" : undoState.GetType().FullName);
            return bound;
        }

        private static void AssertGraphLevelRefusalContains(OpWeaveGraph graph, string expected)
        {
            GraphMigrationBufferGuard.FingerprintDestructibleState(graph, out var unavailable);
            StringAssert.Contains(expected, unavailable);
            AssertExportMatchesSourceExactly(graph, Source);
            AssertPreviewRefusesNoncanonicalState(graph, "cannot prove");
        }

        private static object InvokeInstanceMethod(object target, string name, params object?[] args)
        {
            var method = target.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
            Assert.IsNotNull(method, target.GetType().FullName + " must expose " + name);
            return method!.Invoke(target, args)!;
        }

        private static object ModelProperty(object model, string name)
        {
            var property = model.GetType().GetProperty(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(property, model.GetType().FullName + " must expose " + name);
            return property!.GetValue(model)!;
        }

        private static string ModelTitle(object model) => (string)ModelProperty(model, "Title");

        private static bool GroupTreeContains(object root, string title)
        {
            if (ModelTitle(root) == title) return true;
            if (ModelProperty(root, "Items") is System.Collections.IEnumerable items)
            {
                foreach (var item in items)
                {
                    if (item is not null && item.GetType().GetProperty("Items") is not null &&
                        GroupTreeContains(item, title))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static string BitsText(uint bits) => "0x" + bits.ToString("x8");

        internal static void RequireGraphicsDevice(string reason)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Assert.Ignore(reason + "; run this row in the graphics-enabled exact-editor lane");
            }
        }

        internal static EditorWindow OpenGraphWindowForCurrentAsset(string path = TempPath)
        {
            var main = AssetDatabase.LoadMainAssetAtPath(path);
            Assert.IsNotNull(main, "the graph asset must exist before it can be opened");
            var before = Resources.FindObjectsOfTypeAll<EditorWindow>()
                .Where(w => w.GetType().Namespace is not null &&
                    w.GetType().Namespace.StartsWith("Unity.GraphToolkit", StringComparison.Ordinal))
                .ToList();
            AssetDatabase.OpenAsset(main!);
            var window = Resources.FindObjectsOfTypeAll<EditorWindow>()
                .Where(w => w.GetType().Namespace is not null &&
                    w.GetType().Namespace.StartsWith("Unity.GraphToolkit", StringComparison.Ordinal) &&
                    !before.Contains(w))
                .FirstOrDefault();
            Assert.IsNotNull(window, "opening the graph asset must create its GTK editor window");
            return window!;
        }

        private static void CloseMigrationPreviewWindows()
        {
            foreach (var window in Resources.FindObjectsOfTypeAll<GraphMigrationPreviewWindow>())
            {
                window.Close();
            }
        }

        private static void AssertPreviewRefusesNoncanonicalState(
            OpWeaveGraph graph,
            string expectedApplyMessage = "canonical imported representation")
        {
            var created = GraphMigrationService.CreatePreview(graph);
            Assert.IsNotNull(created.Session, created.Message);
            Assert.AreEqual(WorkflowMigrationPreviewStatus.Ready, created.Session!.Preview.Status);
            Assert.IsFalse(created.Session.BufferCanApply,
                "GUI-only/noncanonical state must not be accepted merely because semantic export ignores it");
            var result = GraphMigrationService.Apply(created.Session);
            Assert.AreEqual(GraphMigrationApplyStatus.Refused, result.Status);
            StringAssert.Contains(expectedApplyMessage, result.Message);
            Assert.IsTrue(string.IsNullOrEmpty(graph.pendingMigrationJson),
                "the refused Apply must not create a migration overlay");
        }
    }
}
#endif
