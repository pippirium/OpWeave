#nullable enable

// T-W5.1-04 [Edit] tests (SPEC §H9, §H7 item 3, §0.6 SG-17): the legacy
// document lane's window lifecycle — creation, open, the explicit save,
// the close/quit unsaved prompt semantics, the open and focus checks,
// the arbitrary-path import/export and the one-session prompt memory.
// Every write path runs through DocumentSyncWorkflow (no second
// orchestration); the scripted ConflictChoiceProvider stands in for the
// modal a batch session cannot show. Temporary workflow documents live
// under Temp/ and are removed by the fixture; intent records the
// writes leave behind are removed per bound identity.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using UnityEditor;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
using UnityEngine.UIElements;

namespace OpWeave.LegacyEditor.Tests
{
    internal sealed class LegacyEditorWindowTests
    {
        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        private string _dir = null!;
        private string _root = null!;
        private readonly List<LegacyWorkflowWindow> _windows =
            new List<LegacyWorkflowWindow>();
        private readonly List<string> _identities = new List<string>();
        private int _promptCount;
        private int _exportPromptCount;

        [SetUp]
        public void SetUp()
        {
            _root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            _dir = Path.GetFullPath(Path.Combine(
                _root, "Temp", "OpWeaveLegacyEditorTests"));
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            Directory.CreateDirectory(_dir);
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
            // The lifecycle runs on detached windows — no Show, so the
            // tests run identically on a -batchmode -nographics lane
            // (SPEC §H9 テスト: an Ignored result is not evidence).
            LegacyEditorCommands.WindowPresenter = _ => { };
            _promptCount = 0;
            _exportPromptCount = 0;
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
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
            ClearIntentRecords();
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        // ── Fixture plumbing ─────────────────────────────────────────

        // A bound window keeps its identity key stable; the test
        // registers it for intent-record cleanup.
        private LegacyWorkflowWindow Track(LegacyWorkflowWindow window)
        {
            _windows.Add(window);
            if (window.IdentityKey is { } key && !_identities.Contains(key))
            {
                _identities.Add(key);
            }
            return window;
        }

        private void ClearIntentRecords()
        {
            var coordinator = new JsonSaveCoordinator(_root);
            foreach (var key in _identities)
            {
                var intent = coordinator.IntentPathFor(key);
                if (File.Exists(intent))
                {
                    File.Delete(intent);
                }
            }
            _identities.Clear();
        }

        private string StoredPath(string fileName) =>
            LegacyEditorCommands.ToStoredPath(Path.Combine(_dir, fileName));

        private string FullPath(string stored) =>
            LegacyEditorCommands.FullPathOf(stored);

        private void WriteDocument(string stored, WorkflowDocument doc)
        {
            var full = FullPath(stored);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, s_utf8.GetBytes(WorkflowSerializer.Write(doc)));
        }

        private byte[] ReadBytes(string stored) => File.ReadAllBytes(FullPath(stored));

        private static Result<WorkflowDocument> ReadDocument(string stored) =>
            WorkflowSerializer.Read(
                File.ReadAllText(LegacyEditorCommands.FullPathOf(stored)));

        // The fixture document: one core.start plus one operation node
        // and a layout entry for each (SPEC §A8 drops layout keys whose
        // node is absent, so every positioned id names a real node).
        private static WorkflowDocument Doc(
            string title = "Test", double x = 0, string id = "workflow.test") =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = id,
                Title = title,
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "start", Operation = "core.start", Version = 1,
                    },
                    new NodeData
                    {
                        Id = "work", Operation = "test.work", Version = 1,
                    },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "work"),
                },
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["start"] = new LayoutNodePosition(x, 0),
                        ["work"] = new LayoutNodePosition(200, 0),
                    },
                    new List<LayoutNote>()),
            }).Value!;

        // A hand-formatted document in the §A3 writer's member shape:
        // member order and member-level whitespace match the writer, so
        // an unchanged save reconciles byte-exact, while the carried
        // members hold hand formatting inside their raw values — an
        // explicit null, an x-* object with interior whitespace the
        // writer never emits, a second x-* array with odd spacing, and
        // the full presence surface (inputs/outputs/inputBindings and
        // layout.notes). The unknown members the lane preserves are the
        // x-* extension members — a non-x-* unknown member is refused by
        // the reader (OW-WF-006), never silently carried.
        private static string PreservationJson(out WorkflowDocument doc)
        {
            var data = new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.keep",
                TitlePresence = MemberPresence.Null,
                InputsPresence = MemberPresence.Present,
                Inputs = new List<WorkflowInput>
                {
                    new WorkflowInput("threshold", "core.Float", true),
                },
                OutputsPresence = MemberPresence.Present,
                Outputs = new List<WorkflowOutput>
                {
                    new WorkflowOutput("result", new PortRef("work", "out")),
                },
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "start", Operation = "core.start", Version = 1,
                    },
                    new NodeData
                    {
                        Id = "work", Operation = "test.work", Version = 1,
                    },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "work"),
                },
                InputBindingsPresence = MemberPresence.Present,
                InputBindings = new List<InputBinding>
                {
                    new InputBinding("threshold", new PortRef("work", "in")),
                },
                LayoutPresence = MemberPresence.Present,
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["start"] = new LayoutNodePosition(0, 0),
                        ["work"] = new LayoutNodePosition(200, 0),
                    },
                    new List<LayoutNote>
                    {
                        new LayoutNote("n1", 10, 20, "keep me"),
                    }),
                Extensions = new Dictionary<string, JToken>(StringComparer.Ordinal)
                {
                    ["x-vendor-meta"] = JToken.Parse("{\"signed\":true}"),
                    ["x-vendor-seq"] = JToken.Parse("[1,2,3]"),
                },
            };
            doc = WorkflowDocument.Create(data).Value!;
            var written = WorkflowSerializer.Write(doc);
            return written
                .Replace(
                    doc.Extensions["x-vendor-meta"].CanonicalText,
                    "{\n          \"signed\":  true\n        }")
                .Replace(
                    doc.Extensions["x-vendor-seq"].CanonicalText,
                    "[ 1, 2 ,3 ]");
        }

        private LegacyWorkflowWindow OpenWindow(string stored)
        {
            var window = LegacyEditorCommands.OpenForPath(stored, null);
            Assert.IsNotNull(window, "the document window did not open");
            return Track(window!);
        }

        private Func<DocumentSyncCheck, DocumentSyncChoice> Scripted(
            DocumentSyncChoice answer) => check =>
        {
            _promptCount++;
            return answer;
        };

        // ── Creation (SPEC §H9 仕様 2) ──────────────────────────────

        [Test]
        public void NewWorkflow_CreatesSeededDocument_AndPublishesCreateOnly()
        {
            var target = Path.Combine(_dir, "fresh.opweave.json");
            LegacyEditorCommands.NewPathProvider = () => target;
            var window = LegacyEditorCommands.NewWorkflow();
            Assert.IsNotNull(window, "NewWorkflow produced no window");
            Track(window!);
            var stored = window!.BoundPath;
            Assert.IsTrue(File.Exists(FullPath(stored)),
                "the create-only publish did not write the file");
            var doc = ReadDocument(stored).Value!;
            Assert.IsNotNull(doc, "the written file does not parse");
            Assert.AreEqual(1, doc.Nodes.Count,
                "a new workflow must carry exactly one node");
            Assert.AreEqual("core.start", doc.Nodes[0].Operation);
            // §H9 仕様 2: the file-name-derived identity follows the
            // same rule as the GTK lane's first creation — the whole
            // ".opweave.json" suffix is the file's extension, so
            // "fresh.opweave.json" seeds "fresh", never "fresh.opweave".
            Assert.AreEqual("fresh", doc.Id,
                "the seed id comes from the file stem");
            Assert.AreEqual("fresh", doc.Title,
                "the seed title comes from the file stem");
            Assert.IsFalse(window.hasUnsavedChanges,
                "a just-written document must read clean");
        }

        [Test]
        public void NewWorkflow_ExistingFile_IsRefused()
        {
            var stored = StoredPath("taken.opweave.json");
            WriteDocument(stored, Doc());
            var before = ReadBytes(stored);
            LegacyEditorCommands.NewPathProvider = () => FullPath(stored);
            var window = LegacyEditorCommands.NewWorkflow();
            Assert.IsNull(window, "creation over an existing file must be refused");
            Assert.AreEqual(before, ReadBytes(stored),
                "the existing file must be left untouched");
        }

        [Test]
        public void NewWorkflow_RacedFile_IsRefusedByPublish()
        {
            // The friendly pre-check passes, a file lands inside the
            // lock's absence window — the create-only publish must still
            // refuse and the document must not be silently discarded.
            var stored = StoredPath("raced.opweave.json");
            LegacyEditorCommands.NewPathProvider = () => FullPath(stored);
            LegacyJsonSync.AbsenceProbe = path => WriteDocument(stored, Doc());
            var window = LegacyEditorCommands.NewWorkflow();
            Assert.IsNotNull(window,
                "a refused race keeps the window with its unsaved document");
            Track(window!);
            Assert.IsTrue(window!.hasUnsavedChanges,
                "the unwritten document must stay marked unsaved");
            Assert.AreEqual("workflow.test", ReadDocument(stored).Value!.Id,
                "the raced file must not be overwritten by the seed");
        }

        // ── Open (SPEC §H9 仕様 3/4) ────────────────────────────────

        [Test]
        public void OpenForPath_ExistingFile_OpensSynced_NotDirty()
        {
            var stored = StoredPath("open.opweave.json");
            WriteDocument(stored, Doc(title: "Opened"));
            var window = OpenWindow(stored);
            window.PerformOpenCheck();
            Assert.AreEqual("workflow.test", window.Document!.Id);
            Assert.IsFalse(window.hasUnsavedChanges,
                "a freshly opened in-sync document must read clean");
            Assert.AreEqual(1, window.OpenChecksPerformed);
            Assert.AreEqual(0, window.OpenDialogsShown,
                "an unchanged file must not prompt");
        }

        [Test]
        public void OpenForPath_SecondOpen_FocusesTheSameWindow()
        {
            var stored = StoredPath("once.opweave.json");
            WriteDocument(stored, Doc());
            var first = OpenWindow(stored);
            var second = LegacyEditorCommands.OpenForPath(stored, null);
            Assert.AreSame(first, second,
                "one window per document path — a second open focuses it");
        }

        [Test]
        public void OpenForPath_UnparseableFile_IsRefused()
        {
            var stored = StoredPath("broken.opweave.json");
            File.WriteAllText(FullPath(stored), "{ not a workflow");
            var window = LegacyEditorCommands.OpenForPath(stored, null);
            Assert.IsNull(window,
                "an unparseable file is never edited (SPEC §0.6 SG-17)");
        }

        [Test]
        public void OpenForPath_InvalidStartCount_RendersUnchanged_NeverRewrites()
        {
            // A v1-invalid document (two core.start nodes) opens
            // unchanged: open must never add, delete or rewrite nodes.
            var doc = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.twostart",
                Title = "Two starts",
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "a", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "b", Operation = "core.start", Version = 1 },
                },
                ControlEdges = new List<ControlEdge>(),
            }).Value!;
            var stored = StoredPath("twostart.opweave.json");
            WriteDocument(stored, doc);
            var before = ReadBytes(stored);
            var window = OpenWindow(stored);
            window.PerformOpenCheck();
            Assert.AreEqual(2, window.Document!.Nodes.Count,
                "open must not drop the second start node");
            Assert.AreEqual(before, ReadBytes(stored),
                "open must never write the file");
        }

        [Test]
        public void OpenForPath_FailedOpen_LeavesNoBinding_AndRetryOpens()
        {
            // §H9 仕様 1: a refused open must bind nothing — a pending
            // path that outlives the refusal leaves a document-less
            // shell claiming it: the registry matches the dead window,
            // every later open just focuses it without reading the
            // file, and the serialized field carries the phantom
            // binding across a domain reload.
            var stored = StoredPath("retry.opweave.json");
            File.WriteAllText(FullPath(stored), "{ not a workflow");
            var shell = Track(
                ScriptableObject.CreateInstance<LegacyWorkflowWindow>());
            Assert.IsNull(LegacyEditorCommands.OpenForPath(stored, shell),
                "an unparseable file is refused (SPEC §0.6 SG-17)");
            Assert.AreEqual("", shell.BoundPath,
                "a failed open must not bind the shell to the path");
            Assert.IsNull(shell.Document);
            Assert.IsNull(LegacyEditorCommands.FindWindowFor(stored),
                "a document-less window never claims the path");
            WriteDocument(stored, Doc(title: "Recovered"));
            var opened = LegacyEditorCommands.OpenForPath(stored, shell);
            Assert.AreSame(shell, opened,
                "the still-unbound shell reuses itself for the retry");
            Assert.IsNotNull(opened!.Document,
                "the retry reads the now-valid file");
            Assert.AreEqual("Recovered", opened!.Document!.Title);
            Assert.AreEqual(stored, opened!.BoundPath);
            Assert.AreSame(opened, LegacyEditorCommands.FindWindowFor(stored));
        }

        [Test]
        public void NewWorkflow_AfterFailedOpen_DocumentlessShellDoesNotRefuse()
        {
            // The phantom binding's other face: a failed open leaves a
            // document-less shell that must not read as "already open"
            // to a create targeting the same path. The failed file is
            // removed first so only the dead window's claim could
            // refuse the create.
            var stored = StoredPath("created-after-fail.opweave.json");
            File.WriteAllText(FullPath(stored), "{ not a workflow");
            var shell = Track(
                ScriptableObject.CreateInstance<LegacyWorkflowWindow>());
            Assert.IsNull(LegacyEditorCommands.OpenForPath(stored, shell));
            File.Delete(FullPath(stored));
            LegacyEditorCommands.NewPathProvider = () => FullPath(stored);
            var window = LegacyEditorCommands.NewWorkflow();
            Assert.IsNotNull(window,
                "a document-less shell must not refuse creation");
            Track(window!);
            Assert.AreNotSame(shell, window,
                "the phantom 'already open' answer must not return the dead shell");
            Assert.IsTrue(File.Exists(FullPath(stored)),
                "the create-only publish wrote the file");
            Assert.AreEqual(1, ReadDocument(stored).Value!.Nodes.Count,
                "the created document is the seeded one");
        }

        // ── Save (SPEC §H9 仕様 8, §H7 item 3) ──────────────────────

        [Test]
        public void SaveDocument_Unchanged_ReconcilesWithoutWrite()
        {
            // The shared workflow's byte-equal reconcile reports Saved —
            // the merge produced bytes identical to the disk revision,
            // so the baseline re-records and nothing is published
            // (DocumentSyncWorkflow.MergeLocked; the shared test
            // Save_AlreadySynced_ReconcilesWithoutWrite asserts Saved).
            var stored = StoredPath("clean.opweave.json");
            WriteDocument(stored, Doc());
            var before = ReadBytes(stored);
            var window = OpenWindow(stored);
            var result = window.SaveDocument();
            Assert.IsNotNull(result);
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome);
            Assert.AreEqual(before, ReadBytes(stored),
                "an unchanged document is never written");
        }

        [Test]
        public void SaveDocument_ChangedDocument_WritesAndRecordsBaseline()
        {
            var stored = StoredPath("edit.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            var changed = Doc(title: "Moved", x: 99);
            window.RebuildFromDocument(changed);
            Assert.IsTrue(window.hasUnsavedChanges,
                "a rebuilt document is an unsaved change");
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome);
            Assert.IsFalse(window.hasUnsavedChanges);
            var onDisk = ReadDocument(stored).Value!;
            Assert.AreEqual(99, onDisk.Layout!.Nodes["start"].X,
                "the written file must carry the edited layout");
        }

        [Test]
        public void SaveDocument_ExternalEdit_CancelLeavesBothSidesUntouched()
        {
            var stored = StoredPath("conflict.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(title: "Lane", x: 50));
            WriteDocument(stored, Doc(title: "Disk", x: 60));
            LegacyJsonSync.ConflictChoiceProvider = Scripted(DocumentSyncChoice.Cancel);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result!.Outcome);
            Assert.AreEqual(1, _promptCount, "the explicit save asks exactly once");
            Assert.IsTrue(window.hasUnsavedChanges,
                "a cancelled save keeps the edits unsaved");
            Assert.AreEqual(60, ReadDocument(stored).Value!.Layout!.Nodes["start"].X,
                "the diverged file must be left untouched");
        }

        [Test]
        public void SaveDocument_ExternalEdit_OverwriteWritesLaneOwnedMembers()
        {
            var stored = StoredPath("overwrite.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(title: "Lane", x: 70));
            WriteDocument(stored, Doc(title: "Disk", x: 80));
            LegacyJsonSync.ConflictChoiceProvider =
                Scripted(DocumentSyncChoice.OverwriteJson);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Overwritten, result!.Outcome);
            Assert.IsFalse(window.hasUnsavedChanges);
            Assert.AreEqual(70, ReadDocument(stored).Value!.Layout!.Nodes["start"].X,
                "an explicit overwrite writes the lane's owned members");
        }

        [Test]
        public void SaveDocument_ExternalEdit_ReloadAdoptsTheDiskDocument()
        {
            var stored = StoredPath("reload.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(title: "Lane", x: 11));
            WriteDocument(stored, Doc(title: "Disk", x: 22));
            LegacyJsonSync.ConflictChoiceProvider =
                Scripted(DocumentSyncChoice.ReloadJson);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Reloaded, result!.Outcome);
            Assert.AreEqual(22, window.Document!.Layout!.Nodes["start"].X,
                "reload adopts the disk document");
            Assert.IsFalse(window.hasUnsavedChanges,
                "a reloaded lane reads clean against the file");
        }

        [Test]
        public void SaveDocument_ImportedDocument_KeepsFileIdentity_AndReadsClean()
        {
            // §H9 仕様 8, §0.6 SG-17: an import replaces the edited
            // document as an unsaved change — its non-owned members
            // (id, title) ride along in memory — but the merged save
            // takes every non-owned member from the file's last read,
            // so the written file keeps its own id and title. After
            // the write the window's document agrees with the synced
            // file and the lane reads clean; an imported identity left
            // in place would hash against the file's non-owned members
            // and keep the flag set forever.
            var stored = StoredPath("import-save.opweave.json");
            var other = StoredPath("import-source.opweave.json");
            WriteDocument(stored, Doc(id: "workflow.opened", title: "Opened"));
            WriteDocument(other, Doc(id: "workflow.imported", title: "Imported", x: 55));
            var window = OpenWindow(stored);
            var imported = LegacyJsonSync.ImportJsonFrom(window, FullPath(other));
            Assert.AreEqual(DocumentSyncOutcome.Imported, imported.Outcome);
            Assert.IsTrue(window.hasUnsavedChanges,
                "the imported content is an unsaved change");
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome);
            var onDisk = ReadDocument(stored).Value!;
            Assert.AreEqual("workflow.opened", onDisk.Id,
                "the file keeps its own id — it is not GUI-owned");
            Assert.AreEqual("Opened", onDisk.Title,
                "the file keeps its own title");
            Assert.AreEqual(55, onDisk.Layout!.Nodes["start"].X,
                "the imported GUI-owned members are written");
            Assert.IsFalse(window.hasUnsavedChanges,
                "a save the sync wrote must clear the unsaved flag");
            Assert.AreEqual("workflow.opened", window.Document!.Id,
                "the saved document agrees with the file's non-owned members");
            Assert.AreEqual("Opened", window.Document!.Title,
                "the saved document agrees with the file's non-owned members");
        }

        [Test]
        public void Reopen_AfterImportedSave_OpensClean_WithoutPrompt()
        {
            // §H9 仕様 9: the saved window carries no unsaved changes —
            // its container may close it without asking — and a fresh
            // open of the file reads exactly what the save wrote:
            // synced, clean and prompt-free.
            var stored = StoredPath("reopen.opweave.json");
            var other = StoredPath("reopen-import.opweave.json");
            WriteDocument(stored, Doc(id: "workflow.opened", title: "Opened"));
            WriteDocument(other, Doc(id: "workflow.imported", x: 77));
            var window = OpenWindow(stored);
            LegacyJsonSync.ImportJsonFrom(window, FullPath(other));
            Assert.AreEqual(DocumentSyncOutcome.Saved,
                window.SaveDocument()!.Outcome);
            Assert.IsFalse(window.hasUnsavedChanges,
                "a clean window closes without a save prompt");
            UnityEngine.Object.DestroyImmediate(window);
            var reopened = OpenWindow(stored);
            reopened.PerformOpenCheck();
            var doc = reopened.Document!;
            Assert.AreEqual("workflow.opened", doc.Id);
            Assert.AreEqual("Opened", doc.Title);
            Assert.AreEqual(77, doc.Layout!.Nodes["start"].X);
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(ReadDocument(stored).Value!),
                WorkflowDocumentFile.GuiOwnedHash(doc),
                "the reopened document equals the file");
            Assert.IsFalse(reopened.hasUnsavedChanges,
                "a freshly reopened synced document reads clean");
            Assert.AreEqual(0, reopened.OpenDialogsShown,
                "an in-sync reopen never prompts");
            Assert.AreEqual(0, _promptCount, "no dialog was shown");
        }

        // ── Unsaved-close semantics (SPEC §H9 仕様 9) ───────────────

        [Test]
        public void SaveChanges_AppliedSave_ClearsTheUnsavedFlag()
        {
            var stored = StoredPath("close-save.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(x: 42));
            Assert.IsTrue(window.hasUnsavedChanges);
            window.SaveChanges();
            Assert.IsFalse(window.hasUnsavedChanges,
                "Save the close prompt accepted writes and clears the flag");
        }

        [Test]
        public void SaveChanges_ImportedDocument_AppliedSave_ClearsTheFlag()
        {
            // §H9 仕様 9: the close prompt's Save runs the same explicit
            // save — once the sync reports it written, the window's
            // document agrees with the synced file, the flag clears and
            // the container may close. An imported identity left in the
            // document would keep the lane dirty forever, so Save could
            // never close the window.
            var stored = StoredPath("import-close.opweave.json");
            var other = StoredPath("import-close-src.opweave.json");
            WriteDocument(stored, Doc(id: "workflow.opened", title: "Opened"));
            WriteDocument(other, Doc(id: "workflow.imported", x: 66));
            var window = OpenWindow(stored);
            LegacyJsonSync.ImportJsonFrom(window, FullPath(other));
            Assert.IsTrue(window.hasUnsavedChanges);
            window.SaveChanges();
            Assert.IsFalse(window.hasUnsavedChanges,
                "the close prompt's Save applies the write and clears the flag");
            var onDisk = ReadDocument(stored).Value!;
            Assert.AreEqual("workflow.opened", onDisk.Id,
                "the file keeps its own id");
            Assert.AreEqual(66, onDisk.Layout!.Nodes["start"].X,
                "the imported GUI-owned members are written");
        }

        [Test]
        public void SaveChanges_CancelledSave_KeepsWindowOpen_AndEdits()
        {
            var stored = StoredPath("close-cancel.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(x: 5));
            WriteDocument(stored, Doc(x: 6));
            LegacyJsonSync.ConflictChoiceProvider = Scripted(DocumentSyncChoice.Cancel);
            window.SaveChanges();
            Assert.IsTrue(window.hasUnsavedChanges,
                "a cancelled Save must veto the close — the flag stays set");
            Assert.AreEqual(5, window.Document!.Layout!.Nodes["start"].X,
                "the unsaved edits must not be silently discarded");
            Assert.AreEqual(6, ReadDocument(stored).Value!.Layout!.Nodes["start"].X,
                "the file must be untouched");
        }

        [Test]
        public void DiscardChanges_ClearsFlag_WithoutWriting()
        {
            var stored = StoredPath("close-discard.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(x: 77));
            var before = ReadBytes(stored);
            window.DiscardChanges();
            Assert.IsFalse(window.hasUnsavedChanges,
                "Discard discards without writing and lets the window close");
            Assert.AreEqual(before, ReadBytes(stored));
        }

        // ── Open / focus divergence checks (SPEC §H9 仕様 8) ────────

        [Test]
        public void PerformOpenCheck_ExternalChange_PromptsOncePerSession()
        {
            var stored = StoredPath("focus.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.PerformOpenCheck();
            Assert.AreEqual(0, _promptCount);
            // The file moves out-of-band; the focus/open check presents
            // the divergence once — the remembered session decision
            // answers the same divergence's next check without a second
            // dialog.
            WriteDocument(stored, Doc(x: 900));
            LegacyJsonSync.ConflictChoiceProvider = Scripted(DocumentSyncChoice.Cancel);
            window.PerformOpenCheck();
            Assert.AreEqual(1, _promptCount, "the divergence asks once");
            Assert.AreEqual(1, window.OpenDialogsShown);
            window.PerformOpenCheck();
            Assert.AreEqual(1, _promptCount,
                "a remembered notice must not re-prompt in the same session");
            Assert.AreEqual(3, window.OpenChecksPerformed,
                "every performed check is counted — the deferred open " +
                "check is consumed by the first manual call");
            Assert.AreEqual(1, window.OpenDialogsShown,
                "the same divergence never shows a second dialog");
            Assert.AreEqual(900, ReadDocument(stored).Value!.Layout!.Nodes["start"].X,
                "a Cancelled check leaves the file as the external write left it");
        }

        [Test]
        public void OnFocus_ExternalChange_RunsTheOpenCheck()
        {
            // SPEC §H9 仕様 8: the focus return is what detects a file
            // that moved while the window was open — drive OnFocus
            // itself, not the check body it calls. The deferred open
            // check is consumed first so OnFocus's own guard passes.
            var stored = StoredPath("focus-return.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.PerformOpenCheck();
            Assert.AreEqual(1, window.OpenChecksPerformed);
            WriteDocument(stored, Doc(x: 700));
            LegacyJsonSync.ConflictChoiceProvider =
                Scripted(DocumentSyncChoice.Cancel);
            window.OnFocus();
            Assert.AreEqual(2, window.OpenChecksPerformed,
                "the focus return must run the open check");
            Assert.AreEqual(1, _promptCount,
                "the divergence asks once on focus");
            Assert.AreEqual(1, window.OpenDialogsShown);
            window.OnFocus();
            Assert.AreEqual(1, _promptCount,
                "the remembered decision never re-prompts");
            Assert.AreEqual(3, window.OpenChecksPerformed);
            Assert.AreEqual(1, window.OpenDialogsShown);
        }

        [Test]
        public void PerformOpenCheck_UnsyncedDocument_NotifiesOnce()
        {
            // The §H7 item 3 verified-open notice: the file still matches
            // the recorded revision while the lane's export diverged —
            // the JSON is behind the document, reported once per shape.
            var stored = StoredPath("unsynced.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(x: 12));
            UnityEngine.TestTools.LogAssert.Expect(
                LogType.Warning,
                new System.Text.RegularExpressions.Regex("unsaved changes"));
            window.PerformOpenCheck();
            window.PerformOpenCheck();
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
            Assert.AreEqual(0, _promptCount,
                "the unsynced notice is a warning, never a prompt");
        }

        [Test]
        public void PerformOpenCheck_ReconciledIntent_AdoptsTheSyncedDocument()
        {
            // §H9 仕様 8, §H7 item 3: a save that dies between the
            // publish and the persist leaves its intent record; the
            // next open check reconciles it — the recorded baseline
            // moves to the file's merged document (Saved) and the
            // window's document must adopt that synced form exactly
            // like the explicit save does. A window still holding the
            // imported identity hashes its id against the file's
            // non-owned members and the unsaved flag could never clear.
            var stored = StoredPath("crash-import.opweave.json");
            var other = StoredPath("crash-import-src.opweave.json");
            WriteDocument(stored, Doc(id: "workflow.opened", title: "Opened"));
            WriteDocument(other, Doc(id: "workflow.imported", x: 44));
            var window = OpenWindow(stored);
            var imported = LegacyJsonSync.ImportJsonFrom(window, FullPath(other));
            Assert.AreEqual(DocumentSyncOutcome.Imported, imported.Outcome);
            var coordinator = new JsonSaveCoordinator(_root);
            var intentPath = coordinator.IntentPathFor(window.IdentityKey!);
            LegacyJsonSync.PublishPersistFault = _ =>
                throw new InvalidOperationException("injected crash");
            Assert.Throws<InvalidOperationException>(
                () => { window.SaveDocument(); },
                "the injected crash escapes the save between the " +
                "publish and the persist");
            Assert.IsTrue(File.Exists(intentPath),
                "the interrupted write leaves its intent record standing");
            Assert.AreEqual("workflow.opened", ReadDocument(stored).Value!.Id,
                "the published merge kept the file's non-owned members");
            Assert.IsTrue(window.hasUnsavedChanges,
                "the baseline never moved — the lane still reads unsaved");
            LegacyJsonSync.PublishPersistFault = null;
            window.PerformOpenCheck();
            Assert.IsFalse(File.Exists(intentPath),
                "recovery completes the reconcile and clears the record");
            Assert.AreEqual("workflow.opened", window.Document!.Id,
                "the reconciled document adopts the file's non-owned members");
            Assert.IsFalse(window.hasUnsavedChanges,
                "a reconciled intent reads clean — the flag must clear");
            Assert.AreEqual(0, window.OpenDialogsShown,
                "a reconciled intent never prompts");
            window.PerformOpenCheck();
            Assert.AreEqual(0, window.OpenDialogsShown);
        }

        // ── Import / export (SPEC §H9 仕様 8, §H7 item 3) ───────────

        [Test]
        public void Import_ReplacesDocument_AsUnsavedChange_KeepingLink()
        {
            var stored = StoredPath("linked.opweave.json");
            var other = StoredPath("other.opweave.json");
            WriteDocument(stored, Doc());
            WriteDocument(other, Doc(title: "Imported", x: 33, id: "workflow.other"));
            var window = OpenWindow(stored);
            var baseline = window.BaselineOwnedHash;
            var result = LegacyJsonSync.ImportJsonFrom(window, FullPath(other));
            Assert.AreEqual(DocumentSyncOutcome.Imported, result.Outcome);
            Assert.AreEqual("workflow.other", window.Document!.Id,
                "the imported document replaces the edited one");
            Assert.AreEqual(stored, window.LinkedPath,
                "import must not move the recorded link");
            Assert.AreEqual(baseline, window.BaselineOwnedHash,
                "import must not move the sync baseline");
            Assert.IsTrue(window.hasUnsavedChanges,
                "the imported content is an unsaved change");
            Assert.AreEqual(0, _promptCount, "import never prompts");
        }

        [Test]
        public void Export_WritesArbitraryCopy_KeepingLinkAndBaseline()
        {
            var stored = StoredPath("source.opweave.json");
            var target = StoredPath("copy.opweave.json");
            WriteDocument(stored, Doc(title: "Exported"));
            var window = OpenWindow(stored);
            var baseline = window.BaselineOwnedHash;
            var result = LegacyJsonSync.ExportJsonTo(
                window, FullPath(target), check =>
                {
                    _exportPromptCount++;
                    return DocumentSyncChoice.OverwriteJson;
                });
            Assert.AreEqual(DocumentSyncOutcome.Exported, result.Outcome);
            Assert.IsTrue(File.Exists(FullPath(target)),
                "the explicit export writes the selected path");
            Assert.AreEqual("workflow.test", ReadDocument(target).Value!.Id);
            Assert.AreEqual(stored, window.LinkedPath);
            Assert.AreEqual(baseline, window.BaselineOwnedHash,
                "export must not move the sync baseline");
            Assert.IsFalse(window.hasUnsavedChanges,
                "export changes no document state");
        }

        // ── The six §H7 item 3 save cases (§H9 テスト) ──────────────

        [Test]
        public void SaveDocument_ExternalNonOwnedEdit_IntegratesWithoutPrompt()
        {
            // Case 3: an external change touching only non-owned members
            // (title) does not diverge the GUI-owned projection — the
            // save integrates it without a prompt and without reverting
            // the metadata.
            var stored = StoredPath("meta.opweave.json");
            WriteDocument(stored, Doc(title: "Original"));
            var window = OpenWindow(stored);
            var renamed = File.ReadAllText(FullPath(stored))
                .Replace("\"title\": \"Original\"", "\"title\": \"Renamed outside\"");
            File.WriteAllText(FullPath(stored), renamed);
            LegacyJsonSync.ConflictChoiceProvider = Scripted(DocumentSyncChoice.Cancel);
            window.PerformOpenCheck();
            var result = window.SaveDocument();
            Assert.AreEqual(0, _promptCount,
                "a non-owned-only change never prompts");
            Assert.IsTrue(
                result!.Outcome == DocumentSyncOutcome.NoAction ||
                result.Outcome == DocumentSyncOutcome.Saved,
                "a non-owned-only divergence resolves without conflict: " +
                result.Outcome);
            StringAssert.Contains("Renamed outside",
                File.ReadAllText(FullPath(stored)),
                "the external metadata edit is integrated, not reverted");
        }

        [Test]
        public void SaveDocument_RevisionChangesMidPrompt_ConsentIsInvalidated()
        {
            // Case 5: the human's answer binds to the presented byte
            // revision — a file that changes between the prompt and the
            // write must present a new conflict instead of overwriting
            // unseen content (SPEC §0.6 SG-17).
            var stored = StoredPath("moving.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(x: 10));
            WriteDocument(stored, Doc(x: 20));
            LegacyJsonSync.ConflictChoiceProvider = check =>
            {
                _promptCount++;
                if (_promptCount == 1)
                {
                    // The file moves under the presented revision.
                    WriteDocument(stored, Doc(x: 30));
                    return DocumentSyncChoice.OverwriteJson;
                }
                return DocumentSyncChoice.Cancel;
            };
            var result = window.SaveDocument();
            Assert.AreEqual(2, _promptCount,
                "the moved revision must present a new conflict");
            Assert.AreEqual(DocumentSyncOutcome.Cancelled, result!.Outcome);
            Assert.AreEqual(30, ReadDocument(stored).Value!.Layout!.Nodes["start"].X,
                "the second external revision is never overwritten unseen");
            Assert.AreEqual(10, window.Document!.Layout!.Nodes["start"].X,
                "the lane keeps its edits");
        }

        [Test]
        public void SaveDocument_PersistFault_RecoversOnNextEntry()
        {
            // Case 6: a crash between the publish's byte write and the
            // baseline persist leaves the intent record standing — the
            // next entry's recovery finishes the reconcile (SPEC §H7
            // item 3). The crash is the real publish path's own fault
            // seam: the exception escapes the save exactly where a dead
            // process would leave it — output bytes on disk, the intent
            // record standing, the baseline unpersisted — and the
            // lane's persisted state (the window's serialized fields)
            // is durable by construction, so the pending publish is
            // reconciled on recovery, never re-published.
            var stored = StoredPath("crash.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(x: 44));
            var coordinator = new JsonSaveCoordinator(_root);
            var intentPath =
                coordinator.IntentPathFor(window.IdentityKey!);
            LegacyJsonSync.PublishPersistFault = _ =>
                throw new InvalidOperationException("injected crash");
            Assert.Throws<InvalidOperationException>(
                () => { window.SaveDocument(); },
                "the injected crash escapes the save — the write died " +
                "between the publish and the persist");
            Assert.IsTrue(File.Exists(intentPath),
                "the interrupted write leaves its intent record standing");
            Assert.AreEqual(44, ReadDocument(stored).Value!.Layout!.Nodes["start"].X,
                "the published bytes stand");
            Assert.IsTrue(window.hasUnsavedChanges,
                "the baseline never moved — the lane still reads unsaved");
            LegacyJsonSync.PublishPersistFault = null;
            window.PerformOpenCheck();
            Assert.IsFalse(File.Exists(intentPath),
                "recovery completes the reconcile and clears the record");
            Assert.IsFalse(window.hasUnsavedChanges);
            window.PerformOpenCheck();
            Assert.AreEqual(0, window.OpenDialogsShown,
                "a reconciled intent never prompts");
        }

        // ── Preservation (SPEC §H9 仕様 11, §0.6 SG-17) ─────────────

        [Test]
        public void SaveDocument_UnchangedHandFormatted_LeavesEveryByte()
        {
            // §H9 仕様 8/11: opening a hand-formatted file and saving it
            // untouched must leave every byte — the merge's byte-equal
            // reconcile writes nothing, and the carried members' raw
            // value text (explicit null, x-* interior whitespace,
            // inputs/outputs/inputBindings, layout.notes) is never
            // re-emitted.
            var json = PreservationJson(out _);
            var stored = StoredPath("hand.opweave.json");
            File.WriteAllBytes(FullPath(stored), s_utf8.GetBytes(json));
            var before = ReadBytes(stored);
            var window = OpenWindow(stored);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome,
                "the byte-equal reconcile reports Saved");
            Assert.AreEqual(before, ReadBytes(stored),
                "an unchanged open-save must not change one byte");
        }

        [Test]
        public void SaveDocument_EditedHandFormatted_KeepsCarriedMembers()
        {
            // The edit half of §H9 仕様 11: an owned edit republishes,
            // but the carried members' raw bytes — the explicit null,
            // the x-* values' hand formatting, inputs/outputs,
            // inputBindings and layout.notes — are preserved verbatim.
            var json = PreservationJson(out _);
            var stored = StoredPath("hand-edit.opweave.json");
            File.WriteAllBytes(FullPath(stored), s_utf8.GetBytes(json));
            var window = OpenWindow(stored);
            var parsed = ReadDocument(stored).Value!;
            var data = WorkflowDocumentSession.ToData(parsed);
            data.Layout = new LayoutInfo(
                new Dictionary<string, LayoutNodePosition>
                {
                    ["start"] = new LayoutNodePosition(1, 0),
                    ["work"] = new LayoutNodePosition(200, 0),
                },
                parsed.Layout!.Notes);
            window.RebuildFromDocument(WorkflowDocument.Create(data).Value!);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome);
            var written = File.ReadAllText(FullPath(stored));
            StringAssert.Contains("\"title\": null",
                written, "the explicit null must survive the write");
            StringAssert.Contains("{\n          \"signed\":  true\n        }",
                written,
                "the x-* member's raw value text must survive byte-exact");
            StringAssert.Contains("[ 1, 2 ,3 ]",
                written,
                "the second x-* member's raw value must survive byte-exact");
            StringAssert.Contains("\"threshold\"", written,
                "the inputs member must survive");
            StringAssert.Contains("\"fromInput\": \"threshold\"", written,
                "the input bindings must survive");
            StringAssert.Contains("\"outputs\"", written,
                "the outputs member must survive");
            StringAssert.Contains("keep me", written,
                "layout.notes is lane-owned and must survive");
            StringAssert.Contains("\"x\": 1", written,
                "the edited layout position must be written");
        }

        [Test]
        public void Write_PreservesNullUnknownAndOwnedMembers()
        {
            // A document carrying the full preservation surface — an
            // explicit-null member, an x-* extension, inputs, an input
            // binding, an output and layout.notes — edited and written
            // through the SG-17 merge must reproduce every member.
            const string json =
                "{\n" +
                "  \"schemaVersion\": \"1.0\",\n" +
                "  \"id\": \"workflow.keep\",\n" +
                "  \"title\": null,\n" +
                "  \"x-vendor-meta\": {\"signed\": true},\n" +
                "  \"inputs\": [{\"id\": \"threshold\", \"type\": \"core.Float\", \"required\": true}],\n" +
                "  \"outputs\": [{\"id\": \"result\", \"from\": {\"node\": \"work\", \"port\": \"out\"}}],\n" +
                "  \"nodes\": [\n" +
                "    {\"id\": \"start\", \"operation\": \"core.start\", \"version\": 1},\n" +
                "    {\"id\": \"work\", \"operation\": \"test.work\", \"version\": 1}\n" +
                "  ],\n" +
                "  \"controlEdges\": [{\"from\": \"start\", \"to\": \"work\"}],\n" +
                "  \"inputBindings\": [{\"fromInput\": \"threshold\", \"to\": {\"node\": \"work\", \"port\": \"in\"}}],\n" +
                "  \"layout\": {\"nodes\": {\"start\": {\"x\": 0, \"y\": 0}, \"work\": {\"x\": 200, \"y\": 0}}, \"notes\": [{\"id\": \"n1\", \"x\": 10, \"y\": 20, \"text\": \"keep me\"}]}\n" +
                "}\n";
            var stored = StoredPath("keep.opweave.json");
            File.WriteAllText(FullPath(stored), json);
            var window = OpenWindow(stored);
            // The unsaved edit: the same document with a moved layout —
            // every other member must round-trip through the lane.
            var parsed = ReadDocument(stored).Value!;
            var data = WorkflowDocumentSession.ToData(parsed);
            data.Layout = new LayoutInfo(
                new Dictionary<string, LayoutNodePosition>
                {
                    ["start"] = new LayoutNodePosition(1, 0),
                    ["work"] = new LayoutNodePosition(200, 0),
                },
                parsed.Layout!.Notes);
            window.RebuildFromDocument(WorkflowDocument.Create(data).Value!);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome);
            var written = File.ReadAllText(FullPath(stored));
            Assert.IsTrue(written.Contains("\"title\": null") ||
                          written.Contains("\"title\":null"),
                "the explicit null must survive the write");
            StringAssert.Contains("x-vendor-meta", written,
                "the unknown x-* member must survive");
            StringAssert.Contains("\"signed\": true", written,
                "the unknown member's content must survive intact");
            StringAssert.Contains("\"threshold\"", written,
                "the inputs member must survive");
            StringAssert.Contains("\"inputBindings\"", written,
                "the input bindings must survive");
            StringAssert.Contains("\"fromInput\": \"threshold\"", written);
            StringAssert.Contains("\"outputs\"", written,
                "the outputs member must survive");
            StringAssert.Contains("keep me", written,
                "layout.notes is lane-owned and must survive");
            StringAssert.Contains("\"x\": 1", written,
                "the edited layout position must be written");
        }

        [Test]
        public void Write_ExternalNonOwnedEdit_MergesByteSemantics()
        {
            // The merge's second half: non-owned members come from the
            // file's presented revision, so an external title/x-* edit
            // made under an owned-content conflict survives the lane's
            // explicit overwrite.
            const string json =
                "{\n" +
                "  \"schemaVersion\": \"1.0\",\n" +
                "  \"id\": \"workflow.keep\",\n" +
                "  \"title\": null,\n" +
                "  \"x-vendor-meta\": {\"signed\": true},\n" +
                "  \"nodes\": [\n" +
                "    {\"id\": \"start\", \"operation\": \"core.start\", \"version\": 1},\n" +
                "    {\"id\": \"work\", \"operation\": \"test.work\", \"version\": 1}\n" +
                "  ],\n" +
                "  \"controlEdges\": [{\"from\": \"start\", \"to\": \"work\"}]\n" +
                "}\n";
            var stored = StoredPath("merge.opweave.json");
            File.WriteAllText(FullPath(stored), json);
            var window = OpenWindow(stored);
            window.RebuildFromDocument(Doc(x: 1));
            // The external edit changes OWNED content — the conflict the
            // human resolves with Overwrite — while title/x-* stay put.
            File.WriteAllText(FullPath(stored), json.Replace(
                "\"version\": 1}", "\"version\": 2}"));
            LegacyJsonSync.ConflictChoiceProvider =
                Scripted(DocumentSyncChoice.OverwriteJson);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Overwritten, result!.Outcome);
            var written = File.ReadAllText(FullPath(stored));
            Assert.IsTrue(written.Contains("\"title\": null") ||
                          written.Contains("\"title\":null"),
                "the explicit null must survive the merge");
            Assert.IsTrue(written.Contains("x-vendor-meta"),
                "the unknown x-* member must survive the merge");
            Assert.IsTrue(written.Contains("\"signed\": true") ||
                          written.Contains("\"signed\":true"),
                "the unknown member's content must survive intact");
        }

        // ── §H9 仕様 3/6: registry-facing acceptance rows ───────────

        private static OperationDescriptor Op0(
            string id, string summary, params PortDescriptor[] inputs) =>
            Op.Define(id, 1)
                .Summary(summary)
                .Build() with
            {
                Inputs = new List<PortDescriptor>(inputs),
                DisplayName = id,
            };

        private static PortDescriptor In(
            string name, string type, bool required = false) =>
            new PortDescriptor(name, type, required, null, string.Empty, null);

        private static RegistrySnapshot SnapshotOf(
            params OperationDescriptor[] descriptors)
        {
            var members = new List<RegisteredOperation>();
            var n = 0;
            foreach (var descriptor in descriptors)
            {
                var origin = descriptor.Id.StartsWith(
                    "custom.", StringComparison.Ordinal)
                    ? OperationOrigin.Custom
                    : OperationOrigin.Standard;
                members.Add(new RegisteredOperation(
                    descriptor,
                    origin,
                    origin == OperationOrigin.Standard
                        ? "OpWeave.Operations"
                        : "OpWeave.Custom",
                    null,
                    DescriptorHash.Compute(descriptor),
                    new string((char)('a' + n++ % 26), 64))
                {
                    // The D3 phase refuses a snapshot entry that carries
                    // no implementation instance; the fixture Operations
                    // need a no-op one — every diagnostic the tests
                    // assert comes from the phases, never ValidateStatic.
                    Implementation = new NoopOperation(descriptor),
                });
            }
            return new RegistrySnapshot(
                "reg_legacywindow",
                new string('e', 64),
                members,
                TypeRegistryBuilder.Build(new[]
                {
                    new TypeProviderCandidate(
                        CoreTypeProvider.ProviderId,
                        new CoreTypeProvider(), OperationOrigin.Standard),
                }).Registry,
                Array.Empty<RegistryChange>(),
                Array.Empty<TypeRegistryFailure>());
        }

        // A compile-ready snapshot entry's implementation: static
        // validation calls ValidateStatic through this slot, and the
        // fixture Operations declare no node-level findings. The
        // lifecycle members never run in these tests.
        private sealed class NoopOperation : IOperation
        {
            internal NoopOperation(OperationDescriptor descriptor) =>
                Descriptor = descriptor;

            public OperationDescriptor Descriptor { get; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                throw new NotSupportedException();
            public StepResult Execute(StepContext ctx) =>
                throw new NotSupportedException();
            public StepResult Poll(StepContext ctx) =>
                throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        // The §C1 control input is always named "in" and lives in the
        // same inputContainer as declared data inputs — a name-only
        // query cannot tell a declared port from the control port of
        // the same name, so the member kind is part of the lookup.
        private static Port? PortNamed(
            LegacyGraphView view, string nodeId, Direction direction,
            LegacyGraphView.PortKind kind, string name)
        {
            var element = view.ElementFor(nodeId);
            if (element is null)
            {
                return null;
            }
            var container = direction == Direction.Input
                ? element.inputContainer
                : element.outputContainer;
            foreach (var child in container.Children())
            {
                if (child is Port port && port.portName == name &&
                    port.userData is LegacyGraphView.PortTag tag &&
                    tag.Kind == kind)
                {
                    return port;
                }
            }
            return null;
        }

        [Test]
        public void OpenAndSave_UnknownOperation_SurvivesUnchanged()
        {
            // §H9 仕様 3: a node whose Operation the registry does not
            // describe opens unchanged — parameters, edges and layout
            // kept — and an unedited save writes nothing.
            var doc = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.unknown",
                Title = "Unknown op",
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "start", Operation = "core.start", Version = 1,
                    },
                    new NodeData
                    {
                        Id = "mystery",
                        Operation = "vendor.unknown",
                        Version = 9,
                        Parameters = new Dictionary<string, JToken>
                        {
                            ["kept"] = JToken.Parse("{\"x\":1}"),
                        },
                        ParametersPresence = MemberPresence.Present,
                    },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "mystery"),
                },
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["start"] = new LayoutNodePosition(0, 0),
                        ["mystery"] = new LayoutNodePosition(200, 0),
                    },
                    new List<LayoutNote>()),
            }).Value!;
            var stored = StoredPath("unknown.opweave.json");
            WriteDocument(stored, doc);
            var before = ReadBytes(stored);
            var window = OpenWindow(stored);
            Assert.AreEqual(2, window.Document!.Nodes.Count);
            Assert.AreEqual(
                "vendor.unknown", window.Document.Nodes[1].Operation);
            Assert.IsTrue(
                window.Document.Nodes[1].Parameters.ContainsKey("kept"),
                "the unknown node's parameters survive the open");
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome);
            Assert.AreEqual(before, ReadBytes(stored),
                "open plus save without edits writes nothing");
        }

        [Test]
        public void SaveDocument_V1InvalidUnedited_WritesNothing()
        {
            // §H9 仕様 6 acceptance: a document violating the v1 rules —
            // here a merge and a self-cycle — opened and saved without
            // edits writes nothing.
            var doc = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.invalid",
                Title = "Invalid",
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "start", Operation = "core.start", Version = 1,
                    },
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "a"),
                    new ControlEdge("b", "a"),
                    new ControlEdge("a", "a"),
                },
            }).Value!;
            var stored = StoredPath("v1invalid.opweave.json");
            WriteDocument(stored, doc);
            var before = ReadBytes(stored);
            var window = OpenWindow(stored);
            var result = window.SaveDocument();
            Assert.AreEqual(DocumentSyncOutcome.Saved, result!.Outcome);
            Assert.AreEqual(before, ReadBytes(stored),
                "an unedited save of a v1-invalid document writes nothing");
        }

        [Test]
        public void RegistryChanged_RedefinesPorts_AndShowsOwOp001Badge()
        {
            // §H9 仕様 3: on a §C3 diff delivered as the §E8
            // RegistryChanged event, every open window rebuilds its port
            // definitions from the new snapshot and re-arms live
            // validation — a node whose Operation left the registry
            // shows OW-OP-001, its document untouched.
            Assert.IsTrue(LegacyLiveValidation.PolicyEnvironmentOk(),
                "the runner host must be installed in this domain");
            // The declared data input is deliberately named "in" — the
            // §C1 control input's own name — so the refresh must prove
            // it removes the declared port, not the node's structure.
            LegacyJsonSync.RegistrySnapshotSource = () => SnapshotOf(
                Op0("core.start", "Start."),
                Op0("test.work", "Work.", In("in", "core.Int")));
            var now = 0.0;
            Action? deferred = null;
            LegacyLiveValidation.Clock = () => now;
            LegacyLiveValidation.Schedule = (_, action) => deferred = action;
            var stored = StoredPath("refresh.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            // A detached window's rootVisualElement is built through the
            // same path CreateGUI uses — the headless fixture shows
            // nothing, so the tree the assertion queries is built by
            // hand (the RunViewerWindow fixture's seam shape).
            window.BuildView();
            Assert.IsNotNull(
                PortNamed(window.View!, "work", Direction.Input,
                    LegacyGraphView.PortKind.Data, "in"),
                "the Descriptor's input renders before the change");

            // The Operation leaves the registry: the §E8 handler runs
            // RefreshFromRegistry on every open window.
            LegacyJsonSync.RegistrySnapshotSource =
                () => SnapshotOf(Op0("core.start", "Start."));
            LegacyRegistryRefresh.WindowsSource = () => new[] { window };
            LegacyRegistryRefresh.OnRegistryChanged(new[]
            {
                new RegistryChange(
                    "removed", "test.work", 1, null,
                    Array.Empty<Diagnostic>()),
            });
            Assert.IsNull(
                PortNamed(window.View!, "work", Direction.Input,
                    LegacyGraphView.PortKind.Data, "in"),
                "the removed Operation's declared ports are rebuilt away");
            Assert.IsNotNull(
                PortNamed(window.View!, "work", Direction.Input,
                    LegacyGraphView.PortKind.Control, "in"),
                "the node's universal control input stays — only declared ports rebuild");
            Assert.AreEqual(2, window.Document!.Nodes.Count,
                "the refresh never touches the document");
            Assert.IsNotNull(deferred,
                "the refresh re-arms the live-validation pass");
            now += 1.0;
            deferred!();
            StringAssert.Contains(
                "OW-OP-001", window.View!.BadgeFor("work")!,
                "the node whose Operation left the registry shows OW-OP-001");
        }

        // ── §H9 仕様 2/4–6: gestures through the window's view ───────

        // A bound window whose view is built through the CreateGUI path,
        // with no registry snapshot (ports come from the document's own
        // edges) and the live-validation pass captured so no deferred
        // work outlives the test.
        private LegacyWorkflowWindow AuthoringWindow(
            string fileName, WorkflowDocument doc)
        {
            LegacyJsonSync.RegistrySnapshotSource = () => null;
            LegacyLiveValidation.Schedule = (_, _) => { };
            var stored = StoredPath(fileName);
            WriteDocument(stored, doc);
            var window = OpenWindow(stored);
            window.BuildView();
            return window;
        }

        private static Edge ControlEdgeTo(LegacyGraphView view, string to)
        {
            foreach (var element in view.graphElements)
            {
                if (element is Edge { userData: LegacyEdgeRef { Control: true } reference } edge &&
                    reference.To == to)
                {
                    return edge;
                }
            }
            throw new AssertionException("no rendered control edge into '" + to + "'");
        }

        private static WorkflowDocument BoundaryDoc() =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.boundary",
                Title = "Boundary",
                InputsPresence = MemberPresence.Present,
                Inputs = new List<WorkflowInput>
                {
                    new WorkflowInput("seed", "core.Int", false),
                },
                OutputsPresence = MemberPresence.Present,
                Outputs = new List<WorkflowOutput>
                {
                    new WorkflowOutput("result", new PortRef("work", "out")),
                },
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "work", Operation = "test.work", Version = 1 },
                },
                ControlEdges = new List<ControlEdge>(),
                DataEdges = new List<DataEdge>(),
                InputBindingsPresence = MemberPresence.Present,
                InputBindings = new List<InputBinding>
                {
                    new InputBinding("seed", new PortRef("work", "in")),
                },
            }).Value!;

        private static List<Edge> BoundaryEdges(LegacyGraphView view)
        {
            var found = new List<Edge>();
            foreach (var element in view.graphElements)
            {
                if (element is Edge edge && edge.userData is not LegacyEdgeRef)
                {
                    found.Add(edge);
                }
            }
            return found;
        }

        private static int EdgeCount(LegacyGraphView view)
        {
            var count = 0;
            foreach (var _ in view.edges)
            {
                count++;
            }
            return count;
        }

        private static bool GraphContains(LegacyGraphView view, GraphElement wanted)
        {
            foreach (var element in view.graphElements)
            {
                if (ReferenceEquals(element, wanted))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool PortHas(Port port, Edge edge)
        {
            foreach (var candidate in port.connections)
            {
                if (ReferenceEquals(candidate, edge))
                {
                    return true;
                }
            }
            return false;
        }

        private static void AssertBoundaryProjectionUnchanged(
            LegacyGraphView view,
            IReadOnlyList<Edge> edges,
            IReadOnlyList<Port> outputs,
            IReadOnlyList<Port> inputs,
            int edgeCount)
        {
            Assert.AreEqual(edgeCount, EdgeCount(view),
                "the rejected operation must not remove any graph edge");
            for (var i = 0; i < edges.Count; i++)
            {
                Assert.IsTrue(GraphContains(view, edges[i]),
                    "the boundary edge element remains in the projection");
                Assert.AreSame(outputs[i], edges[i].output,
                    "the boundary edge output endpoint is unchanged");
                Assert.AreSame(inputs[i], edges[i].input,
                    "the boundary edge input endpoint is unchanged");
                Assert.IsTrue(PortHas(outputs[i], edges[i]),
                    "the output port connection is unchanged");
                Assert.IsTrue(PortHas(inputs[i], edges[i]),
                    "the input port connection is unchanged");
            }
        }

        [Test]
        public void WorkflowIOEdits_SaveCloseReopen_RoundTripAndPreserveReferences()
        {
            var stored = StoredPath("workflow-io.opweave.json");
            var window = AuthoringWindow("workflow-io.opweave.json", Doc());
            var before = ReadBytes(stored);
            var input = new WorkflowInput(
                "seed", "core.Int", true,
                JsonValue.Parse("0").Value, "input description");
            var addedInput = window.UpsertInputEdit(null, input);
            Assert.IsTrue(addedInput.Applied, string.Join(";", addedInput.Diagnostics));
            var renamed = window.UpsertInputEdit(
                "seed", input with { Id = "renamed", Required = false });
            Assert.IsTrue(renamed.Applied);
            var binding = window.AddBindingEdit(
                new InputBinding("seed", new PortRef("work", "in")));
            Assert.IsTrue(binding.Applied);
            var output = window.UpsertOutputEdit(
                null, new WorkflowOutput(
                    "result", new PortRef("work", "out"), "output description"));
            Assert.IsTrue(output.Applied);
            Assert.AreEqual(before, ReadBytes(stored),
                "Workflow I/O edits never write file bytes before explicit save");

            Assert.AreEqual(DocumentSyncOutcome.Saved,
                window.SaveDocument()!.Outcome);
            UnityEngine.Object.DestroyImmediate(window);
            var reopened = OpenWindow(stored);
            reopened.BuildView();
            var roundTrip = reopened.Document!;
            Assert.AreEqual(1, roundTrip.Inputs.Count);
            Assert.AreEqual("renamed", roundTrip.Inputs[0].Id);
            Assert.AreEqual("core.Int", roundTrip.Inputs[0].Type);
            Assert.IsFalse(roundTrip.Inputs[0].Required);
            Assert.AreEqual("0", roundTrip.Inputs[0].Default!.CanonicalText,
                "the entered JsonValue is preserved without Codec normalization");
            Assert.AreEqual("input description", roundTrip.Inputs[0].Description);
            Assert.AreEqual(1, roundTrip.InputBindings.Count);
            Assert.AreEqual("seed", roundTrip.InputBindings[0].FromInput,
                "renaming the input does not silently rewrite or delete dependent bindings");
            Assert.AreEqual("work", roundTrip.InputBindings[0].To.Node);
            Assert.AreEqual("in", roundTrip.InputBindings[0].To.Port);
            Assert.AreEqual(1, roundTrip.Outputs.Count);
            Assert.AreEqual("result", roundTrip.Outputs[0].Id);
            Assert.AreEqual("work", roundTrip.Outputs[0].From.Node);
            Assert.AreEqual("out", roundTrip.Outputs[0].From.Port);
            Assert.AreEqual("output description", roundTrip.Outputs[0].Description);

            var deleteInput = reopened.DeleteInputEdit("renamed");
            Assert.IsTrue(deleteInput.Applied);
            Assert.AreEqual(1, reopened.Document!.InputBindings.Count,
                "deleting an input preserves dependent references for OW-VAL-011 diagnosis");
            var removeBinding = reopened.RemoveBindingAtEdit(0);
            Assert.IsTrue(removeBinding.Applied);
            Assert.AreEqual(0, reopened.Document.InputBindings.Count);
            var deleteOutput = reopened.DeleteOutputEdit("result");
            Assert.IsTrue(deleteOutput.Applied);
            Assert.AreEqual(0, reopened.Document.Outputs.Count);
        }

        [Test]
        public void WorkflowIOEdits_DuplicateAndMissingReferences_ArePreserved()
        {
            var window = AuthoringWindow("workflow-io-invalid.opweave.json", Doc());
            Assert.IsTrue(window.UpsertInputEdit(
                null, new WorkflowInput("seed", "core.Int", false)).Applied);
            Assert.IsTrue(window.AddBindingEdit(
                new InputBinding("seed", new PortRef("work", "in"))).Applied);
            Assert.IsTrue(window.AddBindingEdit(
                new InputBinding("seed", new PortRef("missing", "in"))).Applied);
            Assert.IsTrue(window.UpsertOutputEdit(
                null, new WorkflowOutput("result", new PortRef("missing", "out"))).Applied);

            var document = window.Document!;
            Assert.AreEqual(2, document.InputBindings.Count,
                "duplicate-source and missing-reference content are not auto-repaired");
            Assert.AreEqual("missing", document.InputBindings[1].To.Node);
            Assert.AreEqual("missing", document.Outputs[0].From.Node);
        }

        [Test]
        public void WorkflowInputDefaultParts_TypeMismatchAndRawMode_SelectGenericJson()
        {
            var window = Track(ScriptableObject.CreateInstance<LegacyWorkflowWindow>());
            var boolInput = new WorkflowInput(
                "flag", "core.Bool", false, JsonValue.Parse("true").Value!);
            Assert.AreEqual(
                LegacyWorkflowWindow.InputDefaultPart.Bool,
                window.InputDefaultPartForEdit(boolInput),
                "a matching core.Bool default starts on the typed control");

            window.SetInputDefaultRawMode("flag", true);
            Assert.AreEqual(
                LegacyWorkflowWindow.InputDefaultPart.Json,
                window.InputDefaultPartForEdit(boolInput),
                "the generic JSON escape remains available for a typed bool");
            window.SetInputDefaultRawMode("flag", false);

            var objectValue = JsonValue.Parse("{\"x\":1}").Value!;
            Assert.AreEqual(
                LegacyWorkflowWindow.InputDefaultPart.Json,
                window.InputDefaultPartForEdit(boolInput with { Default = objectValue }),
                "a non-bool JsonValue is not captured by the bool control");
            var stringInput = new WorkflowInput(
                "name", "core.String", false, JsonValue.Parse("4").Value!);
            Assert.AreEqual(
                LegacyWorkflowWindow.InputDefaultPart.Json,
                window.InputDefaultPartForEdit(stringInput),
                "a non-string JsonValue is not captured by the string control");
            Assert.AreEqual(
                LegacyWorkflowWindow.InputDefaultPart.Int,
                window.InputDefaultPartForEdit(
                    stringInput with { Type = "core.Int" }));
            Assert.AreEqual(
                LegacyWorkflowWindow.InputDefaultPart.Float,
                window.InputDefaultPartForEdit(
                    stringInput with { Type = "core.Float" }));
        }

        [Test]
        public void WorkflowInputDefaultNumber_AcceptsJsonNumbersAndRejectsNonNumbers()
        {
            Assert.IsTrue(LegacyWorkflowWindow.TryParseInputDefaultNumber(
                "0.10", out var fractional, out var error));
            Assert.IsNull(error);
            Assert.AreEqual(JTokenType.Float, fractional!.ToToken().Type,
                "the numeric part keeps the user's JSON value rather than coercing it");
            Assert.IsTrue(LegacyWorkflowWindow.TryParseInputDefaultNumber(
                "1e20", out var exponent, out _));
            Assert.AreEqual(JTokenType.Float, exponent!.ToToken().Type);
            Assert.IsTrue(LegacyWorkflowWindow.TryParseInputDefaultNumber(
                "-2", out var integer, out _));
            Assert.AreEqual(JTokenType.Integer, integer!.ToToken().Type);

            Assert.IsFalse(LegacyWorkflowWindow.TryParseInputDefaultNumber(
                "\"1\"", out _, out var stringError));
            Assert.AreEqual(ErrorCodes.OW_WF_001, stringError!.Code);
            Assert.IsFalse(LegacyWorkflowWindow.TryParseInputDefaultNumber(
                "not-json", out _, out var parseError));
            Assert.AreEqual(ErrorCodes.OW_WF_001, parseError!.Code);
        }

        [Test]
        public void WorkflowIOState_RebuildFromDocument_ClearsDefaultDraftsAndRawMode()
        {
            var window = AuthoringWindow("workflow-io-reset.opweave.json", Doc());
            var drafts = IoDefaultDrafts(window);
            var rawMode = IoDefaultRawMode(window);
            drafts["seed"] = "{";
            rawMode.Add("seed");
            Assert.AreEqual(1, drafts.Count);
            Assert.AreEqual(1, rawMode.Count);

            window.RebuildFromDocument(Doc(title: "Replacement"));

            Assert.AreEqual(0, drafts.Count,
                "an invalid default draft must not bleed into the replacement document");
            Assert.AreEqual(0, rawMode.Count,
                "a per-document JSON-mode flag must not bleed into the replacement document");
        }

        [Test]
        public void WorkflowInputDefaultNull_SaveCloseReopen_RoundTripsDistinctFromAbsent()
        {
            var stored = StoredPath("workflow-io-null.opweave.json");
            var window = AuthoringWindow("workflow-io-null.opweave.json", Doc());
            var explicitNull = new WorkflowInput(
                "nullable", "core.Json", false, JsonValue.Parse("null").Value!);
            var absent = new WorkflowInput("absent", "core.Json", false);
            Assert.IsTrue(window.UpsertInputEdit(null, explicitNull).Applied);
            Assert.IsTrue(window.UpsertInputEdit(null, absent).Applied);
            Assert.AreEqual(DocumentSyncOutcome.Saved, window.SaveDocument()!.Outcome);
            UnityEngine.Object.DestroyImmediate(window);

            var text = File.ReadAllText(FullPath(stored));
            var inputs = (JArray)JObject.Parse(text)["inputs"]!;
            var nullObject = (JObject)inputs[0];
            var absentObject = (JObject)inputs[1];
            Assert.AreEqual("nullable", nullObject["id"]!.Value<string>());
            Assert.IsTrue(nullObject.TryGetValue("default", out var defaultToken));
            Assert.AreEqual(JTokenType.Null, defaultToken!.Type,
                "explicit JSON null is written as default:null");
            Assert.AreEqual("absent", absentObject["id"]!.Value<string>());
            Assert.IsFalse(absentObject.TryGetValue("default", out _),
                "an absent default is not serialized as null");

            var reopened = OpenWindow(stored);
            reopened.BuildView();
            Assert.AreEqual("null", reopened.Document!.Inputs[0].Default!.CanonicalText);
            Assert.IsNull(reopened.Document.Inputs[1].Default,
                "the absent-default state remains distinct from explicit null after reload");
        }

        [Test]
        public void WorkflowIOEdits_InputsNullAndAbsentPresence_SurviveSaveRoundTrip()
        {
            var nullStored = StoredPath("workflow-inputs-null.opweave.json");
            var nullWindow = AuthoringWindow(
                "workflow-inputs-null.opweave.json", DocWithInputsPresence(MemberPresence.Null));
            Assert.IsTrue(nullWindow.UpsertOutputEdit(
                null, new WorkflowOutput("result", new PortRef("work", "out"))).Applied);
            Assert.AreEqual(DocumentSyncOutcome.Saved, nullWindow.SaveDocument()!.Outcome);

            var absentStored = StoredPath("workflow-inputs-absent.opweave.json");
            var absentWindow = AuthoringWindow(
                "workflow-inputs-absent.opweave.json", DocWithInputsPresence(MemberPresence.Absent));
            Assert.IsTrue(absentWindow.UpsertOutputEdit(
                null, new WorkflowOutput("result", new PortRef("work", "out"))).Applied);
            Assert.AreEqual(DocumentSyncOutcome.Saved, absentWindow.SaveDocument()!.Outcome);

            var nullText = File.ReadAllText(FullPath(nullStored));
            var absentText = File.ReadAllText(FullPath(absentStored));
            Assert.AreEqual(JTokenType.Null, JObject.Parse(nullText)["inputs"]!.Type,
                "an unrelated Workflow I/O edit preserves explicit inputs:null");
            Assert.IsFalse(JObject.Parse(absentText).TryGetValue("inputs", out _),
                "an unrelated Workflow I/O edit does not materialize absent inputs");
            Assert.AreEqual(
                MemberPresence.Null,
                WorkflowSerializer.Read(nullText).Value!.InputsPresence);
            Assert.AreEqual(
                MemberPresence.Absent,
                WorkflowSerializer.Read(absentText).Value!.InputsPresence);
        }

        private static Dictionary<string, string> IoDefaultDrafts(
            LegacyWorkflowWindow window) =>
            (Dictionary<string, string>)typeof(LegacyWorkflowWindow)
                .GetField("_ioDefaultDrafts", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;

        private static HashSet<string> IoDefaultRawMode(
            LegacyWorkflowWindow window) =>
            (HashSet<string>)typeof(LegacyWorkflowWindow)
                .GetField("_ioDefaultRawMode", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;

        private static WorkflowDocument DocWithInputsPresence(MemberPresence presence) =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.inputs-" + presence.ToString().ToLowerInvariant(),
                Title = "Inputs presence",
                InputsPresence = presence,
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "start", Operation = "core.start", Version = 1,
                    },
                    new NodeData
                    {
                        Id = "work", Operation = "test.work", Version = 1,
                    },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "work"),
                },
            }).Value!;

        [Test]
        public void NodeMoveGesture_SaveCloseReopen_RestoresPosition()
        {
            var stored = StoredPath("move.opweave.json");
            var window = AuthoringWindow("move.opweave.json", Doc());
            var before = ReadBytes(stored);
            var view = window.View!;
            var work = view.ElementFor("work")!;

            work.SetPosition(new Rect(320, 140, 0, 0));
            view.graphViewChanged(new GraphViewChange
            {
                movedElements = new List<GraphElement> { work },
            });
            view.FlushPendingMoves();

            Assert.AreEqual(320, window.Document!.Layout!.Nodes["work"].X);
            Assert.AreEqual(140, window.Document.Layout.Nodes["work"].Y);
            Assert.IsTrue(window.hasUnsavedChanges,
                "the applied move is unsaved document state");
            Assert.AreEqual(before, ReadBytes(stored),
                "a move alone never writes file bytes before explicit save");
            Assert.AreEqual(320, view.ElementFor("work")!.style.left.value.value,
                "the rebuilt projection reads the document position");

            Assert.AreEqual(DocumentSyncOutcome.Saved,
                window.SaveDocument()!.Outcome);
            Assert.IsFalse(window.hasUnsavedChanges);
            UnityEngine.Object.DestroyImmediate(window);

            var reopened = OpenWindow(stored);
            reopened.BuildView();
            Assert.AreEqual(320, reopened.Document!.Layout!.Nodes["work"].X);
            Assert.AreEqual(140, reopened.Document.Layout.Nodes["work"].Y);
            Assert.AreEqual(320, reopened.View!.ElementFor("work")!.style.left.value.value,
                "close/reopen restores the element from layout.nodes");
            Assert.AreEqual(140, reopened.View.ElementFor("work")!.style.top.value.value);
        }

        [Test]
        public void NodeMoveGesture_NoEffectiveChange_WritesNothing()
        {
            var stored = StoredPath("move-noop.opweave.json");
            var window = AuthoringWindow("move-noop.opweave.json", Doc());
            var beforeBytes = ReadBytes(stored);
            var beforeDocument = WorkflowSerializer.Write(window.Document!);
            var view = window.View!;
            var work = view.ElementFor("work")!;

            work.SetPosition(new Rect(200, 0, 0, 0));
            view.graphViewChanged(new GraphViewChange
            {
                movedElements = new List<GraphElement> { work },
            });
            view.FlushPendingMoves();

            Assert.AreEqual(beforeDocument, WorkflowSerializer.Write(window.Document!),
                "a zero-delta move is not adopted as a document edit");
            Assert.IsFalse(window.hasUnsavedChanges,
                "a no-op move never dirties the window");
            Assert.AreEqual(beforeBytes, ReadBytes(stored),
                "a no-op move leaves file bytes untouched");
        }

        [Test]
        public void NodeMoveGesture_UnknownLayoutEntry_FollowsReadDropRule()
        {
            // §A8's existing rule drops layout entries whose node id is
            // absent while reading. Moving a real node must neither
            // resurrect nor preserve that stale key through the save.
            const string json =
                @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""workflow.move-unknown"",
  ""nodes"": [
    {""id"": ""start"", ""operation"": ""core.start"", ""version"": 1},
    {""id"": ""work"", ""operation"": ""test.work"", ""version"": 1}
  ],
  ""controlEdges"": [],
  ""layout"": {""nodes"": {""ghost"": {""x"": 999, ""y"": 999}, ""work"": {""x"": 200, ""y"": 0}}, ""notes"": []}
}
";
            var stored = StoredPath("move-unknown.opweave.json");
            File.WriteAllText(FullPath(stored), json);
            var window = OpenWindow(stored);
            window.BuildView();
            Assert.IsFalse(window.Document!.Layout!.Nodes.ContainsKey("ghost"),
                "the §A3 reader drops the unknown-node layout entry");
            var work = window.View!.ElementFor("work")!;
            work.SetPosition(new Rect(240, 80, 0, 0));
            window.View.graphViewChanged(new GraphViewChange
            {
                movedElements = new List<GraphElement> { work },
            });
            window.View.FlushPendingMoves();
            Assert.AreEqual(DocumentSyncOutcome.Saved,
                window.SaveDocument()!.Outcome);

            var written = File.ReadAllText(FullPath(stored));
            StringAssert.Contains("\"work\"", written);
            Assert.IsFalse(written.Contains("\"ghost\""),
                "the stale unknown-node entry is not written back");
            Assert.AreEqual(240, ReadDocument(stored).Value!.Layout!.Nodes["work"].X);
        }

        [Test]
        public void BoundaryEdges_RejectedDeleteAndEndpointDrag_LeaveDocumentAndGraphUnchanged()
        {
            // §H9 仕様 11/12: inputs/inputBindings/outputs are displayed but
            // never edited in v0.1.3. Drive the same public DeleteElements
            // endpoint Unity's EdgeDragHelper uses, then the endpoint re-drop
            // funnel: both are rejected, so the document and the projection
            // remain exactly as they were.
            var window = AuthoringWindow("boundary.opweave.json", BoundaryDoc());
            var before = WorkflowSerializer.Write(window.Document!);
            var view = window.View!;
            var substituteOutput = view.ElementFor("work")!.DataPortFor(
                "substitute", Direction.Output);
            var boundaryEdges = BoundaryEdges(view);
            Assert.AreEqual(2, boundaryEdges.Count,
                "the fixture renders one inputBinding edge and one output edge");

            var outputs = new List<Port>();
            var inputs = new List<Port>();
            Edge? inputBindingEdge = null;
            foreach (var edge in boundaryEdges)
            {
                Assert.IsFalse(edge.capabilities.HasFlag(Capabilities.Deletable),
                    "a read-only boundary edge is never deletable");
                Assert.AreEqual(PickingMode.Ignore, edge.pickingMode,
                    "a read-only boundary edge does not start edge gestures");
                Assert.AreEqual(PickingMode.Ignore, edge.edgeControl.pickingMode,
                    "the edge hit-test child does not start edge gestures either");
                Assert.IsNotNull(edge.output);
                Assert.IsNotNull(edge.input);
                outputs.Add(edge.output!);
                inputs.Add(edge.input!);
                if (edge.output!.node?.title.StartsWith(
                    "input:", StringComparison.Ordinal) == true)
                {
                    inputBindingEdge = edge;
                }
            }
            Assert.IsNotNull(inputBindingEdge,
                "the inputBinding edge is the dangerous endpoint re-drag case");
            var inputEdge = inputBindingEdge!;
            var edgeCount = EdgeCount(view);

            // A drag outside every port is not the canvas add-Operation
            // gesture when the dragged edge is a read-only boundary edge.
            var addRequests = 0;
            view.AddOperationRequested = _ => addRequests++;
            view.OnDropOutsidePort(inputEdge, Vector2.zero);
            Assert.AreEqual(0, addRequests,
                "the rejected boundary-edge drag opens no add-Operation picker");

            // EdgeDragHelper deletes an existing edge through this public
            // API before completing or abandoning the re-drag. The view's
            // graphViewChanged result must leave nothing for GraphView to
            // disconnect/remove when every entry is read-only.
            var removal = new List<GraphElement>();
            foreach (var edge in boundaryEdges)
            {
                removal.Add(edge);
            }
            view.DeleteElements(removal);
            Assert.AreEqual(before, WorkflowSerializer.Write(window.Document!),
                "the rejected boundary-edge delete leaves the document unchanged");
            AssertBoundaryProjectionUnchanged(
                view, boundaryEdges, outputs, inputs, edgeCount);

            // The dangerous endpoint case: the detached boundary end of an
            // inputBinding edge is dropped on a document output, which would
            // otherwise look like a new document data edge. The boundary
            // edge pins its endpoints and the connect funnel rejects it.
            var pinnedOutput = inputEdge.output;
            inputEdge.output = substituteOutput;
            Assert.AreSame(pinnedOutput, inputEdge.output,
                "the boundary edge endpoint itself is pinned");
            view.graphViewChanged(new GraphViewChange
            {
                edgesToCreate = new List<Edge> { inputEdge },
            });

            Assert.AreEqual(before, WorkflowSerializer.Write(window.Document!),
                "the rejected endpoint re-drag leaves the document unchanged");
            AssertBoundaryProjectionUnchanged(
                view, boundaryEdges, outputs, inputs, edgeCount);
        }

        [Test]
        public void DeleteSelection_Cut_LeavesDocumentUnchanged()
        {
            // Unity's Cut copies — nothing, the view registers no
            // serializer — and then runs DeleteSelectionOperation("Cut"):
            // honoring it would drop the node with nothing to paste back.
            // Only the "Delete" operation deletes.
            var window = AuthoringWindow("cut.opweave.json", Doc());
            var before = WorkflowSerializer.Write(window.Document!);
            var view = window.View!;
            view.AddToSelection(view.ElementFor("work")!);

            view.deleteSelection("Cut", GraphView.AskUser.DontAskUser);
            Assert.AreEqual(before, WorkflowSerializer.Write(window.Document!),
                "Cut must leave the document unchanged");

            view.deleteSelection("Delete", GraphView.AskUser.DontAskUser);
            Assert.AreEqual(1, window.Document!.Nodes.Count,
                "the Delete operation removes the selected node");
        }

        [Test]
        public void DeleteSelection_OnlyStart_IsKept_WithoutAValidationCode()
        {
            // §H9 仕様 2: the delete command keeps the document's only
            // core.start. OW-VAL-001 means zero or several start nodes
            // (SPEC §J) and this document has one, so the refusal lists
            // no diagnostic.
            var window = AuthoringWindow("onlystart.opweave.json", Doc());
            var before = WorkflowSerializer.Write(window.Document!);
            var view = window.View!;
            view.AddToSelection(view.ElementFor("start")!);

            view.deleteSelection("Delete", GraphView.AskUser.DontAskUser);

            Assert.AreEqual(before, WorkflowSerializer.Write(window.Document!),
                "the only core.start survives the delete");
            CollectionAssert.IsEmpty(window.RejectedEdits,
                "the kept start is a notice, not a diagnostic");
        }

        [Test]
        public void EdgeRedrag_RefusedDrop_RestoresTheDraggedEdge()
        {
            // Unity's endpoint re-drag (EdgeDragHelper.HandlePointerUp)
            // deletes the dragged edge through DeleteElements, then drops
            // the same Edge on the new port. Dropping start→a's input end
            // on b duplicates start→b: the connect is refused (OW-WF-004)
            // and the refused gesture leaves the document as it found it.
            // A drop on a free port applies both halves.
            var doc = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.redrag",
                Title = "Redrag",
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "c", Operation = "test.work", Version = 1 },
                },
                ControlEdges = new List<ControlEdge>
                {
                    new ControlEdge("start", "a"),
                    new ControlEdge("start", "b"),
                },
            }).Value!;
            var window = AuthoringWindow("redrag.opweave.json", doc);
            var before = WorkflowSerializer.Write(window.Document!);
            var view = window.View!;

            // EdgeDragHelper's sequence, replayed: the drop target comes
            // from the view the drag started on, then the delete, then
            // the drop of the same Edge.
            var dragged = ControlEdgeTo(view, "a");
            var duplicate = view.ElementFor("b")!.ControlInput;
            view.graphViewChanged(new GraphViewChange
            {
                elementsToRemove = new List<GraphElement> { dragged },
            });
            Assert.AreEqual(1, window.Document!.ControlEdges.Count,
                "the drag's delete half reached the document");
            dragged.input = duplicate;
            view.graphViewChanged(new GraphViewChange
            {
                edgesToCreate = new List<Edge> { dragged },
            });

            Assert.AreEqual(before, WorkflowSerializer.Write(window.Document!),
                "the refused re-drag restores the document exactly");
            Assert.AreEqual(1, window.RejectedEdits.Count);
            Assert.AreEqual("OW-WF-004", window.RejectedEdits[0].Code);

            var again = ControlEdgeTo(view, "a");
            var free = view.ElementFor("c")!.ControlInput;
            view.graphViewChanged(new GraphViewChange
            {
                elementsToRemove = new List<GraphElement> { again },
            });
            again.input = free;
            view.graphViewChanged(new GraphViewChange
            {
                edgesToCreate = new List<Edge> { again },
            });
            var edges = window.Document!.ControlEdges;
            Assert.AreEqual(2, edges.Count);
            Assert.AreEqual("b", edges[0].To);
            Assert.AreEqual("c", edges[1].To,
                "a drop on a free port re-routes the edge");
        }

        [Test]
        public void Inspector_KeepsItsNodeAcrossEdits_AndClosesWhenItIsDeleted()
        {
            // §H9 仕様 5: every applied edit rebuilds the projection, and
            // GraphView unselects a selected element as the rebuild
            // detaches it — a refresh must not close the inspector. A
            // headless window has no panel, so the detach handler's
            // OnUnselected call is made by hand on the replaced element;
            // the real-panel path is interactive evidence.
            var window = AuthoringWindow("inspect.opweave.json", Doc());
            var view = window.View!;
            var original = view.ElementFor("work")!;
            view.AddToSelection(original);
            Assert.AreEqual("work", window.InspectedNodeId);

            view.graphViewChanged(new GraphViewChange
            {
                elementsToRemove = new List<GraphElement>
                {
                    ControlEdgeTo(view, "work"),
                },
            });
            Assert.AreEqual(0, window.Document!.ControlEdges.Count);
            original.OnUnselected();
            Assert.AreEqual("work", window.InspectedNodeId,
                "the rebuild's detach must not close the inspector");
            Assert.IsTrue(view.selection.Contains(view.ElementFor("work")!),
                "the node's fresh element is selected again");

            view.deleteSelection("Delete", GraphView.AskUser.DontAskUser);
            Assert.AreEqual(1, window.Document!.Nodes.Count);
            Assert.IsNull(window.InspectedNodeId,
                "deleting the inspected node closes the inspector");
        }

        // ── Multi-document routing (SPEC §H9 仕様 1, §G0) ───────────

        [Test]
        public void TwoDocuments_InterleavedEditAndSave_StayBoundToTheirOwnPaths()
        {
            var firstStored = StoredPath("first.opweave.json");
            var secondStored = StoredPath("second.opweave.json");
            var first = AuthoringWindow("first.opweave.json",
                Doc(id: "workflow.first", x: 1));
            var second = AuthoringWindow("second.opweave.json",
                Doc(id: "workflow.second", x: 2));
            var secondBytes = ReadBytes(secondStored);

            var view = first.View!;
            view.AddToSelection(view.ElementFor("work")!);
            view.deleteSelection("Delete", GraphView.AskUser.DontAskUser);

            Assert.AreEqual(1, first.Document!.Nodes.Count,
                "the first document loses its edited node");
            Assert.AreEqual(2, second.Document!.Nodes.Count,
                "the second document does not observe the first edit");
            Assert.AreEqual("workflow.second", second.Document.Id,
                "the second window keeps its own document identity");

            first.SaveDocument();

            Assert.IsFalse(first.hasUnsavedChanges,
                "the first explicit save applies to its own document");
            Assert.AreEqual(1, ReadDocument(firstStored).Value!.Nodes.Count,
                "the first file records the first window's edit");
            Assert.AreEqual(secondBytes, ReadBytes(secondStored),
                "the first save never writes the second document's file");
            Assert.AreEqual(2, ReadDocument(secondStored).Value!.Nodes.Count,
                "the second file keeps its original document");
            Assert.IsFalse(second.hasUnsavedChanges,
                "the untouched second document remains clean");
        }

        [Test]
        public void TwoDocuments_ReverseOrderEditsAndSaves_StayBoundToTheirOwnPaths()
        {
            var firstStored = StoredPath("reverse-first.opweave.json");
            var secondStored = StoredPath("reverse-second.opweave.json");
            var first = AuthoringWindow("reverse-first.opweave.json",
                Doc(id: "workflow.reverse-first", x: 1));
            var second = AuthoringWindow("reverse-second.opweave.json",
                Doc(id: "workflow.reverse-second", x: 2));
            var firstBytes = ReadBytes(firstStored);

            var secondView = second.View!;
            secondView.AddToSelection(secondView.ElementFor("work")!);
            secondView.deleteSelection("Delete", GraphView.AskUser.DontAskUser);

            Assert.AreEqual(2, first.Document!.Nodes.Count,
                "the first-opened document does not observe the second edit");
            Assert.AreEqual(1, second.Document!.Nodes.Count,
                "the second-opened document loses only its own edited node");

            second.SaveDocument();

            Assert.AreEqual(firstBytes, ReadBytes(firstStored),
                "the second save never writes the first-opened document's file");
            Assert.AreEqual(1, ReadDocument(secondStored).Value!.Nodes.Count,
                "the second file records the second window's edit");
            Assert.IsFalse(first.hasUnsavedChanges,
                "the untouched first document remains clean");
            Assert.IsFalse(second.hasUnsavedChanges,
                "the second explicit save applies to its own document");
        }

        [Test]
        public void TwoDocuments_SelectionAndValidationStayBoundToOwningWindow()
        {
            var first = AuthoringWindow("route-first.opweave.json",
                Doc(id: "workflow.route-first", x: 1));
            var second = AuthoringWindow("route-second.opweave.json",
                Doc(id: "workflow.route-second", x: 2));

            first.View!.AddToSelection(first.View.ElementFor("work")!);
            Assert.AreEqual("work", first.InspectedNodeId);
            Assert.IsNull(second.InspectedNodeId,
                "the first selection must not inspect the second document");

            second.View!.AddToSelection(second.View.ElementFor("work")!);
            Assert.AreEqual("work", first.InspectedNodeId,
                "the second selection must not replace the first inspector");
            Assert.AreEqual("work", second.InspectedNodeId);

            first.PublishValidationDiagnostics(new[]
            {
                new Diagnostic(
                    "OW-VAL-001", Severity.Error, "first fixture", NodeId: "work"),
            });
            StringAssert.Contains("OW-VAL-001", first.View.BadgeFor("work")!,
                "the first validation result lands on the first document's node");
            Assert.IsNull(second.View.BadgeFor("work"),
                "the first validation result never badges the second document");
            Assert.AreEqual(0, second.UnmappedDiagnostics.Count,
                "the first validation result never fills the second diagnostics list");

            second.PublishValidationDiagnostics(new[]
            {
                new Diagnostic(
                    "OW-VAL-004", Severity.Error, "second fixture", NodeId: "work"),
            });
            StringAssert.Contains("OW-VAL-001", first.View.BadgeFor("work")!,
                "the second validation publication does not replace the first window's badges");
            StringAssert.Contains("OW-VAL-004", second.View.BadgeFor("work")!,
                "the second validation result lands on its own node");
        }

        [Test]
        public void TwoDocuments_RegistryRefresh_RefreshesEachWindowWithoutCrossingState()
        {
            LegacyJsonSync.RegistrySnapshotSource = () => null;
            var scheduled = new Queue<Action>();
            LegacyLiveValidation.Schedule = (_, action) => scheduled.Enqueue(action);
            var firstStored = StoredPath("refresh-first.opweave.json");
            var secondStored = StoredPath("refresh-second.opweave.json");
            WriteDocument(firstStored, Doc(id: "workflow.refresh-first", x: 1));
            WriteDocument(secondStored, Doc(id: "workflow.refresh-second", x: 2));
            var first = OpenWindow(firstStored);
            first.BuildView();
            var second = OpenWindow(secondStored);
            second.BuildView();
            while (scheduled.Count > 0)
            {
                scheduled.Dequeue()();
            }
            first.View!.AddToSelection(first.View.ElementFor("work")!);
            var firstDocument = WorkflowSerializer.Write(first.Document!);
            var secondDocument = WorkflowSerializer.Write(second.Document!);
            LegacyRegistryRefresh.WindowsSource = () => new[] { first, second };

            LegacyRegistryRefresh.OnRegistryChanged(new[]
            {
                new RegistryChange(
                    "removed", "test.work", 1, null,
                    Array.Empty<Diagnostic>()),
            });

            Assert.AreEqual(2, scheduled.Count,
                "each open window re-arms its own validation pass");
            Assert.AreEqual(firstDocument, WorkflowSerializer.Write(first.Document!),
                "the refresh never writes the first document");
            Assert.AreEqual(secondDocument, WorkflowSerializer.Write(second.Document!),
                "the refresh never writes the second document");
            Assert.AreEqual("work", first.InspectedNodeId,
                "the first window keeps its own inspector selection");
            Assert.IsNull(second.InspectedNodeId,
                "the refresh never copies the first selection into the second window");
        }

        [Test]
        public void TwoDocuments_CloseOneAndReopen_LeavesSurvivingWindowIndependent()
        {
            var firstStored = StoredPath("close-first.opweave.json");
            var first = AuthoringWindow("close-first.opweave.json",
                Doc(id: "workflow.close-first", x: 1));
            var second = AuthoringWindow("close-second.opweave.json",
                Doc(id: "workflow.close-second", x: 2));
            second.View!.AddToSelection(second.View.ElementFor("work")!);

            UnityEngine.Object.DestroyImmediate(first);
            _windows.Remove(first);
            second.PerformOpenCheck();

            Assert.AreEqual("workflow.close-second", second.Document!.Id,
                "closing the first window must not rebind the survivor");
            Assert.AreEqual("work", second.InspectedNodeId,
                "closing the first window must not clear the survivor's inspector");
            Assert.AreEqual(2, second.Document.Nodes.Count,
                "closing the first window must not edit the survivor's document");

            var reopened = OpenWindow(firstStored);
            Assert.AreEqual("workflow.close-first", reopened.Document!.Id,
                "the reopened window reads its own file rather than the survivor's session");
            Assert.AreEqual(2, reopened.Document.Nodes.Count);
            Assert.IsFalse(reopened.hasUnsavedChanges,
                "the reopened document is clean from its own file");
        }

        // ── Seams' housekeeping ──────────────────────────────────────

        [Test]
        public void SyncSeamOccupancy_ReportsAndResets()
        {
            var occupancy = LegacyJsonSync.SyncSeamOccupancy();
            Assert.IsNotEmpty(occupancy);
            LegacyJsonSync.ClearSyncTestState();
            foreach (var pair in LegacyJsonSync.SyncSeamOccupancy())
            {
                Assert.AreEqual(0, pair.Value,
                    "seam '" + pair.Key + "' must reset between fixtures");
            }
        }
    }
}
