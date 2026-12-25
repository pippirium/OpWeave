#nullable enable

// T-W5.3-26 [Edit] tests (SPEC §H7 item 3, §0.6 SG-17): the lane-neutral
// sync orchestration OpWeave.DocumentServices.DocumentSyncWorkflow now
// owns, driven through a test-only in-memory DocumentSyncSurface with
// no GTK type — so the moved orchestration is exercised on exact
// 6000.0.67f1, where the GTK surface and its tests do not compile. The
// GTK lane's own GraphJsonSyncTests* remain the equivalence proof on
// 6000.5; every case below is independently observable.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using OpWeave.UnityAdapter.Tests;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class DocumentSyncWorkflowTests
    {
        // The intent identity the fake lane carries — a 32-hex key, the
        // same shape the graph asset GUID takes for the GTK lane.
        private const string FixtureGuid = "0123456789abcdef0123456789abcdef";

        private string _dir = null!;
        private List<string> _warnings = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveDocSyncWorkflowTests"));
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            Directory.CreateDirectory(_dir);
            _warnings = new List<string>();
            ClearIntentRecords();
        }

        [TearDown]
        public void TearDown()
        {
            ClearIntentRecords();
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        // ── The test-only in-memory lane ──────────────────────────────
        //
        // FakeSyncSurface supplies only lane-owned facts and effects:
        // the recorded link, the sync baseline (GUI-owned hash and
        // document), the lane's export, the rebuild, the baseline record
        // and durable persist, the identity/sibling/seed/display paths.
        // The DocumentSyncLane around it carries the per-lane session
        // state the workflow must never own statically.

        private sealed class FakeSyncSurface : DocumentSyncSurface
        {
            internal string LinkedPathValue = "";
            internal string? OwnedHash;
            internal WorkflowDocument? Baseline;
            internal WorkflowDocument Current = null!;
            internal WorkflowDocument? Rebuilt;
            internal int RebuildCount;
            internal int RecordCount;
            internal bool PersistOk = true;
            internal int PersistCount;
            internal string? Identity = FixtureGuid;
            internal string? Sibling;
            internal string? SeedPath;
            internal string Noun = "test lane";
            internal string AssetKind = ".testlane asset";
            internal string SaveAction = "Test > Save Lane JSON";
            internal Func<WorkflowDocument, Result<WorkflowDocument>>? ExportOverride;

            // Set to an exact document instance to make Export throw for
            // that one source — the diff builder's Export(baseline)
            // faults while the save path's own export (over the disk
            // document) still runs its real merge.
            internal WorkflowDocument? ExportThrowOnSource;

            public string LinkedPath => LinkedPathValue;

            public string? BaselineOwnedHash => OwnedHash;

            public WorkflowDocument? BaselineDocument => Baseline;

            // The §H7 document-producer contract the GTK lane's
            // GraphJsonConverter.Export implements (SPEC §0.6 SG-17):
            // the GUI-owned members — the CanonicalWorkflow content
            // and the §A8 layout — come from the lane's Current, and
            // every non-owned top-level member (schemaVersion, id,
            // title, description, tags, x-*) is copied unchanged from
            // nonOwnedSource, so an external metadata edit survives a
            // merge byte-exactly. The produced members keep the base
            // document's lexical presence — an absent member is never
            // materialized and an explicit-empty state is kept, the
            // same rule the GTK export applies. Current is a whole
            // document, so this lane owns its §A8 notes as well (the
            // GTK lane keeps the base document's notes only because
            // the graph has no note element).
            public Result<WorkflowDocument> Export(
                WorkflowDocument nonOwnedSource)
            {
                if (ExportThrowOnSource is not null &&
                    ReferenceEquals(nonOwnedSource, ExportThrowOnSource))
                {
                    throw new InvalidOperationException("lane exploded");
                }
                if (ExportOverride is not null)
                {
                    return ExportOverride(nonOwnedSource);
                }
                var extensions =
                    new Dictionary<string, JToken>(StringComparer.Ordinal);
                foreach (var pair in nonOwnedSource.Extensions)
                {
                    extensions[pair.Key] = pair.Value.ToToken();
                }
                var nodes = new List<NodeData>(Current.Nodes.Count);
                foreach (var node in Current.Nodes)
                {
                    nodes.Add(NodeDataOf(node));
                }
                return WorkflowDocument.Create(new WorkflowDocumentData
                {
                    SchemaVersion = nonOwnedSource.SchemaVersion,
                    Id = nonOwnedSource.Id,
                    Title = nonOwnedSource.Title,
                    TitlePresence = nonOwnedSource.TitlePresence,
                    Description = nonOwnedSource.Description,
                    DescriptionPresence = nonOwnedSource.DescriptionPresence,
                    Tags = nonOwnedSource.TagsPresence == MemberPresence.Present
                        ? new List<string>(nonOwnedSource.Tags)
                        : null,
                    TagsPresence = nonOwnedSource.TagsPresence,
                    Inputs = ProducedMember(
                        Current.Inputs, nonOwnedSource.InputsPresence),
                    InputsPresence = nonOwnedSource.InputsPresence,
                    Outputs = ProducedMember(
                        Current.Outputs, nonOwnedSource.OutputsPresence),
                    OutputsPresence = nonOwnedSource.OutputsPresence,
                    Nodes = nodes,
                    ControlEdges = new List<ControlEdge>(Current.ControlEdges),
                    DataEdges = ProducedMember(
                        Current.DataEdges, nonOwnedSource.DataEdgesPresence),
                    DataEdgesPresence = nonOwnedSource.DataEdgesPresence,
                    InputBindings = ProducedMember(
                        Current.InputBindings,
                        nonOwnedSource.InputBindingsPresence),
                    InputBindingsPresence =
                        nonOwnedSource.InputBindingsPresence,
                    Layout = Current.Layout is not null ||
                            nonOwnedSource.LayoutPresence ==
                                MemberPresence.Present
                        ? new LayoutInfo(
                            Current.Layout?.Nodes ??
                                new Dictionary<string, LayoutNodePosition>(),
                            Current.Layout?.Notes ?? Array.Empty<LayoutNote>())
                        : null,
                    LayoutPresence = nonOwnedSource.LayoutPresence,
                    Extensions = extensions.Count == 0 ? null : extensions,
                });
            }

            // The §A2 member-presence rule for a produced list member
            // (OD-08) — the same rule GraphJsonConverter.Export's
            // ProducedMember applies: the produced content is emitted
            // while it has any, the explicit-empty state only when the
            // base document actually carried it, and an absent member
            // is never materialized.
            private static List<T>? ProducedMember<T>(
                IReadOnlyList<T> produced, MemberPresence presence) =>
                produced.Count == 0 && presence != MemberPresence.Present
                    ? null
                    : new List<T>(produced);

            // The lane's node record back to serializer input: the
            // node record and the parameters member's lexical state
            // are wholly lane-owned — null when the record carries no
            // parameters and the member was not written explicit-empty.
            private static NodeData NodeDataOf(NodeModel node)
            {
                Dictionary<string, JToken>? parameters = null;
                if (node.Parameters.Count != 0 ||
                    node.ParametersPresence == MemberPresence.Present)
                {
                    parameters =
                        new Dictionary<string, JToken>(StringComparer.Ordinal);
                    foreach (var pair in node.Parameters)
                    {
                        parameters[pair.Key] = pair.Value.ToToken();
                    }
                }
                return new NodeData
                {
                    Id = node.Id,
                    Operation = node.Operation,
                    Version = node.Version,
                    Parameters = parameters,
                    ParametersPresence = node.ParametersPresence,
                    Label = node.Label,
                    LabelPresence = node.LabelPresence,
                    Policy = node.Policy,
                };
            }

            public void RebuildFromDocument(WorkflowDocument document)
            {
                Rebuilt = document;
                RebuildCount++;
            }

            public void RecordBaseline(
                string displayPath,
                WorkflowDocument document,
                string? syncedBytesHash)
            {
                LinkedPathValue = displayPath;
                Baseline = document;
                OwnedHash = WorkflowDocumentFile.GuiOwnedHash(document);
                RecordCount++;
            }

            public bool PersistBaseline()
            {
                PersistCount++;
                return PersistOk;
            }

            public string? IdentityKey => Identity;

            public string? SiblingPath => Sibling;

            public string? DefaultSeedPath => SeedPath;

            public string DisplayPath(string recordedPath, string? siblingPath) =>
                recordedPath.Length != 0
                    ? recordedPath
                    : siblingPath ?? recordedPath;

            public string LaneNoun => Noun;

            public string BackingAssetKind => AssetKind;

            public string SaveActionText => SaveAction;
        }

        private DocumentSyncLane Lane(FakeSyncSurface surface) =>
            new DocumentSyncLane(
                surface,
                new DocumentDecisionMemory(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                w => _warnings.Add(w));

        // The fixture's layout names node "start", so the document must
        // carry a real "start" node: SPEC §A8 drops layout entries for
        // nodes that do not exist while reading
        // (WorkflowSerializer.MapLayoutNodes), and a layout key that
        // resolves to nothing makes every fixture revision collapse onto
        // one GUI-owned hash after the BuildOutput → read round trip —
        // the sync checks below would then exercise no real revision.
        private static WorkflowDocument Document(
            string title = "Test", double x = 0) =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.test",
                Title = title,
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "start", Operation = "core.start", Version = 1,
                    },
                },
                ControlEdges = new List<ControlEdge>(),
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["start"] = new LayoutNodePosition(x, 0),
                    },
                    new List<LayoutNote>()),
            }).Value!;

        private string WriteJson(WorkflowDocument document, string name)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllBytes(
                path, WorkflowDocumentFile.BuildOutput(document, null).Bytes);
            return path;
        }

        private static byte[] JsonBytes(WorkflowDocument document) =>
            WorkflowDocumentFile.BuildOutput(document, null).Bytes;

        // A lane synced to <paramref name="path"/> holding
        // <paramref name="document"/>: the link recorded, the baseline the
        // document's GUI-owned hash and the lane's current export the same
        // document — the state a previous save left behind.
        private FakeSyncSurface SyncedSurface(
            string path, WorkflowDocument document)
        {
            return new FakeSyncSurface
            {
                LinkedPathValue = path,
                Baseline = document,
                OwnedHash = WorkflowDocumentFile.GuiOwnedHash(document),
                Current = document,
                Sibling = Path.Combine(_dir, "lane.opweave.json"),
                SeedPath = Path.Combine(_dir, "lane.opweavegraph"),
            };
        }

        // The test-side coordinator over the real project root — the
        // same root DocumentSyncWorkflow.Coordinator() uses, so the
        // intent slot it names is the workflow's own.
        private static JsonSaveCoordinator TestCoordinator() =>
            new JsonSaveCoordinator(Path.GetFullPath(
                Path.Combine(Application.dataPath, "..")));

        // Fixture isolation: every intent record under the test project's
        // jsonsync directory. A record a previous test left — the pending
        // persist of an interrupted publish — would sit under the same
        // GUID slot and refuse the next save. Swept in SetUp and TearDown.
        private static void ClearIntentRecords()
        {
            var dir = TestCoordinator().IntentDirectory;
            if (!Directory.Exists(dir))
            {
                return;
            }
            foreach (var file in Directory.GetFiles(dir, "graph-*.intent.json"))
            {
                File.Delete(file);
            }
        }

        private static string IntentPathFor() =>
            TestCoordinator().IntentPathFor(FixtureGuid);

        // ── The fixture ─────────────────────────────────────────────

        [Test]
        public void FixtureDocument_SurvivesDiskRoundTrip()
        {
            // Guard for the fixture invariant the whole class depends
            // on: a Document() revision keeps its GUI-owned content —
            // the canonical workflow and the §A8 layout — through a
            // BuildOutput → read round trip, and two revisions that
            // differ in a GUI-owned member stay distinct on disk.
            var path = WriteJson(Document(), "fixture.opweave.json");
            var disk = WorkflowDocumentFile.Read(path).ParsedDocument!;
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(Document()),
                WorkflowDocumentFile.GuiOwnedHash(disk),
                "the fixture document loses GUI-owned content on a " +
                    "BuildOutput → read round trip");

            var movedPath =
                WriteJson(Document(x: 100), "fixture-moved.opweave.json");
            var moved = WorkflowDocumentFile.Read(movedPath).ParsedDocument!;
            Assert.AreNotEqual(
                WorkflowDocumentFile.GuiOwnedHash(disk),
                WorkflowDocumentFile.GuiOwnedHash(moved),
                "Document() and Document(x: 100) stay distinct " +
                    "GUI-owned revisions after the round trip");
        }

        // ── The seam's own shape ──────────────────────────────────────

        [Test]
        public void DocumentSyncOutcome_CarriesTheDocumentedMembers()
        {
            // The lane-neutral outcome is the GTK outcome verbatim —
            // member for member at the same values, so the adapter's
            // numeric mapping is the whole conversion.
            var names = Enum.GetNames(typeof(DocumentSyncOutcome));
            CollectionAssert.AreEqual(
                new[]
                {
                    "NoAction", "Cancelled", "Reloaded", "Overwritten",
                    "Saved", "Refused", "ReloadFailed", "BaselineUnavailable",
                    "PersistPending", "Imported", "Exported",
                },
                names);
            for (var i = 0; i < names.Length; i++)
            {
                Assert.AreEqual(
                    i, (int)Enum.Parse(typeof(DocumentSyncOutcome), names[i]));
            }
        }

        [Test]
        public void DocumentSyncWorkflow_DeclaresNoMutableStaticField()
        {
            // The isolation contract of T-W5.3-26: remembered decisions,
            // warned intents and every probe live on the lane, so the
            // workflow type itself may hold no mutable static field — a
            // field added without a lane home fails here.
            var fields = typeof(DocumentSyncWorkflow).GetFields(
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public);
            foreach (var field in fields)
            {
                Assert.IsTrue(
                    field.IsInitOnly || field.IsLiteral,
                    "mutable static field escaped onto the workflow: " +
                        field.Name);
            }
        }

        [Test]
        public void DocumentServicesAssembly_ReferencesNoGraphToolkit()
        {
            var referenced = typeof(DocumentSyncWorkflow).Assembly
                .GetReferencedAssemblies();
            foreach (var name in referenced)
            {
                StringAssert.DoesNotContain(
                    "GraphToolkit", name.Name ?? "",
                    "DocumentServices must stay lane-neutral");
            }
        }

        [Test]
        public void FakeExport_ProducesLaneOwnedContent_OverNonOwnedSource()
        {
            // The fake's §H7 producer contract is the GTK lane's own:
            // the lane's owned content over the base document's
            // non-owned members. A fake that returned Current verbatim
            // passed every GUI-owned hash assertion while silently
            // dropping an external metadata edit on merge — this guard
            // pins the merge direction so that defect cannot recur.
            var surface = new FakeSyncSurface { Current = Document() };
            var nonOwnedSource = Document(title: "External rename");

            var exported = surface.Export(nonOwnedSource);

            Assert.IsTrue(exported.Ok);
            Assert.AreEqual(
                "External rename", exported.Value!.Title,
                "the non-owned member comes from the base document");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                WorkflowDocumentFile.GuiOwnedHash(exported.Value!),
                "the GUI-owned projection is the lane's own");
        }

        // ── The explicit save ─────────────────────────────────────────

        [Test]
        public void Save_FirstLinkTargetAbsent_CreatesOnlyAndLinks()
        {
            var surface = new FakeSyncSurface
            {
                Current = Document(),
                Sibling = Path.Combine(_dir, "lane.opweave.json"),
                SeedPath = Path.Combine(_dir, "lane.opweavegraph"),
            };
            var lane = Lane(surface);
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(lane, _ =>
            {
                prompts++;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Saved, result.Outcome);
            Assert.IsFalse(result.PromptShown,
                "an absent first-link target creates without asking");
            Assert.AreEqual(0, prompts);
            Assert.IsTrue(File.Exists(surface.Sibling),
                "the create-only write lands at the sibling path");
            Assert.AreEqual(surface.Sibling, surface.LinkedPathValue,
                "the baseline record links the lane to the sibling");
            Assert.AreEqual(1, surface.RecordCount);
            Assert.AreEqual(1, surface.PersistCount);
            Assert.IsFalse(File.Exists(IntentPathFor()),
                "a completed publish leaves no intent record");
        }

        [Test]
        public void Save_FirstLinkTargetExists_AutomaticRefuses()
        {
            var surface = new FakeSyncSurface
            {
                Current = Document(),
                Sibling = Path.Combine(_dir, "lane.opweave.json"),
                SeedPath = Path.Combine(_dir, "lane.opweavegraph"),
            };
            var disk = Document(x: 100);
            File.WriteAllBytes(surface.Sibling!, JsonBytes(disk));
            var lane = Lane(surface);

            var result = DocumentSyncWorkflow.Save(lane, null);

            Assert.AreEqual(DocumentSyncOutcome.Refused, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.ExternalModification, result.Check.State);
            Assert.IsFalse(result.PromptShown);
            Assert.AreEqual(0, surface.LinkedPathValue.Length,
                "a refused first link records no link");
            CollectionAssert.AreEqual(
                JsonBytes(disk), File.ReadAllBytes(surface.Sibling!),
                "the file is untouched");
        }

        [Test]
        public void Save_FirstLinkTargetExists_PromptOverwriteLinks()
        {
            var surface = new FakeSyncSurface
            {
                Current = Document(),
                Sibling = Path.Combine(_dir, "lane.opweave.json"),
                SeedPath = Path.Combine(_dir, "lane.opweavegraph"),
            };
            File.WriteAllBytes(
                surface.Sibling!, JsonBytes(Document(x: 100)));
            var lane = Lane(surface);
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(lane, _ =>
            {
                prompts++;
                return DocumentSyncChoice.OverwriteJson;
            });

            Assert.AreEqual(DocumentSyncOutcome.Overwritten, result.Outcome);
            Assert.IsTrue(result.PromptShown);
            Assert.AreEqual(1, prompts);
            Assert.AreEqual(surface.Sibling, surface.LinkedPathValue);
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                WorkflowDocumentFile.GuiOwnedHash(
                    WorkflowDocumentFile.Read(surface.Sibling!)
                        .ParsedDocument!),
                "the lane's export overwrote the file");
        }

        [Test]
        public void Save_FirstLinkNoBackingPath_StaysUnlinked()
        {
            var surface = new FakeSyncSurface { Current = Document() };
            var result = DocumentSyncWorkflow.Save(Lane(surface), null);
            Assert.AreEqual(DocumentSyncOutcome.NoAction, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.Unlinked, result.Check.State);
            Assert.AreEqual(0, surface.RecordCount);
            Assert.AreEqual(0, surface.PersistCount);
        }

        [Test]
        public void Save_AlreadySynced_ReconcilesWithoutWrite()
        {
            var document = Document();
            var path = WriteJson(document, "synced.opweave.json");
            var surface = SyncedSurface(path, document);
            var bytes = File.ReadAllBytes(path);
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), _ =>
            {
                prompts++;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Saved, result.Outcome);
            Assert.IsFalse(result.PromptShown);
            Assert.AreEqual(0, prompts);
            CollectionAssert.AreEqual(
                bytes, File.ReadAllBytes(path),
                "the already-applied output reconciles without a write");
            Assert.AreEqual(1, surface.PersistCount);
        }

        [Test]
        public void Save_NonOwnedOnlyChange_MergesWithoutPrompt()
        {
            // A file that differs only in a non-GUI-owned member (title)
            // keeps the baseline projection: the save merges the lane's
            // export over it, bound to the disk revision — the carried
            // title makes the output byte-equal, so no write happens.
            var document = Document();
            var path = WriteJson(document, "merge.opweave.json");
            var retitled = Document(title: "External rename");
            File.WriteAllBytes(path, JsonBytes(retitled));
            var surface = SyncedSurface(path, document);
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), _ =>
            {
                prompts++;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Saved, result.Outcome);
            Assert.IsFalse(result.PromptShown);
            Assert.AreEqual(0, prompts,
                "a projection-equal file merges without asking");
            var disk = WorkflowDocumentFile.Read(path);
            Assert.AreEqual(
                "External rename", disk.ParsedDocument!.Title,
                "the carried member survived byte-exact");
        }

        [Test]
        public void Save_GuiOwnedExternalChange_AutomaticRefuses()
        {
            var path = WriteJson(Document(), "diverged.opweave.json");
            var surface = SyncedSurface(path, Document());
            var external = JsonBytes(Document(x: 100));
            File.WriteAllBytes(path, external);

            var result = DocumentSyncWorkflow.Save(Lane(surface), null);

            Assert.AreEqual(DocumentSyncOutcome.Refused, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.ExternalModification, result.Check.State);
            Assert.IsFalse(result.PromptShown,
                "an automatic save never prompts");
            CollectionAssert.AreEqual(
                external, File.ReadAllBytes(path),
                "the diverged file is untouched");
        }

        [Test]
        public void Save_GuiOwnedExternalChange_PromptReloadRebuilds()
        {
            var path = WriteJson(Document(), "reload.opweave.json");
            var surface = SyncedSurface(path, Document());
            var external = Document(x: 100);
            File.WriteAllBytes(path, JsonBytes(external));
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), _ =>
            {
                prompts++;
                return DocumentSyncChoice.ReloadJson;
            });

            Assert.AreEqual(DocumentSyncOutcome.Reloaded, result.Outcome);
            Assert.IsTrue(result.PromptShown);
            Assert.AreEqual(1, prompts);
            Assert.AreEqual(1, surface.RebuildCount,
                "the reload rebuilds the lane once");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(external),
                WorkflowDocumentFile.GuiOwnedHash(surface.Rebuilt!),
                "the lane rebuilt from the on-disk document");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(external),
                surface.OwnedHash,
                "the baseline moved to the reloaded document");
            Assert.AreEqual(1, surface.PersistCount);
        }

        [Test]
        public void Save_GuiOwnedExternalChange_PromptOverwritePublishes()
        {
            var path = WriteJson(Document(), "overwrite.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), _ =>
            {
                prompts++;
                return DocumentSyncChoice.OverwriteJson;
            });

            Assert.AreEqual(DocumentSyncOutcome.Overwritten, result.Outcome);
            Assert.IsTrue(result.PromptShown);
            Assert.AreEqual(1, prompts);
            var disk = WorkflowDocumentFile.Read(path);
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                WorkflowDocumentFile.GuiOwnedHash(disk.ParsedDocument!),
                "the published output is the lane's export");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                surface.OwnedHash,
                "the baseline moved to the written output");
            Assert.IsFalse(File.Exists(IntentPathFor()));
        }

        [Test]
        public void Save_ChoiceBoundToShownRevision_ChangeReprompts()
        {
            // The consent binds to the revision the prompt showed: a file
            // that changed between the prompt and the write invalidates
            // the choice and the loop presents the new revision.
            var path = WriteJson(Document(), "raced.opweave.json");
            var surface = SyncedSurface(path, Document());
            var v1 = Document(x: 100);
            var v2 = Document(x: 200);
            File.WriteAllBytes(path, JsonBytes(v1));
            var revisions = new List<string?>();
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                prompts++;
                revisions.Add(check.PresentedRevision);
                if (prompts == 1)
                {
                    File.WriteAllBytes(path, JsonBytes(v2));
                    return DocumentSyncChoice.OverwriteJson;
                }
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            Assert.AreEqual(2, prompts,
                "the invalidated choice reprompts on the new revision");
            CollectionAssert.AreEqual(
                JsonBytes(v2), File.ReadAllBytes(path),
                "the bound write never touched the new revision");
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(JsonBytes(v1)), revisions[0]);
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(JsonBytes(v2)), revisions[1]);
        }

        [Test]
        public void Save_ChoiceBoundToShownRevision_ReloadChangeReprompts()
        {
            // The same race on the Reload side: the consent binds to the
            // revision the prompt showed — a file that changed between
            // the prompt and the reload's bound re-read invalidates the
            // choice, the unseen revision is never applied and the loop
            // presents the new revision.
            var path = WriteJson(Document(), "reloadraced.opweave.json");
            var surface = SyncedSurface(path, Document());
            var v1 = Document(x: 100);
            var v2 = Document(x: 200);
            File.WriteAllBytes(path, JsonBytes(v1));
            var revisions = new List<string?>();
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                prompts++;
                revisions.Add(check.PresentedRevision);
                if (prompts == 1)
                {
                    File.WriteAllBytes(path, JsonBytes(v2));
                    return DocumentSyncChoice.ReloadJson;
                }
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            Assert.AreEqual(2, prompts,
                "the invalidated reload reprompts on the new revision");
            Assert.AreEqual(0, surface.RebuildCount,
                "the reload never applied the unseen revision");
            CollectionAssert.AreEqual(
                JsonBytes(v2), File.ReadAllBytes(path),
                "the file keeps the revision nobody reloaded");
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(JsonBytes(v1)), revisions[0]);
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(JsonBytes(v2)), revisions[1]);
        }

        [Test]
        public void Save_MissingTarget_PromptReload_FailsReload()
        {
            // A linked lane whose file vanished: the Missing conflict
            // carries no document, so a Reload answer fails the reload —
            // the write never invents a file from nothing.
            var path = Path.Combine(_dir, "gone.opweave.json");
            var surface = SyncedSurface(path, Document());

            var result = DocumentSyncWorkflow.Save(Lane(surface), _ =>
                DocumentSyncChoice.ReloadJson);

            Assert.AreEqual(DocumentSyncOutcome.ReloadFailed, result.Outcome);
            Assert.AreEqual(DocumentSyncChoice.ReloadJson, result.Choice);
            Assert.AreEqual(0, surface.RebuildCount);
            Assert.IsFalse(File.Exists(path));
        }

        [Test]
        public void Save_InvalidJsonTarget_RefusesWithoutPrompt()
        {
            // Unparseable content is never overwritten — even with
            // consent: the refusal is terminal and the prompt never runs.
            var path = WriteJson(Document(), "broken.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllText(path, "{ not json");
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), _ =>
            {
                prompts++;
                return DocumentSyncChoice.OverwriteJson;
            });

            Assert.AreEqual(DocumentSyncOutcome.Refused, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.InvalidJson, result.Check.State);
            Assert.AreEqual(0, prompts);
            Assert.AreEqual("{ not json", File.ReadAllText(path));
        }

        [Test]
        public void Save_LinkedWithoutBaseline_FailsClosed()
        {
            // No usable baseline means the SG-17 check cannot run —
            // the save refuses without guessing.
            var path = WriteJson(Document(), "nobase.opweave.json");
            var surface = new FakeSyncSurface
            {
                LinkedPathValue = path,
                Baseline = null,
                OwnedHash = null,
                Current = Document(),
            };

            var result = DocumentSyncWorkflow.Save(Lane(surface), null);

            Assert.AreEqual(
                DocumentSyncOutcome.BaselineUnavailable, result.Outcome);
            Assert.AreEqual(0, surface.PersistCount);
        }

        // ── The decision memory ───────────────────────────────────────

        [Test]
        public void Save_RememberedCancel_AutomaticAttemptRefuses()
        {
            // A decision a previous prompt made for the exact (P, R,
            // output, B) request is reused by an automatic attempt —
            // without a dialog, without touching the file.
            var path = WriteJson(Document(), "coalesced.opweave.json");
            var surface = SyncedSurface(path, Document());
            var external = JsonBytes(Document(x: 100));
            File.WriteAllBytes(path, external);
            var lane = Lane(surface);
            var prompts = 0;

            var cancelled = DocumentSyncWorkflow.Save(lane, _ =>
            {
                prompts++;
                return DocumentSyncChoice.Cancel;
            });
            Assert.AreEqual(DocumentSyncOutcome.Cancelled, cancelled.Outcome);
            Assert.AreEqual(1, prompts, "the explicit save asks once");

            var automatic = DocumentSyncWorkflow.Save(lane, null);
            Assert.AreEqual(DocumentSyncOutcome.Refused, automatic.Outcome);
            Assert.IsFalse(automatic.PromptShown,
                "the remembered decision applies with no dialog");
            CollectionAssert.AreEqual(
                external, File.ReadAllBytes(path),
                "the remembered cancel still touches nothing");
        }

        [Test]
        public void Save_RememberedOverwrite_AutomaticAttemptApplies()
        {
            // An Overwrite the prompt remembered but never applied — a
            // mid-prompt rewrite invalidated it — is applied by a later
            // automatic attempt for the exact same (P, R, output, B)
            // request, still bound to the presented revision, with no
            // dialog.
            var path = WriteJson(Document(), "reused.opweave.json");
            var surface = SyncedSurface(path, Document());
            var v1 = Document(x: 100);
            File.WriteAllBytes(path, JsonBytes(v1));
            var lane = Lane(surface);

            var prompts = 0;
            var refused = DocumentSyncWorkflow.Save(lane, _ =>
            {
                prompts++;
                File.WriteAllText(path, "{ broken");
                return DocumentSyncChoice.OverwriteJson;
            });
            Assert.AreEqual(DocumentSyncOutcome.Refused, refused.Outcome);
            Assert.AreEqual(1, prompts,
                "the invalidated overwrite ends refused, remembered");

            File.WriteAllBytes(path, JsonBytes(v1));
            var automatic = DocumentSyncWorkflow.Save(lane, null);
            Assert.AreEqual(
                DocumentSyncOutcome.Overwritten, automatic.Outcome);
            Assert.IsFalse(automatic.PromptShown,
                "the remembered overwrite applies with no dialog");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                surface.OwnedHash,
                "the remembered write moved the baseline");
        }

        [Test]
        public void Save_AppliedAction_RetiresRememberedDecisions()
        {
            // An applied action moves the path's sync state: every
            // remembered decision for the path retires — a later
            // recurrence of the identical (P, R, output, B) request is a
            // new request, so the automatic attempt refuses again
            // instead of re-applying the leaked overwrite.
            var path = WriteJson(Document(), "retired.opweave.json");
            var baseline = Document();
            var surface = SyncedSurface(path, baseline);
            var v1 = Document(x: 100);
            var v2 = Document(x: 200);
            File.WriteAllBytes(path, JsonBytes(v1));
            var lane = Lane(surface);

            // Remember (P, V1, out, B) → Overwrite without applying it.
            DocumentSyncWorkflow.Save(lane, _ =>
            {
                File.WriteAllText(path, "{ broken");
                return DocumentSyncChoice.OverwriteJson;
            });

            // An applied action on a different revision retires the
            // path's memory entirely.
            File.WriteAllBytes(path, JsonBytes(v2));
            var applied = DocumentSyncWorkflow.Save(lane, _ =>
                DocumentSyncChoice.OverwriteJson);
            Assert.AreEqual(DocumentSyncOutcome.Overwritten, applied.Outcome);

            // The identical request state recurs — the remembered
            // overwrite must be gone: the automatic attempt refuses.
            File.WriteAllBytes(path, JsonBytes(v1));
            surface.Baseline = baseline;
            surface.OwnedHash = WorkflowDocumentFile.GuiOwnedHash(baseline);
            surface.Current = baseline;
            var automatic = DocumentSyncWorkflow.Save(lane, null);
            Assert.AreEqual(DocumentSyncOutcome.Refused, automatic.Outcome,
                "a leaked remembered Overwrite would apply silently");
            CollectionAssert.AreEqual(
                JsonBytes(v1), File.ReadAllBytes(path));
        }

        // ── The intent record ─────────────────────────────────────────

        [Test]
        public void Save_BaselinePersistFails_ReportsPersistPending()
        {
            // The publish landed but the baseline persist cannot be
            // proven: the outcome is pending, the intent record stands
            // as the pending-persist state (SPEC §H7 item 3).
            var path = WriteJson(Document(), "pending.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            surface.PersistOk = false;
            var lane = Lane(surface);

            var result = DocumentSyncWorkflow.Save(lane, _ =>
                DocumentSyncChoice.OverwriteJson);

            Assert.AreEqual(
                DocumentSyncOutcome.PersistPending, result.Outcome);
            Assert.IsTrue(File.Exists(IntentPathFor()),
                "the intent record stands for the next entry's recovery");
        }

        [Test]
        public void Save_HeldIntentAfterPublish_ReconcilesOnNextEntry()
        {
            // A crash between publish and persist: the next entry's
            // recovery finds the published output on disk, proves the
            // lane's projection still matches the recorded output and
            // reconciles — baseline recorded, record cleared, no prompt.
            var path = WriteJson(Document(), "held.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            surface.PersistOk = false;
            var lane = Lane(surface);
            var pending = DocumentSyncWorkflow.Save(lane, _ =>
                DocumentSyncChoice.OverwriteJson);
            Assert.AreEqual(
                DocumentSyncOutcome.PersistPending, pending.Outcome);
            Assert.IsTrue(File.Exists(IntentPathFor()));

            surface.PersistOk = true;
            var prompts = 0;
            var recovered = DocumentSyncWorkflow.Save(lane, _ =>
            {
                prompts++;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Saved, recovered.Outcome);
            Assert.AreEqual(0, prompts,
                "the reconcile needs no prompt");
            Assert.IsFalse(File.Exists(IntentPathFor()),
                "the reconciled record is cleared");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                surface.OwnedHash,
                "the reconciled baseline is the published output");
        }

        [Test]
        public void Save_HeldIntentLaneMoved_PromptReloads()
        {
            // Same held record, but the lane's projection no longer
            // matches the recorded output — the recovery presents the
            // §H7.3 choice; Reload adopts the published JSON and clears
            // the record.
            var path = WriteJson(Document(), "heldmoved.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            surface.PersistOk = false;
            var lane = Lane(surface);
            DocumentSyncWorkflow.Save(lane, _ =>
                DocumentSyncChoice.OverwriteJson);
            Assert.IsTrue(File.Exists(IntentPathFor()));

            surface.PersistOk = true;
            surface.Current = Document(x: 300);
            var prompts = 0;
            var recovered = DocumentSyncWorkflow.Save(lane, _ =>
            {
                prompts++;
                return DocumentSyncChoice.ReloadJson;
            });

            Assert.AreEqual(DocumentSyncOutcome.Reloaded, recovered.Outcome);
            Assert.AreEqual(1, prompts,
                "the moved lane is asked");
            Assert.IsFalse(File.Exists(IntentPathFor()));
            Assert.AreEqual(1, surface.RebuildCount,
                "the reload rebuilt the lane from the published document");
        }

        [Test]
        public void Save_InvalidIntentRecord_WarnsOnceAndStays()
        {
            // A record that fails validation is reported once per record
            // identity, left untouched and never acted on: the save
            // refuses until it is resolved.
            var path = WriteJson(Document(), "invalid.opweave.json");
            var surface = SyncedSurface(path, Document());
            var intentPath = IntentPathFor();
            Directory.CreateDirectory(Path.GetDirectoryName(intentPath)!);
            File.WriteAllText(intentPath, "{ not an intent");
            var lane = Lane(surface);

            var first = DocumentSyncWorkflow.Save(lane, null);
            Assert.AreEqual(DocumentSyncOutcome.Refused, first.Outcome);
            Assert.AreEqual(1, _warnings.Count,
                "the invalid record reports once");
            var second = DocumentSyncWorkflow.Save(lane, null);
            Assert.AreEqual(DocumentSyncOutcome.Refused, second.Outcome);
            Assert.AreEqual(1, _warnings.Count,
                "the same record does not report twice");
            Assert.AreEqual(
                "{ not an intent", File.ReadAllText(intentPath),
                "the record's bytes are untouched");
        }

        // ── The open decision ─────────────────────────────────────────

        [Test]
        public void CheckOnOpen_DivergedFile_ReportsExternalModification()
        {
            var path = WriteJson(Document(), "open.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));

            var check = DocumentSyncWorkflow.CheckOnOpen(Lane(surface));

            Assert.AreEqual(
                DocumentSyncState.ExternalModification, check.State);
        }

        [Test]
        public void ResolveOnOpen_UnchangedFile_NoActionNoPrompt()
        {
            var path = WriteJson(Document(), "quiet.opweave.json");
            var surface = SyncedSurface(path, Document());
            var prompts = 0;

            var result = DocumentSyncWorkflow.ResolveOnOpen(
                Lane(surface), _ =>
                {
                    prompts++;
                    return DocumentSyncChoice.Cancel;
                });

            Assert.AreEqual(DocumentSyncOutcome.NoAction, result.Outcome);
            Assert.AreEqual(0, prompts);
            Assert.IsFalse(result.PromptShown);
        }

        [Test]
        public void ResolveOnOpen_DivergedFile_PromptOverwriteApplies()
        {
            var path = WriteJson(Document(), "openwrite.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            var prompts = 0;

            var result = DocumentSyncWorkflow.ResolveOnOpen(
                Lane(surface), _ =>
                {
                    prompts++;
                    return DocumentSyncChoice.OverwriteJson;
                });

            Assert.AreEqual(DocumentSyncOutcome.Overwritten, result.Outcome);
            Assert.AreEqual(1, prompts);
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                WorkflowDocumentFile.GuiOwnedHash(
                    WorkflowDocumentFile.Read(path).ParsedDocument!));
        }

        // ── The explicit arbitrary-path copy ──────────────────────────

        [Test]
        public void ImportJsonFrom_ValidFile_RebuildsLeavingLinkAndBaseline()
        {
            var linked = WriteJson(Document(), "linked.opweave.json");
            var surface = SyncedSurface(linked, Document());
            var import = Document(x: 100, title: "Imported");
            var importPath = Path.Combine(_dir, "elsewhere.opweave.json");
            File.WriteAllBytes(importPath, JsonBytes(import));

            var result = DocumentSyncWorkflow.ImportJsonFrom(
                Lane(surface), importPath);

            Assert.AreEqual(DocumentSyncOutcome.Imported, result.Outcome);
            Assert.AreEqual(1, surface.RebuildCount,
                "the import rebuilds the lane from the selected document");
            Assert.AreEqual(linked, surface.LinkedPathValue,
                "the link is untouched");
            Assert.AreEqual(0, surface.RecordCount,
                "the baseline record never ran");
            Assert.AreEqual(0, surface.PersistCount,
                "nothing was persisted");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(Document()),
                surface.OwnedHash,
                "the baseline is untouched");
        }

        [Test]
        public void ImportJsonFrom_MissingFile_Refuses()
        {
            var surface = SyncedSurface(
                WriteJson(Document(), "link.opweave.json"), Document());

            var result = DocumentSyncWorkflow.ImportJsonFrom(
                Lane(surface), Path.Combine(_dir, "absent.opweave.json"));

            Assert.AreEqual(DocumentSyncOutcome.Refused, result.Outcome);
            Assert.AreEqual(0, surface.RebuildCount,
                "a missing file rebuilds nothing");
        }

        [Test]
        public void ExportJsonTo_AbsentTarget_CreatesOnly()
        {
            var surface = SyncedSurface(
                WriteJson(Document(), "linked.opweave.json"), Document());
            var target = Path.Combine(_dir, "copy.opweave.json");
            var confirms = 0;

            var result = DocumentSyncWorkflow.ExportJsonTo(
                Lane(surface), target, _ =>
                {
                    confirms++;
                    return DocumentSyncChoice.Cancel;
                });

            Assert.AreEqual(DocumentSyncOutcome.Exported, result.Outcome);
            Assert.AreEqual(0, confirms,
                "an absent target creates without asking");
            Assert.IsFalse(result.PromptShown);
            var disk = WorkflowDocumentFile.Read(target);
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                WorkflowDocumentFile.GuiOwnedHash(disk.ParsedDocument!),
                "the copy carries the lane's document");
            Assert.AreEqual(0, surface.RecordCount,
                "the copy never moves the baseline");
        }

        [Test]
        public void ExportJsonTo_ExistingTarget_ConfirmedOverwriteBound()
        {
            var surface = SyncedSurface(
                WriteJson(Document(), "linked.opweave.json"), Document());
            var target = Path.Combine(_dir, "existing.opweave.json");
            File.WriteAllBytes(target, JsonBytes(Document(x: 100)));
            var confirms = 0;
            string? presented = null;

            var result = DocumentSyncWorkflow.ExportJsonTo(
                Lane(surface), target, check =>
                {
                    confirms++;
                    presented = check.PresentedRevision;
                    return DocumentSyncChoice.OverwriteJson;
                });

            Assert.AreEqual(DocumentSyncOutcome.Exported, result.Outcome);
            Assert.AreEqual(1, confirms);
            Assert.IsTrue(result.PromptShown);
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(JsonBytes(Document(x: 100))),
                presented,
                "the overwrite was bound to the shown revision");
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(surface.Current),
                WorkflowDocumentFile.GuiOwnedHash(
                    WorkflowDocumentFile.Read(target).ParsedDocument!));
        }

        [Test]
        public void ExportJsonTo_ExistingTarget_ConfirmCancel_TouchesNothing()
        {
            var surface = SyncedSurface(
                WriteJson(Document(), "linked.opweave.json"), Document());
            var target = Path.Combine(_dir, "kept.opweave.json");
            var existing = JsonBytes(Document(x: 100));
            File.WriteAllBytes(target, existing);

            var result = DocumentSyncWorkflow.ExportJsonTo(
                Lane(surface), target, _ => DocumentSyncChoice.Cancel);

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            CollectionAssert.AreEqual(
                existing, File.ReadAllBytes(target),
                "a refused confirmation writes nothing");
        }

        [Test]
        public void ExportJsonTo_OwnLinkedPath_Refused()
        {
            var linked = WriteJson(Document(), "linked.opweave.json");
            var surface = SyncedSurface(linked, Document());
            var bytes = File.ReadAllBytes(linked);

            var result = DocumentSyncWorkflow.ExportJsonTo(
                Lane(surface), linked, _ => DocumentSyncChoice.OverwriteJson);

            Assert.AreEqual(DocumentSyncOutcome.Refused, result.Outcome);
            Assert.AreEqual(0, surface.PersistCount);
            CollectionAssert.AreEqual(
                bytes, File.ReadAllBytes(linked),
                "the copy lane never targets the source of truth");
        }

        // The guard protects the file, not one spelling of its path. Where the
        // disk opens the lane's own file under the target spelling the export is
        // refused; where the spelling names no file the copy is created.
        [Test]
        public void ExportJsonTo_AnotherSpellingOfAnOwnFile_NeverOverwritesIt(
            [Values("folder link", "letter case", "unicode form")] string spelling,
            [Values] bool backingAsset)
        {
            var windows = Application.platform == RuntimePlatform.WindowsEditor;
            var folder = Path.Combine(_dir, "real");
            var link = Path.Combine(_dir, "link");
            Directory.CreateDirectory(folder);
            var made = ProjectChildWorkflowsTests.Shell(windows
                ? $"mklink /J \"{link}\" \"{folder}\""
                : $"ln -s \"{folder}\" \"{link}\"");
            Assert.AreEqual(0, made.ExitCode, "the link could not be made");
            try
            {
                var own = WriteJson(
                    Document(), Path.Combine("real", "Own-\u304c.opweave.json"));
                var surface = SyncedSurface(
                    WriteJson(Document(), "linked.opweave.json"), Document());
                surface.Current = Document(x: 50);
                if (backingAsset)
                {
                    surface.SeedPath = own;
                }
                else
                {
                    surface.LinkedPathValue = own;
                }
                var target = spelling switch
                {
                    "folder link" => Path.Combine(link, "Own-\u304c.opweave.json"),
                    "letter case" => Path.Combine(folder, "OWN-\u304c.opweave.json"),
                    _ => Path.Combine(folder, "Own-\u304b\u3099.opweave.json"),
                };
                var expected = File.Exists(target)
                    ? DocumentSyncOutcome.Refused
                    : DocumentSyncOutcome.Exported;
                var bytes = File.ReadAllBytes(own);

                var result = DocumentSyncWorkflow.ExportJsonTo(
                    Lane(surface), target, _ => DocumentSyncChoice.OverwriteJson);

                Assert.AreEqual(expected, result.Outcome);
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(own));
            }
            finally
            {
                ProjectChildWorkflowsTests.Shell(
                    windows ? $"rmdir \"{link}\"" : $"rm \"{link}\"");
            }
        }

        // ── Lane-supplied diagnostic wording ─────────────────────────

        [Test]
        public void RefusalDiagnostics_EmitLaneSuppliedWording()
        {
            // Every refusal the workflow composes names the lane through
            // the surface's own vocabulary — the fake lane calls itself
            // "document" with its own asset kind and save action, so an
            // emitted message proves nothing lane-specific is hard-coded
            // into DocumentSyncWorkflow.
            var linked = WriteJson(Document(), "wordlinked.opweave.json");
            var surface = SyncedSurface(linked, Document());
            surface.Noun = "document";
            surface.AssetKind = ".opwedoc asset";
            surface.SaveAction = "Tools > Save Document JSON";

            // The held-intent refusal names the lane's record.
            var intentPath = IntentPathFor();
            Directory.CreateDirectory(Path.GetDirectoryName(intentPath)!);
            File.WriteAllText(intentPath, "{ not an intent");
            var held = DocumentSyncWorkflow.Save(Lane(surface), null);
            Assert.AreEqual(DocumentSyncOutcome.Refused, held.Outcome);
            Assert.AreEqual(
                "the document's pending JSON sync intent record at " +
                    intentPath +
                    " was not resolved; the save is refused until it is resolved",
                held.Check.ErrorMessage);

            // The own-link refusal points at the lane's save action.
            var ownLink = DocumentSyncWorkflow.ExportJsonTo(
                Lane(surface), linked, _ => DocumentSyncChoice.OverwriteJson);
            Assert.AreEqual(DocumentSyncOutcome.Refused, ownLink.Outcome);
            Assert.AreEqual(
                "the selected path is the document's linked JSON " +
                    "source of truth — run Tools > Save Document JSON",
                ownLink.Check.ErrorMessage);

            // The own-asset refusal names the lane's asset kind.
            var ownAsset = DocumentSyncWorkflow.ExportJsonTo(
                Lane(surface), surface.SeedPath!,
                _ => DocumentSyncChoice.OverwriteJson);
            Assert.AreEqual(DocumentSyncOutcome.Refused, ownAsset.Outcome);
            Assert.AreEqual(
                "the selected path is the document's own .opwedoc asset",
                ownAsset.Check.ErrorMessage);

            // The seedless export refusal keeps the lane's subject.
            var bare = new FakeSyncSurface
            {
                Current = Document(),
                Noun = "document",
            };
            var seedless = DocumentSyncWorkflow.ExportJsonTo(
                Lane(bare), Path.Combine(_dir, "nowhere.opweave.json"),
                _ => DocumentSyncChoice.OverwriteJson);
            Assert.AreEqual(DocumentSyncOutcome.Refused, seedless.Outcome);
            Assert.AreEqual(
                "the document has no synced baseline and no asset " +
                    "name to seed a document identity from",
                seedless.Check.ErrorMessage);
        }

        // ── The presented conflict diff (T-W5.3-24) ─────────────────
        //
        // Every prompt the workflow fires is handed a check enriched
        // with the bounded baseline-relative diffs the dialog renders —
        // baseline→disk (what changed outside the lane) and
        // baseline→the lane's current document form (the lane's own
        // unsaved divergence). The payload is presentation-only: the
        // presented revision still binds the choice, and each case
        // below is independently observable.

        [Test]
        public void Save_ConflictPrompt_PresentsBaselineToDiskAndCurrentDiffs()
        {
            // The lane moved a node (x 0 → 50) while the file diverged
            // elsewhere (x 0 → 100): the prompt sees both directions.
            var path = WriteJson(Document(), "differed.opweave.json");
            var surface = SyncedSurface(path, Document());
            surface.Current = Document(x: 50);
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            DocumentSyncCheck? presented = null;

            var result = DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            var diff = presented!.ConflictDiff;
            Assert.IsNotNull(diff, "the prompt receives the conflict diff");
            var toDisk = diff!.BaselineToDisk;
            Assert.IsNotNull(toDisk, "the observed file parses — the disk side diffs");
            Assert.IsTrue(toDisk!.Compared);
            Assert.AreEqual(
                new[] { "layout|changed|$.layout.nodes[start]|start" },
                Describe(toDisk));

            var toCurrent = diff.BaselineToCurrent;
            Assert.IsNotNull(toCurrent);
            Assert.IsTrue(toCurrent!.Compared);
            Assert.AreEqual(
                new[] { "layout|changed|$.layout.nodes[start]|start" },
                Describe(toCurrent));
            var moved = toCurrent.Changes[0];
            Assert.AreEqual(
                50.0, ((JObject)moved.To!)["x"]!.ToObject<double>(),
                "the current side shows the lane's own unsaved divergence");
        }

        [Test]
        public void Save_ConflictPrompt_DiffClassifiesEveryChangeOnDisk()
        {
            // The presented baseline→disk classification is the diff
            // service's own: a metadata change, a node add, its layout
            // position and a root extension each report at their
            // identity path — and the added node's credential-named
            // parameter reaches the prompt only as "***".
            var path = WriteJson(Document(), "classified.opweave.json");
            var surface = SyncedSurface(path, Document());
            var external = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.test",
                Title = "External Title",
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "start", Operation = "core.start", Version = 1,
                    },
                    new NodeData
                    {
                        Id = "extra", Operation = "test.extra", Version = 1,
                        Parameters = new Dictionary<string, JToken>
                        {
                            ["password"] = "s3cret",
                        },
                    },
                },
                ControlEdges = new List<ControlEdge>(),
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["start"] = new LayoutNodePosition(0, 0),
                        ["extra"] = new LayoutNodePosition(7, 3),
                    },
                    new List<LayoutNote>()),
                Extensions = new Dictionary<string, JToken>
                {
                    ["x-owner"] = "external-system",
                },
            }).Value!;
            File.WriteAllBytes(path, JsonBytes(external));
            DocumentSyncCheck? presented = null;

            DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            var toDisk = presented!.ConflictDiff!.BaselineToDisk!;
            Assert.IsTrue(toDisk.Compared);
            Assert.AreEqual(
                new[]
                {
                    "metadata|changed|$.title|",
                    "node|added|$.nodes[extra]|extra",
                    "layout|added|$.layout.nodes[extra]|extra",
                    "extension|added|$.x-owner|",
                },
                Describe(toDisk));

            var added = FindChange(toDisk, "$.nodes[extra]")!;
            var payload = added.To!.ToString();
            StringAssert.Contains("\"***\"", payload);
            StringAssert.DoesNotContain("s3cret", payload);
        }

        [Test]
        public void Save_MissingTarget_PromptPresentsCurrentDiffOnly()
        {
            // A vanished file carries no text: only the lane side of the
            // diff can render.
            var path = Path.Combine(_dir, "gone.opweave.json");
            var surface = SyncedSurface(path, Document());
            surface.Current = Document(x: 50);
            DocumentSyncCheck? presented = null;

            DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            var diff = presented!.ConflictDiff;
            Assert.IsNotNull(diff);
            Assert.IsNull(diff!.BaselineToDisk,
                "a missing file has no text to diff");
            var toCurrent = diff.BaselineToCurrent;
            Assert.IsNotNull(toCurrent);
            Assert.AreEqual(
                new[] { "layout|changed|$.layout.nodes[start]|start" },
                Describe(toCurrent!));
        }

        [Test]
        public void Save_FirstLinkConflict_PromptPresentsNoDiff()
        {
            // A first link has no baseline — nothing can be diffed and
            // the prompt degrades to the pre-T-W5.3-24 wording.
            var surface = new FakeSyncSurface
            {
                Current = Document(),
                Sibling = Path.Combine(_dir, "lane.opweave.json"),
                SeedPath = Path.Combine(_dir, "lane.opweavegraph"),
            };
            File.WriteAllBytes(
                surface.Sibling!, JsonBytes(Document(x: 100)));
            DocumentSyncCheck? presented = null;

            var result = DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            Assert.IsNull(presented!.ConflictDiff,
                "a first link has no baseline — no diff to present");
        }

        [Test]
        public void Save_StaleChoiceReprompt_PresentsTheNewRevisionDiff()
        {
            // The consent binds to the revision the prompt showed — and
            // so does the diff: an invalidated overwrite reprompts with
            // a diff of the NEW revision, never the raced one.
            var path = WriteJson(Document(), "racediff.opweave.json");
            var surface = SyncedSurface(path, Document());
            var v1 = Document(x: 100);
            var v2 = Document(x: 200);
            File.WriteAllBytes(path, JsonBytes(v1));
            var diffs = new List<DocumentConflictDiff?>();
            var prompts = 0;

            var result = DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                prompts++;
                diffs.Add(check.ConflictDiff);
                if (prompts == 1)
                {
                    File.WriteAllBytes(path, JsonBytes(v2));
                    return DocumentSyncChoice.OverwriteJson;
                }
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            Assert.AreEqual(2, prompts);
            Assert.IsNotNull(diffs[0]);
            Assert.IsNotNull(diffs[1]);
            var first = FindChange(
                diffs[0]!.BaselineToDisk!, "$.layout.nodes[start]")!;
            Assert.AreEqual(
                100.0, ((JObject)first.To!)["x"]!.ToObject<double>(),
                "the first prompt diffs the revision it presented");
            var second = FindChange(
                diffs[1]!.BaselineToDisk!, "$.layout.nodes[start]")!;
            Assert.AreEqual(
                200.0, ((JObject)second.To!)["x"]!.ToObject<double>(),
                "the reprompt diffs the new revision, not the raced one");
        }

        [Test]
        public void Save_UnemittableExport_PromptPresentsDiskDiffOnly()
        {
            // The lane's export refuses: the current side cannot be
            // produced, while the (unchanged) file still diffs and
            // classifies nothing.
            var path = WriteJson(Document(), "unemittable.opweave.json");
            var surface = SyncedSurface(path, Document());
            surface.ExportOverride = _ => Result<WorkflowDocument>.Failure(
                ErrorCodes.Create(
                    ErrorCodes.OW_UNITY_002, "test export refusal"));
            DocumentSyncCheck? presented = null;

            var result = DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.UnemittableDocument, presented!.State);
            var diff = presented.ConflictDiff;
            Assert.IsNotNull(diff);
            Assert.IsTrue(
                diff!.BaselineToDisk!.Compared,
                "the unchanged file still diffs — it classifies nothing");
            Assert.IsEmpty(diff.BaselineToDisk.Changes);
            Assert.IsNull(diff.BaselineToCurrent,
                "the lane cannot produce a document — no current side");
        }

        [Test]
        public void Save_ConflictPrompt_ThrowingLaneExport_KeepsTheDiskDiff()
        {
            // "Never faults the prompt" covers a lane Export that throws
            // instead of reporting Result failure: only the lane
            // direction degrades; the disk diff still reaches the
            // prompt. The fault lands on exactly the diff builder's
            // call — Export(baseline): the save path's own export (the
            // decision key's prepared build over the disk document)
            // runs first, unguarded, and still succeeds.
            var baseline = Document();
            var path = WriteJson(baseline, "throwexport.opweave.json");
            var surface = SyncedSurface(path, baseline);
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            surface.ExportThrowOnSource = baseline;
            DocumentSyncCheck? presented = null;

            var result = DocumentSyncWorkflow.Save(Lane(surface), check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            var diff = presented!.ConflictDiff;
            Assert.IsNotNull(diff,
                "a throwing lane export must not fault the prompt");
            Assert.IsTrue(diff!.BaselineToDisk!.Compared);
            Assert.AreEqual(
                new[] { "layout|changed|$.layout.nodes[start]|start" },
                Describe(diff.BaselineToDisk));
            Assert.IsNull(diff.BaselineToCurrent,
                "only the throwing direction degrades");
        }

        [Test]
        public void ResolveOnOpen_DivergedFile_PromptPresentsBothDiffs()
        {
            // The open-time prompt carries the same payload the save
            // prompt does.
            var path = WriteJson(Document(), "opendiff.opweave.json");
            var surface = SyncedSurface(path, Document());
            surface.Current = Document(x: 50);
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            DocumentSyncCheck? presented = null;

            var result = DocumentSyncWorkflow.ResolveOnOpen(
                Lane(surface), check =>
                {
                    presented = check;
                    return DocumentSyncChoice.Cancel;
                });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result.Outcome);
            var diff = presented!.ConflictDiff;
            Assert.IsNotNull(diff);
            Assert.IsTrue(diff!.BaselineToDisk!.Compared);
            Assert.AreEqual(
                new[] { "layout|changed|$.layout.nodes[start]|start" },
                Describe(diff.BaselineToDisk));
            Assert.IsTrue(diff.BaselineToCurrent!.Compared);
        }

        [Test]
        public void ResolveOnOpen_InvalidJson_PresentsUnreadableDiskSide()
        {
            // An unparseable file can be read as text but not diffed:
            // the disk side reports Unreadable honestly instead of
            // pretending a classification.
            var path = WriteJson(Document(), "brokenjson.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllText(path, "{ not json");
            DocumentSyncCheck? presented = null;

            DocumentSyncWorkflow.ResolveOnOpen(Lane(surface), check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            var diff = presented!.ConflictDiff;
            Assert.IsNotNull(diff);
            Assert.IsFalse(
                diff!.BaselineToDisk!.Compared,
                "unparseable content cannot be diffed");
            Assert.AreEqual(
                DocumentDiffSide.Unreadable,
                diff.BaselineToDisk.CandidateSide);
            Assert.IsNotNull(diff.BaselineToCurrent);
        }

        [Test]
        public void Save_HeldIntentLaneMoved_RecoveryPromptPresentsDiff()
        {
            // The crash-recovery §H7.3 choice carries the same payload:
            // baseline→the intent's published output on disk, and
            // baseline→the lane's moved content.
            var path = WriteJson(Document(), "helddiff.opweave.json");
            var surface = SyncedSurface(path, Document());
            File.WriteAllBytes(path, JsonBytes(Document(x: 100)));
            surface.PersistOk = false;
            var lane = Lane(surface);
            DocumentSyncWorkflow.Save(lane, _ => DocumentSyncChoice.OverwriteJson);
            Assert.IsTrue(File.Exists(IntentPathFor()));

            surface.PersistOk = true;
            surface.Current = Document(x: 300);
            DocumentSyncCheck? presented = null;
            var recovered = DocumentSyncWorkflow.Save(lane, check =>
            {
                presented = check;
                return DocumentSyncChoice.Cancel;
            });

            Assert.AreEqual(DocumentSyncOutcome.Cancelled, recovered.Outcome);
            var diff = presented!.ConflictDiff;
            Assert.IsNotNull(diff,
                "the recovery prompt carries the same payload");
            Assert.IsTrue(diff!.BaselineToDisk!.Compared);
            Assert.IsTrue(diff.BaselineToCurrent!.Compared);
        }

        [Test]
        public void ConflictDiffText_Format_BoundsTheRenderedSection()
        {
            // The rendered section caps at MaxEntriesPerSection lines
            // plus the overflow marker — an oversized diff cannot grow
            // the dialog without bound, and a missing direction renders
            // no section at all.
            var nodes = new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
            };
            var positions = new Dictionary<string, LayoutNodePosition>
            {
                ["start"] = new LayoutNodePosition(0, 0),
            };
            for (var i = 0; i < 12; i++)
            {
                var id = "extra" + i.ToString("00");
                nodes.Add(new NodeData
                {
                    Id = id, Operation = "test.extra", Version = 1,
                });
                positions[id] = new LayoutNodePosition(i, i);
            }
            var big = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.test",
                Title = "Test",
                Nodes = nodes,
                ControlEdges = new List<ControlEdge>(),
                Layout = new LayoutInfo(positions, new List<LayoutNote>()),
            }).Value!;
            var result = WorkflowDocumentDiff.Compare(
                WorkflowSerializer.Write(Document()),
                WorkflowSerializer.Write(big));
            Assert.IsTrue(result.Compared);
            Assert.Greater(
                result.Changes.Count,
                DocumentConflictDiffText.MaxEntriesPerSection);

            var section = DocumentConflictDiffText.Format(
                new DocumentConflictDiff(result, null),
                "Changed on disk since the last sync:",
                "Changed in this graph since the last sync:")!;

            var lines = section.Split('\n');
            Assert.AreEqual(
                1 + DocumentConflictDiffText.MaxEntriesPerSection + 1,
                lines.Length,
                "header + bounded entries + the overflow marker line");
            StringAssert.Contains(
                "… and " +
                    (result.Changes.Count -
                        DocumentConflictDiffText.MaxEntriesPerSection) +
                    " more",
                section);
            StringAssert.DoesNotContain(
                "Changed in this graph", section,
                "a missing direction renders no section");
        }

        [Test]
        public void ConflictDiffText_Format_UnreadableSideSaysSo()
        {
            var unreadable = WorkflowDocumentDiff.Compare(
                WorkflowSerializer.Write(Document()), "{ not json");
            var diff = new DocumentConflictDiff(unreadable, null);

            var section = DocumentConflictDiffText.Format(
                diff, "Changed on disk:", "Changed in this lane:")!;

            StringAssert.Contains("Changed on disk:", section);
            StringAssert.Contains("could not be compared", section);
        }

        [Test]
        public void ConflictDiffText_Format_NothingToShowRendersNull()
        {
            Assert.IsNull(
                DocumentConflictDiffText.Format(null, "Disk:", "Lane:"));
            Assert.IsNull(
                DocumentConflictDiffText.Format(
                    new DocumentConflictDiff(null, null), "Disk:", "Lane:"));
        }

        [Test]
        public void ConflictDiffText_RenderChange_NeverEmitsRawSecrets()
        {
            // Every change value arrives already CredentialMask-masked:
            // a credential-named parameter renders "***" — the raw
            // secret never reaches the dialog text (non-goal honored).
            var result = WorkflowDocumentDiff.Compare(
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", " +
                    "\"nodes\": [ { \"id\": \"n\", \"operation\": \"op\", " +
                    "\"version\": 1, \"parameters\": " +
                    "{ \"password\": \"s3cret\" } } ] }",
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", " +
                    "\"nodes\": [ { \"id\": \"n\", \"operation\": \"op\", " +
                    "\"version\": 1, \"parameters\": " +
                    "{ \"password\": \"hunter9\" } } ] }");
            var change = FindChange(
                result, "$.nodes[n].parameters[password]")!;

            var line = DocumentConflictDiffText.RenderChange(change);

            StringAssert.Contains("***", line);
            StringAssert.DoesNotContain("s3cret", line);
            StringAssert.DoesNotContain("hunter9", line);
        }

        [Test]
        public void ConflictDiffText_RenderChange_MalformedElementsNeverEmitRawSecrets()
        {
            // A parseable but malformed element has no string identity,
            // so its path names it by content: a non-string node id, an
            // object tag, and edges and a binding without string
            // endpoints all label masked — the raw secret reaches no
            // rendered path, no rendered value and no summary path.
            var result = WorkflowDocumentDiff.Compare(
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\" }",
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", " +
                    "\"tags\": [ { \"password\": \"tagsecret\" } ], " +
                    "\"nodes\": [ { \"id\": 7, \"parameters\": " +
                    "{ \"token\": \"hunter2\" } } ], " +
                    "\"controlEdges\": [ { \"from\": 1, \"to\": \"n\", " +
                    "\"secret\": \"edgesecret\" } ], " +
                    "\"dataEdges\": [ { \"from\": 1, \"to\": 2, " +
                    "\"auth\": \"datasecret\" } ], " +
                    "\"inputBindings\": [ { \"fromInput\": 3, " +
                    "\"apiKey\": \"bindsecret\" } ], " +
                    "\"x-https://user:pass@host/r\": 1 }");
            Assert.IsTrue(result.Compared);
            Assert.IsNotNull(
                FindChange(
                    result, "$.nodes[{\"id\":7,\"parameters\":{\"token\":\"***\"}}]"),
                "the malformed node keeps a content label — masked");

            var lines = string.Join("\n", RenderAll(result));
            var summary = result.ToSummaryJson();

            StringAssert.Contains("***", lines);
            foreach (var secret in new[]
                { "hunter2", "tagsecret", "edgesecret", "datasecret", "bindsecret" })
            {
                StringAssert.DoesNotContain(secret, lines);
                StringAssert.DoesNotContain(secret, summary);
            }
            // A member name is document structure the service keeps
            // as written; the dialog line still masks a URL credential
            // it carries.
            StringAssert.Contains("x-https://***@host/r", lines);
            StringAssert.DoesNotContain("user:pass", lines);
        }

        [Test]
        public void ConflictDiffText_RenderChange_EscapesControlCharactersInPath()
        {
            var jsonId = "bad" + (char)92 + "nnode" + (char)92 + "t" +
                (char)92 + "u0001";
            var result = WorkflowDocumentDiff.Compare(
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\" }",
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", " +
                    "\"nodes\": [ { \"id\": \"" + jsonId + "\", " +
                    "\"operation\": \"op\", \"version\": 1 } ] }");
            Assert.IsTrue(result.Compared);

            var lines = RenderAll(result);
            var joined = string.Join("\n", lines);

            StringAssert.Contains(jsonId, joined);
            foreach (var line in lines)
            {
                Assert.AreEqual(-1, line.IndexOfAny(new[]
                    { '\n', '\r', '\t', '\u0001', '\u2028', '\u2029' }),
                    "rendered dialog lines remain single-line escaped text");
            }
        }

        [Test]
        public void ConflictDiffText_RenderChange_EscapesControlCharactersInValues()
        {
            var escapedTitle = "bad" + (char)92 + "u2028line" + (char)92 +
                "u007fend";
            var result = WorkflowDocumentDiff.Compare(
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\" }",
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", " +
                    "\"title\": \"" + escapedTitle + "\" }");
            Assert.IsTrue(result.Compared);

            var lines = RenderAll(result);
            var joined = string.Join("\n", lines);

            StringAssert.Contains(escapedTitle, joined);
            foreach (var line in lines)
            {
                Assert.AreEqual(-1, line.IndexOfAny(new[]
                    { '\u0001', '\u007f', '\u2028', '\u2029' }),
                    "rendered dialog values remain single-line escaped text");
            }
        }

        [Test]
        public void ConflictDiffText_RenderChange_ScalarAddRemoveShowsTheValue()
        {
            // A tracked scalar written on one side only is a content
            // change with one missing side: the line shows the value
            // that exists, and the presence transition reads as a
            // state change, never as a quoted string change.
            const string without = "{ \"schemaVersion\": \"1.0\", \"id\": \"w\" }";
            const string with =
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", \"title\": \"Build\" }";

            Assert.AreEqual(
                new[]
                {
                    "changed presence of $.title: absent -> nonEmpty",
                    "changed $.title: (none) -> \"Build\"",
                },
                RenderAll(WorkflowDocumentDiff.Compare(without, with)));
            Assert.AreEqual(
                new[]
                {
                    "changed presence of $.title: nonEmpty -> absent",
                    "changed $.title: \"Build\" -> (none)",
                },
                RenderAll(WorkflowDocumentDiff.Compare(with, without)));
        }

        [Test]
        public void ConflictDiffText_RenderChange_TruncationKeepsSurrogatePairsWhole()
        {
            // A cut landing inside a UTF-16 surrogate pair steps back one
            // char: neither a capped value nor a capped path ends on a
            // lone surrogate half.
            var title = new string('a', 77) + "\U0001F600tail";
            var id = new string('b', 70) + "\U0001F600tail";
            var result = WorkflowDocumentDiff.Compare(
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\" }",
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", " +
                    "\"title\": \"" + title + "\", \"nodes\": [ { \"id\": \"" +
                    id + "\", \"operation\": \"op\", \"version\": 1 } ] }");
            var strictUtf8 = new UTF8Encoding(false, true);

            var lines = RenderAll(result);

            Assert.Contains(
                "changed $.title: (none) -> \"" + new string('a', 77) + "…",
                lines);
            StringAssert.StartsWith(
                "added $.nodes[" + new string('b', 70) + "…: ",
                lines[lines.Length - 1]);
            foreach (var line in lines)
            {
                Assert.DoesNotThrow(
                    () => strictUtf8.GetBytes(line),
                    "a rendered line holds a lone surrogate: " + line);
            }
        }

        private static string[] RenderAll(DocumentDiffResult result)
        {
            var lines = new List<string>(result.Changes.Count);
            foreach (var change in result.Changes)
            {
                lines.Add(DocumentConflictDiffText.RenderChange(change));
            }
            return lines.ToArray();
        }

        private static string[] Describe(DocumentDiffResult result)
        {
            var lines = new List<string>(result.Changes.Count);
            foreach (var change in result.Changes)
            {
                lines.Add(
                    WorkflowDocumentDiff.CategoryName(change.Category) + "|" +
                    WorkflowDocumentDiff.KindName(change.Kind) + "|" +
                    change.Path + "|" + (change.NodeId ?? ""));
            }
            return lines.ToArray();
        }

        private static DocumentChange? FindChange(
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
