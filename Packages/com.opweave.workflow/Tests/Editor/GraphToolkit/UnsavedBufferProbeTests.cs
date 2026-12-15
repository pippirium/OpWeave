#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-23 probe (Graph Toolkit lane EditMode rows): the in-session
// half of the PERSIST-03 unsaved-buffer measurements (SPEC §H7 item 3,
// §0.6 SG-17; coverage W5.3-R03/W5.3-R05). Each test measures one fact
// the evidence document quotes — which entry points move an unsaved
// graph edit to disk and which do not, what the toolkit's own dirty
// flag does, and what OpWeave's existing unsynced-edit signal actually
// tracks. The restart/crash/domain-reload rows the -executeMethod
// scenarios (UnsavedBufferProbeEntry) produce live in
// UnsavedBufferProcessProbeTests. Test-only; the fixture graph lives in
// Assets/OpWeaveUbGtkProbe and is removed after each test.
using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>The GTK-lane in-session measurements: the unsaved graph
    /// buffer vs the .opweavegraph asset, per public save entry
    /// point.</summary>
    internal sealed class UnsavedBufferProbeTests
    {
        private Func<RegistrySnapshot?>? _previousSource;

        [SetUp]
        public void SetUp()
        {
            _previousSource = GraphToolkitRegistry.SnapshotSource;
            Ubg.InstallSnapshot();
            GraphJsonSync.ClearSyncTestState();
            Ubg.CleanupTempAssets();
            SessionState.EraseString(UbSessionKey);
        }

        [TearDown]
        public void TearDown()
        {
            GraphJsonSync.ClearSyncTestState();
            Ubg.CleanupTempAssets();
            SessionState.EraseString(UbSessionKey);
            GraphToolkitRegistry.SnapshotSource = _previousSource!;
            _previousSource = null;
        }

        private const string UbSessionKey = "OpWeave.UbProbe.SessionBuffer";

        private static void Record(UbVerdict verdict)
        {
            Debug.Log(verdict.ToString());
            Assert.AreNotEqual("error", verdict.Verdict, verdict.Detail);
        }

        // The core fact the buffer-recovery gap rests on: an imported
        // edit changes only the live graph — the persisted asset keeps
        // the pre-edit bytes until a save entry point runs.
        [Test]
        public void UBG_Edit_WithoutSave_LeavesAssetUnchanged()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            GraphDatabase.SaveGraph(graph);
            var before = File.ReadAllBytes(Ubg.AssetPath);

            Ubg.Import(graph, Ubg.FixtureV2);

            var after = File.ReadAllBytes(Ubg.AssetPath);
            Record(new UbVerdict(
                "edit-no-save", "recorded",
                "import mutated the live graph; .opweavegraph bytes " +
                (before.SequenceEqual(after)
                    ? "unchanged"
                    : "CHANGED (unexpected!)") +
                " len=" + before.Length + "->" + after.Length));
            CollectionAssert.AreEqual(before, after,
                "an in-memory import must not rewrite the asset");
        }

        // The toolkit save entry point moves the buffer to disk: after
        // SaveGraph the persisted file carries the edit — proved through
        // the importer's fresh, disk-only instance.
        [Test]
        public void UBG_SaveGraph_PersistsEdit()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            GraphDatabase.SaveGraph(graph);
            var before = File.ReadAllBytes(Ubg.AssetPath);
            Ubg.Import(graph, Ubg.FixtureV2);

            GraphDatabase.SaveGraph(graph);

            var after = File.ReadAllBytes(Ubg.AssetPath);
            var persisted = Ubg.LoadPersisted();
            var edited = Ubg.ExportHash(persisted,
                System.Text.Encoding.UTF8.GetBytes(Ubg.FixtureV2));
            var live = Ubg.ExportHash(graph,
                System.Text.Encoding.UTF8.GetBytes(Ubg.FixtureV2));
            Record(new UbVerdict(
                "savegraph-persists", "recorded",
                "SaveGraph moved the edit to the asset: bytesChanged=" +
                !before.SequenceEqual(after) +
                " persistedHash==liveHash " + (edited == live)));
            Assert.IsFalse(before.SequenceEqual(after),
                "SaveGraph must write the edited graph");
            Assert.AreEqual(live, edited,
                "the persisted instance must carry the edit");
        }

        // The save is dirty-gated: with no model mutation since the last
        // persist, SaveGraph does not rewrite the file (the same gate
        // GraphDirtyMark exists to defeat for baseline-only moves).
        [Test]
        public void UBG_SaveGraph_CleanGraph_WritesNothing()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            GraphDatabase.SaveGraph(graph);
            var before = File.ReadAllBytes(Ubg.AssetPath);
            var stamp = File.GetLastWriteTimeUtc(Ubg.AssetPath);

            GraphDatabase.SaveGraph(graph);

            var after = File.ReadAllBytes(Ubg.AssetPath);
            var rewrote = !before.SequenceEqual(after) ||
                File.GetLastWriteTimeUtc(Ubg.AssetPath) != stamp;
            Record(new UbVerdict(
                "savegraph-clean-noop", "recorded",
                "SaveGraph on a model-clean graph " +
                (rewrote ? "REWROTE" : "left the file untouched") +
                " — the toolkit dirty flag gates the write"));
            Assert.IsFalse(rewrote,
                "a clean graph's SaveGraph must be a no-op");
        }

        // The two readers disagree exactly by the buffer: LoadGraph
        // returns the live instance (unsaved edits visible),
        // LoadGraphForImporter returns a fresh disk-only instance.
        [Test]
        public void UBG_LoadGraph_IsLive_Importer_IsDiskOnly()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            GraphDatabase.SaveGraph(graph);
            Ubg.Import(graph, Ubg.FixtureV2);

            var again = GraphDatabase.LoadGraph<OpWeaveGraph>(Ubg.AssetPath);
            var disk = Ubg.LoadPersisted();
            var doc = System.Text.Encoding.UTF8.GetBytes(Ubg.FixtureV2);
            var liveHash = Ubg.ExportHash(graph, doc);
            var againHash = Ubg.ExportHash(again!, doc);
            var diskHash = Ubg.ExportHash(disk, doc);
            var v1Hash = Ubg.ExportHash(disk,
                System.Text.Encoding.UTF8.GetBytes(Ubg.FixtureV1));

            Record(new UbVerdict(
                "load-live-vs-disk", "recorded",
                "LoadGraph live instance (same object=" +
                ReferenceEquals(graph, again) + ", hash=" +
                (liveHash == againHash ? "matches buffer" : "DIFFERS") +
                "); importer instance projects " +
                (diskHash == v1Hash ? "the pre-edit V1" : "the edited V2") +
                " — the unsaved buffer lives only in the live instance"));
            // Object identity is not asserted: a Graph is a managed
            // wrapper (not a UnityEngine.Object), so a second LoadGraph
            // may wrap the same GraphObject in a new instance — the
            // buffer visibility (hash equality) is what matters.
            Assert.AreEqual(liveHash, againHash,
                "a second LoadGraph must see the unsaved buffer");
            Assert.AreNotEqual(diskHash, liveHash,
                "the disk-only instance must not see the buffer");
        }

        // The Unity save pipeline (the path Ctrl+S and a clean quit
        // reach): AssetDatabase.SaveAssets on a dirty model — the
        // measured answer to "does Unity's own save persist a GTK
        // buffer?".
        [Test]
        public void UBG_SaveAssets_OnUnsavedEdit()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            GraphDatabase.SaveGraph(graph);
            var before = File.ReadAllBytes(Ubg.AssetPath);
            Ubg.Import(graph, Ubg.FixtureV2);

            // Protocol proof the scenario ran: the edit must exist as a
            // live-only buffer before SaveAssets — the disk instance
            // still projects the pre-edit document. Which side
            // SaveAssets lands on is the measurement, never asserted.
            var doc = System.Text.Encoding.UTF8.GetBytes(Ubg.FixtureV2);
            var liveHash = Ubg.ExportHash(graph, doc);
            var preSaveHash = Ubg.ExportHash(Ubg.LoadPersisted(), doc);
            Assert.AreNotEqual(liveHash, preSaveHash,
                "the unsaved edit must be live-only before SaveAssets");

            AssetDatabase.SaveAssets();

            var after = File.ReadAllBytes(Ubg.AssetPath);
            var changed = !before.SequenceEqual(after);
            var persistedHash = Ubg.ExportHash(Ubg.LoadPersisted(), doc);
            Record(new UbVerdict(
                "saveassets-persist", "recorded",
                "AssetDatabase.SaveAssets " +
                (changed ? "rewrote" : "did NOT rewrite") +
                " the .opweavegraph; persisted carries the buffer: " +
                (persistedHash == liveHash)));
        }

        // The existing OpWeave signal: UnsyncedExportHash compares the
        // live export against the linked JSON — it tracks graph-vs-JSON
        // staleness, and (measured) also fires for an asset-persisted but
        // never-published edit. It does NOT track graph-vs-asset.
        [Test]
        public void UBG_UnsyncedSignal_TracksJsonNotAsset()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            var saved = GraphJsonSync.Save(
                graph, GraphJsonSyncDialog.ShowConflictPrompt);
            Assert.AreEqual(DocumentSaveStatus.Saved, saved.SaveStatus,
                "the first-link save must succeed: " + saved.Outcome);
            Assert.IsNull(GraphJsonSync.UnsyncedExportHash(graph),
                "a just-synced graph must show no unsynced signal");

            Ubg.Import(graph, Ubg.FixtureV2);
            var unsavedSignal = GraphJsonSync.UnsyncedExportHash(graph);

            GraphDatabase.SaveGraph(graph);
            var savedSignal = GraphJsonSync.UnsyncedExportHash(graph);

            Record(new UbVerdict(
                "unsynced-signal", "recorded",
                "UnsyncedExportHash after unsaved edit=" +
                (unsavedSignal is null ? "null" : "set") +
                "; after asset-only SaveGraph=" +
                (savedSignal is null ? "null" : "set") +
                " — the signal keys JSON staleness, not asset dirty"));
            Assert.IsNotNull(unsavedSignal,
                "the JSON-staleness signal must fire for the edit");
        }

        // The reflection seam the persist path relies on: SyncSeamOccupancy
        // reports whether the toolkit dirty-flag entry point resolved on
        // this Editor — the "partly reflection-based" surface the ticket
        // names.
        [Test]
        public void UBG_DirtyMark_ReflectionResolves()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            GraphJsonSync.Save(
                graph, GraphJsonSyncDialog.ShowConflictPrompt);
            var seams = GraphJsonSync.SyncSeamOccupancy();
            var resolved = seams.TryGetValue("GraphDirtyMark", out var v) &&
                v == 1;
            Record(new UbVerdict(
                "dirtymark-resolved", resolved ? "resolved" : "unresolved",
                "GraphDirtyMark resolved=" + resolved +
                " on " + Application.unityVersion));
            Assert.IsTrue(resolved,
                "the dirty-mark reflection seam must resolve on " +
                Application.unityVersion);
        }
    }
}
#endif
