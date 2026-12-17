#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.1-07 coexistence regression: one .opweave.json is open in the
// document-native Legacy editor and linked into a Graph Toolkit graph at
// the same time. Both lanes share DocumentServices/JsonSaveCoordinator;
// an edit saved by one lane is an external change for the other until the
// human explicitly reloads or overwrites. Cancel must never overwrite or
// discard either side.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using OpWeave.LegacyEditor;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class LegacyGtkCoexistenceTests
    {
        private const string AssetFolder = "Assets/LegacyGtkInteropTests";
        private const string GraphPath = AssetFolder + "/coexistence.opweavegraph";

        private string _projectRoot = null!;
        private string _jsonDir = null!;
        private string _jsonPath = null!;
        private RegistrySnapshot? _snapshot;
        private Func<RegistrySnapshot?>? _previousGtkSnapshotSource;
        private Func<RegistrySnapshot?>? _previousLegacySnapshotSource;
        private readonly List<LegacyWorkflowWindow> _windows =
            new List<LegacyWorkflowWindow>();

        [SetUp]
        public void SetUp()
        {
            _projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            _jsonDir = Path.Combine(_projectRoot, "Temp", "OpWeaveLegacyGtkInteropTests");
            Directory.CreateDirectory(_jsonDir);
            _jsonPath = Path.Combine(_jsonDir, "coexistence.opweave.json");
            _snapshot = BuildSnapshot();
            _previousGtkSnapshotSource = GraphToolkitRegistry.SnapshotSource;
            _previousLegacySnapshotSource = LegacyJsonSync.RegistrySnapshotSource;
            var snapshot = _snapshot;
            GraphToolkitRegistry.SnapshotSource = () => snapshot;
            LegacyJsonSync.RegistrySnapshotSource = () => snapshot;
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            GraphJsonSync.ClearSyncTestState();
            LegacyEditorCommands.WindowPresenter = _ => { };
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var window in _windows)
            {
                if (window != null)
                {
                    UnityEngine.Object.DestroyImmediate(window);
                }
            }
            _windows.Clear();
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            GraphJsonSync.ClearSyncTestState();
            GraphToolkitRegistry.SnapshotSource = _previousGtkSnapshotSource;
            LegacyJsonSync.RegistrySnapshotSource = _previousLegacySnapshotSource;
            if (AssetDatabase.LoadMainAssetAtPath(GraphPath) is not null)
            {
                AssetDatabase.DeleteAsset(GraphPath);
            }
            if (AssetDatabase.IsValidFolder(AssetFolder))
            {
                AssetDatabase.DeleteAsset(AssetFolder);
            }
            if (Directory.Exists(_jsonDir))
            {
                Directory.Delete(_jsonDir, true);
            }
        }

        [Test]
        public void SameLinkedJson_BothLanesOpen_CancelPreservesBothSides_ReloadIsExplicit()
        {
            File.WriteAllText(_jsonPath, Fixture("Original"));
            var window = OpenLegacyWindow(_jsonPath);
            var graph = CreateGraph();
            var initial = ReadDocument(Fixture("Original"));
            GraphJsonSync.MarkSynced(
                graph, _jsonPath, initial,
                Sha256Hex(File.ReadAllBytes(_jsonPath)));

            var legacyEdit = ReadDocument(Fixture("LegacyEdit"));
            window.RebuildFromDocument(legacyEdit);
            var saved = window.SaveDocument();
            Assert.IsNotNull(saved, "the Legacy lane save returns a result");
            Assert.AreEqual(DocumentSyncOutcome.Saved, saved!.Outcome,
                "the first in-sync Legacy edit saves cleanly");
            StringAssert.Contains("LegacyEdit", File.ReadAllText(_jsonPath));

            Assert.IsTrue(GraphJsonConverter.Import(graph, Fixture("GtkEdit")).Ok,
                "the GTK lane can hold its own unsaved edit");
            var automatic = GraphJsonSync.Save(graph, null);
            Assert.AreEqual(GraphJsonSyncOutcome.Refused, automatic.Outcome,
                "the Legacy save is an external change for the stale GTK baseline");
            Assert.IsFalse(automatic.PromptShown);
            StringAssert.Contains("LegacyEdit", File.ReadAllText(_jsonPath),
                "the refused GTK save never overwrites the Legacy write");
            Assert.AreEqual("GtkEdit", ExportedName(graph),
                "the refused GTK save never discards the GTK lane's unsaved edit");

            var cancelled = GraphJsonSync.Save(graph, _ => DocumentSyncChoice.Cancel);
            Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, cancelled.Outcome);
            StringAssert.Contains("LegacyEdit", File.ReadAllText(_jsonPath),
                "Cancel leaves the shared JSON untouched");
            Assert.AreEqual("GtkEdit", ExportedName(graph),
                "Cancel leaves the GTK lane's unsaved edit intact");
            Assert.AreEqual("LegacyEdit", window.Document!.Nodes
                .Single(n => n.Id == "alpha").Parameters["name"].ToToken().ToObject<string>(),
                "the Legacy window remains bound to its own document state");

            var reloaded = GraphJsonSync.Save(graph, _ => DocumentSyncChoice.ReloadJson);
            Assert.AreEqual(GraphJsonSyncOutcome.Reloaded, reloaded.Outcome,
                "only the explicit Reload choice may discard the GTK edit");
            Assert.AreEqual("LegacyEdit", ExportedName(graph),
                "Reload adopts the JSON written by the Legacy lane");
        }

        [Test]
        public void SameLinkedJson_GtkOverwrite_IsExternalChangeForLegacyUntilChoice()
        {
            File.WriteAllText(_jsonPath, Fixture("Original"));
            var window = OpenLegacyWindow(_jsonPath);
            var graph = CreateGraph();
            var initial = ReadDocument(Fixture("Original"));
            GraphJsonSync.MarkSynced(
                graph, _jsonPath, initial,
                Sha256Hex(File.ReadAllBytes(_jsonPath)));

            Assert.IsTrue(GraphJsonConverter.Import(graph, Fixture("GtkOverwrite")).Ok);
            var overwritten = GraphJsonSync.Save(graph, _ => DocumentSyncChoice.OverwriteJson);
            Assert.IsTrue(
                overwritten.Outcome is GraphJsonSyncOutcome.Saved or GraphJsonSyncOutcome.Overwritten,
                "the GTK lane writes its in-sync edit: " + overwritten.Outcome);
            StringAssert.Contains("GtkOverwrite", File.ReadAllText(_jsonPath));

            var legacyEdit = ReadDocument(Fixture("LegacyUnsaved"));
            window.RebuildFromDocument(legacyEdit);
            LegacyJsonSync.ConflictChoiceProvider = _ => DocumentSyncChoice.Cancel;
            window.PerformOpenCheck();
            var cancelled = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Cancelled, cancelled!.Outcome,
                "the GTK overwrite is a conflict for the Legacy lane");
            StringAssert.Contains("GtkOverwrite", File.ReadAllText(_jsonPath),
                "Legacy Cancel never rewrites the GTK save");
            Assert.AreEqual("LegacyUnsaved", window.Document!.Nodes
                .Single(n => n.Id == "alpha").Parameters["name"].ToToken().ToObject<string>(),
                "Legacy Cancel preserves the Legacy lane's unsaved edit");

            LegacyJsonSync.ConflictChoiceProvider = _ => DocumentSyncChoice.ReloadJson;
            var reloaded = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Reloaded, reloaded!.Outcome,
                "the explicit Legacy save may choose Reload after seeing the conflict");
            Assert.AreEqual("GtkOverwrite", window.Document!.Nodes
                .Single(n => n.Id == "alpha").Parameters["name"].ToToken().ToObject<string>(),
                "explicit Reload adopts the GTK-written JSON");
        }

        private LegacyWorkflowWindow OpenLegacyWindow(string fullPath)
        {
            var stored = LegacyEditorCommands.ToStoredPath(fullPath);
            var window = LegacyEditorCommands.OpenForPath(stored, null);
            Assert.IsNotNull(window, "the linked JSON opens in the Legacy editor");
            _windows.Add(window!);
            window!.PerformOpenCheck();
            return window;
        }

        private static OpWeaveGraph CreateGraph()
        {
            if (!AssetDatabase.IsValidFolder(AssetFolder))
            {
                AssetDatabase.CreateFolder("Assets", "LegacyGtkInteropTests");
            }
            if (AssetDatabase.LoadMainAssetAtPath(GraphPath) is not null)
            {
                AssetDatabase.DeleteAsset(GraphPath);
            }
            var graph = GraphDatabase.CreateGraph<OpWeaveGraph>(GraphPath);
            Assert.IsNotNull(graph, "GraphDatabase.CreateGraph must return a graph");
            return graph!;
        }

        private static string ExportedName(OpWeaveGraph graph)
        {
            var disk = ReadDocument(File.ReadAllText(graph.jsonPath));
            var exported = GraphJsonConverter.Export(graph, disk);
            Assert.IsTrue(exported.Ok, "the graph must export: " +
                string.Join(";", exported.Diagnostics.Select(d => d.Code)));
            return exported.Value!.Nodes.Single(n => n.Id == "alpha")
                .Parameters["name"].ToToken().ToObject<string>()!;
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
        }

        private static WorkflowDocument ReadDocument(string json)
        {
            var read = WorkflowSerializer.Read(json);
            Assert.IsTrue(read.Ok, "the fixture document must parse");
            return read.Value!;
        }

        private static string Fixture(string name) => @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.legacygtk.coexistence"",
  ""title"": ""Legacy/GTK coexistence"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""alpha"", ""operation"": ""test.conv.alpha"", ""version"": 1,
      ""parameters"": { ""name"": """ + name + @""" } }
  ],
  ""controlEdges"": [
    { ""from"": ""start"", ""to"": ""alpha"" }
  ],
  ""x-owner"": { ""reviewed"": true }
}";

        private static RegistrySnapshot BuildSnapshot()
        {
            var descriptors = new[]
            {
                Op.Define("core.start", 1)
                    .Summary("Start fixture.")
                    .Build(),
                Op.Define("test.conv.alpha", 1)
                    .Summary("Coexistence fixture.")
                    .Input("name", "core.String", required: false)
                    .Output("result", "core.String")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build(),
            };
            var operations = descriptors
                .Select((d, i) => new RegisteredOperation(
                    d, OperationOrigin.Custom, "OpWeave.GraphToolkit.Tests",
                    null, new string((char)('a' + i), 64), new string((char)('A' + i), 64))
                {
                    Implementation = new NoopOperation(d),
                })
                .ToArray();
            var types = TypeRegistryBuilder.Build(new[]
            {
                new TypeProviderCandidate(
                    CoreTypeProvider.ProviderId, new CoreTypeProvider(), OperationOrigin.Standard),
            }).Registry;
            return new RegistrySnapshot(
                "reg_01J00000000000000000000000", new string('f', 64), operations, types,
                Array.Empty<RegistryChange>(), Array.Empty<TypeRegistryFailure>());
        }

        private sealed class NoopOperation : IOperation
        {
            internal NoopOperation(OperationDescriptor descriptor) => Descriptor = descriptor;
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
    }
}
#endif
