#nullable enable

// T-W5.1-04 [Edit] tests (SPEC §H9, §0.5, §T.1): the assembly's shape
// contract — no public types, the [OnOpenAsset] hook, the read-only
// GraphView projection's diagnostics (an unrenderable edge is reported,
// never silently dropped; a v1-invalid document renders every node) —
// and the window's serialized state surviving a real domain reload.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Model;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
using UnityEngine.TestTools;

namespace OpWeave.LegacyEditor.Tests
{
    internal sealed class LegacyEditorContractTests
    {
        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        // Everything the reload test touches lives in static or computed
        // state — UTF resumes a fresh fixture instance after the domain
        // reload, so instance fields would be default (null) in phase 2
        // (the RunnerHostDomainReloadTests shape).
        private static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static string Dir =>
            Path.Combine(ProjectRoot, "Temp", "OpWeaveLegacyContractTests");

        private static readonly List<LegacyWorkflowWindow> s_windows =
            new List<LegacyWorkflowWindow>();

        [SetUp]
        public void SetUp()
        {
            if (Directory.Exists(Dir))
            {
                Directory.Delete(Dir, true);
            }
            Directory.CreateDirectory(Dir);
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            // The window lifecycle runs on detached windows — no Show —
            // so the tests run identically on a -batchmode -nographics
            // lane.
            LegacyEditorCommands.WindowPresenter = _ => { };
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var window in s_windows)
            {
                if (window != null)
                {
                    UnityEngine.Object.DestroyImmediate(window);
                }
            }
            s_windows.Clear();
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            CleanupReloadArtifacts(refresh: false);
            if (Directory.Exists(Dir))
            {
                Directory.Delete(Dir, true);
            }
        }

        // The UnityTest's setup/teardown must never yield a
        // domain-reload instruction (RecompileScripts): UTF's
        // PrepareForDomainReload records the CURRENT test enumerator's
        // program counter, so a reload emitted here would resume a
        // different test's fresh enumerator at a stale PC. The marker
        // cleanup itself is safe — its queued compile drains at the
        // test body's own RecompileScripts yield (T-W2.4-10).
        [UnitySetUp]
        public IEnumerator UnitySetUp()
        {
            CleanupReloadArtifacts(refresh: true);
            yield break;
        }

        [UnityTearDown]
        public IEnumerator UnityTearDown()
        {
            CleanupReloadArtifacts(refresh: false);
            yield break;
        }

        private static WorkflowDocument Doc(
            string id = "workflow.contract",
            List<NodeData>? nodes = null,
            List<ControlEdge>? controlEdges = null,
            List<DataEdge>? dataEdges = null,
            Dictionary<string, LayoutNodePosition>? positions = null,
            List<LayoutNote>? notes = null)
        {
            var nodeList = nodes ?? new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData { Id = "work", Operation = "test.work", Version = 1 },
            };
            return WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = id,
                Title = "Contract",
                Nodes = nodeList,
                ControlEdges =
                    controlEdges ?? new List<ControlEdge>(),
                DataEdges = dataEdges ?? new List<DataEdge>(),
                Layout = positions is not null || notes is not null
                    ? new LayoutInfo(
                        positions ??
                            new Dictionary<string, LayoutNodePosition>(),
                        notes ?? new List<LayoutNote>())
                    : null,
            }).Value!;
        }

        // ── Assembly shape (SPEC §0.5, §H9 構成 1) ───────────────────

        [Test]
        public void Assembly_ExportsNoPublicTypes()
        {
            var exported = typeof(LegacyWorkflowWindow).Assembly.GetExportedTypes();
            Assert.IsEmpty(exported,
                "OpWeave.LegacyEditor must declare no public types: " +
                string.Join(", ", (IEnumerable<Type>)exported));
        }

        [Test]
        public void Assembly_ReferencesOnlyCoreUnityAdapterDocumentServices()
        {
            var references = typeof(LegacyWorkflowWindow).Assembly
                .GetReferencedAssemblies();
            var opweave = new List<string>();
            foreach (var name in references)
            {
                if (name.Name!.StartsWith("OpWeave.", StringComparison.Ordinal) &&
                    name.Name != "OpWeave.LegacyEditor")
                {
                    opweave.Add(name.Name);
                }
            }
            opweave.Sort(StringComparer.Ordinal);
            Assert.AreEqual(
                new[]
                {
                    "OpWeave.Core", "OpWeave.DocumentServices",
                    "OpWeave.UnityAdapter",
                },
                opweave.ToArray(),
                "the assembly must reference exactly Core, UnityAdapter " +
                "and DocumentServices — never Unity.GraphToolkit");
        }

        [Test]
        public void OnOpenAssetHook_IsRegisteredForTheWorkflowExtension()
        {
            var method = typeof(LegacyEditorCommands).GetMethod(
                "OnOpenWorkflowJson",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method,
                "the Project-window open hook must exist");
            Assert.IsNotNull(
                method!.GetCustomAttribute<OnOpenAssetAttribute>(),
                "the hook must carry [OnOpenAsset]");
            var parameters = method.GetParameters();
            Assert.AreEqual(2, parameters.Length,
                "the hook keeps Unity's asset-open callback shape");
#if UNITY_6000_5_OR_NEWER
            Assert.AreEqual(typeof(EntityId), parameters[0].ParameterType,
                "6000.5 removed the int asset-open overload");
#else
            Assert.AreEqual(typeof(int), parameters[0].ParameterType,
                "6000.0 uses the int InstanceID asset-open overload");
#endif
        }

        [Test]
        public void MenuPath_IsTheSpecPath()
        {
            Assert.AreEqual(
                "Window/OpWeave/Workflow Editor",
                LegacyEditorCommands.WindowMenuPath);
            var method = typeof(LegacyEditorCommands).GetMethod(
                "OpenShellMenu", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);
            Assert.IsNotNull(method!.GetCustomAttribute<MenuItem>());
        }

        // ── Projection diagnostics (SPEC §H9 構成 2, §0.6 SG-17) ─────

        [Test]
        public void Projection_EdgeToMissingNode_IsReported_NeverDropped()
        {
            var doc = Doc(controlEdges: new List<ControlEdge>
            {
                new ControlEdge("start", "work"),
                new ControlEdge("work", "ghost"),
            });
            var view = new LegacyGraphView();
            try
            {
                var issues = view.Rebuild(doc, null);
                Assert.AreEqual(2, view.NodeElementCount,
                    "every document node is rendered");
                var joined = string.Join("\n", issues);
                StringAssert.Contains("ghost", joined,
                    "the unrenderable edge's missing node must be named");
                StringAssert.Contains("not in the document", joined);
                var edgeCount = 0;
                foreach (var element in view.graphElements)
                {
                    if (element is Edge)
                    {
                        edgeCount++;
                    }
                }
                Assert.AreEqual(1, edgeCount,
                    "the renderable edge is drawn; the broken one is reported");
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void Projection_TwoStartNodes_RenderBoth_AndReport()
        {
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "a", Operation = "core.start", Version = 1 },
                new NodeData { Id = "b", Operation = "core.start", Version = 1 },
            });
            var view = new LegacyGraphView();
            try
            {
                var issues = view.Rebuild(doc, null);
                Assert.AreEqual(2, view.NodeElementCount,
                    "both start nodes render — the projection never drops nodes");
                StringAssert.Contains("core.start", string.Join("\n", issues),
                    "the v1-invalid start count must be reported");
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void Projection_ZeroStartNodes_Rendered_AndReported()
        {
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "work", Operation = "test.work", Version = 1 },
            });
            var view = new LegacyGraphView();
            try
            {
                var issues = view.Rebuild(doc, null);
                Assert.AreEqual(1, view.NodeElementCount,
                    "a zero-start document renders unchanged");
                StringAssert.Contains("no core.start node",
                    string.Join("\n", issues));
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void Projection_UnknownOperation_RendersWithImpliedPorts()
        {
            // An operation the registry does not describe still renders:
            // its edges' ports are created on demand from the document.
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "mystery", Operation = "vendor.unknown", Version = 9 },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "mystery", "next"),
                },
                dataEdges: new List<DataEdge>
                {
                    new DataEdge(
                        new PortRef("mystery", "result"),
                        new PortRef("start", "in")),
                });
            var view = new LegacyGraphView();
            var issues = view.Rebuild(doc, null);
            Assert.AreEqual(2, view.NodeElementCount);
            Assert.IsEmpty(issues,
                "a resolvable document projects with no diagnostics: " +
                string.Join("; ", issues));
        }

        // ── Domain reload (SPEC §H9 仕様 9) ─────────────────────────
        //
        // The window's lane state is its SerializeField record; across a
        // script reload the fields must carry the bound path, the current
        // document's write and the sync baseline verbatim — never "" — so
        // the restored window reopens the same lane and its unsaved flag.
        // The two-phase [UnityTest] pattern of RunnerHostDomainReloadTests
        // (marker compile + RecompileScripts + SessionState probe nonce +
        // domain sentinel + stale-resume re-drive): UTF resumes a fresh
        // enumerator at the captured PC, so phase-2 reads back only what
        // crossed the reload through Unity serialization, and every value
        // it touches lives in static or computed state.

        private const string MarkerFolder =
            "Assets/Editor/OpWeaveLegacyReloadProbe";
        private const string MarkerSource =
            "#nullable enable\n" +
            "namespace OpWeaveLegacyReloadProbe\n{\n" +
            "    internal static class ReloadMarker\n" +
            "    {\n" +
            "        public const int Value = 1;\n" +
            "    }\n" +
            "}\n";

        // SPEC §D9 item 13 across the reload: a parent that uses one port its
        // saved child has and one it does not.
        private const string ChildSource =
            @"{'schemaVersion':'1.0','id':'workflow.contract-child',
            'inputs':[{'id':'folder','type':'unity.AssetPath','required':true}],
            'outputs':[{'id':'made','from':{'node':'step','port':'path'}}],
            'nodes':[{'id':'start','operation':'core.start','version':1},
                {'id':'step','operation':'unity.asset.create_folder','version':1}],
            'controlEdges':[{'from':'start','to':'step'}],
            'inputBindings':[{'fromInput':'folder','to':{'node':'step','port':'path'}}]}";
        private const string ParentSource =
            @"{'schemaVersion':'1.0','id':'workflow.contract-second',
            'outputs':[{'id':'made','from':{'node':'sub','port':'made'}}],
            'nodes':[{'id':'start','operation':'core.start','version':1},
                {'id':'sub','operation':'core.subworkflow','version':1,'parameters':{
                    'workflowPath':'" + MarkerFolder + @"/Child.opweave.json','gone':1}}],
            'controlEdges':[{'from':'start','to':'sub'}]}";

        private static string ParentText => WorkflowSerializer.Write(
            WorkflowSerializer.Read(JObject.Parse(ParentSource).ToString()).Value!);

        // What the reloaded window shows on the subworkflow node.
        private const string ParentPorts =
            "in workflowPath unity.AssetPath, required; " +
            "in folder unity.AssetPath, required; in gone not in child; " +
            "out made unity.AssetPath";

        private static string ProbeFile =>
            Path.Combine(
                ProjectRoot, "Library", "OpWeaveLegacyReloadProbe", "probe.txt");

        private static string MarkerDisk =>
            Path.Combine(
                ProjectRoot, MarkerFolder.Replace('/', Path.DirectorySeparatorChar));

        // A per-Editor-session token phase-1 stores in SessionState and
        // writes as the probe file's last line; phase-2 reads both to
        // prove the file belongs to this session's phase-1 — a stale
        // resume that skipped phase-1, a deleted probe and cross-session
        // residue each fail closed, never silently (the
        // RunnerHostDomainReloadTests self-heal).
        private const string ProbeSessionKey = "OpWeave.W5104.ProbeToken";

        // Bound on phase-1 re-drive legs after a stale resume is
        // detected; the this-session probe check is what ends the loop.
        private const int MaxReDriveLegs = 3;

        private static object? s_domainSentinel;
        private static void ArmDomainSentinel() => s_domainSentinel = new object();
        private static bool DomainSentinelAlive => s_domainSentinel is not null;

        private static string ArmProbeNonce()
        {
            var nonce = Guid.NewGuid().ToString("N");
            SessionState.SetString(ProbeSessionKey, nonce);
            return nonce;
        }

        // The probe proves phase-1 ran in THIS Editor session: the file
        // must exist AND its last line must equal the nonce phase-1
        // stored in SessionState.
        private static bool ProbeWrittenThisSession()
        {
            if (!File.Exists(ProbeFile))
            {
                return false;
            }
            var expected = SessionState.GetString(ProbeSessionKey, "");
            if (expected.Length == 0)
            {
                return false;
            }
            var lines = File.ReadAllLines(ProbeFile);
            return lines.Length > 0 &&
                lines[lines.Length - 1] == expected;
        }

        [Serializable]
        private sealed class PhaseResult
        {
            public bool Ok;
            public string Failure = string.Empty;
            public static PhaseResult Pass() => new PhaseResult { Ok = true };
            public static PhaseResult Fail(string message) =>
                new PhaseResult { Failure = message };
        }

        // Deleting the marker must not Refresh inside a teardown — the
        // queued compile's domain reload would drain into the NEXT test's
        // captured enumerator. The compile drains only at the test body's
        // own RecompileScripts yield (the T-W2.4-10 hazard the
        // RunnerHostDomainReloadTests comments document).
        private static void CleanupReloadArtifacts(bool refresh)
        {
            if (Directory.Exists(MarkerDisk))
            {
                Directory.Delete(MarkerDisk, true);
            }
            var meta = MarkerDisk.TrimEnd(Path.DirectorySeparatorChar) + ".meta";
            if (File.Exists(meta))
            {
                File.Delete(meta);
            }
            var probe = Path.GetDirectoryName(ProbeFile);
            if (probe is not null && Directory.Exists(probe))
            {
                Directory.Delete(probe, true);
            }
            if (refresh)
            {
                AssetDatabase.Refresh();
            }
        }

        // Phase 1 (pre-reload): write the document, open its window,
        // apply the unsaved edit the reload must carry, and persist the
        // bound path + baseline revision + document id + session nonce
        // as the probe — then queue the real reload through the marker
        // compile and arm the sentinel.
        private static PhaseResult RunPhaseBeforeReload(bool shown = false)
        {
            try
            {
                // A re-drive leg runs in a fresh domain — the seam SetUp
                // installed is gone, so phase-1 reinstalls it to keep the
                // window detached headless.
                LegacyEditorCommands.WindowPresenter = shown ? null : _ => { };
                var stored = LegacyEditorCommands.ToStoredPath(
                    Path.Combine(Dir, "reload.opweave.json"));
                var full = LegacyEditorCommands.FullPathOf(stored);
                File.WriteAllBytes(full, s_utf8.GetBytes(
                    WorkflowSerializer.Write(Doc())));
                var window = LegacyEditorCommands.OpenForPath(stored, null);
                if (window is null)
                {
                    return PhaseResult.Fail("the document window did not open");
                }
                if (!s_windows.Contains(window))
                {
                    s_windows.Add(window);
                }
                // The unsaved admitted edit the reload must carry. It is a
                // real ApplyEdit-funnel edit (not RebuildFromDocument's sync
                // replacement) so phase 1 also has one in-memory Undo entry
                // whose safe loss phase 2 can prove.
                var edit = window.UpsertInputEdit(
                    null, new WorkflowInput("reloadInput", "core.String", true));
                if (!edit.Applied)
                {
                    return PhaseResult.Fail("the pre-reload input edit did not apply");
                }
                if (window.UndoHistoryCount != 1)
                {
                    return PhaseResult.Fail("the pre-reload edit was not undoable in memory");
                }
                if (!window.hasUnsavedChanges)
                {
                    return PhaseResult.Fail("the edit was not marked unsaved");
                }
                var baselineHash = window.BaselineBytesHash;
                if (baselineHash.Length == 0)
                {
                    return PhaseResult.Fail("no baseline revision was recorded");
                }
                // A second independently bound document crosses the same
                // reload unchanged. P07 requires per-window restoration, not
                // one global document record shared by the first window.
                var secondStored = LegacyEditorCommands.ToStoredPath(
                    Path.Combine(Dir, "reload-second.opweave.json"));
                File.WriteAllText(
                    LegacyEditorCommands.FullPathOf(secondStored), ParentText);
                var second = LegacyEditorCommands.OpenForPath(secondStored, null);
                if (second is null || second.BaselineBytesHash.Length == 0)
                {
                    return PhaseResult.Fail("the second document window did not open");
                }
                if (!s_windows.Contains(second))
                {
                    s_windows.Add(second);
                }
                if (shown)
                {
                    // The focus would refresh the second window too.
                    window.Focus();
                }
                Directory.CreateDirectory(Path.GetDirectoryName(ProbeFile)!);
                File.WriteAllText(ProbeFile,
                    stored + "\n" + baselineHash + "\n" +
                    window.Document!.Id + "\n" +
                    secondStored + "\n" + second.BaselineBytesHash + "\n" +
                    second.Document!.Id + "\n" + ArmProbeNonce() + "\n");
                Directory.CreateDirectory(MarkerDisk);
                File.WriteAllText(
                    Path.Combine(MarkerDisk, "ReloadMarker.cs"), MarkerSource);
                File.WriteAllText(
                    Path.Combine(MarkerDisk, "Child.opweave.json"),
                    JObject.Parse(ChildSource).ToString());
                AssetDatabase.Refresh();
                ArmDomainSentinel();
                return PhaseResult.Pass();
            }
            catch (Exception e)
            {
                return PhaseResult.Fail(
                    "phase-1 threw " + e.GetType().Name + ": " + e.Message);
            }
        }

        // Phase 2 (post-reload): the probe file carries the pre-reload
        // identity; the window must be the restored instance holding the
        // same serialized record — not an empty rebind.
        private static PhaseResult RunPhaseAfterReload()
        {
            try
            {
                var expectedToken = SessionState.GetString(ProbeSessionKey, "");
                if (!File.Exists(ProbeFile))
                {
                    return PhaseResult.Fail(
                        "phase-1 never wrote " + ProbeFile +
                        " in this Editor session");
                }
                var lines = File.ReadAllLines(ProbeFile);
                var boundPath = lines[0];
                var baseline = lines[1];
                var documentId = lines[2];
                if (expectedToken.Length == 0 || lines.Length < 7 ||
                    lines[lines.Length - 1] != expectedToken)
                {
                    return PhaseResult.Fail(
                        "the persisted window identity is stale — a " +
                        "previous Editor session or an abandoned leg wrote " +
                        ProbeFile + "; refusing to trust it");
                }
                var secondPath = lines[3];
                var secondBaseline = lines[4];
                var secondDocumentId = lines[5];
                LegacyWorkflowWindow? restored = null;
                foreach (var candidate in
                    Resources.FindObjectsOfTypeAll<LegacyWorkflowWindow>())
                {
                    if (candidate.BoundPath == boundPath)
                    {
                        restored = candidate;
                        break;
                    }
                }
                if (restored is null)
                {
                    return PhaseResult.Fail(
                        "the serialized window must survive the domain reload");
                }
                if (restored.Document is null)
                {
                    return PhaseResult.Fail(
                        "the serialized document must reparse after the reload");
                }
                if (restored.Document.Id != documentId)
                {
                    return PhaseResult.Fail(
                        "the restored window carries a different document");
                }
                if (!restored.Document.Inputs.Any(input => input.Id == "reloadInput"))
                {
                    return PhaseResult.Fail(
                        "the unsaved edit must cross the reload");
                }
                if (restored.UndoHistoryCount != 0 || restored.RedoHistoryCount != 0 ||
                    restored.CanUndoDocumentEdit || restored.CanRedoDocumentEdit)
                {
                    return PhaseResult.Fail(
                        "the in-memory Undo/Redo history must be empty after the reload");
                }
                if (restored.UndoDocumentEdit() || restored.RedoDocumentEdit())
                {
                    return PhaseResult.Fail(
                        "an empty post-reload history manufactured an undo or redo transition");
                }
                if (!restored.Document.Inputs.Any(input => input.Id == "reloadInput"))
                {
                    return PhaseResult.Fail(
                        "empty post-reload Undo/Redo corrupted the preserved current document");
                }
                // History may legitimately restart empty after the reload;
                // prove the next admitted edit starts exactly that fresh
                // lineage without crossing back into pre-reload state.
                var postReload = restored.UpsertInputEdit(
                    null, new WorkflowInput("postReloadInput", "core.Int", false));
                if (!postReload.Applied)
                {
                    return PhaseResult.Fail("the post-reload edit did not apply");
                }
                if (restored.UndoHistoryCount != 1 || !restored.UndoDocumentEdit() ||
                    restored.Document!.Inputs.Any(input => input.Id == "postReloadInput") ||
                    !restored.Document.Inputs.Any(input => input.Id == "reloadInput"))
                {
                    return PhaseResult.Fail(
                        "the post-reload Undo did not restore the preserved current document");
                }
                if (!restored.RedoDocumentEdit() ||
                    !restored.Document!.Inputs.Any(input => input.Id == "postReloadInput") ||
                    !restored.Document.Inputs.Any(input => input.Id == "reloadInput"))
                {
                    return PhaseResult.Fail(
                        "the post-reload Redo did not reapply only the fresh lineage");
                }
                if (restored.BaselineBytesHash != baseline)
                {
                    return PhaseResult.Fail(
                        "the sync baseline revision must cross the reload");
                }
                if (!restored.hasUnsavedChanges)
                {
                    return PhaseResult.Fail(
                        "the unsaved flag must cross the reload");
                }
                LegacyWorkflowWindow? secondRestored = null;
                foreach (var candidate in
                    Resources.FindObjectsOfTypeAll<LegacyWorkflowWindow>())
                {
                    if (candidate.BoundPath == secondPath)
                    {
                        secondRestored = candidate;
                        break;
                    }
                }
                if (secondRestored?.Document is null)
                {
                    return PhaseResult.Fail(
                        "the second serialized window/document must survive the reload");
                }
                if (secondRestored.Document.Id != secondDocumentId ||
                    secondRestored.BaselineBytesHash != secondBaseline)
                {
                    return PhaseResult.Fail(
                        "the second window restored the wrong document or baseline");
                }
                if (secondRestored.hasUnsavedChanges)
                {
                    return PhaseResult.Fail(
                        "the first window's unsaved edit leaked into the second window");
                }
                secondRestored.BuildView();
                var ports = string.Join("; ", LegacyChildPortsTests.Shown(secondRestored));
                if (ports != ParentPorts ||
                    WorkflowSerializer.Write(secondRestored.Document) != ParentText)
                {
                    return PhaseResult.Fail(
                        "the second window lost child ports or what uses them: " + ports);
                }
                if (!s_windows.Contains(restored))
                {
                    s_windows.Add(restored);
                }
                if (!s_windows.Contains(secondRestored))
                {
                    s_windows.Add(secondRestored);
                }
                return PhaseResult.Pass();
            }
            catch (Exception e)
            {
                return PhaseResult.Fail(
                    "phase-2 threw " + e.GetType().Name + ": " + e.Message);
            }
        }

        [UnityTest]
        [Timeout(180000)]
        public IEnumerator SerializedWindowState_SurvivesDomainReload()
        {
            var phase1 = RunPhaseBeforeReload();
            Assert.That(phase1.Ok, Is.True,
                "pre-reload phase failed: " + phase1.Failure);

            // The stale-resume self-heal (the RunnerHostDomainReloadTests
            // pattern): a predecessor's captured UTF resume PC lands this
            // fresh enumerator at a post-yield state inside this loop —
            // with every local reset to default. Each leg drains, then
            // must pass the this-session probe check; a probe phase-1
            // never wrote re-drives a real phase-1 + compile + reload
            // instead of skipping silently into phase-2.
            for (var leg = 0; leg <= MaxReDriveLegs; leg++)
            {
                yield return new RecompileScripts();
                var guard = 0;
                while (DomainSentinelAlive && guard++ < 10000)
                {
                    yield return null;
                }
                Assert.IsFalse(DomainSentinelAlive,
                    "the marker compile did not produce a domain reload");
                if (ProbeWrittenThisSession() || leg == MaxReDriveLegs)
                {
                    break;
                }
                // A marker file an abandoned leg left behind carries
                // identical bytes — clearing the probe assets guarantees
                // the re-write queues a real compile.
                CleanupReloadArtifacts(refresh: true);
                var redrive = RunPhaseBeforeReload();
                Assert.That(redrive.Ok, Is.True,
                    "re-driven pre-reload phase failed: " + redrive.Failure);
            }

            for (var frame = 0;
                LegacyJsonSync.RegistrySnapshot is null && frame < 10000; frame++)
            {
                yield return null;
            }
            var phase2 = RunPhaseAfterReload();
            Assert.That(phase2.Ok, Is.True,
                "post-reload phase failed: " + phase2.Failure);
            CleanupReloadArtifacts(refresh: false);
        }

        // An open window is drawn again before the Registry exists, and has to
        // show the types of the ports once it does. Nothing here asks it to. It
        // needs a graphics device: without one it is Ignored, which is not a pass
        // (SPEC §H9).
        [UnityTest]
        [Timeout(180000)]
        public IEnumerator RealWindow_ShowsTheTypedPortsAgain_AfterADomainReload()
        {
            LegacyChildPortsTests.RequireGraphicsDevice();
            for (var leg = 0; leg <= MaxReDriveLegs; leg++)
            {
                if (!ProbeWrittenThisSession())
                {
                    CleanupReloadArtifacts(refresh: true);
                    var before = RunPhaseBeforeReload(shown: true);
                    Assert.IsTrue(before.Ok, before.Failure);
                }
                yield return new RecompileScripts();
                var guard = 0;
                while (DomainSentinelAlive && guard++ < 10000)
                {
                    yield return null;
                }
                Assert.IsFalse(DomainSentinelAlive,
                    "the marker compile did not produce a domain reload");
                if (ProbeWrittenThisSession())
                {
                    break;
                }
            }

            for (var after = WaitForTheParentsPorts(); after.MoveNext();)
            {
                yield return after.Current;
            }
            CleanupReloadArtifacts(refresh: false);
        }

        // Apart from the test: the runner resumes that one without the objects its
        // lambdas would share.
        private static IEnumerator WaitForTheParentsPorts()
        {
            var path = File.ReadAllLines(ProbeFile)[3];
            var windows = Resources.FindObjectsOfTypeAll<LegacyWorkflowWindow>();
            var parent = windows.Single(window => window.BoundPath == path);
            string Ports() => parent.View?.ElementFor("sub") is null
                ? "no node"
                : string.Join("; ", LegacyChildPortsTests.Shown(parent));
            var deadline = EditorApplication.timeSinceStartup + 60;
            while (Ports() != ParentPorts && EditorApplication.timeSinceStartup < deadline)
            {
                yield return null;
            }
            var ports = Ports();
            var text = WorkflowSerializer.Write(parent.Document!);
            foreach (var window in windows)
            {
                window.DiscardChanges();
                window.Close();
            }
            Assert.AreEqual(ParentPorts, ports);
            Assert.AreEqual(ParentText, text);
        }
    }
}
