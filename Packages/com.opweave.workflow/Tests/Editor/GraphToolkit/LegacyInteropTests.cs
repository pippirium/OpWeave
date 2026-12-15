#nullable enable

// T-W5.1-06 [Edit] tests on exact Unity 6000.5: legacy-saved corpus JSON is
// imported through the real Graph Toolkit conversion machinery, exported again
// through the same production converter, and compared in SPEC §A4 canonical
// form. The assembly is constrained to UNITY_6000_5_OR_NEWER because the
// production Graph Toolkit assembly is absent on 6000.0.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using OpWeave.UnityAdapter;
using Unity.GraphToolkit.Editor;
using UnityEditor;

namespace OpWeave.LegacyInterop.Tests
{
    [TestFixture]
    internal sealed class LegacyInteropTests
    {
        private const string TempDir = "Assets/LegacyInteropTests";
        private const string TempPath = TempDir + "/legacy-interop." + OpWeaveGraph.AssetExtension;

        private static readonly string[] Cases =
        {
            "start-only.opweave.json",
            "control-data-parameters.opweave.json",
            "workflow-io.opweave.json",
            "presence-null-empty.opweave.json",
            "layout-notes-extensions.opweave.json",
        };

        private Func<RegistrySnapshot?>? _previousSource;

        [SetUp]
        public void SetUp()
        {
            _previousSource = GraphToolkitRegistry.SnapshotSource;
            var snapshot = BuildSnapshot();
            GraphToolkitRegistry.SnapshotSource = () => snapshot;
        }

        [TearDown]
        public void TearDown()
        {
            if (_previousSource is not null)
            {
                GraphToolkitRegistry.SnapshotSource = _previousSource;
                _previousSource = null;
            }
            if (AssetDatabase.LoadMainAssetAtPath(TempPath) is not null)
            {
                AssetDatabase.DeleteAsset(TempPath);
            }
            if (AssetDatabase.IsValidFolder(TempDir))
            {
                AssetDatabase.DeleteAsset(TempDir);
            }
        }

        [TestCaseSource(nameof(Cases))]
        public void LegacySavedCorpus_ImportsInGraphToolkit_CanonicalRoundTripMatches(string fileName)
        {
            var path = CorpusPath(fileName);
            var json = File.ReadAllText(path);
            var baseline = WorkflowSerializer.Read(json);
            Assert.IsTrue(baseline.Ok,
                fileName + " must parse: " + string.Join(";", baseline.Diagnostics.Select(d => d.Code)));

            WithGraph(graph =>
            {
                var imported = GraphJsonConverter.Import(graph, json);
                Assert.IsTrue(imported.Ok,
                    "GTK import failed for " + fileName + ": " +
                    string.Join(";", imported.Diagnostics.Select(d => d.Code + ":" + d.Message)));
                var exported = GraphJsonConverter.Export(graph, baseline.Value!);
                Assert.IsTrue(exported.Ok,
                    "GTK export failed for " + fileName + ": " +
                    string.Join(";", exported.Diagnostics.Select(d => d.Code + ":" + d.Message)));
                Assert.AreEqual(
                    baseline.Value!.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "legacy JSON → GTK graph → JSON must preserve the §A4 canonical form");
            });
        }

        [Test]
        public void LegacySavedCorpus_CarriedContent_HasNoSilentLoss()
        {
            var path = CorpusPath("layout-notes-extensions.opweave.json");
            var json = File.ReadAllText(path);
            var baseline = WorkflowSerializer.Read(json).Value!;
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, json).Ok);
                var exported = GraphJsonConverter.Export(graph, baseline);
                Assert.IsTrue(exported.Ok);
                Assert.IsFalse(exported.Diagnostics.Any(d => d.Code == "OW-UNITY-002"),
                    "the import must not silently drop carried non-owned content");
                foreach (var pair in baseline.Extensions)
                {
                    Assert.IsTrue(exported.Value!.Extensions.TryGetValue(pair.Key, out var actual),
                        "x-* key was lost: " + pair.Key);
                    Assert.AreEqual(pair.Value.CanonicalText, actual!.CanonicalText,
                        "x-* value differs: " + pair.Key);
                }
                Assert.AreEqual(
                    baseline.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText);
            });
        }

        [Test]
        public void LegacySavedCorpus_CanOpenThroughRealGtkOpenPath()
        {
            // This automated evidence proves the production graph asset/database
            // load path, including a fresh disk-only importer instance. Literal
            // interactive GUI opening remains part of the graphics-enabled
            // exact-editor evidence boundary documented in the parity record and
            // completion report; it is not fabricated here.
            var json = File.ReadAllText(CorpusPath("workflow-io.opweave.json"));
            var baseline = WorkflowSerializer.Read(json);
            Assert.IsTrue(baseline.Ok,
                "the open-path corpus file must parse: " +
                string.Join(";", baseline.Diagnostics.Select(d => d.Code)));
            WithGraph(graph =>
            {
                var imported = GraphJsonConverter.Import(graph, json);
                Assert.IsTrue(imported.Ok);
                GraphDatabase.SaveGraph(graph);
                AssetDatabase.SaveAssets();
                var main = AssetDatabase.LoadMainAssetAtPath(TempPath);
                Assert.IsNotNull(main, "the .opweavegraph asset must exist");
                var loaded = GraphDatabase.LoadGraph<OpWeaveGraph>(TempPath);
                Assert.IsNotNull(loaded,
                    "the production Graph Toolkit database must load the imported graph");
                var fresh = GraphDatabase.LoadGraphForImporter<OpWeaveGraph>(TempPath);
                Assert.IsNotNull(fresh,
                    "the importer database path must read a fresh serialized instance from disk");
                Assert.AreNotSame(graph, fresh,
                    "the fresh serialized reload must not be the live in-memory instance");
                var exported = GraphJsonConverter.Export(fresh!, baseline.Value!);
                Assert.IsTrue(exported.Ok,
                    "the fresh serialized reload must export through the production converter: " +
                    string.Join(";", exported.Diagnostics.Select(d => d.Code + ":" + d.Message)));
                Assert.AreEqual(
                    baseline.Value!.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "the fresh serialized reload must preserve the §A4 canonical form");
            });
        }

        private static void WithGraph(Action<OpWeaveGraph> body)
        {
            var folderCreated = false;
            try
            {
                if (!AssetDatabase.IsValidFolder(TempDir))
                {
                    AssetDatabase.CreateFolder("Assets", "LegacyInteropTests");
                    folderCreated = true;
                }
                if (AssetDatabase.LoadMainAssetAtPath(TempPath) is not null)
                {
                    AssetDatabase.DeleteAsset(TempPath);
                }
                var graph = GraphDatabase.CreateGraph<OpWeaveGraph>(TempPath);
                Assert.IsNotNull(graph, "GraphDatabase.CreateGraph must return a graph");
                body(graph!);
            }
            finally
            {
                if (AssetDatabase.LoadMainAssetAtPath(TempPath) is not null)
                {
                    AssetDatabase.DeleteAsset(TempPath);
                }
                if (folderCreated && AssetDatabase.IsValidFolder(TempDir))
                {
                    AssetDatabase.DeleteAsset(TempDir);
                }
            }
        }

        private static string CorpusPath(string fileName)
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(
                typeof(OpWeaveGraph).Assembly);
            Assert.IsNotNull(info, "the com.opweave.workflow package must resolve");
            return Path.Combine(
                info!.resolvedPath, "Tests", "Editor", "LegacyInterop", "Corpus",
                "legacy-saved", fileName);
        }

        private static RegistrySnapshot BuildSnapshot()
        {
            var descriptors = new[]
            {
                Op.Define("test.interop.alpha", 1)
                    .Summary("Interop fixture alpha.")
                    .Input("target", "unity.SceneRef", required: false)
                    .Input("name", "core.String", required: false)
                    .Input("config", "core.Json", required: false)
                    .Input("opt", "core.Json", required: false)
                    .Output("result", "unity.GameObjectRef")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build(),
                Op.Define("test.interop.beta", 1)
                    .Summary("Interop fixture beta.")
                    .Input("source", "unity.GameObjectRef", required: false)
                    .Input("count", "core.String", required: false)
                    .Input("items", "core.List<core.String>", required: false)
                    .Output("done", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build(),
            };
            var operations = descriptors
                .Select((d, i) => new RegisteredOperation(
                    d,
                    OperationOrigin.Custom,
                    "OpWeave.GraphToolkit.Tests",
                    null,
                    new string((char)('a' + i), 64),
                    new string((char)('A' + i), 64)))
                .ToArray();
            return new RegistrySnapshot(
                "reg_01J00000000000000000000000",
                new string('f', 64),
                operations,
                TypeRegistryBuilder.Build(
                    new[]
                    {
                        new TypeProviderCandidate(
                            CoreTypeProvider.ProviderId,
                            new CoreTypeProvider(),
                            OperationOrigin.Standard),
                        new TypeProviderCandidate(
                            UnityTypeProvider.ProviderId,
                            new UnityTypeProvider(),
                            OperationOrigin.Standard),
                    },
                    new UnityClassRelationProvider()).Registry,
                Array.Empty<RegistryChange>(),
                Array.Empty<TypeRegistryFailure>());
        }
    }
}
