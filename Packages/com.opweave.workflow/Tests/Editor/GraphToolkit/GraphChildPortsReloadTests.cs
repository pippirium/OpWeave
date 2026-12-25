#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-28 [Edit] test (SPEC §D9 item 13, §H7, AT-F09): a real domain reload
// with a saved graph, an unsaved one and one saved before the port names were
// stored. The toolkit loads all of them again before the Registry exists, and
// what a port held then has to survive. The Operations are the standard ones,
// because those of a fixture are gone after the reload. The phases follow
// RunnerHostDomainReloadTests: a marker script, RecompileScripts and a sentinel
// that dies with the domain.
using System;
using System.Collections;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Registry;
using OpWeave.GraphToolkit;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class GraphChildPortsReloadTests
    {
        private const string Folder = "Assets/GraphChildPortsReloadTests";
        private const string SavedPath = Folder + "/Saved." + OpWeaveGraph.AssetExtension;
        private const string UnsavedPath = Folder + "/Unsaved." + OpWeaveGraph.AssetExtension;
        private static readonly string OlderPath =
            OlderGraphAsset.PathOf(nameof(GraphChildPortsReloadTests));
        private const string Marker = "Assets/Editor/GraphChildPortsReload";
        private const string Armed = "OpWeave.GraphChildPortsReload.Armed";

        private static object? s_domain;

        [OneTimeSetUp]
        public void OneTimeSetUp() => EditorDrain.RequireReloadProbe();

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            Clean();
            // The runner resumes this enumerator at its yield, without its locals,
            // when the drain crossed a reload (RegistrationDiagnosticsTests).
            IEnumerator? drain = null;
            for (;;)
            {
                drain ??= EditorDrain.Run(nameof(GraphChildPortsReloadTests) + "." + nameof(SetUp));
                if (!drain.MoveNext())
                {
                    break;
                }
                yield return drain.Current;
            }
        }

        // Deleting the marker script queues a compile. Left alone it stays queued
        // for the rest of the run, and no open check runs while Unity compiles.
        [UnityTearDown]
        public IEnumerator TearDown()
        {
            Clean();
            IEnumerator? drain = null;
            for (;;)
            {
                drain ??= EditorDrain.Run(nameof(GraphChildPortsReloadTests) + "." + nameof(TearDown));
                if (!drain.MoveNext())
                {
                    break;
                }
                yield return drain.Current;
            }
        }

        private static void Clean()
        {
            SessionState.EraseString(Armed);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.DeleteAsset(Marker);
            OlderGraphAsset.Delete();
        }

        [UnityTest]
        [Timeout(300000)]
        public IEnumerator ADomainReload_KeepsASavedAnUnsavedAndAnOlderGraph()
        {
            // The loop is in the test itself: the test runner resumes only this
            // enumerator after the reload, and a resumed one can start behind the
            // first yield (T-W2.4-06). So it arms the reload until it did so itself.
            for (var leg = 0; leg < 3; leg++)
            {
                if (SessionState.GetString(Armed, "").Length == 0)
                {
                    for (var ready = Registry(); ready.MoveNext();)
                    {
                        yield return ready.Current;
                    }
                    BeforeTheReload(withWindow: false);
                }
                yield return new RecompileScripts();
                var guard = 0;
                while (s_domain is not null && guard++ < 10000)
                {
                    yield return null;
                }
                Assert.IsNull(s_domain, "the marker script did not reload the domain");
                if (SessionState.GetString(Armed, "").Length != 0)
                {
                    break;
                }
            }
            for (var after = AfterTheReload(withWindow: false); after.MoveNext();)
            {
                yield return after.Current;
            }
        }

        [UnityTest]
        [Timeout(300000)]
        public IEnumerator Window_ADomainReload_KeepsAnOpenGraph()
        {
            GraphMigrationTests.RequireGraphicsDevice("a graph window has to survive the reload");
            for (var leg = 0; leg < 3; leg++)
            {
                if (SessionState.GetString(Armed, "").Length == 0)
                {
                    for (var ready = Registry(); ready.MoveNext();)
                    {
                        yield return ready.Current;
                    }
                    BeforeTheReload(withWindow: true);
                }
                yield return new RecompileScripts();
                var guard = 0;
                while (s_domain is not null && guard++ < 10000)
                {
                    yield return null;
                }
                Assert.IsNull(s_domain, "the marker script did not reload the domain");
                if (SessionState.GetString(Armed, "").Length != 0)
                {
                    break;
                }
            }
            for (var after = AfterTheReload(withWindow: true); after.MoveNext();)
            {
                yield return after.Current;
            }
        }

        private static IEnumerator AfterTheReload(bool withWindow)
        {
            // Nobody asks for a refresh here: the first snapshot is the trigger.
            for (var ready = Registry(); ready.MoveNext();)
            {
                yield return ready.Current;
            }
            for (var frame = 0; frame < 10; frame++)
            {
                yield return null;
            }

            foreach (var path in new[] { SavedPath, UnsavedPath, OlderPath })
            {
                var graph = GraphDatabase.LoadGraph<OpWeaveGraph>(path)!;
                Assert.That(
                    GraphChildPortsTests.Facts(GraphChildPortsTests.Exported(graph)),
                    Is.EqualTo(GraphChildPortsTests.Facts(OlderGraphAsset.Parent)), path);
                OlderGraphAsset.AssertChildPorts(graph);
                Assert.IsTrue(
                    GraphChildPortsTests.Node(graph, "find").GetInputPortByName("name")
                        .TryGetValue<OwValue>(out var name), path);
                Assert.AreEqual("\"Root\"", name!.json, path);
            }
            if (!withWindow)
            {
                yield break;
            }
            var window = Resources.FindObjectsOfTypeAll<EditorWindow>().Single(w =>
                w.GetType().Namespace?.StartsWith("Unity.GraphToolkit", StringComparison.Ordinal) ?? false);
            for (var wait = GraphChildPortsTests.Until(() =>
                GraphChildPortsTests.Drawn(window, "made")); wait.MoveNext();)
            {
                yield return wait.Current;
            }
            Assert.IsTrue(GraphChildPortsTests.Drawn(window, "made"));
            window.Close();
        }

        private static IEnumerator Registry()
        {
            var guard = 0;
            while (RegistryPublication.Shared.Snapshot is null && guard++ < 5000)
            {
                yield return null;
            }
            Assert.IsNotNull(
                RegistryPublication.Shared.Snapshot?.Find("core.subworkflow", 1),
                "the standard Operations are not registered");
        }

        private static void BeforeTheReload(bool withWindow)
        {
            var older = new OlderGraphAsset(nameof(GraphChildPortsReloadTests));
            Assert.IsNotNull(older.Load());
            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
            foreach (var path in new[] { SavedPath, UnsavedPath })
            {
                var graph = GraphDatabase.CreateGraph<OpWeaveGraph>(path)!;
                Assert.IsTrue(GraphJsonConverter.Import(graph, OlderGraphAsset.Parent.ToString()).Ok);
                if (path == SavedPath)
                {
                    GraphDatabase.SaveGraph(graph);
                }
            }
            if (withWindow)
            {
                GraphMigrationTests.OpenGraphWindowForCurrentAsset(SavedPath);
            }

            Directory.CreateDirectory(Marker);
            File.WriteAllText(
                Marker + "/ReloadMarker.cs",
                "internal static class GraphChildPortsReloadMarker { internal const string Value = \"" +
                Guid.NewGuid().ToString("N") + "\"; }\n");
            AssetDatabase.Refresh();
            s_domain = new object();
            SessionState.SetString(Armed, "yes");
        }
    }
}
#endif
