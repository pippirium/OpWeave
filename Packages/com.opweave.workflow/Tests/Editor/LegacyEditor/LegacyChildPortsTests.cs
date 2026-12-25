#nullable enable

// T-W5.3-28 [Edit] SPEC §D9 item 13, §H9: the document-native editor shows the
// typed ports of the saved child on a core.subworkflow node, connects them, and
// keeps whatever uses a port the child no longer has.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Registry;
using OpWeave.Operations;
using OpWeave.UnityAdapter.Tests;
using UnityEditor;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace OpWeave.LegacyEditor.Tests
{
    internal sealed class LegacyChildPortsTests
    {
        private const string FixedPort = "in workflowPath unity.AssetPath, required";

        // What a user reads on the node of SavedChildScenario.Parent().
        private static readonly string[] s_childPorts =
        {
            FixedPort,
            "in word core.String, required",
            "in flag core.Bool, required",
            "in count core.Int, required",
            "out said core.String",
        };

        // Every wire of SavedChildScenario.Parent().
        private static readonly string[] s_wires =
        {
            "start.next > before.in", "before.next > sub.in", "sub.next > after.in",
            "before.flag > sub.flag", "sub.said > after.text",
            "input: who (core.String).value > sub.word", "sub.said > output: heard.value",
        };

        private readonly List<LegacyWorkflowWindow> _windows = new List<LegacyWorkflowWindow>();
        private readonly List<Action> _deferred = new List<Action>();
        private string _dir = null!;
        private RunnerHostFixture _fixture = null!;
        private SavedChildScenario _child = null!;
        private RegistrySnapshot? _snapshot;
        private double _now;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(
                RunnerHostFixture.ProjectRoot, "Temp", "OpWeaveLegacyChildPorts");
            Directory.CreateDirectory(_dir);
            _fixture = new RunnerHostFixture(Path.Combine(_dir, "host"));
            _fixture.Register(new StartOperation(), 'a');
            _child = new SavedChildScenario(_fixture);
            // One snapshot for the whole test, as between two Registry changes.
            _snapshot = _fixture.Snapshot();

            ResetEditor();
            LegacyEditorCommands.WindowPresenter = _ => { };
            LegacyJsonSync.RegistrySnapshotSource = () => _snapshot;
            LegacyLiveValidation.PolicyEnvironment =
                () => _fixture.Host.CurrentRunPolicyEnvironment();
            LegacyLiveValidation.Clock = () => _now;
            LegacyLiveValidation.Schedule = (_, action) => _deferred.Add(action);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var window in _windows.Where(window => window != null))
            {
                // A shown window is closed, a detached one has nothing to close.
                if (window.rootVisualElement.panel is not null)
                {
                    window.DiscardChanges();
                    window.Close();
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(window);
                }
            }
            _windows.Clear();
            _deferred.Clear();
            ResetEditor();
            _child.Dispose();
            _fixture.Dispose();
            Directory.Delete(_dir, true);
        }

        private static void ResetEditor()
        {
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            LegacyLiveValidation.ResetLiveValidationTestState();
        }

        // ── The window under test ────────────────────────────────────────────

        private string ParentFile => Path.Combine(_dir, "parent.opweave.json");

        private LegacyWorkflowWindow Open(JObject parent)
        {
            File.WriteAllText(ParentFile, Text(parent));
            return OpenFile(ParentFile);
        }

        private LegacyWorkflowWindow OpenFile(string file)
        {
            var window = LegacyEditorCommands.OpenForPath(
                LegacyEditorCommands.ToStoredPath(file), null);
            Assert.IsNotNull(window, file);
            _windows.Add(window!);
            if (window!.View is null)
            {
                window.BuildView();
            }
            // The check that otherwise runs on the next Editor tick.
            window.PerformOpenCheck();
            return window;
        }

        private LegacyWorkflowWindow Reopen(LegacyWorkflowWindow window)
        {
            UnityEngine.Object.DestroyImmediate(window);
            return OpenFile(ParentFile);
        }

        // Lets the 300 ms live validation run.
        private void Settle()
        {
            _now += 1;
            var due = _deferred.ToArray();
            _deferred.Clear();
            foreach (var action in due)
            {
                action();
            }
        }

        private static string Text(JObject workflow)
        {
            var read = WorkflowSerializer.Read(workflow.ToString());
            Assert.IsTrue(read.Ok, string.Join("; ", read.Diagnostics));
            return WorkflowSerializer.Write(read.Value!);
        }

        // ── What a user sees ─────────────────────────────────────────────────

        private static IEnumerable<Port> DataPorts(LegacyWorkflowWindow window, string node) =>
            window.View!.ElementFor(node)!.Query<Port>().ToList()
                .Where(port => port.userData is LegacyGraphView.PortTag
                {
                    Kind: LegacyGraphView.PortKind.Data
                });

        internal static string[] Shown(LegacyWorkflowWindow window, string node = "sub") =>
            DataPorts(window, node)
                .Select(port => (port.direction == Direction.Input ? "in " : "out ") +
                    string.Join(" ", port.Query<Label>().ToList().Select(label => label.text)))
                .ToArray();

        private static string[] Marked(string reason) => new[]
        {
            FixedPort,
            "in count " + reason, "in flag " + reason, "in word " + reason,
            "out said " + reason,
        };

        private static string[] Wires(LegacyWorkflowWindow window)
        {
            string End(Port port) =>
                (port.node is LegacyGraphView.LegacyGraphNode node
                    ? node.NodeId
                    : port.node.title) + "." + port.portName;
            return window.View!.edges.ToList()
                .Select(edge => End(edge.output) + " > " + End(edge.input)).ToArray();
        }

        // The errors on the nodes and in the window's list.
        private static string[] Errors(LegacyWorkflowWindow window) =>
            window.Document!.Nodes.SelectMany(node => window.View!.DiagnosticsFor(node.Id))
                .Concat(window.UnmappedDiagnostics)
                .Where(diagnostic => diagnostic.Severity == Severity.Error)
                .Select(diagnostic =>
                    $"{diagnostic.Code} {diagnostic.NodeId}.{diagnostic.Port}").ToArray();

        private static void AssertKept(
            LegacyWorkflowWindow window, JObject expected, string[] ports, string because)
        {
            Assert.AreEqual(
                Text(expected), WorkflowSerializer.Write(window.Document!), because);
            Assert.That(Wires(window), Is.EquivalentTo(s_wires), because);
            Assert.That(Shown(window), Is.EquivalentTo(ports), because);
        }

        private static Port PortOf(
            LegacyWorkflowWindow window, string node, string name, Direction direction,
            LegacyGraphView.PortKind kind = LegacyGraphView.PortKind.Data) =>
            window.View!.ElementFor(node)!.Query<Port>().ToList().Single(port =>
                port.portName == name && port.direction == direction &&
                port.userData is LegacyGraphView.PortTag tag && tag.Kind == kind);

        // A finished drag from an output to an input, as GraphView reports it.
        private static void Drag(LegacyWorkflowWindow window, Port output, Port input)
        {
            Assert.That(window.View!.GetCompatiblePorts(output, null!), Does.Contain(input));
            window.View.graphViewChanged(new GraphViewChange
            {
                edgesToCreate = new List<Edge> { new Edge { output = output, input = input } },
            });
        }

        // ── A valid child ────────────────────────────────────────────────────

        [Test]
        public void ValidChild_ShowsNameTypeRequiredAndDefault()
        {
            var child = SavedChildScenario.Child();
            child["inputs"]![2]!["required"] = false;
            child["inputs"]![2]!["default"] = 7;
            ((JArray)child["inputs"]!).Add(new JObject
            {
                ["id"] = "note", ["type"] = "core.String", ["required"] = false,
            });
            _child.SaveChild(child.ToString());

            var window = Open(_child.Parent());

            Assert.That(Shown(window), Is.EqualTo(new[]
            {
                FixedPort,
                "in word core.String, required",
                "in flag core.Bool, required",
                "in count core.Int = 7",
                "in note core.String",
                "out said core.String",
            }));
            // Other nodes keep their look and tell the type on hover, so that
            // both ends of a connection can be compared.
            Assert.That(Shown(window, "before"), Is.EqualTo(new[]
            {
                "in text", "in flag", "in count", "out text", "out flag",
            }));
            Assert.AreEqual(
                "core.String, required",
                PortOf(window, "before", "text", Direction.Input).tooltip);
        }

        // The inspector is where a user types the value of a child input, set or
        // not. Its rows follow the ports on the node.
        [Test]
        public void Inspector_ListsEveryInputOfTheChild_AndEveryValueWithoutAPort()
        {
            var child = SavedChildScenario.Child();
            ((JArray)child["inputs"]!).Add(new JObject
            {
                ["id"] = "note", ["type"] = "core.String", ["required"] = false,
            });
            _child.SaveChild(child.ToString());
            var window = Open(_child.Parent());
            window.View!.ElementFor("sub")!.OnSelected();
            Assert.AreEqual("sub", window.InspectedNodeId);

            Assert.That(Inspected(window), Is.EqualTo(new[]
            {
                "workflowPath unity.AssetPath", "word core.String", "flag core.Bool",
                "count core.Int", "note core.String",
            }));

            child["inputs"]!.Last!.Remove();
            child["inputs"]![2]!["id"] = "number";
            child["inputBindings"]![2]!["fromInput"] = "number";
            _child.SaveChild(child.ToString());
            window.OnFocus();
            Assert.That(Inspected(window), Is.EqualTo(new[]
            {
                "workflowPath unity.AssetPath", "word core.String", "flag core.Bool",
                "number core.Int", "count without a port",
            }));

            _child.DeleteChild();
            window.OnFocus();
            Assert.That(Inspected(window), Is.EqualTo(new[]
            {
                "workflowPath unity.AssetPath", "count without a port",
            }));
        }

        private static string[] Inspected(LegacyWorkflowWindow window) =>
            window.InspectedPorts.Declared!.Select(port => port.Name + " " + port.Type)
                .Concat(window.InspectedPorts.Undeclared.Select(name => name + " without a port"))
                .ToArray();

        [Test]
        public void ConnectedChildPorts_AreStored_AndSurviveUndoSaveAndReopen()
        {
            var connected = _child.Parent();
            var open = _child.Parent();
            ((JArray)open["dataEdges"]!).Clear();
            var window = Open(open);

            Drag(window,
                PortOf(window, "before", "flag", Direction.Output),
                PortOf(window, "sub", "flag", Direction.Input));
            Drag(window,
                PortOf(window, "sub", "said", Direction.Output),
                PortOf(window, "after", "text", Direction.Input));
            AssertKept(window, connected, s_childPorts, "connected");

            Assert.IsTrue(window.UndoDocumentEdit() && window.UndoDocumentEdit());
            Assert.AreEqual(Text(open), WorkflowSerializer.Write(window.Document!));
            Assert.That(Shown(window), Is.EqualTo(s_childPorts));
            Assert.IsTrue(window.RedoDocumentEdit() && window.RedoDocumentEdit());
            AssertKept(window, connected, s_childPorts, "redone");

            window.SaveDocument();
            Assert.AreEqual(Text(connected), File.ReadAllText(ParentFile));
            window = Reopen(window);
            AssertKept(window, connected, s_childPorts, "reopened");
            var validated = window.ValidateCommand();
            Assert.IsTrue(validated.Ok, validated.Message);
        }

        // "in" and "next" are also the names of the node's control ports.
        [Test]
        public void ChildPortsNamedLikeTheControlPorts_ConnectOnTheirOwn()
        {
            var child = SavedChildScenario.Child();
            child["inputs"]![1]!["id"] = "in";
            child["inputBindings"]![1]!["fromInput"] = "in";
            child["outputs"]![0]!["id"] = "next";
            _child.SaveChild(child.ToString());
            var connected = _child.Parent();
            connected["dataEdges"]![0]!["to"]!["port"] = "in";
            connected["dataEdges"]![1]!["from"]!["port"] = "next";
            connected["outputs"]![0]!["from"]!["port"] = "next";
            var open = (JObject)connected.DeepClone();
            ((JArray)open["dataEdges"]!).Clear();
            ((JArray)open["controlEdges"]!).RemoveAt(2);
            var window = Open(open);

            Drag(window,
                PortOf(window, "sub", "next", Direction.Output,
                    LegacyGraphView.PortKind.Control),
                PortOf(window, "after", "in", Direction.Input,
                    LegacyGraphView.PortKind.Control));
            Drag(window,
                PortOf(window, "before", "flag", Direction.Output),
                PortOf(window, "sub", "in", Direction.Input));
            Drag(window,
                PortOf(window, "sub", "next", Direction.Output),
                PortOf(window, "after", "text", Direction.Input));

            Assert.AreEqual(Text(connected), WorkflowSerializer.Write(window.Document!));
            Assert.That(Shown(window), Is.EqualTo(new[]
            {
                FixedPort,
                "in word core.String, required",
                "in in core.Bool, required",
                "in count core.Int, required",
                "out next core.String",
            }));
            var validated = window.ValidateCommand();
            Assert.IsTrue(validated.Ok, validated.Message);
        }

        // ── Following the saved child ────────────────────────────────────────

        [TestCase("focus")]
        [TestCase("edit")]
        [TestCase("save")]
        [TestCase("validate")]
        public void ChangedChild_ShowsItsPortsAndFindings_WithoutAnyNotice(string moment)
        {
            var document = _child.Parent();
            var window = Open(document);
            Settle();
            Assert.That(Shown(window), Is.EqualTo(s_childPorts));
            Assert.IsEmpty(Errors(window));

            var child = SavedChildScenario.Child();
            child["inputs"]![0]!["id"] = "term";
            child["inputBindings"]![0]!["fromInput"] = "term";
            child["outputs"]!.Last!.AddAfterSelf(
                JObject.Parse("{'id':'flagged','from':{'node':'step','port':'flag'}}"));
            _child.SaveChild(child.ToString());
            switch (moment)
            {
                case "focus":
                    window.OnFocus();
                    break;
                case "edit":
                    document["nodes"]![1]!["parameters"]!["text"] = "edited";
                    Assert.IsTrue(window.SetParameterEdit("before", "text", "edited").Applied);
                    break;
                case "save":
                    window.SaveDocument();
                    break;
                default:
                    Assert.IsFalse(window.ValidateCommand().Ok);
                    break;
            }

            AssertKept(window, document, new[]
            {
                FixedPort,
                "in term core.String, required",
                "in flag core.Bool, required",
                "in count core.Int, required",
                "in word not in child",
                "out said core.String",
                "out flagged core.Bool",
            }, moment);
            Settle();
            Assert.That(
                Errors(window), Is.EquivalentTo(new[] { "OW-OP-005 sub.word", "OW-VAL-005 sub.term" }));
            Assert.AreEqual(0, window.OpenDialogsShown);
            Assert.IsEmpty(window.ProjectionIssues);
            Assert.IsEmpty(window.RejectedEdits);
        }

        [Test]
        public void WorkflowPathEdit_SwitchesThePorts_AndUndoSwitchesThemBack()
        {
            var other = SavedChildScenario.Child();
            other["inputs"]![0]!["id"] = "term";
            other["inputBindings"]![0]!["fromInput"] = "term";
            File.WriteAllText(
                Path.Combine(Path.GetDirectoryName(_child.ChildFile)!, "Other.opweave.json"),
                other.ToString());
            var before = _child.Parent();
            var after = _child.Parent();
            var path = ((string)before["nodes"]![2]!["parameters"]!["workflowPath"]!)
                .Replace("/Child.", "/Other.");
            after["nodes"]![2]!["parameters"]!["workflowPath"] = path;
            var window = Open(before);

            Assert.IsTrue(window.SetParameterEdit("sub", "workflowPath", path).Applied);
            AssertKept(window, after, new[]
            {
                FixedPort,
                "in term core.String, required",
                "in flag core.Bool, required",
                "in count core.Int, required",
                "in word not in child",
                "out said core.String",
            }, "another child");

            Assert.IsTrue(window.UndoDocumentEdit());
            AssertKept(window, before, s_childPorts, "undone");

            after["nodes"]![2]!["parameters"]!["workflowPath"] = path + ".opweave.json";
            Assert.IsTrue(window.SetParameterEdit(
                "sub", "workflowPath", path + ".opweave.json").Applied);
            AssertKept(window, after, Marked("child not usable"), "no such file");
        }

        // After a domain reload the window is back before the Registry is.
        [Test]
        public void WithoutARegistry_EverythingStays_AndTheTypesComeWithIt()
        {
            var document = _child.Parent();
            var snapshot = _snapshot;
            _snapshot = null;
            var window = Open(document);
            AssertKept(window, document, new[] { "in flag", "in word", "out said" }, "no Registry");

            _snapshot = snapshot;
            window.PerformOpenCheck();

            AssertKept(window, document, s_childPorts, "with the Registry");
        }

        // ── A child whose ports are gone ─────────────────────────────────────

        // Validation names the value on an unknown port first, then the
        // connections, then the workflow output, so each has its own case.
        [TestCase("all removed", "not in child", "OW-OP-005 sub.count")]
        [TestCase("connected removed", "not in child",
            "OW-OP-005 sub.flag", "OW-OP-005 sub.word", "OW-OP-005 sub.said")]
        [TestCase("deleted", "child not usable", "OW-VAL-016 sub.workflowPath")]
        [TestCase("not JSON", "child not usable", "OW-WF-001 sub.workflowPath")]
        [TestCase("invalid", "child not usable", "OW-OP-001 sub.workflowPath")]
        public void PortsGone_KeepsWhatUsesThem_MarksThem_AndShowsWhy(
            string reason, string mark, params string[] errors)
        {
            var ports = Marked(mark);
            var document = _child.Parent();
            var window = Open(document);
            var child = SavedChildScenario.Child();
            switch (reason)
            {
                case "all removed":
                case "connected removed":
                    child["nodes"]![1]!["parameters"] = JObject.Parse("{'text':'alone'}");
                    ((JArray)child["outputs"]!).Clear();
                    foreach (var list in new[] { child["inputs"]!, child["inputBindings"]! })
                    {
                        list[0]!.Remove();
                        list[0]!.Remove();
                        if (reason == "all removed")
                        {
                            list[0]!.Remove();
                        }
                    }
                    if (reason == "connected removed")
                    {
                        ports[1] = "in count core.Int, required";
                    }
                    _child.SaveChild(child.ToString());
                    break;
                case "deleted":
                    _child.DeleteChild();
                    break;
                case "not JSON":
                    _child.SaveChild("{");
                    break;
                default:
                    child["nodes"]![1]!["operation"] = "test.saved.unknown";
                    _child.SaveChild(child.ToString());
                    break;
            }
            void AssertStillKept(JObject expected, string because)
            {
                because = reason + ", " + because;
                AssertKept(window, expected, ports, because);
                Settle();
                Assert.That(Errors(window), Is.EquivalentTo(errors), because);
                StringAssert.Contains("OW-", window.View!.BadgeFor("sub"), because);
            }

            window.OnFocus();
            AssertStillKept(document, "refreshed");
            Assert.IsFalse(window.hasUnsavedChanges);
            Assert.IsFalse(window.ValidateCommand().Ok);
            AssertStillKept(document, "validated");

            var edited = _child.Parent();
            edited["nodes"]![1]!["parameters"]!["text"] = "edited";
            Assert.IsTrue(window.SetParameterEdit("before", "text", "edited").Applied);
            AssertStillKept(edited, "edited elsewhere");
            Assert.IsTrue(window.UndoDocumentEdit());
            AssertStillKept(document, "undone");
            Assert.IsTrue(window.RedoDocumentEdit());
            AssertStillKept(edited, "redone");

            window.SaveDocument();
            Assert.AreEqual(Text(edited), File.ReadAllText(ParentFile), reason + ", saved");
            AssertStillKept(edited, "saved");
            window = Reopen(window);
            AssertStillKept(edited, "reopened");

            _child.SaveChild(SavedChildScenario.Child().ToString());
            window.OnFocus();
            AssertKept(window, edited, s_childPorts, reason + ", repaired");
            Settle();
            Assert.IsEmpty(Errors(window), reason + ", repaired");
        }

        [Test]
        public void WorkflowOutputOfAGonePort_IsKept_Marked_AndExplained()
        {
            var document = _child.Parent();
            document["dataEdges"]![1]!.Remove();
            document["nodes"]![3]!["parameters"] = JObject.Parse("{'text':'mine'}");
            var window = Open(document);
            var child = SavedChildScenario.Child();
            ((JArray)child["outputs"]!).Clear();
            _child.SaveChild(child.ToString());

            window.OnFocus();
            Settle();

            Assert.AreEqual(Text(document), WorkflowSerializer.Write(window.Document!));
            Assert.That(Wires(window), Does.Contain("sub.said > output: heard.value"));
            Assert.That(Shown(window), Does.Contain("out said not in child"));
            Assert.That(Errors(window), Is.EqualTo(new[] { "OW-OP-005 sub.said" }));
        }

        [Test]
        public void MarkedPort_GoesWithItsLastUse_AndUndoBringsItBack()
        {
            _child.DeleteChild();
            var window = Open(_child.Parent());
            Assert.That(Shown(window), Is.EquivalentTo(Marked("child not usable")));

            window.View!.graphViewChanged(new GraphViewChange
            {
                elementsToRemove = PortOf(window, "sub", "flag", Direction.Input)
                    .connections.Cast<GraphElement>().ToList(),
            });
            Assert.IsTrue(window.ClearParameterEdit("sub", "count").Applied);
            Assert.IsTrue(window.RemoveBindingAtEdit(0).Applied);
            Assert.That(
                Shown(window), Is.EqualTo(new[] { FixedPort, "out said child not usable" }));

            Assert.IsTrue(window.UndoDocumentEdit());
            Assert.IsTrue(window.UndoDocumentEdit());
            Assert.IsTrue(window.UndoDocumentEdit());
            AssertKept(window, _child.Parent(), Marked("child not usable"), "undone");
        }

        // ── A policy on the subworkflow node ─────────────────────────────────

        [TestCase("sub", "{'timeoutSeconds':30}", true)]
        [TestCase("sub", "{'maxAttempts':2}", true)]
        [TestCase("sub", "{}", false)]
        [TestCase("sub", null, false)]
        [TestCase("before", "{'timeoutSeconds':30,'maxAttempts':2}", false)]
        public void PolicyWithoutEffect_IsExplainedOnTheSubworkflowNodeOnly(
            string node, string? policy, bool explained)
        {
            var document = _child.Parent();
            if (policy is not null)
            {
                document["nodes"]!.Single(entry => (string)entry["id"]! == node)["policy"] =
                    JObject.Parse(policy);
            }
            var window = Open(document);

            Assert.That(
                window.View!.ElementFor(node)!.Query<HelpBox>().ToList().Select(box => box.text),
                Is.EqualTo(explained
                    ? new[]
                    {
                        "timeoutSeconds and maxAttempts on this node have no effect. " +
                        "Set them on the steps inside the child workflow.",
                    }
                    : new string[0]));
            Settle();
            Assert.IsEmpty(Errors(window));
            document["nodes"]![1]!["parameters"]!["text"] = "edited";
            Assert.IsTrue(window.SetParameterEdit("before", "text", "edited").Applied);
            window.SaveDocument();
            Assert.AreEqual(Text(document), File.ReadAllText(ParentFile));
        }

        // ── Real windows ─────────────────────────────────────────────────────
        //
        // These two need a graphics device. Without one they are Ignored, which
        // is not a pass (SPEC §H9).

        internal static void RequireGraphicsDevice()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Assert.Ignore("requires a graphics device; run without -nographics");
            }
        }

        private static IEnumerable<object?> Until(Func<bool> condition, string what)
        {
            var deadline = EditorApplication.timeSinceStartup + 10;
            while (!condition())
            {
                Assert.Less(EditorApplication.timeSinceStartup, deadline, "waited for " + what);
                yield return null;
            }
        }

        private static bool IsLaidOut(LegacyWorkflowWindow window) =>
            window.View?.ElementFor("sub") is { } node &&
            node.Query<Label>().ToList()
                .Where(label => label.resolvedStyle.display == DisplayStyle.Flex)
                .All(label => label.worldBound.width > 0 &&
                    node.worldBound.Contains(label.worldBound.center));

        [UnityTest]
        public IEnumerator RealWindow_ShowsTheChildSavedInItsOwnWindow_OnFocus()
        {
            RequireGraphicsDevice();
            LegacyEditorCommands.WindowPresenter = null;
            var parent = Open(_child.Parent());
            foreach (var _ in Until(() => IsLaidOut(parent), "the parent window"))
            {
                yield return null;
            }
            var child = OpenFile(_child.ChildFile);
            Assert.IsTrue(child.UpsertInputEdit(
                null, new WorkflowInput("note", "core.String", false)).Applied);
            child.SaveDocument();
            parent.Focus();

            foreach (var _ in Until(
                () => Shown(parent).Contains("in note core.String"), "the new port"))
            {
                yield return null;
            }
            Assert.AreEqual(Text(_child.Parent()), WorkflowSerializer.Write(parent.Document!));
        }

        // The inspector is IMGUI, so only a drawn window runs it. An exception
        // there reaches the log and fails the case.
        [UnityTest]
        public IEnumerator RealWindow_DrawsPortsInspectorAndNote_WithAndWithoutTheChild()
        {
            RequireGraphicsDevice();
            LegacyEditorCommands.WindowPresenter = null;
            var document = _child.Parent();
            document["nodes"]![2]!["policy"] = JObject.Parse("{'timeoutSeconds':30}");
            var window = Open(document);
            foreach (var _ in Until(() => IsLaidOut(window), "the window"))
            {
                yield return null;
            }
            window.View!.AddToSelection(window.View.ElementFor("sub")!);
            Assert.AreEqual("sub", window.InspectedNodeId);
            Assert.That(Shown(window), Is.EqualTo(s_childPorts));

            foreach (var usable in new[] { true, false })
            {
                if (!usable)
                {
                    _child.DeleteChild();
                    window.OnFocus();
                    Assert.That(Shown(window), Is.EquivalentTo(Marked("child not usable")));
                }
                for (var frame = 0; frame < 10; frame++)
                {
                    window.Repaint();
                    yield return null;
                }
                Assert.IsTrue(IsLaidOut(window), "child usable: " + usable);
                Assert.Greater(
                    window.View!.ElementFor("sub")!.Q<HelpBox>().worldBound.height, 0);
            }
            LogAssert.NoUnexpectedReceived();
        }
    }
}
