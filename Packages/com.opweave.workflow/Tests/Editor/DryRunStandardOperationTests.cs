#nullable enable

// [Edit] SPEC §D8 over the real standard Operations: a Dry Run drives the
// Preflights a Run would drive, so a workflow the Run completes must pass its
// Dry Run too. The Dry Run executes no step, so the state an earlier step
// would leave behind — the open prefab contents of SPEC §G6 — is judged from
// the steps that precede it, and the paths a step may touch come from the same
// settings the static checks of this validation read (SPEC §G7 item 1, §H4).
// Every Dry Run of this suite must also leave the project, the loaded scenes
// and the preview scenes exactly as it found them.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class DryRunStandardOperationTests
    {
        private const string ProbeFolder = "Assets/OpWeaveDryRunStandardProbe";
        private const string CharacterPath = ProbeFolder + "/Character.prefab";
        private const string RingPath = ProbeFolder + "/Ring.prefab";
        private const string MaterialPath = ProbeFolder + "/M0.mat";

        private RunnerHostFixture _fixture = null!;
        private string _characterGuid = null!;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(ProbeFolder);
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(ProbeFolder));
            SavePrefab(CharacterPath, "Hips", "RightHand");
            SavePrefab(RingPath);
            AssetDatabase.CreateAsset(
                new Material(Shader.Find("Hidden/InternalErrorShader")), MaterialPath);
            _characterGuid = AssetDatabase.AssetPathToGUID(CharacterPath);

            _fixture = new RunnerHostFixture(Path.Combine(
                RunnerHostFixture.ProjectRoot, "Library", "OpWeaveDryRunTests",
                "s" + Guid.NewGuid().ToString("N")));
            foreach (var operation in StandardOperations())
            {
                _fixture.Register(operation, 'a');
            }
        }

        [TearDown]
        public void TearDown()
        {
            _fixture.Dispose();
            PrefabContentsFixture.UnloadAllOpenedContents();
            AssetDatabase.DeleteAsset(ProbeFolder);
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        // ── Opened prefab contents (SPEC §G2, §G6) ───────────────────────────

        [Test]
        public void OpenThenSaveContents_Passes()
        {
            AssertPasses(DryRun(Linear(
                new[] { Open("open"), Save("save") },
                Edge("open", "root", "save", "root"))));
        }

        [Test]
        public void LiteralParentInsideTheOpenedContents_Passes()
        {
            AssertPasses(DryRun(Linear(
                new[]
                {
                    Open("open"),
                    PutRing("put"),
                    Node("adj", "unity.transform.set", new JObject
                    {
                        ["position"] = Vector(0.1, 0, 0),
                        ["rotation"] = Vector(0, 90, 0),
                        ["scale"] = Vector(0.2, 0.2, 0.2),
                    }),
                    Save("save"),
                },
                Edge("put", "instance", "adj", "target"),
                Edge("open", "root", "save", "root"))));
        }

        // The other Ref shapes that carry the scene key: a component names it
        // through its owner, and the save step may name the contents root itself.
        [Test]
        public void LiteralComponentAndRootOfTheOpenedContents_Pass()
        {
            AssertPasses(DryRun(Linear(new[]
            {
                Open("open"),
                Node("read", "unity.property.get", new JObject
                {
                    ["target"] = new JObject
                    {
                        ["kind"] = "component",
                        ["owner"] = InContents("/Character/Hips"),
                        ["type"] = "UnityEngine.Transform",
                    },
                    ["propertyPath"] = "m_LocalPosition",
                }),
                Node("save", "unity.prefab.save_contents", new JObject
                {
                    ["root"] = InContents("/Character"),
                }),
            })));
        }

        // The Prefab a preceding step would produce has no value in a Dry Run,
        // so a later Ref into opened contents cannot be judged wrong.
        [Test]
        public void ContentsOfAPendingPrefab_AreNotRefused()
        {
            AssertPasses(DryRun(Linear(
                new[]
                {
                    Node("variant", "unity.prefab.create_variant", new JObject
                    {
                        ["base"] = PrefabRef(CharacterPath),
                        ["path"] = ProbeFolder + "/Variant.prefab",
                    }),
                    Node("open", "unity.prefab.open_contents", new JObject()),
                    PutRing("put"),
                    Save("save"),
                },
                Edge("variant", "variant", "open", "prefab"),
                Edge("open", "root", "save", "root"))));
        }

        [Test]
        public void ReopeningAfterTheSave_Passes()
        {
            AssertPasses(DryRun(Linear(
                new[]
                {
                    Open("open"), Save("save"), Open("again"), PutRing("put"), Save("save2"),
                },
                Edge("open", "root", "save", "root"),
                Edge("again", "root", "save2", "root"))));
        }

        // The Run refuses these at the same step, so the Dry Run must too.
        [Test]
        public void SecondOpenOfTheSamePrefab_IsOwUnity002()
        {
            AssertRefused(
                DryRun(Linear(
                    new[] { Open("open"), Open("again"), Save("save") },
                    Edge("open", "root", "save", "root"))),
                "again", "prefab", "OW-UNITY-002");
        }

        [Test]
        public void RefIntoContentsNoStepOpened_IsOwUnity003()
        {
            AssertRefused(
                DryRun(Linear(new[] { PutRing("put") })),
                "put", "parent", "OW-UNITY-003");
        }

        [Test]
        public void RefIntoContentsAlreadySaved_IsOwUnity003()
        {
            AssertRefused(
                DryRun(Linear(
                    new[] { Open("open"), Save("save"), PutRing("put") },
                    Edge("open", "root", "save", "root"))),
                "put", "parent", "OW-UNITY-003");
        }

        [Test]
        public void RefIntoContentsOfAnotherPrefab_IsOwUnity003()
        {
            AssertRefused(
                DryRun(Linear(
                    new[]
                    {
                        Node("open", "unity.prefab.open_contents", new JObject
                        {
                            ["prefab"] = PrefabRef(RingPath),
                        }),
                        PutRing("put"),
                        Save("save"),
                    },
                    Edge("open", "root", "save", "root"))),
                "put", "parent", "OW-UNITY-003");
        }

        // ── Steps of child workflows (SPEC §D9 item 8) ───────────────────────

        private const string OpenFlow = ProbeFolder + "/Open.opweave.json";
        private const string EditFlow = ProbeFolder + "/Edit.opweave.json";

        // One child opens the Prefab. The other one names an object inside the
        // opened contents, edits it and saves the root it is handed.
        private void SaveOpenAndEditFlows()
        {
            var open = LinearData(new[] { Open("open") });
            open.Outputs = new List<WorkflowOutput>
            {
                new WorkflowOutput("root", new PortRef("open", "root")),
            };
            SaveChild(OpenFlow, open);

            var edit = LinearData(new[] { PutRing("put"), Save("save") });
            edit.Inputs = new List<WorkflowInput>
            {
                new WorkflowInput("root", "unity.GameObjectRef", Required: true),
            };
            edit.InputBindings = new List<InputBinding>
            {
                new InputBinding("root", new PortRef("save", "root")),
            };
            SaveChild(EditFlow, edit);
        }

        [Test]
        public void PrefabOpenedInOneChild_IsEditedAndSavedInAnother()
        {
            SaveOpenAndEditFlows();

            var report = DryRun(Linear(
                new[] { Sub("first", OpenFlow), Sub("second", EditFlow) },
                Edge("first", "root", "second", "root")));

            AssertPasses(report);
            var plan = report.Plan!;
            Assert.That(
                plan.Steps.Select(step => step.NodeId + ": " + string.Join(",", step.Effects)),
                Is.EqualTo(new[]
                {
                    "start: read", "first/open: read", "second/put: scene.modify",
                    "second/save: asset.modify",
                }));
            Assert.That(
                plan.SourceMap.Select(entry => entry.StepIndex + " " + entry.SourcePath),
                Is.EqualTo(new[]
                {
                    "1 " + OpenFlow + "#open", "2 " + EditFlow + "#put", "3 " + EditFlow + "#save",
                }));
        }

        [Test]
        public void PrefabContentsNoEarlierChildOpened_AreRefusedAtTheReference()
        {
            SaveOpenAndEditFlows();

            AssertRefused(
                DryRun(Linear(new[] { Sub("edit", EditFlow) })), "edit", "root", "OW-VAL-005");
            AssertRefused(
                DryRun(Linear(
                    new[] { Sub("edit", EditFlow), Sub("open", OpenFlow) },
                    Edge("open", "root", "edit", "root"))),
                "edit", "root", "OW-VAL-007");

            var report = DryRun(Linear(
                new[] { Open("other", RingPath), Sub("edit", EditFlow) },
                Edge("other", "root", "edit", "root")));
            AssertRefused(report, "edit", "workflowPath", "OW-UNITY-003");
            StringAssert.Contains(EditFlow, report.Errors.Single().Hint);
        }

        [Test]
        public void CompileBetweenTwoChildrenThatShareOpenedContents_IsRefused()
        {
            SaveOpenAndEditFlows();

            AssertRefused(
                DryRun(Linear(
                    new[]
                    {
                        Sub("open", OpenFlow),
                        Node("compile", "unity.script.compile", new JObject()),
                        Sub("edit", EditFlow),
                    },
                    Edge("open", "root", "edit", "root"))),
                "compile", "", "OW-VAL-012");
        }

        // The settings limit what a leaf writes, never which child is read.
        [Test]
        public void AllowedPaths_ApplyToTheLeafAndNotToTheChildFile()
        {
            const string deleteFlow = ProbeFolder + "/Delete.opweave.json";
            const string createFlow = ProbeFolder + "/Create.opweave.json";
            var elsewhere = new[] { "Assets/OpWeaveElsewhere/" };
            SaveChild(deleteFlow, LinearData(new[]
            {
                Node("delete", "unity.asset.delete",
                    new JObject { ["asset"] = AssetRef(MaterialPath) }),
            }));
            SaveChild(createFlow, LinearData(new[]
            {
                Node("create", "unity.gameobject.create", new JObject { ["name"] = "Marker" }),
            }));

            AssertPasses(DryRun(Linear(new[] { Sub("sub", deleteFlow) })));
            AssertRefused(
                DryRun(Linear(new[] { Sub("sub", deleteFlow) }), elsewhere),
                "sub", "workflowPath", "OW-PERM-002");
            AssertPasses(DryRun(Linear(new[] { Sub("sub", createFlow) }), elsewhere));
        }

        // ── Allowed paths (SPEC §G7 item 1, §H4) ─────────────────────────────

        private static IEnumerable<TestCaseData> AssetSteps()
        {
            yield return new TestCaseData("unity.asset.find", "folders", new JObject
            {
                ["filter"] = "t:Material",
                ["folders"] = new JArray(ProbeFolder),
            }).SetName("{m}(asset.find)");
            yield return new TestCaseData("unity.asset.move", "asset", new JObject
            {
                ["asset"] = AssetRef(MaterialPath),
                ["destination"] = ProbeFolder + "/M0b.mat",
            }).SetName("{m}(asset.move)");
            yield return new TestCaseData("unity.asset.delete", "asset", new JObject
            {
                ["asset"] = AssetRef(MaterialPath),
            }).SetName("{m}(asset.delete)");
        }

        [TestCaseSource(nameof(AssetSteps))]
        public void AssetInsideTheAllowedPaths_Passes(
            string operation, string port, JObject parameters)
        {
            var doc = Linear(new[] { Node("step", operation, parameters) });

            // The §H4 default, and a narrower setting that still covers it.
            AssertPasses(DryRun(doc));
            AssertPasses(DryRun(doc, new[] { ProbeFolder + "/" }));
        }

        [TestCaseSource(nameof(AssetSteps))]
        public void AssetOutsideTheAllowedPaths_IsOwPerm002(
            string operation, string port, JObject parameters)
        {
            const string elsewhere = "Assets/OpWeaveElsewhere/";
            parameters = (JObject)parameters.DeepClone();
            if (parameters.ContainsKey("destination"))
            {
                // An allowed destination leaves the source as the only refusal.
                parameters["destination"] = elsewhere + "M0b.mat";
            }

            AssertRefused(
                DryRun(
                    Linear(new[] { Node("step", operation, parameters) }),
                    new[] { elsewhere }),
                "step", port, "OW-PERM-002");
        }

        // An empty setting allows nothing; it is not the missing setting that
        // selects the default.
        [Test]
        public void EmptyAllowedPaths_AllowNothing()
        {
            AssertRefused(
                DryRun(
                    Linear(new[]
                    {
                        Node("step", "unity.asset.delete", new JObject
                        {
                            ["asset"] = AssetRef(MaterialPath),
                        }),
                    }),
                    Array.Empty<string>()),
                "step", "asset", "OW-PERM-002");
        }

        // ── Every standard Operation ─────────────────────────────────────────

        // The Examples are the workflows OpWeave publishes as correct. A Dry
        // Run may still refuse one for the state of this project (a scene that
        // is not loaded), but never because the Dry Run itself lacks something a
        // Run provides: a Preflight that throws, or a path judged without the
        // configured allowed paths.
        [Test]
        public void ExamplesOfEveryStandardOperation_FindTheDryRunComplete()
        {
            var operations = StandardOperations();
            Assert.That(operations, Has.Count.EqualTo(37), "the SPEC §G standard set");
            var problems = new List<string>();
            foreach (var operation in operations)
            {
                using var project = new ExampleFixture();
                foreach (var example in operation.Descriptor.Examples)
                {
                    if (example.FixtureManifest is { } manifest)
                    {
                        project.Apply(manifest);
                    }
                    var read = WorkflowSerializer.Read(example.WorkflowJson.CanonicalText);
                    Assert.IsTrue(read.Ok, operation.Descriptor.Id + ": " + example.Title);
                    var report = DryRun(read.Value!);
                    TestContext.WriteLine(operation.Descriptor.Id + " '" + example.Title +
                        "': " + (report.Ok ? "ok" : Describe(report.Errors)));
                    problems.AddRange(report.Errors
                        .Where(d => d.Code == "OW-RUN-006" || d.Code == "OW-PERM-002")
                        .Select(d => operation.Descriptor.Id + " '" + example.Title + "': " +
                            Describe(new[] { d })));
                }
            }
            Assert.IsEmpty(problems, string.Join("\n", problems));
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static IReadOnlyList<IOperation> StandardOperations() =>
            typeof(FindAssetsOperation).Assembly.GetTypes()
                .Where(type => !type.IsAbstract &&
                    typeof(IOperation).IsAssignableFrom(type) &&
                    type.GetConstructor(Type.EmptyTypes) is not null)
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .Select(type => (IOperation)Activator.CreateInstance(type)!)
                .ToList();

        // The production compiler with the project's child workflow files; a null
        // allowedPaths selects the §H4 default. Every Dry Run of the suite passes
        // through the untouched-project check here.
        private ValidationReport DryRun(
            WorkflowDocument doc, IReadOnlyList<string>? allowedPaths = null)
        {
            var before = ProjectState();
            var report = UnityWorkflowCompiler.Create(
                    _fixture.Snapshot(),
                    new UnityTypeProbe(),
                    UnityPlanProvenance.Capture(IntegrityLevel.Weak, new[]
                    {
                        new TypeProviderCandidate(
                            CoreTypeProvider.ProviderId, new CoreTypeProvider(),
                            OperationOrigin.Standard),
                        new TypeProviderCandidate(
                            UnityTypeProvider.ProviderId, new UnityTypeProvider(),
                            OperationOrigin.Standard),
                    }),
                    allowedPaths: allowedPaths)
                .Validate(new ValidationRequest(
                    doc, null, ValidationMode.DryRun, ActorKind.Human));
            Assert.That(ProjectState(), Is.EqualTo(before),
                "a Dry Run must leave no change and no opened object behind");
            return report;
        }

        // The probe files with their bytes, the loaded scenes, and the preview
        // scenes and live objects that opened prefab contents would add.
        private static string ProjectState()
        {
            var parts = Directory
                .GetFiles(ProbeFolder, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => path + ":" + Convert.ToBase64String(File.ReadAllBytes(path)))
                .ToList();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                parts.Add($"{scene.path}|{scene.isDirty}|{scene.rootCount}");
            }
            parts.Add("previewScenes:" + EditorSceneManager.previewSceneCount);
            parts.Add("sceneObjects:" + Resources.FindObjectsOfTypeAll<GameObject>()
                .Count(go => !EditorUtility.IsPersistent(go)));
            return string.Join("\n", parts);
        }

        private static void AssertPasses(ValidationReport report) =>
            Assert.IsTrue(report.Ok, "the Dry Run was refused: " + Describe(report.Errors));

        private static void AssertRefused(
            ValidationReport report, string nodeId, string port, string code)
        {
            Assert.IsFalse(report.Ok, "the Dry Run must refuse what the Run refuses");
            Assert.That(
                report.Errors.Select(d => d.NodeId + "." + d.Port + " " + d.Code),
                Is.EqualTo(new[] { nodeId + "." + port + " " + code }),
                Describe(report.Errors));
        }

        private static string Describe(IEnumerable<Diagnostic> diagnostics) =>
            string.Join("; ", diagnostics.Select(
                d => d.Code + " " + d.NodeId + "." + d.Port + " " + d.Message));

        // core.start and the given nodes, wired one after the other.
        private static WorkflowDocument Linear(
            IReadOnlyList<NodeData> nodes, params DataEdge[] dataEdges) =>
            Create(LinearData(nodes, dataEdges));

        private static WorkflowDocumentData LinearData(
            IReadOnlyList<NodeData> nodes, params DataEdge[] dataEdges)
        {
            var all = new List<NodeData> { Node("start", "core.start", new JObject()) };
            all.AddRange(nodes);
            return new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "example.dryrun-standard",
                Nodes = all,
                ControlEdges = all.Zip(
                    all.Skip(1), (from, to) => new ControlEdge(from.Id, to.Id)).ToList(),
                DataEdges = dataEdges.ToList(),
            };
        }

        private static WorkflowDocument Create(WorkflowDocumentData data)
        {
            var created = WorkflowDocument.Create(data);
            Assert.IsTrue(created.Ok, Describe(created.Diagnostics));
            return created.Value!;
        }

        private static NodeData Node(string id, string operation, JObject parameters) =>
            new NodeData
            {
                Id = id,
                Operation = operation,
                Version = 1,
                Parameters = parameters.Properties()
                    .ToDictionary(member => member.Name, member => member.Value),
            };

        private static DataEdge Edge(string from, string output, string to, string input) =>
            new DataEdge(new PortRef(from, output), new PortRef(to, input));

        private static NodeData Sub(string id, string path) =>
            Node(id, "core.subworkflow", new JObject { ["workflowPath"] = path });

        private static void SaveChild(string path, WorkflowDocumentData data) =>
            File.WriteAllText(path, WorkflowSerializer.Write(Create(data)));

        private static NodeData Open(string id, string prefab = CharacterPath) =>
            Node(id, "unity.prefab.open_contents", new JObject
            {
                ["prefab"] = PrefabRef(prefab),
            });

        private static NodeData Save(string id) =>
            Node(id, "unity.prefab.save_contents", new JObject());

        private NodeData PutRing(string id) =>
            Node(id, "unity.prefab.instantiate", new JObject
            {
                ["prefab"] = PrefabRef(RingPath),
                ["parent"] = InContents("/Character/Hips/RightHand"),
            });

        private JObject InContents(string path) => new JObject
        {
            ["kind"] = "gameObject",
            ["scene"] = "prefab-contents:" + _characterGuid,
            ["path"] = path,
        };

        private static JObject PrefabRef(string path) =>
            new JObject { ["kind"] = "prefabAsset", ["path"] = path };

        private static JObject AssetRef(string path) =>
            new JObject { ["kind"] = "asset", ["path"] = path };

        private static JObject Vector(double x, double y, double z) =>
            new JObject { ["x"] = x, ["y"] = y, ["z"] = z };

        // One root named after the file, with the given names nested below it.
        private static void SavePrefab(string path, params string[] nested)
        {
            var root = new GameObject(Path.GetFileNameWithoutExtension(path));
            try
            {
                var parent = root.transform;
                foreach (var name in nested)
                {
                    var child = new GameObject(name).transform;
                    child.SetParent(parent, worldPositionStays: false);
                    parent = child;
                }
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, path), path);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }
    }
}
