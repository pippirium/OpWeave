#nullable enable

// T-W5.1-10 [Edit] tests (SPEC §H9 仕様 12): document-scoped Undo/Redo.
// The main round-trip test walks every admitted edit kind through the
// same window funnels as the GUI, then unwinds and reapplies the whole
// linear history. Because the implementation stores immutable
// WorkflowDocument objects, the assertions use reference identity as well
// as the §A3 write: a same-shaped replacement is not enough evidence for
// the exact round-trip contract. Detached headless windows exercise the
// document, projection, persistence and validation seams without needing
// a graphics device.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    internal sealed class LegacyUndoRedoTests
    {
        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        private string _root = null!;
        private string _dir = null!;
        private readonly List<LegacyWorkflowWindow> _windows =
            new List<LegacyWorkflowWindow>();
        private readonly List<string> _identities = new List<string>();

        [SetUp]
        public void SetUp()
        {
            _root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            _dir = Path.GetFullPath(Path.Combine(
                _root, "Temp", "OpWeaveLegacyUndoRedoTests"));
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            Directory.CreateDirectory(_dir);
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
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
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
            ClearIntentRecords();
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        // ── Fixture plumbing ─────────────────────────────────────────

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

        private void WriteDocument(string stored, WorkflowDocument document)
        {
            var full = FullPath(stored);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(
                full, s_utf8.GetBytes(WorkflowSerializer.Write(document)));
        }

        private byte[] ReadBytes(string stored) => File.ReadAllBytes(FullPath(stored));

        // Synthesize the same Ctrl+key event the focused editor window
        // receives from the OS and pass it to the window's production
        // shortcut handler. Batchmode has no graphics device for a real
        // EditorWindow panel, so panel dispatch itself is outside this
        // headless fixture; the event object, modifiers and window command
        // boundary remain the production path under test.
        internal static void SendWindowKey(
            LegacyWorkflowWindow window, KeyCode keyCode,
            EventModifiers modifiers = EventModifiers.Control)
        {
            var osEvent = new Event
            {
                type = EventType.KeyDown,
                keyCode = keyCode,
                character = '\0',
                modifiers = modifiers,
            };
            using (var keyDown = KeyDownEvent.GetPooled(osEvent))
            {
                window.OnUndoRedoShortcut(keyDown);
            }
        }

        private LegacyWorkflowWindow OpenWindow(string stored)
        {
            var window = LegacyEditorCommands.OpenForPath(stored, null);
            Assert.IsNotNull(window, "the document window did not open");
            return Track(window!);
        }

        private LegacyWorkflowWindow AuthoringWindow(
            string fileName, WorkflowDocument document)
        {
            // The projection does not need Descriptor metadata in these
            // tests: document-implied ports are sufficient, and the edit
            // funnels under test are document edits rather than Registry
            // presentation. Validation is captured per test.
            LegacyJsonSync.RegistrySnapshotSource = () => null;
            LegacyLiveValidation.Schedule = (_, _) => { };
            var stored = StoredPath(fileName);
            WriteDocument(stored, document);
            var window = OpenWindow(stored);
            window.BuildView();
            return window;
        }

        private static WorkflowDocument Doc(
            string title = "Undo",
            double x = 0,
            string id = "workflow.undo") =>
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

        private static RegisteredOperation WorkOperation()
        {
            var descriptor = Op.Define("test.work", 1)
                .Summary("Undo/redo fixture operation.")
                .Input("in", "core.String", required: false)
                .Output("out", "core.String")
                .Build();
            return new RegisteredOperation(
                descriptor,
                OperationOrigin.Standard,
                "OpWeave.Operations",
                null,
                DescriptorHash.Compute(descriptor),
                new string('a', 64));
        }

        private static void AssertApplied(LegacyEditResult result, string edit)
        {
            Assert.IsTrue(
                result.Applied,
                edit + " was refused: " + string.Join(
                    ";", result.Diagnostics.Select(d => d.Code + " " + d.Message)));
        }

        private static void AssertExactDocument(
            WorkflowDocument expected, LegacyWorkflowWindow window, string step)
        {
            Assert.AreSame(expected, window.Document,
                step + ": Undo/Redo must restore the exact immutable document object");
            Assert.AreEqual(
                WorkflowSerializer.Write(expected),
                WorkflowSerializer.Write(window.Document!),
                step + ": the §A3 document form differs");
            if (window.View is not null)
            {
                Assert.AreEqual(
                    window.Document!.Nodes.Count, window.View.NodeElementCount,
                    step + ": the projection was not rebuilt for the restored document");
            }
        }

        private static LegacyEdgeRef EdgeIdentity(Edge edge) =>
            edge.userData as LegacyEdgeRef ??
            throw new AssertionException("the edge carries no document identity");

        private static Edge FindDocumentEdge(
            LegacyGraphView view, bool control, string toNode, string toPort)
        {
            foreach (var element in view.graphElements)
            {
                if (element is not Edge { userData: LegacyEdgeRef identity } edge)
                {
                    continue;
                }
                if (identity.Control == control &&
                    identity.To == toNode &&
                    (control || identity.ToPort == toPort))
                {
                    return edge;
                }
            }
            throw new AssertionException(
                "no rendered " + (control ? "control" : "data") +
                " edge into " + toNode + "." + toPort);
        }

        private static void RemoveGraphElement(LegacyGraphView view, GraphElement element)
        {
            view.graphViewChanged(new GraphViewChange
            {
                elementsToRemove = new List<GraphElement> { element },
            });
        }

        private static void ConnectPorts(LegacyGraphView view, Port output, Port input)
        {
            view.graphViewChanged(new GraphViewChange
            {
                edgesToCreate = new List<Edge>
                {
                    new Edge { output = output, input = input },
                },
            });
        }

        // ── Cancelled endpoint re-drag history boundary ─────────────

        [Test]
        public void CancelledEndpointReDrag_RestoresEdgeAndRedoFuture()
        {
            // The endpoint re-drag provisionally deletes its edge before
            // the drop is known. Dropping that edge on empty canvas is a
            // cancel, not the add-Operation gesture: the delete is
            // retracted and the redo future it provisionally cleared is
            // restored because the whole gesture has no net forward edit.
            var window = AuthoringWindow("cancel-redrag.opweave.json", Doc());
            var initial = window.Document!;
            AssertApplied(
                window.SetParameterEdit("work", "in", new JValue("redo-target")),
                "parameter edit");
            var edited = window.Document!;
            Assert.IsTrue(window.UndoDocumentEdit(), "the setup edit must undo");
            AssertExactDocument(initial, window, "setup undo");
            Assert.AreEqual(1, window.RedoHistoryCount,
                "the setup undo must leave one redo transition");

            var edge = FindDocumentEdge(window.View!, true, "work", "");
            RemoveGraphElement(window.View!, edge);
            Assert.IsFalse(window.Document!.ControlEdges.Any(),
                "the provisional endpoint re-drag delete did not reach the document");
            Assert.AreEqual(0, window.RedoHistoryCount,
                "the provisional delete initially clears the redo future");

            var addRequests = 0;
            window.View!.AddOperationRequested = _ => addRequests++;
            window.View.OnDropOutsidePort(edge, Vector2.zero);
            Assert.AreEqual(0, addRequests,
                "cancelling an existing edge re-drag must not open the add-Operation picker");
            AssertExactDocument(initial, window, "cancelled endpoint re-drag");
            Assert.AreEqual(1, window.Document!.ControlEdges.Count,
                "the cancelled re-drag restores its document edge");
            Assert.AreEqual(0, window.UndoHistoryCount,
                "the cancelled delete/restore pair is not a document edit pair");
            Assert.AreEqual(1, window.RedoHistoryCount,
                "the no-net-edit cancel restores the redo future it provisionally cleared");
            Assert.IsTrue(window.RedoDocumentEdit(),
                "the restored redo transition must be executable");
            AssertExactDocument(edited, window, "redo after cancelled endpoint re-drag");
        }

        [Test]
        public void IncompatibleEndpointReDragDrop_RestoresOriginalEdge()
        {
            // The same cancellation boundary applies when the endpoint is
            // dropped on a port the §H9 pairing filter rejects. The refused
            // pair never reaches the document and the original edge returns.
            var window = AuthoringWindow("incompatible-redrag.opweave.json", Doc());
            var initial = window.Document!;
            var view = window.View!;
            var edge = FindDocumentEdge(view, true, "work", "");
            RemoveGraphElement(view, edge);
            Assert.IsFalse(window.Document!.ControlEdges.Any(),
                "the provisional endpoint re-drag delete did not reach the document");

            edge.input = view.ElementFor("work")!.DataPortFor("in", Direction.Input);
            view.graphViewChanged(new GraphViewChange
            {
                edgesToCreate = new List<Edge> { edge },
            });
            AssertExactDocument(initial, window, "incompatible endpoint re-drag");
            Assert.AreEqual(1, window.Document!.ControlEdges.Count,
                "the incompatible drop restores the original control edge");
            Assert.AreEqual(0, window.UndoHistoryCount,
                "the cancelled incompatible re-drag is not an undoable edit pair");
        }

        // ── Exact round-trip over every admitted edit kind ───────────

        [Test]
        public void UndoRedo_AllAdmittedEditKinds_RoundTripExactDocuments()
        {
            var stored = StoredPath("all-edits.opweave.json");
            var window = AuthoringWindow("all-edits.opweave.json", Doc());
            var originalBytes = ReadBytes(stored);
            var originalBaseline = window.BaselineBytesHash;
            var states = new List<WorkflowDocument> { window.Document! };
            var labels = new List<string> { "initial" };

            void Mark(string label)
            {
                states.Add(window.Document!);
                labels.Add(label);
                Assert.AreEqual(
                    states.Count - 1, window.UndoHistoryCount,
                    label + ": the applied edit was not recorded once");
                Assert.AreEqual(0, window.RedoHistoryCount,
                    label + ": a forward edit must clear the redo future");
                CollectionAssert.AreEqual(originalBytes, ReadBytes(stored),
                    label + ": an edit before explicit Save must not write file bytes");
                Assert.AreEqual(originalBaseline, window.BaselineBytesHash,
                    label + ": an edit must not move the sync baseline revision");
            }

            // Node creation and node movement.
            AssertApplied(
                window.AddOperationAt(WorkOperation(), new Vector2(400, 80)),
                "node create");
            Mark("node create");
            var addedId = window.Document!.Nodes
                .Select(node => node.Id)
                .Single(id => id != "start" && id != "work");
            var addedElement = window.View!.ElementFor(addedId)!;
            addedElement.SetPosition(new Rect(510, 170, 0, 0));
            window.View.graphViewChanged(new GraphViewChange
            {
                movedElements = new List<GraphElement> { addedElement },
            });
            window.View.FlushPendingMoves();
            Assert.AreEqual(510, window.Document!.Layout!.Nodes[addedId].X);
            Mark("node move");

            // Parameter set and clear.
            AssertApplied(
                window.SetParameterEdit("work", "in", new JValue("alpha")),
                "parameter set");
            Mark("parameter set");
            AssertApplied(window.ClearParameterEdit("work", "in"), "parameter clear");
            Mark("parameter clear");

            // Control and data edge connection.
            var workElement = window.View.ElementFor("work")!;
            addedElement = window.View.ElementFor(addedId)!;
            ConnectPorts(
                window.View,
                workElement.ControlPortFor("next"), addedElement.ControlInput);
            Assert.IsTrue(window.Document!.ControlEdges.Any(edge => edge.To == addedId),
                "the control connection did not reach the document");
            Mark("control edge connect");
            workElement = window.View.ElementFor("work")!;
            addedElement = window.View.ElementFor(addedId)!;
            ConnectPorts(
                window.View,
                workElement.DataPortFor("out", Direction.Output),
                addedElement.DataPortFor("in", Direction.Input));
            Assert.IsTrue(window.Document!.DataEdges.Any(edge =>
                edge.To.Node == addedId && edge.To.Port == "in"),
                "the data connection did not reach the document");
            Mark("data edge connect");

            // Workflow input add, edit and delete; inputBinding add and remove.
            AssertApplied(
                window.UpsertInputEdit(
                    null, new WorkflowInput("seed", "core.String", true)),
                "workflow input add");
            Mark("workflow input add");
            AssertApplied(
                window.UpsertInputEdit(
                    "seed",
                    new WorkflowInput(
                        "renamed", "core.Int", false,
                        JsonValue.Parse("42").Value, "input description")),
                "workflow input edit");
            Mark("workflow input edit");
            AssertApplied(
                window.AddBindingEdit(
                    new InputBinding("renamed", new PortRef("work", "in"))),
                "inputBinding add");
            Mark("inputBinding add");
            AssertApplied(window.RemoveBindingAtEdit(0), "inputBinding remove");
            Mark("inputBinding remove");
            AssertApplied(window.DeleteInputEdit("renamed"), "workflow input delete");
            Mark("workflow input delete");

            // Workflow output add, edit and delete.
            AssertApplied(
                window.UpsertOutputEdit(
                    null, new WorkflowOutput("result", new PortRef("work", "out"))),
                "workflow output add");
            Mark("workflow output add");
            AssertApplied(
                window.UpsertOutputEdit(
                    "result",
                    new WorkflowOutput(
                        "final", new PortRef("work", "out"), "output description")),
                "workflow output edit");
            Mark("workflow output edit");
            AssertApplied(window.DeleteOutputEdit("final"), "workflow output delete");
            Mark("workflow output delete");

            // Edge removals, then node deletion after its incident edges are gone.
            RemoveGraphElement(
                window.View, FindDocumentEdge(window.View, false, addedId, "in"));
            Assert.IsFalse(window.Document!.DataEdges.Any(edge => edge.To.Node == addedId),
                "the data edge removal did not reach the document");
            Mark("data edge remove");
            RemoveGraphElement(
                window.View, FindDocumentEdge(window.View, true, addedId, ""));
            Assert.IsFalse(window.Document!.ControlEdges.Any(edge => edge.To == addedId),
                "the control edge removal did not reach the document");
            Mark("control edge remove");
            RemoveGraphElement(window.View, window.View.ElementFor(addedId)!);
            Assert.IsFalse(window.Document!.Nodes.Any(node => node.Id == addedId),
                "the node deletion did not reach the document");
            Mark("node delete");

            // Explicit arbitrary-path JSON import replaces the whole document
            // while leaving this window's link, baseline and file bytes alone.
            var importStored = StoredPath("import-source.opweave.json");
            var imported = Doc(
                title: "Imported replacement", x: 333, id: "workflow.imported");
            WriteDocument(importStored, imported);
            var import = LegacyJsonSync.ImportJsonFrom(window, FullPath(importStored));
            Assert.AreEqual(DocumentSyncOutcome.Imported, import.Outcome,
                "the import fixture must apply");
            Mark("JSON import document replacement");
            Assert.AreEqual(stored, window.BoundPath,
                "import must not re-link the window to the selected file");

            // Undo every transition in reverse order. The reference assertion
            // proves exact immutable round-trip; the writer assertion is the
            // persisted representation of the same state.
            for (var index = states.Count - 1; index >= 1; index--)
            {
                Assert.IsTrue(window.UndoDocumentEdit(),
                    labels[index] + ": Undo refused a recorded edit");
                AssertExactDocument(states[index - 1], window,
                    "undo of " + labels[index]);
                CollectionAssert.AreEqual(originalBytes, ReadBytes(stored),
                    "undo of " + labels[index] + " wrote file bytes");
                Assert.AreEqual(originalBaseline, window.BaselineBytesHash,
                    "undo of " + labels[index] + " moved the baseline revision");
            }
            Assert.IsFalse(window.CanUndoDocumentEdit,
                "the initial document has no earlier edit to undo");
            Assert.IsFalse(window.hasUnsavedChanges,
                "undoing back to the baseline document reads clean again");
            Assert.IsFalse(window.UndoDocumentEdit(),
                "Undo at the oldest state is a bounded no-op");

            // Redo the same chain in forward order, again exact by object
            // identity and by serialized form.
            for (var index = 1; index < states.Count; index++)
            {
                Assert.IsTrue(window.RedoDocumentEdit(),
                    labels[index] + ": Redo refused an undone edit");
                AssertExactDocument(states[index], window,
                    "redo of " + labels[index]);
                CollectionAssert.AreEqual(originalBytes, ReadBytes(stored),
                    "redo of " + labels[index] + " wrote file bytes");
                Assert.AreEqual(originalBaseline, window.BaselineBytesHash,
                    "redo of " + labels[index] + " moved the baseline revision");
            }
            Assert.IsFalse(window.CanRedoDocumentEdit,
                "the newest document has no redo future");
            Assert.IsFalse(window.RedoDocumentEdit(),
                "Redo at the newest state is a bounded no-op");
            Assert.AreEqual(stored, window.BoundPath,
                "Undo/Redo never changed the file linkage");
        }

        // ── Per-window independence and redo invalidation ────────────

        [Test]
        public void TwoWindows_InterleavedEdits_HistoriesStayIndependent()
        {
            var firstStored = StoredPath("undo-first.opweave.json");
            var secondStored = StoredPath("undo-second.opweave.json");
            var first = AuthoringWindow(
                "undo-first.opweave.json", Doc(title: "First", id: "workflow.first"));
            var second = AuthoringWindow(
                "undo-second.opweave.json", Doc(title: "Second", id: "workflow.second"));
            var firstBytes = ReadBytes(firstStored);
            var secondBytes = ReadBytes(secondStored);
            var firstInitial = first.Document!;
            var secondInitial = second.Document!;

            AssertApplied(
                first.UpsertInputEdit(
                    null, new WorkflowInput("firstInput", "core.String", false)),
                "first edit 1");
            var firstAfterInput = first.Document!;
            AssertApplied(
                second.UpsertInputEdit(
                    null, new WorkflowInput("secondInput", "core.Int", true)),
                "second edit 1");
            var secondAfterInput = second.Document!;
            AssertApplied(
                first.UpsertOutputEdit(
                    null, new WorkflowOutput("firstOut", new PortRef("work", "out"))),
                "first edit 2");
            var firstAfterOutput = first.Document!;
            AssertApplied(
                second.UpsertOutputEdit(
                    null, new WorkflowOutput("secondOut", new PortRef("work", "out"))),
                "second edit 2");
            var secondAfterOutput = second.Document!;
            Assert.AreEqual(2, first.UndoHistoryCount);
            Assert.AreEqual(2, second.UndoHistoryCount);

            Assert.IsTrue(first.UndoDocumentEdit());
            AssertExactDocument(firstAfterInput, first, "first undo 1");
            AssertExactDocument(secondAfterOutput, second,
                "the first window's Undo must not touch the second document");
            Assert.IsTrue(second.UndoDocumentEdit());
            AssertExactDocument(secondAfterInput, second, "second undo 1");
            AssertExactDocument(firstAfterInput, first,
                "the second window's Undo must not touch the first document");
            Assert.IsTrue(first.UndoDocumentEdit());
            AssertExactDocument(firstInitial, first, "first undo 2");
            Assert.IsTrue(second.UndoDocumentEdit());
            AssertExactDocument(secondInitial, second, "second undo 2");
            Assert.IsFalse(first.hasUnsavedChanges);
            Assert.IsFalse(second.hasUnsavedChanges,
                "each window compares Undo state only against its own baseline");

            Assert.IsTrue(first.RedoDocumentEdit());
            AssertExactDocument(firstAfterInput, first, "first redo 1");
            AssertExactDocument(secondInitial, second,
                "the first window's Redo must not touch the second document");
            Assert.IsTrue(second.RedoDocumentEdit());
            AssertExactDocument(secondAfterInput, second, "second redo 1");
            AssertExactDocument(firstAfterInput, first,
                "the second window's Redo must not touch the first document");
            CollectionAssert.AreEqual(firstBytes, ReadBytes(firstStored));
            CollectionAssert.AreEqual(secondBytes, ReadBytes(secondStored));
        }

        [Test]
        public void WindowShortcuts_InvokeOwningWindowsHistoryOnly()
        {
            var first = AuthoringWindow(
                "shortcut-first.opweave.json",
                Doc(title: "First", id: "workflow.shortcut-first"));
            var second = AuthoringWindow(
                "shortcut-second.opweave.json",
                Doc(title: "Second", id: "workflow.shortcut-second"));
            var firstInitial = first.Document!;
            var secondInitial = second.Document!;
            AssertApplied(
                first.UpsertInputEdit(
                    null, new WorkflowInput("firstInput", "core.String", false)),
                "first shortcut fixture edit");
            var firstEdited = first.Document!;
            AssertApplied(
                second.UpsertInputEdit(
                    null, new WorkflowInput("secondInput", "core.String", false)),
                "second shortcut fixture edit");
            var secondEdited = second.Document!;

            SendWindowKey(first, KeyCode.Z);
            AssertExactDocument(firstInitial, first,
                "Ctrl+Z must undo the first window's document edit");
            AssertExactDocument(secondEdited, second,
                "Ctrl+Z in the first window must not touch the second window");
            Assert.AreEqual(1, first.RedoHistoryCount,
                "the first window consumed the shortcut against its own history");

            SendWindowKey(first, KeyCode.Y);
            AssertExactDocument(firstEdited, first,
                "Ctrl+Y must redo the first window's document edit");
            AssertExactDocument(secondEdited, second,
                "Ctrl+Y in the first window must not touch the second window");

            SendWindowKey(first, KeyCode.Z);
            AssertExactDocument(firstInitial, first,
                "the second Ctrl+Z establishes a redo future again");
            SendWindowKey(first, KeyCode.Z,
                EventModifiers.Control | EventModifiers.Shift);
            AssertExactDocument(firstEdited, first,
                "Ctrl+Shift+Z must invoke Redo for the owning window");
            AssertExactDocument(secondEdited, second,
                "the redo shortcut remains scoped to the owning window");
        }

        [Test]
        public void NewEditAfterUndo_ClearsOnlyThatWindowsRedoFuture()
        {
            var first = AuthoringWindow(
                "redo-invalidate-first.opweave.json",
                Doc(title: "First", id: "workflow.redo-first"));
            var second = AuthoringWindow(
                "redo-invalidate-second.opweave.json",
                Doc(title: "Second", id: "workflow.redo-second"));
            AssertApplied(
                first.UpsertInputEdit(
                    null, new WorkflowInput("old", "core.String", false)),
                "first original edit");
            AssertApplied(
                second.UpsertInputEdit(
                    null, new WorkflowInput("other", "core.String", false)),
                "second original edit");
            Assert.IsTrue(first.UndoDocumentEdit());
            Assert.IsTrue(second.UndoDocumentEdit());
            Assert.AreEqual(1, first.RedoHistoryCount);
            Assert.AreEqual(1, second.RedoHistoryCount);

            AssertApplied(
                first.UpsertInputEdit(
                    null, new WorkflowInput("replacement", "core.Int", true)),
                "first replacement edit");
            Assert.AreEqual(0, first.RedoHistoryCount,
                "the new forward edit invalidates the first window's redo future");
            Assert.IsFalse(first.RedoDocumentEdit());
            Assert.AreEqual(1, second.RedoHistoryCount,
                "the first window's new edit must not invalidate the second window's redo future");
            Assert.IsTrue(second.RedoDocumentEdit(),
                "the second window keeps and reapplies its own redo entry");
        }

        // ── Validation/view integration and sync boundaries ─────────

        [Test]
        public void UndoRedo_RebuildsViewAndRearmsLiveValidation()
        {
            // Install the deterministic validation seams BEFORE BuildView:
            // opening the view itself arms the first pass, so draining that
            // initial booking leaves the debounce idle before the measured
            // edit/undo/redo transitions.
            var now = 0d;
            var scheduleCalls = 0;
            Action? pending = null;
            LegacyJsonSync.RegistrySnapshotSource = () => null;
            LegacyLiveValidation.Clock = () => now;
            LegacyLiveValidation.Schedule = (_, action) =>
            {
                scheduleCalls++;
                pending = action;
            };
            LegacyLiveValidation.SetPolicyEnvironmentUnavailable();
            var stored = StoredPath("validation-undo.opweave.json");
            WriteDocument(stored, Doc());
            var window = OpenWindow(stored);
            window.BuildView();
            Assert.AreEqual(1, scheduleCalls,
                "the initial projection arms validation once");
            Assert.IsNotNull(pending);
            now = 1d;
            pending!();
            Assert.AreEqual(1, scheduleCalls,
                "an unavailable validation environment does not re-arm itself");

            AssertApplied(
                window.SetParameterEdit("work", "in", new JValue("alpha")),
                "parameter edit");
            Assert.AreEqual(2, scheduleCalls,
                "the forward edit arms the document validation debounce");
            Assert.IsNotNull(pending);
            now = 2d;
            pending!();
            Assert.AreEqual(2, scheduleCalls);

            Assert.IsTrue(window.UndoDocumentEdit());
            Assert.AreEqual(3, scheduleCalls,
                "Undo is a document change and re-arms validation");
            Assert.AreEqual(window.Document!.Nodes.Count, window.View!.NodeElementCount,
                "Undo rebuilt the graph projection");
            now = 3d;
            pending!();
            Assert.AreEqual(3, scheduleCalls);

            Assert.IsTrue(window.RedoDocumentEdit());
            Assert.AreEqual(4, scheduleCalls,
                "Redo is a document change and re-arms validation");
            Assert.AreEqual(window.Document!.Nodes.Count, window.View!.NodeElementCount,
                "Redo rebuilt the graph projection");
        }

        [Test]
        public void SyncReplacement_IsNotAnUndoableEdit_AndStartsCleanHistory()
        {
            var window = AuthoringWindow(
                "sync-replacement.opweave.json", Doc());
            AssertApplied(
                window.SetParameterEdit("work", "in", new JValue("alpha")),
                "parameter edit");
            Assert.AreEqual(1, window.UndoHistoryCount);

            // DocumentSyncSurface.RebuildFromDocument is also the mutation a
            // "reload from JSON" sync choice performs. Outside the explicit
            // import context it is not an admitted edit: keeping the old
            // lineage would let Undo smuggle a discarded reload choice back.
            window.RebuildFromDocument(Doc(title: "Reloaded", id: "workflow.reloaded"));
            Assert.AreEqual(0, window.UndoHistoryCount,
                "sync replacement clears the prior edit lineage");
            Assert.AreEqual(0, window.RedoHistoryCount);
            Assert.IsFalse(window.UndoDocumentEdit(),
                "Undo cannot cross the sync replacement boundary");

            AssertApplied(
                window.SetParameterEdit("work", "in", new JValue("after-reload")),
                "post-reload edit");
            Assert.AreEqual(1, window.UndoHistoryCount,
                "the preserved current document starts a fresh history");
            Assert.IsTrue(window.UndoDocumentEdit());
            Assert.AreEqual("workflow.reloaded", window.Document!.Id,
                "the fresh history returns only to the post-replacement document");
        }
    }
}
