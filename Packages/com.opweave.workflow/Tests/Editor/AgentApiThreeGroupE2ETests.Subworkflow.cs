#nullable enable

// T-W3.2-09 [Edit] SPEC §D9, AT-F09: the Agent commands over workflows that
// reference saved child workflows. The children are real files in the test
// folder, their steps are standard Operations on a real scene and real assets,
// and every Run goes through the real Run Store.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.AgentApi;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.UnityAdapter;
using OpWeave.Viewer;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed partial class AgentApiThreeGroupE2ETests
    {
        private const string Made = "ChildHero";

        // ── workflows ────────────────────────────────────────────────────────

        // core.start and the given nodes, run one after the other.
        private static JObject Flow(
            string id, JObject[] nodes, JObject[]? inputs = null, JObject[]? bindings = null,
            JObject[]? edges = null, JObject[]? outputs = null)
        {
            var all = new[] { Node("start", "core.start") }.Concat(nodes).ToArray();
            return new JObject
            {
                ["schemaVersion"] = "1.0",
                ["id"] = id,
                ["inputs"] = new JArray(inputs ?? Array.Empty<JObject>()),
                ["outputs"] = new JArray(outputs ?? Array.Empty<JObject>()),
                ["nodes"] = new JArray(all),
                ["controlEdges"] = new JArray(all.Zip(
                    all.Skip(1), (from, to) => Edge((string)from["id"]!, (string)to["id"]!))),
                ["dataEdges"] = new JArray(edges ?? Array.Empty<JObject>()),
                ["inputBindings"] = new JArray(bindings ?? Array.Empty<JObject>()),
            };
        }

        private static JObject Node(string id, string operation, JObject? parameters = null) =>
            new JObject
            {
                ["id"] = id, ["operation"] = operation, ["version"] = 1,
                ["parameters"] = parameters ?? new JObject(),
            };

        private JObject Sub(string id, string child, JObject? inputs = null) =>
            Node(id, "core.subworkflow", new JObject(
                new JObject(inputs ?? new JObject()).Properties()
                    .Prepend(new JProperty("workflowPath", FlowPath(child)))));

        private static JObject Input(
            string id, string type, bool required = false, string? defaultValue = null)
        {
            var input = new JObject { ["id"] = id, ["type"] = type, ["required"] = required };
            if (defaultValue is not null)
            {
                input["default"] = defaultValue;
            }
            return input;
        }

        private static JObject Bind(string input, string to) =>
            new JObject { ["fromInput"] = input, ["to"] = PortOf(to) };

        private static JObject Wire(string from, string to) =>
            new JObject { ["from"] = PortOf(from), ["to"] = PortOf(to) };

        private static JObject Output(string id, string from) =>
            new JObject { ["id"] = id, ["from"] = PortOf(from) };

        private static JObject PortOf(string nodeAndPort)
        {
            var parts = nodeAndPort.Split('.');
            return new JObject { ["node"] = parts[0], ["port"] = parts[1] };
        }

        private string FlowPath(string name) => _baseFolder + "/" + name + ".opweave.json";

        private void SaveFlow(string name, JObject flow) =>
            File.WriteAllText(Full(FlowPath(name)), flow.ToString());

        private static string Full(string assetPath) =>
            Path.Combine(RunnerHostFixture.ProjectRoot, assetPath);

        // Creates one GameObject and hands it out.
        private static JObject MakeFlow(string? defaultName = Made, bool nameRequired = false) =>
            Flow("example.child.make",
                new[] { Node("create", "unity.gameobject.create") },
                inputs: new[] { Input("name", "core.String", nameRequired, defaultName) },
                bindings: new[] { Bind("name", "create.name") },
                outputs: new[] { Output("made", "create.gameObject") });

        // Stores the GameObject it is given as a Prefab.
        private static JObject StoreFlow() =>
            Flow("example.child.store",
                new[] { Node("prefab", "unity.prefab.create_from_gameobject") },
                inputs: new[]
                {
                    Input("source", "unity.GameObjectRef", required: true),
                    Input("path", "unity.AssetPath", required: true),
                },
                bindings: new[] { Bind("source", "prefab.source"), Bind("path", "prefab.path") },
                outputs: new[] { Output("stored", "prefab.prefab") });

        // Moves the GameObject it is given.
        private static JObject PlaceFlow() =>
            Flow("example.child.place",
                new[]
                {
                    Node("move", "unity.transform.set", new JObject
                    {
                        ["position"] = new JObject { ["x"] = 1, ["y"] = 2, ["z"] = 3 },
                    }),
                },
                inputs: new[] { Input("target", "unity.GameObjectRef", required: true) },
                bindings: new[] { Bind("target", "move.target") });

        // The first child makes the object the second one stores.
        private JObject ChainFlow() =>
            Flow("example.chain",
                new[]
                {
                    Sub("first", "Make"),
                    Sub("second", "Store", new JObject { ["path"] = ChainedPrefab }),
                },
                edges: new[] { Wire("first.made", "second.source") },
                outputs: new[] { Output("result", "second.stored") });

        private string ChainedPrefab => _baseFolder + "/Chained.prefab";

        // ── what the user sees ───────────────────────────────────────────────

        private static IEnumerable<string> SceneObjects() =>
            EditorSceneManager.GetActiveScene().GetRootGameObjects().Select(root => root.name);

        // The workflow, scene and asset files, the open scene and the Run Store.
        private string[] ProjectState(bool withRunStore = true)
        {
            var state = new[] { Full(_baseFolder), withRunStore ? _root : string.Empty }
                .Where(Directory.Exists)
                .SelectMany(folder =>
                    Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                .OrderBy(file => file, StringComparer.Ordinal)
                .Select(file => file + ":" + Convert.ToBase64String(File.ReadAllBytes(file)))
                .ToList();
            state.AddRange(Directory.GetDirectories(Full(_baseFolder)));
            state.Add("scene changed: " + EditorSceneManager.GetActiveScene().isDirty);
            state.AddRange(EditorSceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<Transform>(true))
                .Select(item => item.name + " at " + item.position));
            return state.ToArray();
        }

        private static string PlanHash(
            AgentApiService api, JObject? workflow, string? path = null, JObject? inputs = null)
        {
            var validated = api.ValidateWorkflow(
                new ValidateWorkflowRequest(workflow, path, inputs));
            AssertOk(validated, "validate_workflow");
            return (string)((JObject)validated.Data!)["planHash"]!;
        }

        private static JObject Run(
            AgentApiService api, OpWeaveRunnerHost host, ExecuteWorkflowRequest request,
            string finalState = "succeeded")
        {
            var executed = api.ExecuteWorkflow(request);
            AssertOk(executed, "execute_workflow");
            return Finish(
                api, host, (string)((JObject)executed.Data!)["runId"]!, finalState);
        }

        // Every Operation here is Immediate, so a handful of ticks ends the Run.
        private static JObject Finish(
            AgentApiService api, OpWeaveRunnerHost host, string runId,
            string finalState = "succeeded")
        {
            for (var i = 0; i < 50; i++)
            {
                var tick = host.Tick();
                Assert.IsTrue(tick.Ok, "host tick failed: " + Describe(tick.Diagnostics));
                var status = Status(api, runId);
                if ((string?)status["state"] is
                    "succeeded" or "failed" or "cancelled" or "needs_review")
                {
                    Assert.AreEqual(finalState, (string?)status["state"], status.ToString());
                    return status;
                }
            }
            Assert.Fail("the Run did not end: " + Status(api, runId));
            throw new InvalidOperationException();
        }

        private static JObject Status(AgentApiService api, string runId)
        {
            var polled = api.GetRunStatus(new GetRunStatusRequest(runId));
            AssertOk(polled, "get_run_status");
            return (JObject)polled.Data!;
        }

        private static string[] StepsOf(JObject status) =>
            status["steps"]!.Select(step => step["node"] + " " + step["state"]).ToArray();

        private static JObject[] ChangesOf(AgentApiService api, string runId)
        {
            var logs = api.GetRunLogs(new GetRunLogsRequest(runId));
            AssertOk(logs, "get_run_logs");
            return ((JObject)logs.Data!)["changes"]!.Cast<JObject>().ToArray();
        }

        // Both validations and the execution refuse the parent for the one given
        // reason and leave the project as it was.
        private void AssertRefused(
            AgentApiService api, JObject? parent, string reason,
            bool validWithUnknownInputs = false, string? lockedFile = null, string? path = null)
        {
            var before = ProjectState();
            var answers = new List<AgentApiResponse>();
            using (lockedFile is null
                ? null
                : new FileStream(
                    lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var validated = api.ValidateWorkflow(new ValidateWorkflowRequest(parent, path));
                if (validWithUnknownInputs)
                {
                    AssertOk(validated, "validate_workflow with unknown inputs");
                }
                else
                {
                    answers.Add(validated);
                }
                answers.Add(api.ValidateWorkflow(
                    new ValidateWorkflowRequest(parent, path, DryRun: true)));
                answers.Add(api.ExecuteWorkflow(new ExecuteWorkflowRequest(parent, path, null)));
            }
            foreach (var answer in answers)
            {
                Assert.IsFalse(answer.Ok);
                Assert.That(
                    answer.Errors.Select(d =>
                        d.Code + " " + (d.NodeId is null ? d.JsonPath : d.NodeId + "." + d.Port)),
                    Is.EqualTo(new[] { reason }), Describe(answer.Errors));
            }
            Assert.That(ProjectState(), Is.EqualTo(before));
        }

        // ── running children ─────────────────────────────────────────────────

        [Test]
        public void ChainedChildren_PassTheirTypedOutputOn_AndAnotherParentReusesOne()
        {
            var api = BuildService(out var host);
            SaveFlow("Make", MakeFlow());
            SaveFlow("Store", StoreFlow());
            var chain = ChainFlow();

            var chained = Run(api, host, new ExecuteWorkflowRequest(
                chain, null, null, PlanHash(api, chain)));

            Assert.That(StepsOf(chained), Is.EqualTo(new[]
            {
                "start succeeded", "first/create succeeded", "second/prefab succeeded",
            }));
            Assert.AreEqual(
                ChainedPrefab,
                PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(GameObject.Find(Made)),
                "the second child stored the object the first one made");
            Assert.AreEqual(ChainedPrefab, (string?)chained["outputs"]!["result"]!["path"]);

            // The history is the parent's: the value that crossed from one child
            // to the other, and changes and Viewer rows under the same step names.
            var runId = (string)chained["runId"]!;
            Assert.AreEqual(
                "/" + Made, (string?)chained["steps"]![1]!["outputs"]!["gameObject"]!["path"]);
            Assert.AreEqual(
                new FromStep(1, "gameObject"),
                host.Store.Load(runId).Value!.Plan!.Steps[2].Inputs["source"]);
            var nodes = chained["steps"]!.Select(step => (string?)step["node"]).ToArray();
            var changes = ChangesOf(api, runId);
            Assert.That(
                changes.Select(change => (string?)change["nodeId"]).Distinct(),
                Is.EqualTo(new[] { "first/create", "second/prefab" }));
            foreach (var change in changes)
            {
                Assert.AreEqual(nodes[(int)change["step"]!], (string?)change["nodeId"]);
            }
            Assert.That(
                RunViewerSource.ForHost(host)!.DetailOf(runId)!.Steps.Select(row => row.NodeId),
                Is.EqualTo(nodes));

            var reused = Run(api, host, new ExecuteWorkflowRequest(
                Flow("example.reuse",
                    new[] { Sub("hero", "Make", new JObject { ["name"] = "ReusedHero" }) },
                    outputs: new[] { Output("spawned", "hero.made") }),
                null, null));

            Assert.That(StepsOf(reused), Is.EqualTo(new[]
            {
                "start succeeded", "hero/create succeeded",
            }));
            Assert.AreEqual("/ReusedHero", (string?)reused["outputs"]!["spawned"]!["path"]);
            Assert.That(SceneObjects(), Is.EquivalentTo(new[] { Made, "ReusedHero" }));

            var listed = api.ListRuns(new ListRunsRequest(Limit: 10));
            AssertOk(listed, "list_runs");
            Assert.That(
                ((JObject)listed.Data!)["runs"]!.Select(run => (string?)run["workflowId"]),
                Is.EquivalentTo(new[] { "example.chain", "example.reuse" }),
                "a child has no Run of its own");
        }

        [Test]
        public void FileAndInlineParents_HaveTheSamePlanHashAndResult()
        {
            var api = BuildService(out var host);
            SaveFlow("Make", MakeFlow());
            SaveFlow("Store", StoreFlow());
            SaveFlow("Parent", ChainFlow());
            var observed = new List<string>();

            foreach (var (workflow, path) in new[]
            {
                (ChainFlow(), (string?)null),
                ((JObject?)null, FlowPath("Parent")),
            })
            {
                var hash = PlanHash(api, workflow, path);
                var status = Run(api, host, new ExecuteWorkflowRequest(workflow, path, null, hash));
                var result = new JObject
                {
                    ["planHash"] = hash,
                    ["steps"] = status["steps"],
                    ["outputs"] = status["outputs"],
                    ["changes"] = new JArray(ChangesOf(api, (string)status["runId"]!)),
                };
                // Both Runs start from the same scene and folder. Only the
                // identities Unity assigns to new objects differ.
                UnityEngine.Object.DestroyImmediate(GameObject.Find(Made));
                Assert.IsTrue(AssetDatabase.DeleteAsset(ChainedPrefab));
                foreach (var identity in result.Descendants().OfType<JProperty>()
                    .Where(member => member.Name is "guid" or "globalId" or "handle").ToList())
                {
                    identity.Remove();
                }
                observed.Add(result.ToString());
            }

            Assert.AreEqual(observed[0], observed[1]);
        }

        // Dry Run opens the Prefab in one child and edits and saves it in another
        // without the live contents a Run has, and the Run really does it.
        [Test]
        public void PrefabOpenedInOneChild_IsEditedAndSavedInAnother()
        {
            var api = BuildService(out var host);
            var body = SavePrefab("Body", "Hand");
            var ring = SavePrefab("Ring");
            SaveFlow("Open", Flow("example.child.open",
                new[] { Node("contents", "unity.prefab.open_contents") },
                inputs: new[] { Input("prefab", "unity.PrefabAssetRef", required: true) },
                bindings: new[] { Bind("prefab", "contents.prefab") },
                outputs: new[] { Output("opened", "contents.root") }));
            SaveFlow("Edit", Flow("example.child.edit",
                new[]
                {
                    Node("put", "unity.prefab.instantiate", new JObject
                    {
                        ["prefab"] = PrefabRef(ring),
                        ["parent"] = new JObject
                        {
                            ["kind"] = "gameObject",
                            ["scene"] = "prefab-contents:" + AssetDatabase.AssetPathToGUID(body),
                            ["path"] = "/Body/Hand",
                        },
                    }),
                    Node("save", "unity.prefab.save_contents"),
                },
                inputs: new[] { Input("root", "unity.GameObjectRef", required: true) },
                bindings: new[] { Bind("root", "save.root") }));
            var parent = Flow("example.prefab-edit",
                new[]
                {
                    Sub("open", "Open", new JObject { ["prefab"] = PrefabRef(body) }),
                    Sub("edit", "Edit"),
                },
                edges: new[] { Wire("open.opened", "edit.root") });

            var before = ProjectState();
            var dryRun = api.ValidateWorkflow(
                new ValidateWorkflowRequest(parent, null, DryRun: true));
            AssertOk(dryRun, "dry run");
            Assert.That(ProjectState(), Is.EqualTo(before));
            Assert.AreEqual(0, HandOf(body).childCount);

            var status = Run(api, host, new ExecuteWorkflowRequest(
                parent, null, null, (string?)((JObject)dryRun.Data!)["planHash"]));

            Assert.That(StepsOf(status), Is.EqualTo(new[]
            {
                "start succeeded", "open/contents succeeded",
                "edit/put succeeded", "edit/save succeeded",
            }));
            Assert.AreEqual("Ring", HandOf(body).GetChild(0).name);
        }

        private static Transform HandOf(string prefab) =>
            AssetDatabase.LoadAssetAtPath<GameObject>(prefab).transform.Find("Hand");

        private static JObject PrefabRef(string path) =>
            new JObject { ["kind"] = "prefabAsset", ["path"] = path };

        private string SavePrefab(string name, string? nested = null)
        {
            var path = _baseFolder + "/" + name + ".prefab";
            var root = new GameObject(name);
            if (nested is not null)
            {
                new GameObject(nested).transform.SetParent(root.transform);
            }
            PrefabUtility.SaveAsPrefabAsset(root, path);
            UnityEngine.Object.DestroyImmediate(root);
            return path;
        }

        // ── a child that changes ─────────────────────────────────────────────

        [Test]
        public void EditedChild_InvalidatesTheEarlierPlan_AndRunsOnceValidatedAgain()
        {
            var api = BuildService(out var host);
            SaveFlow("Make", MakeFlow("First"));
            SaveFlow("Parent", Flow("example.parent", new[] { Sub("sub", "Make") }));
            var parent = FlowPath("Parent");
            var first = PlanHash(api, null, parent);

            SaveFlow("Make", MakeFlow("Second"));
            var before = ProjectState();
            var stale = api.ExecuteWorkflow(new ExecuteWorkflowRequest(null, parent, null, first));
            Assert.IsFalse(stale.Ok);
            Assert.That(stale.Errors.Select(d => d.Code), Is.EqualTo(new[] { "OW-RUN-003" }));
            Assert.That(ProjectState(), Is.EqualTo(before));

            var second = PlanHash(api, null, parent);
            Assert.AreNotEqual(first, second);
            var moved = MakeFlow("Second");
            moved["layout"] = new JObject
            {
                ["nodes"] = new JObject { ["create"] = new JObject { ["x"] = 400, ["y"] = 80 } },
                ["notes"] = new JArray(),
            };
            SaveFlow("Make", moved);
            Assert.AreEqual(second, PlanHash(api, null, parent), "a layout change is not a change");
            Run(api, host, new ExecuteWorkflowRequest(null, parent, null, second));
            Assert.That(SceneObjects(), Is.EqualTo(new[] { "Second" }));

            SaveFlow("Make", MakeFlow("Third"));
            Run(api, host, new ExecuteWorkflowRequest(null, parent, null));
            Assert.That(SceneObjects(), Is.EquivalentTo(new[] { "Second", "Third" }));
        }

        // ── plans that are refused ───────────────────────────────────────────

        // A fault is one change to a parent and a child that run without it. The
        // parent has two steps of its own ahead of the child, so a refusal that
        // came too late would leave a folder and an object behind.
        [TestCase("missing child", "OW-VAL-016 sub.workflowPath")]
        [TestCase("unreadable child", "OW-VAL-016 sub.workflowPath")]
        [TestCase("nested child", "OW-VAL-017 sub.workflowPath")]
        [TestCase("parent as its own child", "OW-VAL-017 sub.workflowPath")]
        [TestCase("parent as the child of its child", "OW-VAL-017 sub.workflowPath")]
        [TestCase("ConstantOnly port bound in the child", "OW-OP-006 sub.workflowPath")]
        [TestCase("wrong type", "OW-TYPE-002 sub.target")]
        [TestCase("wrong type of a bound input", "OW-TYPE-002 sub.target")]
        [TestCase("wrong constant", "OW-TYPE-003 sub.target")]
        [TestCase("missing value", "OW-VAL-005 sub.target")]
        [TestCase("unknown port", "OW-OP-005 sub.size")]
        [TestCase("unknown port at the end of an edge", "OW-OP-005 sub.size")]
        [TestCase("unknown port at the start of an edge", "OW-OP-005 sub.size")]
        [TestCase("unknown port of a binding", "OW-OP-005 sub.size")]
        [TestCase("unknown port of an output", "OW-OP-005 sub.size")]
        public void InvalidPlan_ChangesNothing_AndRunsOnceFixed(string fault, string reason)
        {
            var api = BuildService(out var host);
            var folder = _baseFolder + "/Filled";
            JObject Parent() => Flow("example.parent",
                new[]
                {
                    Node("folder", "unity.asset.create_folder", new JObject { ["path"] = folder }),
                    Node("make", "unity.gameobject.create"),
                    Sub("sub", "Place"),
                },
                inputs: new[] { Input("name", "core.String", defaultValue: "Own") },
                bindings: new[] { Bind("name", "make.name") },
                edges: new[] { Wire("make.gameObject", "sub.target") });

            var parent = Parent();
            var child = PlaceFlow();
            var given = (JObject)parent["nodes"]!.Last!["parameters"]!;
            var edges = (JArray)parent["dataEdges"]!;
            var bindings = (JArray)parent["inputBindings"]!;
            switch (fault)
            {
                case "missing child":
                case "unreadable child":
                    // Both files are fine; the child's is kept away below.
                    break;
                case "nested child":
                    Append(child, Sub("again", "Make"));
                    break;
                case "parent as its own child":
                    given["workflowPath"] = FlowPath("Parent");
                    break;
                case "parent as the child of its child":
                    Append(child, Sub("again", "Parent"));
                    break;
                case "ConstantOnly port bound in the child":
                    // The parent gives a constant, so linking alone would turn the
                    // binding into a constant the port accepts.
                    given["package"] = "com.unity.editorcoroutines@1.0.0";
                    ((JArray)child["inputs"]!).Add(Input("package", "core.String", required: true));
                    ((JArray)child["inputBindings"]!).Add(Bind("package", "add.id"));
                    Append(child, Node("add", "unity.package.add"));
                    break;
                case "wrong type":
                    edges[0] = Wire("folder.path", "sub.target");
                    break;
                case "wrong type of a bound input":
                    edges.Clear();
                    bindings.Add(Bind("name", "sub.target"));
                    break;
                case "wrong constant":
                    edges.Clear();
                    given["target"] = "Own";
                    break;
                case "missing value":
                    edges.Clear();
                    break;
                case "unknown port":
                    given["size"] = 3;
                    break;
                case "unknown port at the end of an edge":
                    edges.Add(Wire("make.gameObject", "sub.size"));
                    break;
                case "unknown port at the start of an edge":
                    Append(parent, Sub("last", "Place"));
                    edges.Add(Wire("sub.size", "last.target"));
                    break;
                case "unknown port of a binding":
                    bindings.Add(Bind("name", "sub.size"));
                    break;
                case "unknown port of an output":
                    ((JArray)parent["outputs"]!).Add(Output("result", "sub.size"));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
            }
            SaveFlow("Make", MakeFlow());
            SaveFlow("Parent", parent);
            if (fault != "missing child")
            {
                SaveFlow("Place", child);
            }

            var locked = fault == "unreadable child" ? Full(FlowPath("Place")) : null;
            AssertRefused(api, parent, reason, lockedFile: locked);
            AssertRefused(api, null, reason, lockedFile: locked, path: FlowPath("Parent"));

            SaveFlow("Parent", Parent());
            SaveFlow("Place", PlaceFlow());
            Run(api, host, new ExecuteWorkflowRequest(null, FlowPath("Parent"), null));
            Assert.IsTrue(AssetDatabase.IsValidFolder(folder));
            Assert.AreEqual(new Vector3(1, 2, 3), GameObject.Find("Own").transform.position);
        }

        // Adds a node behind the last one.
        private static void Append(JObject flow, JObject node)
        {
            var nodes = (JArray)flow["nodes"]!;
            ((JArray)flow["controlEdges"]!).Add(
                Edge((string)nodes.Last!["id"]!, (string)node["id"]!));
            nodes.Add(node);
        }

        // ── workflow inputs ──────────────────────────────────────────────────

        // Parent and child both name their input "name". An omitted parent input
        // reaches the child step as the parent's default, and an input the parent
        // leaves alone keeps the child's.
        [Test]
        public void OmittedInput_UsesTheParentDefaultInsideTheChild()
        {
            var api = BuildService(out var host);
            SaveFlow("Make", MakeFlow());
            var parent = Flow("example.parent",
                new[] { Sub("bound", "Make"), Sub("alone", "Make") },
                inputs: new[] { Input("name", "core.String", defaultValue: "ParentDefault") },
                bindings: new[] { Bind("name", "bound.name") });

            Run(api, host, new ExecuteWorkflowRequest(parent, null, null, PlanHash(api, parent)));
            Assert.That(SceneObjects(), Is.EquivalentTo(new[] { "ParentDefault", Made }));

            Run(api, host, new ExecuteWorkflowRequest(
                parent, null, new JObject { ["name"] = "Given" }));
            Assert.That(
                SceneObjects(),
                Is.EquivalentTo(new[] { "ParentDefault", Made, "Given", Made }));
        }

        [TestCase(true, "OW-VAL-008 $.inputs[0]")]
        [TestCase(false, "OW-VAL-005 sub.name")]
        public void MissingRequiredInput_IsRefusedBeforeTheFirstStep(
            bool requiredByTheParent, string reason)
        {
            var api = BuildService(out var host);
            SaveFlow("Make", MakeFlow(defaultName: null, nameRequired: true));
            var parent = Flow("example.parent",
                new[]
                {
                    Node("make", "unity.gameobject.create", new JObject { ["name"] = "Own" }),
                    Sub("sub", "Make"),
                },
                inputs: new[] { Input("who", "core.String", requiredByTheParent) },
                bindings: new[] { Bind("who", "sub.name") });

            AssertRefused(api, parent, reason, validWithUnknownInputs: true);

            Run(api, host, new ExecuteWorkflowRequest(
                parent, null, new JObject { ["who"] = "Given" }));
            Assert.That(SceneObjects(), Is.EquivalentTo(new[] { "Own", "Given" }));
        }

        // ── permissions and failures of a leaf step ──────────────────────────

        [TestCase("allow")]
        [TestCase("ask")]
        [TestCase("deny")]
        public void LeafStep_IsAllowedAskedOrDeniedLikeAStepOfTheParent(string level)
        {
            var api = BuildService(out var host);
            _fixtures.Last().LoadSettings = () => OpWeaveSettingsLoader.Parse(
                "{\"version\":2,\"policy\":{\"agent\":{\"asset.create\":\"" + level + "\"}}}");
            var folder = _baseFolder + "/Filled";
            JObject Fill(string name) => Flow("example.child.fill", new[]
            {
                Node("make", "unity.gameobject.create", new JObject { ["name"] = name }),
                Node("folder", "unity.asset.create_folder", new JObject { ["path"] = folder }),
            });
            SaveFlow("Fill", Fill("Accepted"));
            var parent = Flow("example.parent", new[] { Sub("sub", "Fill") });
            if (level == "deny")
            {
                AssertRefused(api, parent, "OW-PERM-001 sub.workflowPath");
                return;
            }

            var hash = PlanHash(api, parent);
            var executed = api.ExecuteWorkflow(
                new ExecuteWorkflowRequest(parent, null, null, hash));
            AssertOk(executed, "execute_workflow");
            var runId = (string)((JObject)executed.Data!)["runId"]!;
            if (level == "ask")
            {
                // An edit made while the approval waits is not what was approved.
                SaveFlow("Fill", Fill("Edited"));
                var before = ProjectState(withRunStore: false);
                host.Tick();
                host.Tick();
                var waiting = Status(api, runId);
                Assert.AreEqual("awaiting_approval", (string?)waiting["state"]);
                Assert.That(
                    waiting["approvals"]!.Select(item => item["nodeId"] + " " + item["effect"]),
                    Is.EqualTo(new[] { "sub/folder asset.create" }));
                Assert.That(ProjectState(withRunStore: false), Is.EqualTo(before));
                var approved = host.Approvals.Approve(runId, hash);
                Assert.IsTrue(approved.Ok, Describe(approved.Diagnostics));
            }

            var status = Finish(api, host, runId);
            Assert.That(StepsOf(status), Is.EqualTo(new[]
            {
                "start succeeded", "sub/make succeeded", "sub/folder succeeded",
            }));
            Assert.That(SceneObjects(), Is.EqualTo(new[] { "Accepted" }));
            Assert.IsTrue(AssetDatabase.IsValidFolder(folder));
        }

        [Test]
        public void FailingLeafStep_IsNamedInTheHistoryOfTheParent()
        {
            var api = BuildService(out var host);
            SaveFlow("Look", Flow("example.child.look",
                new[] { Node("find", "unity.gameobject.find") },
                inputs: new[] { Input("name", "core.String", required: true) },
                bindings: new[] { Bind("name", "find.name") },
                outputs: new[] { Output("found", "find.gameObject") }));
            SaveFlow("Place", PlaceFlow());

            var status = Run(api, host, new ExecuteWorkflowRequest(
                Flow("example.parent",
                    new[]
                    {
                        Node("make", "unity.gameobject.create", new JObject { ["name"] = "Own" }),
                        Sub("look", "Look", new JObject { ["name"] = "Nobody" }),
                        Sub("place", "Place"),
                    },
                    edges: new[] { Wire("look.found", "place.target") }),
                null, null), finalState: "failed");

            Assert.That(
                StepsOf(status).Take(3), Is.EqualTo(new[]
                {
                    "start succeeded", "make succeeded", "look/find failed",
                }));
            var failed = status["steps"]![2]!;
            Assert.AreEqual("OW-UNITY-001", (string?)failed["error"]!["code"]);
            Assert.IsNotEmpty((string?)failed["error"]!["message"]);
            Assert.AreEqual("place/move", (string?)status["steps"]![3]!["node"]);
            Assert.AreEqual(0, (int)status["steps"]![3]!["attempt"]!);
            Assert.That(
                ChangesOf(api, (string)status["runId"]!).Select(
                    change => (string?)change["nodeId"]).Distinct(),
                Is.EqualTo(new[] { "make" }));
        }

        // Only the step that waits is a test Operation. The steps around it make
        // real objects, so one that ran twice or too late would leave one more.
        [Test]
        public void CancelledLeafStep_EndsTheRunOfTheParent()
        {
            var api = BuildService(out var host);
            var hold = new AgentCancelWorkflowTests.CancelCountingWaitable("test.child.hold");
            var fixture = _fixtures.Last();
            fixture.Register(hold, 'a');
            fixture.SnapshotOverride = fixture.SnapshotOverride! with
            {
                Operations =
                    fixture.SnapshotOverride.Operations.Concat(fixture.Operations).ToList(),
            };
            static JObject Create(string id, string name) =>
                Node(id, "unity.gameobject.create", new JObject { ["name"] = name });
            SaveFlow("Hold", Flow("example.child.hold",
                new[] { Create("make", "Inside"), Node("hold", "test.child.hold") }));

            var executed = api.ExecuteWorkflow(new ExecuteWorkflowRequest(
                Flow("example.parent",
                    new[]
                    {
                        Create("before", "Before"), Sub("sub", "Hold"), Create("after", "After"),
                    }),
                null, null));
            AssertOk(executed, "execute_workflow");
            var runId = (string)((JObject)executed.Data!)["runId"]!;
            host.Tick();
            Assert.AreEqual("sub/hold", (string?)Status(api, runId)["currentStep"]);

            AssertOk(api.CancelWorkflow(new CancelWorkflowRequest(runId)), "cancel_workflow");
            Finish(api, host, runId, finalState: "cancelled");
            host.Tick();

            Assert.That(StepsOf(Status(api, runId)), Is.EqualTo(new[]
            {
                "start succeeded", "before succeeded",
                "sub/make succeeded", "sub/hold cancelled", "after skipped",
            }));
            Assert.AreEqual(1, hold.CancelCalls);
            Assert.That(SceneObjects(), Is.EquivalentTo(new[] { "Before", "Inside" }));
            Assert.That(
                ChangesOf(api, runId).Select(change => (string?)change["nodeId"]),
                Is.EqualTo(new[] { "before", "sub/make" }));
        }
    }
}
