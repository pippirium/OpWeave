#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-24 [Edit] tests (SPEC §H7 item 3, §0.6 SG-17): the §H7.3
// conflict prompt on the Graph Toolkit lane carries the bounded
// semantic diffs it renders — baseline→disk for the external change,
// baseline→this graph for the graph's own unsaved divergence — and
// GraphJsonSyncDialog composes them into the modal's message, bounded
// and credential-masked. The modal itself cannot be shown in tests
// (DisplayDialogComplex needs a human, batch resolves Cancel), so the
// composition is exercised through the internal FormatConflictMessage
// seam and the scripted prompt's captured check.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed partial class GraphJsonSyncTests
    {
        // ── The presented payload on the real lane ────────────────────

        [Test]
        public void Save_ConflictPrompt_CarriesBaselineToDiskAndCurrentDiffs()
        {
            // The disk and the graph each moved alpha's name: the prompt
            // sees baseline→disk (Alpha→External) and baseline→graph
            // (Alpha→Edited) as separate classified changes.
            WithGraph(graph =>
            {
                var path = JsonPath("diffsave.opweave.json");
                var baseline = ImportAndLink(graph, path);
                Assert.IsTrue(GraphJsonConverter.Import(
                    graph,
                    FixtureSync.Replace(
                        "\"name\": \"Alpha\"", "\"name\": \"Edited\"")).Ok);
                File.WriteAllText(
                    path,
                    FixtureSync.Replace(
                        "\"name\": \"Alpha\"", "\"name\": \"External\""));
                var fileBytesBefore = File.ReadAllBytes(path);
                var jsonPathBefore = graph.jsonPath;
                var syncedHashBefore = graph.syncedWorkflowHash;
                var syncedBytesHashBefore = graph.syncedBytesHash;
                var syncedGuiOwnedHashBefore = graph.syncedGuiOwnedHash;
                var exportBefore = GraphJsonConverter.Export(graph, baseline);
                Assert.IsTrue(exportBefore.Ok);
                DocumentSyncCheck? presented = null;

                var result = GraphJsonSync.Save(graph, check =>
                {
                    presented = check;
                    return DocumentSyncChoice.Cancel;
                });

                Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, result.Outcome);
                var diff = presented!.ConflictDiff;
                Assert.IsNotNull(diff,
                    "the scripted prompt receives the conflict diff");

                var toDisk = diff!.BaselineToDisk!;
                Assert.IsTrue(toDisk.Compared);
                var onDisk = FindConflictChange(
                    toDisk, "$.nodes[alpha].parameters[name]")!;
                Assert.AreEqual("Alpha", (string)onDisk.From!);
                Assert.AreEqual("External", (string)onDisk.To!,
                    "the disk side names the external change");

                var toCurrent = diff.BaselineToCurrent!;
                Assert.IsTrue(toCurrent.Compared);
                var inGraph = FindConflictChange(
                    toCurrent, "$.nodes[alpha].parameters[name]")!;
                Assert.AreEqual("Alpha", (string)inGraph.From!);
                Assert.AreEqual("Edited", (string)inGraph.To!,
                    "the graph side names the unsaved divergence");

                CollectionAssert.AreEqual(fileBytesBefore, File.ReadAllBytes(path),
                    "Cancel leaves the disk revision byte-identical");
                Assert.AreEqual(jsonPathBefore, graph.jsonPath,
                    "Cancel leaves the JSON link unchanged");
                Assert.AreEqual(syncedHashBefore, graph.syncedWorkflowHash,
                    "Cancel leaves the synced baseline hash unchanged");
                Assert.AreEqual(syncedBytesHashBefore, graph.syncedBytesHash,
                    "Cancel leaves the synced disk-byte hash unchanged");
                Assert.AreEqual(syncedGuiOwnedHashBefore, graph.syncedGuiOwnedHash,
                    "Cancel leaves the GUI-owned baseline hash unchanged");
                var exportAfter = GraphJsonConverter.Export(graph, baseline);
                Assert.IsTrue(exportAfter.Ok);
                Assert.AreEqual(
                    exportBefore.Value!.Canonical.CanonicalText,
                    exportAfter.Value!.Canonical.CanonicalText,
                    "Cancel neither reloads nor otherwise rebuilds the unsaved graph");
                Assert.AreEqual(
                    WorkflowSerializer.Write(exportBefore.Value!),
                    WorkflowSerializer.Write(exportAfter.Value!),
                    "Cancel preserves layout, title, tags, extensions and graph-owned content");
            });
        }

        [Test]
        public void Open_ConflictPrompt_CarriesBaselineDiffs()
        {
            // The open-time §H7.3 choice carries the same payload the
            // save prompt does — the file diverged since the link.
            WithGraph(graph =>
            {
                var path = JsonPath("diffopen.opweave.json");
                ImportAndLink(graph, path);
                File.WriteAllText(
                    path,
                    FixtureSync.Replace(
                        "\"name\": \"Alpha\"", "\"name\": \"External\""));
                DocumentSyncCheck? presented = null;

                var result = GraphJsonSync.ResolveOnOpen(graph, check =>
                {
                    presented = check;
                    return DocumentSyncChoice.Cancel;
                });

                Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, result.Outcome);
                var diff = presented!.ConflictDiff;
                Assert.IsNotNull(diff);
                Assert.IsTrue(diff!.BaselineToDisk!.Compared);
                Assert.IsNotNull(
                    FindConflictChange(
                        diff.BaselineToDisk,
                        "$.nodes[alpha].parameters[name]"),
                    "the open prompt shows what changed on disk");
                Assert.IsTrue(diff.BaselineToCurrent!.Compared);
            });
        }

        // ── The composed message ──────────────────────────────────────

        [Test]
        public void Save_ConflictMessage_RendersBothDiffSections()
        {
            WithGraph(graph =>
            {
                var path = JsonPath("diffmsg.opweave.json");
                ImportAndLink(graph, path);
                File.WriteAllText(
                    path,
                    FixtureSync.Replace(
                        "\"name\": \"Alpha\"", "\"name\": \"External\""));
                DocumentSyncCheck? presented = null;
                var result = GraphJsonSync.Save(graph, check =>
                {
                    presented = check;
                    return DocumentSyncChoice.Cancel;
                });
                Assert.AreEqual(GraphJsonSyncOutcome.Cancelled, result.Outcome);

                var message = GraphJsonSyncDialog.FormatConflictMessage(presented!);

                StringAssert.Contains(
                    "The JSON source of truth this graph was last synced with " +
                        "diverged: the file was changed outside the editor.",
                    message);
                StringAssert.Contains(
                    "Changed on disk since the last sync:", message);
                StringAssert.Contains(
                    "changed $.nodes[alpha].parameters[name]: " +
                        "\"Alpha\" -> \"External\"",
                    message);
                StringAssert.Contains(
                    "Changed in this graph since the last sync:", message);
                StringAssert.Contains(
                    "Reload from JSON discards unsaved graph changes; " +
                        "Overwrite JSON writes the graph over the file.",
                    message);
            });
        }

        [Test]
        public void FormatConflictMessage_NoDiff_KeepsTheOriginalWording()
        {
            // A check carrying no diff composes byte-for-byte the
            // pre-T-W5.3-24 text — the prompt degrades, never fabricates.
            var check = new DocumentSyncCheck(
                DocumentSyncState.ExternalModification, null, null, null,
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");

            Assert.AreEqual(
                "The JSON source of truth this graph was last synced with " +
                    "diverged: the file was changed outside the editor." +
                    "\n\nReload from JSON discards unsaved graph changes; " +
                    "Overwrite JSON writes the graph over the file.",
                GraphJsonSyncDialog.FormatConflictMessage(check));
        }

        [Test]
        public void FormatConflictMessage_Missing_RendersStateAndCurrentSection()
        {
            // A vanished file has no disk side: the message still shows
            // what the graph holds relative to the baseline.
            var baseline = WorkflowSerializer.Read(FixtureSync).Value!;
            var moved = WorkflowSerializer.Read(
                FixtureSync.Replace(
                    "\"name\": \"Alpha\"", "\"name\": \"Edited\"")).Value!;
            var diff = new DocumentConflictDiff(
                null, WorkflowDocumentDiff.Compare(baseline, moved));
            var check = new DocumentSyncCheck(
                DocumentSyncState.Missing, null, null, null,
                JsonSaveCoordinator.IntentBaseAbsent, null, diff);

            var message = GraphJsonSyncDialog.FormatConflictMessage(check);

            StringAssert.Contains("the file no longer exists", message);
            StringAssert.DoesNotContain("Changed on disk", message);
            StringAssert.Contains(
                "Changed in this graph since the last sync:", message);
            StringAssert.Contains(
                "changed $.nodes[alpha].parameters[name]: " +
                    "\"Alpha\" -> \"Edited\"",
                message);
        }

        [Test]
        public void FormatConflictMessage_UnreadableDisk_RendersHonestNote()
        {
            // An unparseable disk side cannot be classified — the
            // message says so rather than pretending a diff.
            var unreadable = WorkflowDocumentDiff.Compare(
                FixtureSync, "{ not json");
            var check = new DocumentSyncCheck(
                DocumentSyncState.InvalidJson, null, null, null,
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "{ not json", new DocumentConflictDiff(unreadable, null));

            var message = GraphJsonSyncDialog.FormatConflictMessage(check);

            StringAssert.Contains(
                "the file no longer parses as a workflow document", message);
            StringAssert.Contains("Changed on disk since the last sync:", message);
            StringAssert.Contains("could not be compared", message);
        }

        [Test]
        public void FormatConflictMessage_OversizedDiff_StaysBounded()
        {
            // Twelve added nodes exceed the section cap: the rendered
            // message holds the header, the capped lines and the
            // overflow marker — never the unbounded tail. The diff
            // orders changes by identity path with ordinal comparison,
            // so the ids zero-pad — appended order stays the rendered
            // order and the tail ids are the ones that fold.
            var document = JObject.Parse(FixtureSync);
            var nodes = (JArray)document["nodes"]!;
            for (var i = 0; i < 12; i++)
            {
                nodes.Add(new JObject
                {
                    ["id"] = "extra" +
                        i.ToString("D2", CultureInfo.InvariantCulture),
                    ["operation"] = "test.conv.alpha",
                    ["version"] = 1,
                });
            }
            var result = WorkflowDocumentDiff.Compare(
                FixtureSync,
                document.ToString(Newtonsoft.Json.Formatting.None));
            Assert.Greater(
                result.Changes.Count,
                DocumentConflictDiffText.MaxEntriesPerSection);
            var check = new DocumentSyncCheck(
                DocumentSyncState.ExternalModification, null, null, null,
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                null, new DocumentConflictDiff(result, null));

            var message = GraphJsonSyncDialog.FormatConflictMessage(check);

            StringAssert.Contains(
                "… and " +
                    (result.Changes.Count -
                        DocumentConflictDiffText.MaxEntriesPerSection) +
                    " more",
                message);
            StringAssert.DoesNotContain("extra11", message,
                "entries past the cap fold into the overflow count");
        }

        [Test]
        public void FormatConflictMessage_ConsequenceLine_PrecedesTheDiffSections()
        {
            // DisplayDialogComplex is a fixed-size, non-scrolling box:
            // the consequence line must lead the bounded diff sections —
            // proven on the largest message the bounds allow, so no diff
            // can push "Reload discards unsaved graph work" out of view.
            var message =
                GraphJsonSyncDialog.FormatConflictMessage(MaxBoundedCheck());

            var consequence = message.IndexOf(
                "Reload from JSON discards unsaved graph changes",
                StringComparison.Ordinal);
            var diskSection = message.IndexOf(
                "Changed on disk since the last sync:",
                StringComparison.Ordinal);
            var graphSection = message.IndexOf(
                "Changed in this graph since the last sync:",
                StringComparison.Ordinal);
            Assert.GreaterOrEqual(consequence, 0,
                "the consequence line renders");
            Assert.Greater(diskSection, consequence,
                "the disk section follows the consequence line");
            Assert.Greater(graphSection, consequence,
                "the graph section follows the consequence line");
        }

        [Test]
        public void FormatConflictMessage_LargestBoundedCase_StaysWithinLimits()
        {
            // The modal text's documented bound — see
            // docs/verification/T-W5.3-24-conflict-diff-ui.md ("Message
            // size bound"): at most 25 lines and 4,500 characters. The
            // largest case the renderer's caps allow — both directions
            // over the entry cap, every path and value at the character
            // cap — must not exceed it.
            var message =
                GraphJsonSyncDialog.FormatConflictMessage(MaxBoundedCheck());

            Assert.LessOrEqual(
                message.Split('\n').Length, 25,
                "the documented line bound for the composed message");
            Assert.LessOrEqual(
                message.Length, 4500,
                "the documented character bound for the composed message");
        }

        // The largest message the renderer's bounds allow: both
        // directions over the entry cap, every identity path and
        // before/after value beyond the character caps — the case the
        // dialog-size bound and the consequence-first ordering are
        // proven on.
        private static DocumentSyncCheck MaxBoundedCheck()
        {
            var path =
                "$.nodes[" + new string('n', 120) + "].parameters[p]";
            var value = new JValue(new string('v', 120));
            var changes = new List<DocumentChange>(
                DocumentConflictDiffText.MaxEntriesPerSection + 4);
            for (var i = 0;
                i < DocumentConflictDiffText.MaxEntriesPerSection + 4;
                i++)
            {
                changes.Add(new DocumentChange(
                    DocumentChangeCategory.Node, DocumentChangeKind.Changed,
                    path + i, null, value, value));
            }
            var result = new DocumentDiffResult(
                DocumentDiffSide.Parsed, DocumentDiffSide.Parsed, changes);
            return new DocumentSyncCheck(
                DocumentSyncState.UnemittableDocument, null, null, null,
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                null, new DocumentConflictDiff(result, result));
        }

        private static DocumentChange? FindConflictChange(
            DocumentDiffResult result, string path)
        {
            foreach (var change in result.Changes)
            {
                if (change.Path == path)
                {
                    return change;
                }
            }
            return null;
        }
    }
}
#endif
