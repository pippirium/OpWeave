#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-28 [Edit] tests (SPEC §D9 item 13, §H6 item 5, §H7, AT-F09) for the
// Graph Toolkit editor: a core.subworkflow node shows the typed ports of the
// saved child, follows that file, and never loses what the document says about
// a port, whether the port exists, no longer exists or cannot be known yet.
// Below 6000.5 the OpWeave.GraphToolkit asmdef is excluded and this whole file
// compiles to nothing.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using OpWeave.Operations;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class GraphChildPortsTests
    {
        private const string Folder = "Assets/GraphChildPortsTests";

        // One name per test: the toolkit keeps a deleted graph alive under its
        // path, and a queued open check too.
        private string _graphPath = null!;
        private string _jsonPath = null!;
        private string _root = null!;
        private RunnerHostFixture _fixture = null!;
        private SavedChildScenario _child = null!;
        private RegistrySnapshot? _snapshot;
        private double _now;
        private Action? _deferred;
        private Action _restoreSeams = null!;

        [SetUp]
        public void SetUp()
        {
            var name = "t" + Guid.NewGuid().ToString("N");
            _graphPath = Folder + "/" + name + "." + OpWeaveGraph.AssetExtension;
            _jsonPath = Folder + "/" + name + ".opweave.json";
            _root = Path.Combine(
                RunnerHostFixture.ProjectRoot, "Library", "GraphChildPortsTests", name);
            _fixture = new RunnerHostFixture(_root);
            var start = new StartOperation();
            _fixture.Operations.Add(new RegisteredOperation(
                start.Descriptor, OperationOrigin.Standard, "OpWeave.Operations",
                null, new string('a', 64), new string('b', 64))
            {
                Implementation = start,
            });
            _child = new SavedChildScenario(_fixture);
            _snapshot = _fixture.Snapshot();

            var source = GraphToolkitRegistry.SnapshotSource;
            var environment = GraphLiveValidation.PolicyEnvironment;
            var clock = GraphLiveValidation.Clock;
            var schedule = GraphLiveValidation.Schedule;
            _restoreSeams = () =>
            {
                GraphToolkitRegistry.SnapshotSource = source;
                GraphLiveValidation.PolicyEnvironment = environment;
                GraphLiveValidation.Clock = clock;
                GraphLiveValidation.Schedule = schedule;
            };
            GraphToolkitRegistry.SnapshotSource = () => _snapshot;
            GraphLiveValidation.PolicyEnvironment =
                () => _fixture.Host.CurrentRunPolicyEnvironment();
            _now = 0;
            _deferred = null;
            GraphLiveValidation.Clock = () => _now;
            GraphLiveValidation.Schedule = (_, action) => _deferred = action;
            // The processing trigger stays the production one: the refresh is part of it.

            foreach (var leaked in OpWeaveGraphTracker.Live)
            {
                OpWeaveGraphTracker.Unregister(leaked);
            }
            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
            _restoreSeams();
            GraphJsonSync.OpenChoiceProvider = null;
            Undo.ClearAll();
            AssetDatabase.DeleteAsset(Folder);
            _child.Dispose();
            _fixture.Dispose();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        // ── Typed ports ─────────────────────────────────────────────────

        [Test]
        public void TheSavedChildsPorts_AreShownWithTypeRequiredAndDefault_AndHoldTheDocument()
        {
            var child = SavedChildScenario.Child();
            child["inputs"]![2] = JObject.Parse(
                "{'id':'count','type':'core.Int','required':false,'default':7}");
            _child.SaveChild(child.ToString());

            var graph = Opened(_child.Parent());

            var sub = Node(graph, "sub");
            Assert.AreEqual("in, workflowPath, word, flag, count | next, said", Labels(sub));
            Assert.AreEqual("word\ncore.String, required", sub.GetInputPortByName("word").Tooltip);
            Assert.AreEqual(
                "count\ncore.Int, optional, default 7", sub.GetInputPortByName("count").Tooltip);
            Assert.AreEqual("said\ncore.String", sub.GetOutputPortByName("said").Tooltip);
            // Every other Operation says the same about its own ports.
            Assert.AreEqual(
                "text\ncore.String, required",
                Node(graph, "after").GetInputPortByName("text").Tooltip);

            Assert.IsTrue(sub.GetInputPortByName("word").IsConnected);
            Assert.IsTrue(sub.GetInputPortByName("flag").IsConnected);
            Assert.IsTrue(sub.GetOutputPortByName("said").IsConnected);
            Assert.AreEqual("3", ValueOf(sub, "count"));
            Assert.That(Facts(Exported(graph)), Is.EqualTo(Facts(_child.Parent())));
        }

        [Test]
        public void AnEdgeDrawnToAndFromAChildPort_IsSavedInTheDocument()
        {
            var parent = _child.Parent();
            parent["dataEdges"] = new JArray();
            parent["outputs"] = new JArray();
            var graph = Opened(parent);
            Settle(graph);
            Assert.That(Problems(graph), Has.Some.StartsWith("OW-VAL-005 sub"),
                "without the edge the child's required input 'flag' has no supplier");

            Assert.IsTrue(graph.Connect(
                Node(graph, "before").GetOutputPortByName("flag"),
                Node(graph, "sub").GetInputPortByName("flag")));
            Assert.IsTrue(graph.Connect(
                Node(graph, "sub").GetOutputPortByName("said"),
                Node(graph, "after").GetInputPortByName("text")));
            Settle(graph);

            Assert.IsEmpty(Problems(graph));
            Assert.That(
                Facts(Saved(graph)).Where(f => f.StartsWith("data", StringComparison.Ordinal)),
                Is.EqualTo(new[] { "data before.flag -> sub.flag", "data sub.said -> after.text" }));
        }

        // SPEC §H6 item 3: the ports share one data type, so a wire between
        // different types is drawn and saved, and only the validation objects.
        [Test]
        public void AWireOfAnotherType_IsKeptAndReportedByTheValidation()
        {
            var parent = _child.Parent();
            parent["dataEdges"]![0]!["to"]!["port"] = "count";
            ((JObject)parent["nodes"]![2]!["parameters"]!).Remove("count");

            var graph = Opened(parent);
            Settle(graph);

            Assert.IsTrue(Node(graph, "sub").GetInputPortByName("count").IsConnected);
            Assert.That(Problems(graph), Has.Some.StartsWith("OW-TYPE-002 sub"));
            Assert.That(Facts(Exported(graph)), Is.EqualTo(Facts(parent)));
        }

        // A child may name a port like one of the two fixed control ports.
        [Test]
        public void AChildPortNamedInOrNext_CanBeConnected()
        {
            var child = SavedChildScenario.Child();
            child["inputs"]![0]!["id"] = "in";
            child["inputBindings"]![0]!["fromInput"] = "in";
            child["outputs"]![0]!["id"] = "next";
            _child.SaveChild(child.ToString());
            var parent = _child.Parent();
            parent["inputBindings"]![0]!["to"]!["port"] = "in";
            parent["dataEdges"]![1]!["from"]!["port"] = "next";
            parent["outputs"]![0]!["from"]!["port"] = "next";

            var graph = Opened(parent);
            Settle(graph);

            var sub = Node(graph, "sub");
            Assert.AreEqual("in, workflowPath, in, flag, count | next, next", Labels(sub));
            Assert.IsTrue(sub.GetInputPorts().Concat(sub.GetOutputPorts())
                .All(p => p.IsConnected || p.DisplayName is "workflowPath" or "count"));
            Assert.IsEmpty(Problems(graph));
            Assert.That(Facts(Saved(graph)), Is.EqualTo(Facts(parent)));
        }

        // ── Following the saved child ───────────────────────────────────

        public enum Trigger
        {
            Edit,
            Focus,
            Open,
            RegistryChange,
        }

        [UnityTest]
        public IEnumerator PortsFollowTheSavedChild([Values] Trigger trigger)
        {
            var graph = Opened(_child.Parent());
            graph.OnEnable();
            Saved(graph);
            var before = Facts(Exported(graph));
            void AssertMigrationCanReplaceIt()
            {
                var preview = GraphMigrationService.CreatePreview(graph).Session!;
                Assert.IsTrue(preview.BufferCanApply, preview.BufferBlockedReason());
            }
            AssertMigrationCanReplaceIt();
            // Unity asks for no open check while it imports. The one the load asked
            // for is over before the child changes, so it is not what refreshes.
            for (var wait = Until(() => !EditorApplication.isUpdating); wait.MoveNext();)
            {
                yield return wait.Current;
            }
            GraphJsonSync.RunPendingOpenChecks();
            var child = SavedChildScenario.Child();
            ((JArray)child["inputs"]!).Add(JObject.Parse(
                "{'id':'extra','type':'core.String','required':false}"));
            ((JArray)child["outputs"]!).Add(JObject.Parse(
                "{'id':'more','from':{'node':'step','port':'flag'}}"));
            foreach (var (text, ports) in new[]
            {
                (child, "in, workflowPath, word, flag, count, extra | next, said, more"),
                (SavedChildScenario.Child(), "in, workflowPath, word, flag, count | next, said"),
            })
            {
                _child.SaveChild(text.ToString());
                var logged = new List<string>();
                void Log(string message, string stack, LogType type) => logged.Add(message);
                Application.logMessageReceived += Log;
                switch (trigger)
                {
                    case Trigger.Edit:
                        Settle(graph);
                        break;
                    case Trigger.Focus:
                        GraphPortRefresh.OnFocusChanged();
                        for (var wait = Until(() => Labels(Node(graph, "sub")) == ports);
                            wait.MoveNext();)
                        {
                            yield return wait.Current;
                        }
                        break;
                    case Trigger.Open:
                        GraphJsonSync.OnGraphEnabled(graph);
                        GraphJsonSync.RunPendingOpenChecks();
                        break;
                    case Trigger.RegistryChange:
                        GraphRegistryRefresh.OnRegistryChanged(Array.Empty<RegistryChange>());
                        break;
                }
                Application.logMessageReceived -= Log;
                Assert.AreEqual(ports, Labels(Node(graph, "sub")));
                Assert.That(Facts(Exported(graph)), Is.EqualTo(before));
                // A changed child is never announced (SPEC §D9 item 13).
                Assert.IsEmpty(logged);
                // The refresh is no edit.
                AssertMigrationCanReplaceIt();
            }
        }

        [Test]
        public void ARefreshAndAPass_AreNoUndoSteps()
        {
            var graph = Opened(_child.Parent());
            Undo.ClearAll();

            GraphPortRefresh.Run(graph);
            _child.DeleteChild();
            GraphPortRefresh.Run(graph);
            _child.SaveChild(ChildWithOtherPorts().ToString());
            Settle(graph);

            StringAssert.Contains("fresh", Labels(Node(graph, "sub")));
            Assert.IsEmpty(UndoNames());
        }

        // The toolkit writes a graph to disk, and asks about it before it closes a
        // window, only when the graph counts as changed.
        [Test]
        public void ARefresh_LeavesNothingToSave()
        {
            var complete = _snapshot;
            _snapshot = null;
            var graph = GraphDatabase.CreateGraph<OpWeaveGraph>(_graphPath)!;
            Assert.IsTrue(GraphJsonConverter.Import(graph, _child.Parent().ToString()).Ok);
            GraphDatabase.SaveGraph(graph);
            var saved = File.ReadAllText(_graphPath);

            _snapshot = complete;
            GraphPortRefresh.Run(graph);
            Assert.AreEqual("\"mine\"", ValueOf(Node(graph, "before"), "text"),
                "the refresh moved kept content onto its port");
            _child.SaveChild(ChildWithOtherPorts().ToString());
            GraphPortRefresh.Run(graph);
            StringAssert.Contains("fresh", Labels(Node(graph, "sub")));
            GraphDatabase.SaveGraph(graph);
            Assert.AreEqual(saved, File.ReadAllText(_graphPath));

            Edit(graph, "Change the constant", () => Node(graph, "sub")
                .GetInputPortByName("count").TrySetValue(new OwValue { json = "4" }));
            GraphDatabase.SaveGraph(graph);
            WithCopyFromDisk(copy => Assert.That(
                Facts(Exported(copy)), Is.EqualTo(Facts(Exported(graph))), "an edit is saved"));
        }

        // The toolkit copies every field of a node, its document id too. Until a
        // person changes the id, only the path tells the two nodes apart.
        [Test]
        public void ADuplicatedNode_ShowsThePortsOfItsOwnChild()
        {
            SaveOtherChild();
            var graph = Opened(_child.Parent());
            var sub = Node(graph, "sub");
            var model = Model(graph);
            Edit(graph, "Duplicate the node", () => model.GetType()
                .GetMethod("DuplicateNode", AnyInstance)!
                .Invoke(model, new object[] { ModelOf(sub), new Vector2(0, 200) }));
            var copy = graph.GetNodes().OfType<OperationNode>()
                .Single(n => n.nodeId == "sub" && n != sub);
            Edit(graph, "Change the path", () => copy.GetInputPortByName("workflowPath")
                .TrySetValue(new OwValue
                {
                    json = ValueOf(copy, "workflowPath").Replace("Child.", "Other."),
                }));
            Settle(graph);

            Assert.AreEqual("in, workflowPath, word, flag, count | next, said", Labels(sub));
            Assert.AreEqual(
                "phrase\ncore.String, required", copy.GetInputPortByName("phrase")?.Tooltip);

            Edit(graph, "Change the id", () => copy.nodeId = "sub2");
            Settle(graph);
            Assert.AreEqual("in, workflowPath, phrase, flag, count | next, said", Labels(copy));
        }

        [Test]
        public void EditingWorkflowPath_SwitchesThePorts()
        {
            SaveOtherChild();
            var graph = Opened(_child.Parent());
            var sub = Node(graph, "sub");

            UseOtherChild(graph);
            Settle(graph);

            Assert.AreEqual(
                "in, workflowPath, phrase, flag, count, word (not in child) | next, said",
                Labels(sub));
            Assert.That(Problems(graph), Has.Some.StartsWith("OW-VAL-005 sub"),
                "the other child's required input has no supplier");

            // The input binding belongs on the new name. Nothing remains of the old one.
            var binding = Sources(sub.GetInputPortByName("word")).Single();
            Edit(graph, "Move the binding", () =>
            {
                graph.Disconnect(binding, sub.GetInputPortByName("word"));
                Assert.IsTrue(graph.Connect(binding, sub.GetInputPortByName("phrase")));
            });
            Settle(graph);

            Assert.AreEqual("in, workflowPath, phrase, flag, count | next, said", Labels(sub));
            Assert.IsEmpty(Problems(graph));
        }

        // Its first input is named "phrase" instead of "word".
        private void SaveOtherChild()
        {
            var other = SavedChildScenario.Child();
            other["inputs"]![0]!["id"] = "phrase";
            other["inputBindings"]![0]!["fromInput"] = "phrase";
            File.WriteAllText(
                Path.Combine(Path.GetDirectoryName(_child.ChildFile)!, "Other.opweave.json"),
                other.ToString());
        }

        private static void UseOtherChild(OpWeaveGraph graph)
        {
            var sub = Node(graph, "sub");
            var path = ValueOf(sub, "workflowPath").Replace("Child.", "Other.");
            Edit(graph, "Change the path", () => sub.GetInputPortByName("workflowPath")
                .TrySetValue(new OwValue { json = path }));
        }

        // ── Nothing authored is lost ────────────────────────────────────

        private static JObject ChildWithOtherPorts() => JObject.Parse(
            @"{'schemaVersion':'1.0','id':'example.child',
            'inputs':[{'id':'fresh','type':'core.String','required':false,'default':'x'}],
            'outputs':[{'id':'other','from':{'node':'step','port':'text'}}],
            'nodes':[{'id':'start','operation':'core.start','version':1},
                {'id':'step','operation':'test.saved.echo','version':1}],
            'controlEdges':[{'from':'start','to':'step'}],
            'inputBindings':[{'fromInput':'fresh','to':{'node':'step','port':'text'}}]}");

        private static IEnumerable<TestCaseData> BrokenChildren()
        {
            TestCaseData Case(string name, string code, string mark, Action<SavedChildScenario> apply) =>
                new TestCaseData(code, mark, apply).SetName(
                    nameof(ContentWithoutAPort_SurvivesEveryStep) + "(" + name + ")");

            yield return Case("PortsGone", "OW-OP-005 sub", " (not in child)",
                child => child.SaveChild(ChildWithOtherPorts().ToString()));
            yield return Case("Deleted", "OW-VAL-016 sub", " (child not usable)",
                child => child.DeleteChild());
            yield return Case("NotJson", "OW-WF-001 sub", " (child not usable)",
                child => child.SaveChild("{ not json"));
            yield return Case("Invalid", "OW-OP-001 sub", " (child not usable)",
                child => child.SaveChild(SavedChildScenario.Child().ToString()
                    .Replace("test.saved.echo", "test.saved.gone")));
        }

        [TestCaseSource(nameof(BrokenChildren))]
        public void ContentWithoutAPort_SurvivesEveryStep(
            string problem, string mark, Action<SavedChildScenario> breakChild)
        {
            var document = _child.Parent();
            var graph = Opened(document);
            Undo.ClearAll();
            var original = Facts(document);
            Edit(graph, "Change the constant", () => Node(graph, "sub")
                .GetInputPortByName("count").TrySetValue(new OwValue { json = "4" }));
            document["nodes"]![2]!["parameters"]!["count"] = 4;
            var edited = Facts(document);

            breakChild(_child);
            void AssertKept(OpWeaveGraph shown, string[] facts, string when)
            {
                Assert.That(Facts(Exported(shown)), Is.EqualTo(facts), when);
                var sub = Node(shown, "sub");
                foreach (var name in new[] { "word", "flag", "count" })
                {
                    Assert.AreEqual(name + mark, sub.GetInputPortByName(name).DisplayName, when);
                }
                Assert.AreEqual("said" + mark, sub.GetOutputPortByName("said").DisplayName, when);
                Assert.IsTrue(sub.GetInputPortByName("word").IsConnected, when);
                Assert.IsTrue(sub.GetInputPortByName("flag").IsConnected, when);
                Assert.IsTrue(sub.GetOutputPortByName("said").IsConnected, when);
            }

            // Refresh and validate.
            Settle(graph);
            AssertKept(graph, edited, "after the refresh");
            Assert.That(Problems(graph), Has.Some.StartsWith(problem));
            var validated = GraphActions.Validate(graph);
            Assert.IsFalse(validated.Ok);
            AssertKept(graph, edited, "after Validate");

            // One undo and one redo, with the pass that follows each of them.
            graph = Undone(redo: false);
            Assert.That(Facts(Exported(graph)), Is.EqualTo(original), "after undo");
            Settle(graph);
            AssertKept(graph, original, "after the pass behind the undo");
            graph = Undone(redo: true);
            Assert.That(Facts(Exported(graph)), Is.EqualTo(edited), "after redo");
            Settle(graph);
            AssertKept(graph, edited, "after the pass behind the redo");

            // Save both files and open each of them again.
            Assert.That(Facts(Saved(graph)), Is.EqualTo(edited));
            GraphDatabase.SaveGraph(graph);
            foreach (var snapshot in new[] { null, _snapshot })
            {
                _snapshot = snapshot;
                WithCopyFromDisk(copy =>
                {
                    Assert.That(Facts(Exported(copy)), Is.EqualTo(edited));
                    GraphPortRefresh.Run(copy);
                    Assert.That(Facts(Exported(copy)), Is.EqualTo(edited));
                    if (_snapshot is not null)
                    {
                        AssertKept(copy, edited, "after the asset was opened again");
                    }
                });
            }
            graph = Opened(document, graph);
            AssertKept(graph, edited, "after the JSON was opened again");

            // The child is repaired: the same content is on ordinary ports again.
            _child.SaveChild(SavedChildScenario.Child().ToString());
            Settle(graph);
            StringAssert.DoesNotContain("(", Labels(Node(graph, "sub")));
            Assert.IsEmpty(Problems(graph));
            Assert.That(Facts(Exported(graph)), Is.EqualTo(edited));
        }

        [Test]
        public void DeletingAWireWithoutAPort_RemovesOnlyThatWireAndItsPort()
        {
            var graph = Opened(_child.Parent());
            _child.SaveChild(ChildWithOtherPorts().ToString());
            Settle(graph);
            var before = Facts(Exported(graph));
            var sub = Node(graph, "sub");

            Edit(graph, "Delete the wire", () => graph.Disconnect(
                Node(graph, "before").GetOutputPortByName("flag"), sub.GetInputPortByName("flag")));
            Settle(graph);

            Assert.That(before.Except(Facts(Exported(graph))),
                Is.EqualTo(new[] { "data before.flag -> sub.flag" }));
            StringAssert.DoesNotContain("flag", Labels(sub));
            StringAssert.Contains("word (not in child)", Labels(sub));
        }

        // SPEC §A1: two suppliers on one port are an error, and both stay.
        [Test]
        public void ASecondSupplier_StaysUntilTheFirstIsRemoved()
        {
            var parent = _child.Parent();
            parent["nodes"]![2]!["parameters"]!["word"] = "typed";
            var graph = Opened(parent);
            Settle(graph);
            Assert.That(Problems(graph), Has.Some.StartsWith("OW-VAL-006 sub"));
            Assert.That(Facts(Exported(graph)), Is.EqualTo(Facts(parent)));

            var word = Node(graph, "sub").GetInputPortByName("word");
            Edit(graph, "Delete the binding", () => graph.Disconnect(Sources(word).Single(), word));
            Settle(graph);

            Assert.AreEqual("\"typed\"", ValueOf(Node(graph, "sub"), "word"),
                "the value the document always had is now visible on the port");
            Assert.IsEmpty(Problems(graph));
        }

        // The same holds for an Operation that leaves the Registry.
        [Test]
        public void AnUnregisteredOperation_KeepsThePortsInUse()
        {
            var graph = Opened(_child.Parent());
            Settle(graph);
            var before = Facts(Exported(graph));
            var complete = _snapshot;
            _fixture.Operations.RemoveAll(o => o.Descriptor.Id == "test.saved.echo");
            _snapshot = _fixture.Snapshot();

            GraphRegistryRefresh.RefreshGraph(graph);
            Settle(graph);

            Assert.AreEqual(
                "in, text (not declared) | next (not declared), flag (not declared)",
                Labels(Node(graph, "before")));
            Assert.That(Problems(graph), Has.Some.StartsWith("OW-OP-001 before"));
            Assert.That(Facts(Exported(graph)), Is.EqualTo(before));

            _snapshot = complete;
            GraphRegistryRefresh.RefreshGraph(graph);
            Settle(graph);
            Assert.AreEqual("in, text, flag, count | next, text, flag", Labels(Node(graph, "before")));
            Assert.IsEmpty(Problems(graph));
            Assert.That(Facts(Exported(graph)), Is.EqualTo(before));
        }

        // ── Before the first Registry snapshot ──────────────────────────

        // A domain reload loads the open graphs before a Registry exists.
        [Test]
        public void WithoutARegistry_AGraphKeepsEverything_AndTheFirstSnapshotTypesThePorts()
        {
            var document = _child.Parent();
            GraphDatabase.SaveGraph(Opened(document));
            var complete = _snapshot;
            _snapshot = null;

            WithCopyFromDisk(copy =>
            {
                Assert.AreEqual(
                    "in, workflowPath, word, flag, count | next, said", Labels(Node(copy, "sub")));
                GraphPortRefresh.Run(copy);
                Assert.That(Facts(Exported(copy)), Is.EqualTo(Facts(document)));

                _snapshot = complete;
                GraphPortRefresh.Run(copy);

                Assert.AreEqual(
                    "word\ncore.String, required",
                    Node(copy, "sub").GetInputPortByName("word").Tooltip);
                Assert.That(Facts(Exported(copy)), Is.EqualTo(Facts(document)));
            });
        }

        // An import before the first snapshot knows no port of an ordinary
        // Operation, so it keeps their content aside. The ports get it later.
        [Test]
        public void ADocumentImportedWithoutARegistry_GetsItsContentOntoThePortsLater()
        {
            var document = _child.Parent();
            var complete = _snapshot;
            _snapshot = null;
            var graph = GraphDatabase.CreateGraph<OpWeaveGraph>(_graphPath)!;
            Assert.IsTrue(GraphJsonConverter.Import(graph, document.ToString()).Ok);
            Assert.That(Facts(Exported(graph)), Is.EqualTo(Facts(document)));

            _snapshot = complete;
            GraphPortRefresh.Run(graph);

            Assert.AreEqual("\"mine\"", ValueOf(Node(graph, "before"), "text"));
            Assert.IsTrue(Node(graph, "before").GetOutputPortByName("next").IsConnected);
            Assert.IsTrue(Node(graph, "sub").GetInputPortByName("flag").IsConnected);
            Assert.IsTrue(Node(graph, "after").GetInputPortByName("text").IsConnected);
            Assert.That(Facts(Exported(graph)), Is.EqualTo(Facts(document)));
        }

        // ── An asset saved before the port names were stored ────────────

        [TestCase(true, TestName = "AnOlderAsset_GetsItsChildPorts_AndLosesNothing(LoadedWithARegistry)")]
        [TestCase(false, TestName = "AnOlderAsset_GetsItsChildPorts_AndLosesNothing(LoadedBeforeTheRegistry)")]
        public void AnOlderAsset_GetsItsChildPorts_AndLosesNothing(bool registry)
        {
            using var older = new OlderGraphAsset("G" + Guid.NewGuid().ToString("N"));
            RegisterStandard(new GameObjectCreateOperation(), new GameObjectFindOperation(),
                new GameObjectSetParentOperation());
            var complete = _snapshot;
            _snapshot = registry ? complete : null;
            var graph = older.Load();
            Assert.IsFalse(Node(graph, "sub").HasStoredNames, "the asset is an older one");
            Assert.That(Facts(Exported(graph)), Is.EqualTo(Facts(OlderGraphAsset.Parent)));

            _snapshot = complete;
            GraphPortRefresh.Run(graph);

            OlderGraphAsset.AssertChildPorts(graph);
            Assert.That(Facts(Exported(graph)), Is.EqualTo(Facts(OlderGraphAsset.Parent)));
            Assert.IsTrue(GraphMigrationBufferGuard.IsCanonicalImport(graph),
                "a refresh is no edit, so a migration may still replace this buffer");

            // The next save stores the names: a load then needs no Registry.
            Edit(graph, "Change the constant", () => Node(graph, "sub")
                .GetInputPortByName("name").TrySetValue(new OwValue { json = "\"Other\"" }));
            GraphDatabase.SaveGraph(graph);
            var edited = OlderGraphAsset.Parent;
            edited["nodes"]![2]!["parameters"]!["name"] = "Other";
            _snapshot = null;
            WithCopyFromDisk(copy =>
            {
                Assert.AreEqual(Labels(Node(graph, "sub")), Labels(Node(copy, "sub")));
                Assert.That(Facts(Exported(copy)), Is.EqualTo(Facts(edited)));
            }, older.GraphPath);
        }

        // ── The policy note ─────────────────────────────────────────────

        [Test]
        public void ThePolicyNote_IsShownOnlyWhileASubworkflowNodeSetsOne()
        {
            var plain = Opened(_child.Parent());
            AssertNoNote(plain, "sub");

            var parent = _child.Parent();
            var policy = JObject.Parse("{'timeoutSeconds':30,'maxAttempts':2}");
            parent["nodes"]![1]!["policy"] = policy.DeepClone();
            parent["nodes"]![2]!["policy"] = policy.DeepClone();
            var graph = Opened(parent, plain);
            Settle(graph);

            Assert.AreEqual(
                "timeoutSeconds and maxAttempts on this node have no effect. " +
                "Set them on the steps inside the child workflow.",
                Node(graph, "sub").Tooltip);
            Assert.AreEqual(
                "Timeout and retries here have no effect", Node(graph, "sub").Subtitle);
            AssertNoNote(graph, "before");
            Assert.IsEmpty(Problems(graph), "the note is no diagnostic");
            Assert.That(Facts(Saved(graph)), Is.EqualTo(Facts(parent)), "the values stay");

            // The toolkit does not store the text. An opened asset shows it all the same.
            GraphDatabase.SaveGraph(graph);
            WithCopyFromDisk(copy =>
                StringAssert.StartsWith("timeoutSeconds and maxAttempts", Node(copy, "sub").Tooltip));

            parent["nodes"]![2]!["policy"] =
                JObject.Parse("{'timeoutSeconds':null,'maxAttempts':null}");
            AssertNoNote(Opened(parent, graph), "sub");
        }

        private static void AssertNoNote(OpWeaveGraph graph, string nodeId)
        {
            StringAssert.DoesNotContain("no effect", Node(graph, nodeId).Tooltip ?? "");
            StringAssert.DoesNotContain("no effect", Node(graph, nodeId).Subtitle ?? "");
        }

        // ── In a real graph window ──────────────────────────────────────

        private const string ChildMissing = "OW-VAL-016";

        [UnityTest]
        public IEnumerator Window_DrawsTheSavedChildsPorts_WhenItGetsTheFocusAgain()
        {
            GraphMigrationTests.RequireGraphicsDevice("a graph window draws the ports");
            var parent = _child.Parent();
            parent["nodes"]![2]!["policy"] = JObject.Parse("{'timeoutSeconds':30}");
            var graph = Opened(parent);
            var before = Facts(Exported(graph));
            var window = OpenWindow(graph);
            try
            {
                for (var wait = Until(() => Drawn(window, "said") &&
                    Drawn(window, OperationNode.PolicyNoteTitle)); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                Assert.IsTrue(Drawn(window, "said"), "the child's output is drawn");
                Assert.IsTrue(Drawn(window, OperationNode.PolicyNoteTitle), "the policy note is drawn");
                Assert.IsFalse(DrawnFrom(window, ChildMissing));

                // Nobody edits the graph. The focus alone brings the ports and the
                // diagnostic up to date.
                foreach (var (change, port) in new (Action, string)[]
                {
                    (() => _child.SaveChild(ChildWithOtherPorts().ToString()), "said (not in child)"),
                    (_child.DeleteChild, "said (child not usable)"),
                })
                {
                    EditorWindow.GetWindow<SceneView>().Focus();
                    yield return null;
                    change();
                    window.Focus();
                    for (var wait = Until(() => Drawn(window, port)); wait.MoveNext();)
                    {
                        yield return wait.Current;
                    }
                    Assert.IsTrue(Drawn(window, port), "the kept output is marked");
                    Assert.AreEqual(port == "said (not in child)", Drawn(window, "fresh"),
                        "the new input is drawn while the child has it");
                    Assert.That(Facts(Exported(Current())), Is.EqualTo(before));
                }
                for (var wait = Until(() => DrawnFrom(window, ChildMissing)); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                Assert.IsTrue(DrawnFrom(window, ChildMissing), "the node shows the diagnostic");
                Assert.IsFalse(window.hasUnsavedChanges, "nobody edited the graph");
            }
            finally
            {
                window.Close();
            }
        }

        [UnityTest]
        public IEnumerator Window_ThatOpensWithoutTheChild_ShowsTheDiagnostic_UntilTheChildIsBack()
        {
            GraphMigrationTests.RequireGraphicsDevice("a graph window draws the diagnostics");
            var graph = Opened(_child.Parent());
            var text = File.ReadAllText(_child.ChildFile);
            _child.DeleteChild();
            var window = OpenWindow(graph);
            try
            {
                for (var wait = Until(() => DrawnFrom(window, ChildMissing)); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                Assert.IsTrue(DrawnFrom(window, ChildMissing), "the node shows the diagnostic");
                Assert.IsTrue(Drawn(window, "said (child not usable)"), "the kept output is marked");

                EditorWindow.GetWindow<SceneView>().Focus();
                yield return null;
                _child.SaveChild(text);
                window.Focus();
                for (var wait = Until(() => !DrawnFrom(window, ChildMissing)); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                Assert.IsFalse(DrawnFrom(window, ChildMissing), "nothing is wrong any more");
                Assert.IsTrue(Drawn(window, "said"));
            }
            finally
            {
                window.Close();
            }
        }

        // Whoever looks at the result of an undo gives the next pass time to run.
        [UnityTest]
        public IEnumerator Window_UndoAndRedo_KeepEverythingWhileTheChildIsGone()
        {
            GraphMigrationTests.RequireGraphicsDevice("the toolkit's undo needs an open graph window");
            var document = _child.Parent();
            var graph = Opened(document);
            var original = Facts(document);
            document["nodes"]![2]!["parameters"]!["count"] = 4;
            var edited = Facts(document);
            var window = OpenWindow(graph);
            try
            {
                for (var wait = Until(() => GraphMigrationTests.WindowBackedUndoBound(
                    Current(), window, out _)); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                _child.DeleteChild();
                Edit(Current(), "Change the constant", () => Node(Current(), "sub")
                    .GetInputPortByName("count").TrySetValue(new OwValue { json = "4" }));
                for (var wait = Until(() => Drawn(window, "said (child not usable)")); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                Assert.IsTrue(Drawn(window, "said (child not usable)"),
                    "the deferred pass marks the ports by itself");
                Assert.That(Facts(Exported(Current())), Is.EqualTo(edited));

                foreach (var redo in new[] { false, true, false, true })
                {
                    if (redo)
                    {
                        Undo.PerformRedo();
                    }
                    else
                    {
                        Undo.PerformUndo();
                    }
                    var facts = redo ? edited : original;
                    Assert.That(Facts(Exported(Current())), Is.EqualTo(facts), "one step is enough");
                    for (var wait = Until(() => false, seconds: 1); wait.MoveNext();)
                    {
                        yield return wait.Current;
                    }
                    Assert.That(Facts(Exported(Current())), Is.EqualTo(facts), "after the pass");
                    Assert.IsTrue(Drawn(window, "said (child not usable)"));
                    Assert.IsTrue(DrawnFrom(window, ChildMissing), "the node shows the diagnostic");
                }
            }
            finally
            {
                window.Close();
            }
        }

        [UnityTest]
        public IEnumerator Window_UndoAndRedoOfTheWorkflowPath_DrawThePortsOfThatChild()
        {
            GraphMigrationTests.RequireGraphicsDevice("the toolkit's undo needs an open graph window");
            SaveOtherChild();
            var graph = Opened(_child.Parent());
            var window = OpenWindow(graph);
            try
            {
                for (var wait = Until(() => GraphMigrationTests.WindowBackedUndoBound(
                    Current(), window, out _) && Drawn(window, "word")); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                UseOtherChild(Current());
                foreach (var step in new Action?[] { null, Undo.PerformUndo, Undo.PerformRedo })
                {
                    step?.Invoke();
                    var other = step != Undo.PerformUndo;
                    for (var wait = Until(() => Drawn(window, "phrase") == other); wait.MoveNext();)
                    {
                        yield return wait.Current;
                    }
                    for (var wait = Until(() => false, seconds: 1); wait.MoveNext();)
                    {
                        yield return wait.Current;
                    }
                    Assert.AreEqual(other, Drawn(window, "phrase"));
                    Assert.AreEqual(other, Drawn(window, "word (not in child)"));
                    Assert.AreEqual(!other, Drawn(window, "word"));
                }
            }
            finally
            {
                window.Close();
            }
        }

        // The wires come onto the ports with the Registry. An undo past that takes
        // them back, and the next pass puts them there again.
        [UnityTest]
        public IEnumerator Window_AnUndoPastARefresh_DrawsEveryWireOnce()
        {
            GraphMigrationTests.RequireGraphicsDevice("the toolkit's undo needs an open graph window");
            var complete = _snapshot;
            _snapshot = null;
            var graph = GraphDatabase.CreateGraph<OpWeaveGraph>(_graphPath)!;
            Assert.IsTrue(GraphJsonConverter.Import(graph, _child.Parent().ToString()).Ok);
            var original = Facts(Exported(graph));
            var window = OpenWindow(graph);
            try
            {
                for (var wait = Until(() => GraphMigrationTests.WindowBackedUndoBound(
                    Current(), window, out _)); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                Edit(Current(), "Change the constant", () => Node(Current(), "sub")
                    .GetInputPortByName("count").TrySetValue(new OwValue { json = "4" }));
                _snapshot = complete;
                GraphPortRefresh.Run(Current());
                Assert.IsTrue(Node(Current(), "after").GetInputPortByName("text").IsConnected);

                foreach (var step in new Action?[] { null, Undo.PerformUndo, Undo.PerformRedo })
                {
                    step?.Invoke();
                    for (var wait = Until(() => false, seconds: 1); wait.MoveNext();)
                    {
                        yield return wait.Current;
                    }
                    Assert.AreEqual(step != Undo.PerformUndo ? "4" : "3",
                        ValueOf(Node(Current(), "sub"), "count"));
                    Assert.AreEqual(Current().GetNodes().Sum(n => n.GetInputPorts().Sum(p => Sources(p).Count)),
                        window.rootVisualElement.Query<VisualElement>().ToList()
                            .Count(e => e.GetType().Name == "Wire"),
                        "wires drawn after " + (step?.Method.Name ?? "the refresh"));
                }
                Undo.PerformUndo();
                Assert.That(Facts(Exported(Current())), Is.EqualTo(original));
            }
            finally
            {
                window.Close();
            }
        }

        // Showing the ports of a child is no edit: nobody is asked to save it, and no
        // pass starts the next one.
        [UnityTest]
        public IEnumerator Window_OfAnUneditedGraph_ComesToRest_WithNothingToSave()
        {
            GraphMigrationTests.RequireGraphicsDevice("only an open window can ask to save");
            using var older = new OlderGraphAsset("G" + Guid.NewGuid().ToString("N"));
            RegisterStandard(new GameObjectCreateOperation(), new GameObjectFindOperation(),
                new GameObjectSetParentOperation());
            var graph = older.Load();
            UseTheRealClock();
            var passes = 0;
            var schedule = GraphLiveValidation.Schedule;
            GraphLiveValidation.Schedule = (dueAt, pass) =>
            {
                passes++;
                schedule(dueAt, pass);
            };
            var window = GraphMigrationTests.OpenGraphWindowForCurrentAsset(older.GraphPath);
            try
            {
                for (var wait = Until(() => Drawn(window, "made")); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                OlderGraphAsset.AssertChildPorts(graph);
                for (var wait = Until(() => false, seconds: 2); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                var before = passes;
                Assert.Greater(before, 0);
                for (var wait = Until(() => false, seconds: 2); wait.MoveNext();)
                {
                    yield return wait.Current;
                }
                Assert.AreEqual(before, passes, "passes of a window nobody touches");
                Assert.IsFalse(window.hasUnsavedChanges, "nobody edited the graph");
            }
            finally
            {
                window.Close();
            }
        }

        private EditorWindow OpenWindow(OpWeaveGraph graph)
        {
            UseTheRealClock();
            GraphDatabase.SaveGraph(graph);
            return GraphMigrationTests.OpenGraphWindowForCurrentAsset(_graphPath);
        }

        // A window runs the pass by itself.
        private void UseTheRealClock()
        {
            _restoreSeams();
            GraphToolkitRegistry.SnapshotSource = () => _snapshot;
            GraphLiveValidation.PolicyEnvironment =
                () => _fixture.Host.CurrentRunPolicyEnvironment();
        }

        // An undo can replace the graph object.
        private OpWeaveGraph Current() => GraphDatabase.LoadGraph<OpWeaveGraph>(_graphPath)!;

        internal static IEnumerator Until(Func<bool> condition, double seconds = 10)
        {
            var deadline = EditorApplication.timeSinceStartup + seconds;
            while (!condition() && EditorApplication.timeSinceStartup < deadline)
            {
                yield return null;
            }
        }

        internal static bool Drawn(EditorWindow window, string text) =>
            window.rootVisualElement.Query<TextElement>().ToList().Any(e => e.text == text);

        private static bool DrawnFrom(EditorWindow window, string start) =>
            window.rootVisualElement.Query<TextElement>().ToList()
                .Any(e => e.text?.StartsWith(start, StringComparison.Ordinal) ?? false);

        // ── What a user does ────────────────────────────────────────────

        // The JSON next to the graph changed, and the user reloads it.
        private OpWeaveGraph Opened(JObject document, OpWeaveGraph? graph = null)
        {
            document = (JObject)document.DeepClone();
            document["title"] = "Edited " + Guid.NewGuid();
            File.WriteAllText(_jsonPath, document.ToString());
            GraphJsonSync.OpenChoiceProvider = _ => DocumentSyncChoice.ReloadJson;
            graph ??= GraphDatabase.CreateGraph<OpWeaveGraph>(_graphPath)!;
            var opened = string.IsNullOrEmpty(graph.jsonPath)
                ? GraphActions.ExportJson(graph)
                : GraphActions.ImportJson(graph);
            Assert.AreEqual("Graph reloaded from the JSON on disk.", opened.Message);
            return graph;
        }

        private static JObject Saved(OpWeaveGraph graph)
        {
            var saved = GraphActions.ExportJson(graph);
            Assert.AreEqual("JSON saved: " + graph.jsonPath + ".", saved.Message);
            return JObject.Parse(File.ReadAllText(graph.jsonPath));
        }

        // A graph window reports every edit. Without one, the test does.
        private void Settle(OpWeaveGraph graph)
        {
            graph.validationLive = true;
            GraphLiveValidation.OnGraphChanged(graph, (IErrorsAndWarnings?)null);
            _now += GraphLiveValidation.DebounceSeconds;
            _deferred!();
        }

        private static void Edit(OpWeaveGraph graph, string name, Action edit)
        {
            Undo.IncrementCurrentGroup();
            graph.UndoBeginRecordGraph(name);
            edit();
            graph.UndoEndRecordGraph();
            Undo.IncrementCurrentGroup();
        }

        // Unity restores the graph object. The rest is what a graph window does then.
        private OpWeaveGraph Undone(bool redo)
        {
            if (redo)
            {
                Undo.PerformRedo();
            }
            else
            {
                Undo.PerformUndo();
            }
            var graph = GraphDatabase.LoadGraph<OpWeaveGraph>(_graphPath)!;
            var model = Model(graph);
            model.GetType().GetMethod(
                "UndoRedoPerformed", AnyInstance, null, Type.EmptyTypes, null)!.Invoke(model, null);
            return graph;
        }

        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static object Model(OpWeaveGraph graph) =>
            typeof(Graph).GetField("m_Implementation", AnyInstance)!.GetValue(graph)!;

        private static object ModelOf(OperationNode node) =>
            typeof(Node).GetField("m_Implementation", AnyInstance)!.GetValue(node)!;

        private void WithCopyFromDisk(Action<OpWeaveGraph> body, string? path = null)
        {
            var copy = GraphDatabase.LoadGraphForImporter<OpWeaveGraph>(path ?? _graphPath)!;
            try
            {
                body(copy);
            }
            finally
            {
                var model = Model(copy);
                Object.DestroyImmediate(
                    (Object)model.GetType().GetProperty("GraphObject", AnyInstance)!.GetValue(model)!);
            }
        }

        private static List<string> UndoNames()
        {
            var undo = new List<string>();
            var arguments = new object[] { undo, new List<string>() };
            typeof(Undo).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
                .Single(m => m.Name == "GetRecords" && m.GetParameters().Length == 2 &&
                    m.GetParameters().All(p => p.ParameterType == typeof(List<string>)))
                .Invoke(null, arguments);
            return undo;
        }

        // ── What a user sees ────────────────────────────────────────────

        internal static OperationNode Node(OpWeaveGraph graph, string id) =>
            graph.GetNodes().OfType<OperationNode>().Single(n => n.nodeId == id);

        internal static string Labels(OperationNode node) =>
            string.Join(", ", node.GetInputPorts().Select(p => p.DisplayName)) + " | " +
            string.Join(", ", node.GetOutputPorts().Select(p => p.DisplayName));

        private static string ValueOf(OperationNode node, string port) =>
            node.GetInputPortByName(port).TryGetValue<OwValue>(out var value) ? value!.json : "";

        private static List<IPort> Sources(IPort input)
        {
            var sources = new List<IPort>();
            input.GetConnectedPorts(sources);
            return sources;
        }

        private static List<string> Problems(OpWeaveGraph graph) => graph.latestDiagnostics
            .Where(d => d.Severity == Severity.Error)
            .Select(d => d.Code + " " + d.NodeId + ": " + d.Message)
            .ToList();

        internal static JObject Exported(OpWeaveGraph graph)
        {
            var exported = GraphJsonConverter.Export(graph, GraphLiveValidation.BaseDocument());
            Assert.IsTrue(exported.Ok);
            Assert.IsEmpty(exported.Diagnostics.Select(d => d.Message));
            return JObject.Parse(WorkflowSerializer.Write(exported.Value!));
        }

        // Everything a document says besides where its nodes are drawn.
        internal static string[] Facts(JObject document)
        {
            IEnumerable<JToken> All(string member) => document[member] ?? new JArray();
            string Port(JToken end) => end["node"] + "." + end["port"];
            return All("nodes").Select(n => "node " + n["id"] + " " + n["operation"] + " " +
                    n["policy"]?.ToString(Newtonsoft.Json.Formatting.None))
                .Concat(All("nodes").SelectMany(n =>
                    (n["parameters"] as JObject ?? new JObject()).Properties().Select(p =>
                        "value " + n["id"] + "." + p.Name + " = " +
                        p.Value.ToString(Newtonsoft.Json.Formatting.None))))
                .Concat(All("controlEdges").Select(e =>
                    "control " + e["from"] + "." + (e["fromPort"] ?? "next") + " -> " + e["to"]))
                .Concat(All("dataEdges").Select(e => "data " + Port(e["from"]!) + " -> " + Port(e["to"]!)))
                .Concat(All("inputs").Select(i => "input " + i.ToString(Newtonsoft.Json.Formatting.None)))
                .Concat(All("inputBindings").Select(b => "binding " + b["fromInput"] + " -> " + Port(b["to"]!)))
                .Concat(All("outputs").Select(o =>
                    "output " + o["id"] + " <- " + Port(o["from"]!) + " " + o["description"]))
                .OrderBy(fact => fact, StringComparer.Ordinal)
                .ToArray();
        }

        private void RegisterStandard(params OperationBase[] operations)
        {
            foreach (var operation in operations)
            {
                _fixture.Operations.Add(new RegisteredOperation(
                    operation.Descriptor, OperationOrigin.Standard, "OpWeave.Operations",
                    null, new string('a', 64), new string('b', 64))
                {
                    Implementation = operation,
                });
            }
            _snapshot = _fixture.Snapshot();
        }
    }

    /// <summary>
    /// A graph asset that the revision before T-W5.3-28 saved (410de9c4, Unity
    /// 6000.5.11f1), byte for byte. It has no stored port names, and everything
    /// about the child's ports is in the SG-17 carrier. The child is saved next
    /// to it.
    /// </summary>
    internal sealed class OlderGraphAsset : IDisposable
    {
        private const string Folder = "Assets/OpWeaveOlderGraph";

        internal readonly string GraphPath;

        internal static JObject Parent => JObject.Parse(
            @"{'schemaVersion':'1.0','id':'example.parent',
            'inputs':[{'id':'heading','type':'core.String','required':true}],
            'nodes':[{'id':'start','operation':'core.start','version':1},
                {'id':'find','operation':'unity.gameobject.find','version':1,
                    'parameters':{'name':'Root'}},
                {'id':'sub','operation':'core.subworkflow','version':1,'parameters':{
                    'workflowPath':'" + Folder + @"/Child.opweave.json','name':'Made'}},
                {'id':'tail','operation':'unity.gameobject.set_parent','version':1,
                    'parameters':{'worldPositionStays':false}}],
            'controlEdges':[{'from':'start','to':'find'},{'from':'find','to':'sub'},
                {'from':'sub','to':'tail'}],
            'dataEdges':[{'from':{'node':'find','port':'gameObject'},'to':{'node':'sub','port':'under'}},
                {'from':{'node':'sub','port':'made'},'to':{'node':'tail','port':'target'}}],
            'inputBindings':[{'fromInput':'heading','to':{'node':'sub','port':'title'}}],
            'outputs':[{'id':'final','description':'kept','from':{'node':'sub','port':'made'}}]}");

        private static JObject Child => JObject.Parse(
            @"{'schemaVersion':'1.0','id':'example.child',
            'inputs':[{'id':'under','type':'unity.GameObjectRef','required':false},
                {'id':'name','type':'core.String','required':true},
                {'id':'title','type':'core.String','required':true}],
            'nodes':[{'id':'start','operation':'core.start','version':1},
                {'id':'make','operation':'unity.gameobject.create','version':1},
                {'id':'more','operation':'unity.gameobject.create','version':1}],
            'controlEdges':[{'from':'start','to':'make'},{'from':'make','to':'more'}],
            'inputBindings':[{'fromInput':'name','to':{'node':'make','port':'name'}},
                {'fromInput':'under','to':{'node':'make','port':'parent'}},
                {'fromInput':'title','to':{'node':'more','port':'name'}}],
            'outputs':[{'id':'made','from':{'node':'make','port':'gameObject'}}]}");

        internal static string PathOf(string name) =>
            Folder + "/" + name + "." + OpWeaveGraph.AssetExtension;

        internal OlderGraphAsset(string name)
        {
            GraphPath = PathOf(name);
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Folder + "/Child.opweave.json", Child.ToString());
            File.Copy(
                Path.GetFullPath(
                    "Packages/com.opweave.workflow/Tests/Editor/GraphToolkit/Fixtures~/" +
                    "SavedBeforePortNames." + OpWeaveGraph.AssetExtension),
                GraphPath, overwrite: true);
            AssetDatabase.Refresh();
        }

        internal OpWeaveGraph Load() => GraphDatabase.LoadGraph<OpWeaveGraph>(GraphPath)!;

        internal static void AssertChildPorts(OpWeaveGraph graph)
        {
            var sub = GraphChildPortsTests.Node(graph, "sub");
            Assert.AreEqual(
                "in, workflowPath, under, name, title | next, made", GraphChildPortsTests.Labels(sub));
            Assert.AreEqual("name\ncore.String, required", sub.GetInputPortByName("name").Tooltip);
            Assert.IsTrue(sub.GetInputPortByName("under").IsConnected);
            Assert.IsTrue(sub.GetInputPortByName("title").IsConnected);
            Assert.IsTrue(sub.GetOutputPortByName("made").IsConnected);
            Assert.IsTrue(sub.GetInputPortByName("name").TryGetValue<OwValue>(out var name));
            Assert.AreEqual("\"Made\"", name!.json);
        }

        public void Dispose() => Delete();

        internal static void Delete() => AssetDatabase.DeleteAsset(Folder);
    }
}
#endif
