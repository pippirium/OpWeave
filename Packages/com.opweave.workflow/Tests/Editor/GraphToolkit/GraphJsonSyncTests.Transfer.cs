#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-22 [Edit] tests (SPEC §H7 item 3, SPEC §0.6 SG-17): the
// explicit arbitrary-path copy lane — Import Graph JSON... and
// Export Graph JSON... — over the same graph the canonical linked save
// owns. The copy never links, never moves the baseline, never writes an
// intent record and never synchronizes; the canonical lane keeps its
// project confinement, its conflict handling and its revision binding.
// Below 6000.5 the OpWeave.GraphToolkit asmdef is excluded and this file
// compiles to nothing.
using System;
using System.IO;
using NUnit.Framework;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed partial class GraphJsonSyncTests
    {
        // ── Import: validate before any mutation, copy never links ──────

        [Test]
        public void Import_ValidFile_RebuildsGraphAndNeverLinks()
        {
            WithGraph(graph =>
            {
                var path = JsonPath("import.opweave.json");
                File.WriteAllText(path, FixtureSync);

                var result = GraphJsonSync.ImportJsonFrom(graph, path);

                Assert.AreEqual(GraphJsonSyncOutcome.Imported, result.Outcome);
                var document = WorkflowSerializer.Read(FixtureSync).Value!;
                var exported = GraphJsonConverter.Export(graph, document);
                Assert.IsTrue(exported.Ok);
                Assert.AreEqual(
                    document.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "the graph now models the imported document");
                Assert.AreEqual(0, graph.jsonPath.Length,
                    "the copy never adopts the imported path");
                Assert.AreEqual(0, graph.syncedJson.Length,
                    "the copy never records a baseline");
                Assert.AreEqual(FixtureSync, File.ReadAllText(path),
                    "an import never rewrites the source");
                Assert.AreEqual(0, IntentRecordCount(),
                    "a copy writes no intent record");
            });
        }

        [Test]
        public void Import_InvalidFile_RefusedGraphAndFileUntouched()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                var path = JsonPath("bad.opweave.json");
                File.WriteAllText(path, "{ not a workflow document");

                var result = GraphJsonSync.ImportJsonFrom(graph, path);

                Assert.AreEqual(GraphJsonSyncOutcome.Refused, result.Outcome);
                Assert.AreEqual(
                    DocumentSyncState.InvalidJson, result.Check.State);
                Assert.IsTrue(result.Check.Diagnostics.Count != 0,
                    "the refusal carries the §A3 diagnostics");
                var document = WorkflowSerializer.Read(FixtureSync).Value!;
                var exported = GraphJsonConverter.Export(graph, document);
                Assert.AreEqual(
                    document.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "a refused import mutates nothing");
                Assert.AreEqual(
                    "{ not a workflow document", File.ReadAllText(path));
                Assert.AreEqual(0, graph.jsonPath.Length);
            });
        }

        [Test]
        public void Import_MissingFile_Refused()
        {
            WithGraph(graph =>
            {
                var result = GraphJsonSync.ImportJsonFrom(
                    graph, JsonPath("absent.opweave.json"));
                Assert.AreEqual(GraphJsonSyncOutcome.Refused, result.Outcome);
                Assert.AreEqual(
                    DocumentSyncState.Missing, result.Check.State);
                Assert.AreEqual(0, graph.jsonPath.Length);
            });
        }

        // ── Export: in-project and outside-project explicit copies ──────

        [Test]
        public void Export_InProjectAbsentTarget_WritesCopyNeverLinks()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                var path = JsonPath("export.opweave.json");

                var result = GraphJsonSync.ExportJsonTo(graph, path, null);

                Assert.AreEqual(GraphJsonSyncOutcome.Exported, result.Outcome);
                Assert.IsTrue(File.Exists(path));
                var written = WorkflowSerializer.Read(File.ReadAllText(path));
                Assert.IsTrue(written.Ok);
                Assert.AreEqual("graph", written.Value!.Id,
                    "an unlinked graph's copy carries the asset-seeded " +
                    "document identity");
                Assert.AreEqual(0, graph.jsonPath.Length,
                    "the copy never adopts the exported path");
                Assert.AreEqual(0, graph.syncedJson.Length);
                Assert.AreEqual(0, IntentRecordCount());
            });
        }

        [Test]
        public void Export_OutsideProject_WritesCopyBecauseHumanSelected()
        {
            var outside = Path.Combine(
                Path.GetTempPath(), "OpWeaveTransferTests");
            if (Directory.Exists(outside))
            {
                Directory.Delete(outside, true);
            }
            try
            {
                Directory.CreateDirectory(outside);
                WithGraph(graph =>
                {
                    Assert.IsTrue(
                        GraphJsonConverter.Import(graph, FixtureSync).Ok);
                    var path = Path.Combine(outside, "outside.opweave.json");

                    var result = GraphJsonSync.ExportJsonTo(graph, path, null);

                    Assert.AreEqual(
                        GraphJsonSyncOutcome.Exported, result.Outcome,
                        "the arbitrary path may live outside the project " +
                        "because the human explicitly selected it");
                    var written = WorkflowSerializer.Read(
                        File.ReadAllText(path));
                    Assert.IsTrue(written.Ok);
                    Assert.AreEqual(0, graph.jsonPath.Length,
                        "the outside path never becomes a sync target");
                    Assert.AreEqual(
                        new[] { path }, Directory.GetFiles(outside),
                        "the copy leaves no intent record, lock file or " +
                        "temp artifact beside the target");
                });
            }
            finally
            {
                if (Directory.Exists(outside))
                {
                    Directory.Delete(outside, true);
                }
            }
        }

        [Test]
        public void Import_OutsideProject_ReadsBecauseHumanSelected()
        {
            var outside = Path.Combine(
                Path.GetTempPath(), "OpWeaveTransferTests");
            if (Directory.Exists(outside))
            {
                Directory.Delete(outside, true);
            }
            try
            {
                Directory.CreateDirectory(outside);
                var path = Path.Combine(outside, "outside.opweave.json");
                File.WriteAllText(path, FixtureSync);
                WithGraph(graph =>
                {
                    var result = GraphJsonSync.ImportJsonFrom(graph, path);
                    Assert.AreEqual(
                        GraphJsonSyncOutcome.Imported, result.Outcome);
                    Assert.AreEqual(0, graph.jsonPath.Length);
                });
            }
            finally
            {
                if (Directory.Exists(outside))
                {
                    Directory.Delete(outside, true);
                }
            }
        }

        // ── Export: existing target and the linked path ─────────────────

        [Test]
        public void Export_ExistingTarget_RequiresConfirmBoundToRevision()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                var path = JsonPath("occupied.opweave.json");
                var racer = FixtureSync
                    .Replace("\"id\": \"test.sync.main\"", "\"id\": \"racer.doc\"");
                File.WriteAllText(path, racer);
                var racerRevision = JsonSaveCoordinator.Sha256Hex(
                    File.ReadAllBytes(path));

                // No consent channel — the unattended shape — is refused.
                var refused = GraphJsonSync.ExportJsonTo(graph, path, null);
                Assert.AreEqual(GraphJsonSyncOutcome.Refused, refused.Outcome);
                Assert.AreEqual(racer, File.ReadAllText(path));

                // A decline cancels; the file keeps the racer's content.
                var cancelled = GraphJsonSync.ExportJsonTo(
                    graph, path, _ => DocumentSyncChoice.Cancel);
                Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, cancelled.Outcome);
                Assert.AreEqual(racer, File.ReadAllText(path));

                // The presented check binds to the racer's byte revision.
                string? presented = null;
                var exported = GraphJsonSync.ExportJsonTo(
                    graph, path,
                    check =>
                    {
                        presented = check.PresentedRevision;
                        Assert.AreEqual(
                            DocumentSyncState.ExternalModification,
                            check.State);
                        return DocumentSyncChoice.OverwriteJson;
                    });
                Assert.AreEqual(GraphJsonSyncOutcome.Exported, exported.Outcome);
                Assert.AreEqual(racerRevision, presented,
                    "the consent bound to the exact revision presented");
                var written = WorkflowSerializer.Read(File.ReadAllText(path));
                Assert.IsTrue(written.Ok);
                Assert.AreEqual("graph", written.Value!.Id,
                    "the overwrite carries the graph's copy, not the " +
                    "target's document identity");
                Assert.AreEqual(0, graph.jsonPath.Length);
                Assert.AreEqual(0, IntentRecordCount());
            });
        }

        [Test]
        public void Export_InvalidTarget_NeverOverwritten()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                var path = JsonPath("invalid.opweave.json");
                File.WriteAllText(path, "{ not a workflow document");

                var result = GraphJsonSync.ExportJsonTo(
                    graph, path,
                    _ =>
                    {
                        Assert.Fail("an unparseable target never reaches the confirm");
                        return DocumentSyncChoice.OverwriteJson;
                    });

                Assert.AreEqual(GraphJsonSyncOutcome.Refused, result.Outcome);
                Assert.AreEqual(
                    DocumentSyncState.InvalidJson, result.Check.State);
                Assert.AreEqual(
                    "{ not a workflow document", File.ReadAllText(path));
            });
        }

        [Test]
        public void Export_LinkedPath_RefusedCanonicalLaneOwnsIt()
        {
            WithGraph(graph =>
            {
                var linked = JsonPath("linked.opweave.json");
                var baseline = ImportAndLink(graph, linked);

                var result = GraphJsonSync.ExportJsonTo(
                    graph, linked,
                    _ =>
                    {
                        Assert.Fail("the linked path never reaches the export confirm");
                        return DocumentSyncChoice.OverwriteJson;
                    });

                Assert.AreEqual(GraphJsonSyncOutcome.Refused, result.Outcome);
                Assert.AreEqual(
                    FixtureSync, File.ReadAllText(linked),
                    "the linked file is the canonical save's to write");
                AssertSynced(graph, linked, baseline);
            });
        }

        [Test]
        public void Export_RaceBetweenConfirmAndWrite_NeverSilentlyOverwrites()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                var path = JsonPath("raced.opweave.json");
                File.WriteAllText(path, FixtureSync);
                var racer = FixtureSync
                    .Replace("\"id\": \"test.sync.main\"", "\"id\": \"racer.doc\"");
                var planted = false;
                var presentations = 0;
                GraphJsonSync.PublishProbe = p =>
                {
                    if (!planted &&
                        Path.GetFullPath(p).Equals(
                            Path.GetFullPath(path),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        planted = true;
                        File.WriteAllText(p, racer);
                    }
                };
                var result = GraphJsonSync.ExportJsonTo(
                    graph, path,
                    _ =>
                    {
                        presentations++;
                        return presentations == 1
                            ? DocumentSyncChoice.OverwriteJson
                            : DocumentSyncChoice.Cancel;
                    });

                Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, result.Outcome);
                Assert.AreEqual(2, presentations,
                    "the raced target was presented again under its new " +
                    "revision — the stale consent was withdrawn");
                Assert.AreEqual(racer, File.ReadAllText(path));
            });
        }

        // ── The menu commands and their picker/confirm seams ────────────

        [Test]
        public void MenuImport_PickerSelectedFile_ImportsIntoSelectedGraph()
        {
            WithGraph(graph =>
            {
                var path = JsonPath("menuimport.opweave.json");
                File.WriteAllText(path, FixtureSync);
                OpWeaveGraphJsonCommands.ImportPathProvider = () => path;
                try
                {
                    Selection.objects = new[]
                        { AssetDatabase.LoadMainAssetAtPath(TempPath) };
                    Assert.IsTrue(EditorApplication.ExecuteMenuItem(
                        OpWeaveGraphJsonCommands.ToolsImportMenuPath));
                }
                finally
                {
                    Selection.objects = new UnityEngine.Object[0];
                }
                var document = WorkflowSerializer.Read(FixtureSync).Value!;
                var exported = GraphJsonConverter.Export(graph, document);
                Assert.AreEqual(
                    document.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "the menu import applied the selected document to " +
                    "the selected graph");
                Assert.AreEqual(0, graph.jsonPath.Length);
            });
        }

        [Test]
        public void MenuExport_PickerSelectedPath_WritesCopy()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                var path = JsonPath("menuexport.opweave.json");
                OpWeaveGraphJsonCommands.ExportPathProvider = () => path;
                try
                {
                    Selection.objects = new[]
                        { AssetDatabase.LoadMainAssetAtPath(TempPath) };
                    Assert.IsTrue(EditorApplication.ExecuteMenuItem(
                        OpWeaveGraphJsonCommands.ToolsExportMenuPath));
                }
                finally
                {
                    Selection.objects = new UnityEngine.Object[0];
                }
                Assert.IsTrue(File.Exists(path));
                var written = WorkflowSerializer.Read(File.ReadAllText(path));
                Assert.IsTrue(written.Ok);
                Assert.AreEqual(0, graph.jsonPath.Length);
            });
        }

        [Test]
        public void MenuExport_ExistingTarget_ChoiceProviderConfirmOverwrites()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                var path = JsonPath("menuoccupied.opweave.json");
                var racer = FixtureSync
                    .Replace("\"id\": \"test.sync.main\"", "\"id\": \"racer.doc\"");
                File.WriteAllText(path, racer);
                OpWeaveGraphJsonCommands.ExportPathProvider = () => path;
                OpWeaveGraphJsonCommands.ExportChoiceProvider =
                    _ => DocumentSyncChoice.OverwriteJson;
                try
                {
                    Selection.objects = new[]
                        { AssetDatabase.LoadMainAssetAtPath(TempPath) };
                    Assert.IsTrue(EditorApplication.ExecuteMenuItem(
                        OpWeaveGraphJsonCommands.ToolsExportMenuPath));
                }
                finally
                {
                    Selection.objects = new UnityEngine.Object[0];
                }
                var written = WorkflowSerializer.Read(File.ReadAllText(path));
                Assert.IsTrue(written.Ok);
                Assert.AreEqual("graph", written.Value!.Id);
                Assert.AreEqual(0, graph.jsonPath.Length);
            });
        }

        [Test]
        public void ImportJsonForGraph_PickerCancel_NeutralNoMutation()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                OpWeaveGraphJsonCommands.ImportPathProvider = () => null;

                var result = OpWeaveGraphJsonCommands.ImportJsonForGraph(graph);

                Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, result.Outcome);
                Assert.AreEqual(0, graph.jsonPath.Length);
                var document = WorkflowSerializer.Read(FixtureSync).Value!;
                var exported = GraphJsonConverter.Export(graph, document);
                Assert.AreEqual(
                    document.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "a picker cancel mutates nothing");
            });
        }

        [Test]
        public void ExportJsonForGraph_PickerCancel_NeutralNoArtifact()
        {
            WithGraph(graph =>
            {
                Assert.IsTrue(GraphJsonConverter.Import(graph, FixtureSync).Ok);
                OpWeaveGraphJsonCommands.ExportPathProvider = () => "";

                var result = OpWeaveGraphJsonCommands.ExportJsonForGraph(graph);

                Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, result.Outcome);
                Assert.AreEqual(0, Directory.GetFiles(_jsonDir).Length,
                    "a picker cancel leaves no artifact");
                Assert.AreEqual(0, graph.jsonPath.Length);
            });
        }

        // ── No implicit synchronization anywhere in the lane ────────────

        [Test]
        public void CopyLane_NeverSynchronizesLinkBaselineOrIntent()
        {
            WithGraph(graph =>
            {
                var linked = JsonPath("linked.opweave.json");
                var baseline = ImportAndLink(graph, linked);
                var syncedJson = graph.syncedJson;
                var syncedBytesHash = graph.syncedBytesHash;

                // Import from another file — the link stays put and the
                // graph diverges from its baseline.
                var source = JsonPath("source.opweave.json");
                File.WriteAllText(source, FixtureSync);
                var imported = GraphJsonSync.ImportJsonFrom(graph, source);
                Assert.AreEqual(GraphJsonSyncOutcome.Imported, imported.Outcome);
                AssertSynced(graph, linked, baseline,
                    "import never moves the link or the baseline");
                Assert.AreEqual(syncedJson, graph.syncedJson);
                Assert.AreEqual(syncedBytesHash, graph.syncedBytesHash);
                Assert.AreEqual(0, IntentRecordCount());

                // Export to another file — same invariants.
                var target = JsonPath("target.opweave.json");
                var exported = GraphJsonSync.ExportJsonTo(graph, target, null);
                Assert.AreEqual(GraphJsonSyncOutcome.Exported, exported.Outcome);
                AssertSynced(graph, linked, baseline,
                    "export never moves the link or the baseline");
                Assert.AreEqual(syncedJson, graph.syncedJson);
                Assert.AreEqual(syncedBytesHash, graph.syncedBytesHash);
                Assert.AreEqual(0, IntentRecordCount());
            });
        }
    }
}
#endif
