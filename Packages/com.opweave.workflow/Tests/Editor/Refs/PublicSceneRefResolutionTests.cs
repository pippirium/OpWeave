#nullable enable

// T-W2.3-08 [Edit] tests (local:T-W2.3-08:public-scene-ref-resolution):
// the SPEC §G2 / 2026-11-27 OD-04 public SceneRef resolution contract —
// an independent fixture assembly with no friend access resolves a
// loaded Scene through IRefResolver.ResolveScene by guid and by path,
// an unloaded scene is OW-UNITY-003, contradictory keys OW-UNITY-002,
// unresolvable keys OW-UNITY-001, and a prefab-contents ref resolves
// through the Run-resource rule or fails OW-UNITY-003 — never a bypass.
// The fixture is compiled only against OpWeave.Core and the public
// OpWeave.UnityAdapter surface; it is not in any InternalsVisibleTo
// grant (guarded by PublicContractSurfaceTests).
using System;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OpWeave.UnityAdapter.PublicContract.Tests
{
    internal sealed class PublicSceneRefResolutionTests
    {
        private const string ProbeFolder = "Assets/OpWeavePublicSceneRefProbe";
        private const string BaseScenePath = ProbeFolder + "/Base.unity";
        private const string SceneProbePath = ProbeFolder + "/probe.unity";
        private const string OtherProbePath = ProbeFolder + "/other.unity";
        private const string PrefabProbePath = ProbeFolder + "/probe.prefab";

        // The resolver is held through the public contract — the interface
        // an external Operation would receive — constructed through the
        // public RefResolver() seam, never an internal one.
        private IRefResolver _resolver = null!;

        [SetUp]
        public void SetUp()
        {
            _resolver = new RefResolver();
            if (!AssetDatabase.IsValidFolder(ProbeFolder))
            {
                AssetDatabase.CreateFolder("Assets", "OpWeavePublicSceneRefProbe");
            }
            // The proven sibling lifecycle (At02AssetContractTests,
            // At02SceneGameObjectContractTests, AgentApiThreeGroupE2ETests):
            // every test starts from one saved, clean base scene. An
            // untitled scene the runner left loaded blocks
            // NewScene(Additive), so the setup replaces it outright —
            // a pathless SceneSetup entry cannot be reopened by
            // RestoreSceneManagerSetup, and restoring it would hand the
            // untitled scene back to the next test.
            var scene = EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.That(
                EditorSceneManager.SaveScene(scene, BaseScenePath), Is.True,
                "the test's base scene must save.");
        }

        [TearDown]
        public void TearDown()
        {
            // One fresh untitled scene — every loaded fixture, opened or
            // created scene is discarded before the probe folder leaves
            // (the same end state the At02 siblings leave), so no saved
            // setup is restored and the Editor never sits with zero
            // loaded scenes.
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(ProbeFolder))
            {
                AssetDatabase.DeleteAsset(ProbeFolder);
            }
            var probeDisk = PhysicalPath(ProbeFolder);
            if (Directory.Exists(probeDisk))
            {
                try { Directory.Delete(probeDisk, recursive: true); }
                catch (Exception) { /* a still-held file stays for the next run */ }
            }
            if (File.Exists(probeDisk + ".meta"))
            {
                try { File.Delete(probeDisk + ".meta"); } catch (Exception) { }
            }
            AssetDatabase.Refresh();
        }

        private static JsonValue Json(string text)
        {
            var parsed = JsonValue.Parse(text);
            Assert.IsTrue(parsed.Ok, $"fixture JSON must parse: {text}");
            return parsed.Value!;
        }

        private static string CodeOf<T>(Result<T> result) =>
            result.Diagnostics.Count > 0 ? result.Diagnostics[0].Code : "<none>";

        // Opens a saved probe scene loaded additively — the sibling
        // NewLoadedEmptyScene step (At02SceneGameObjectContractTests):
        // the SetUp's saved base scene is the only loaded scene, so an
        // additive scene may be created and saved in one step; every
        // open scene is discarded by TearDown's fresh single scene.
        private Scene OpenSavedScene(string scenePath)
        {
            var scene = EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            Assert.IsTrue(
                EditorSceneManager.SaveScene(scene, scenePath),
                "the probe scene must save");
            return scene;
        }

        private static void EnsureProbeFolder()
        {
            if (!AssetDatabase.IsValidFolder(ProbeFolder))
            {
                AssetDatabase.CreateFolder("Assets", "OpWeavePublicSceneRefProbe");
            }
        }

        private static string ProjectRoot() =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static string PhysicalPath(string assetPath) =>
            Path.Combine(
                ProjectRoot(), assetPath.Replace('/', Path.DirectorySeparatorChar));

        // ── SPEC §G2 SceneRef: guid → path → GetSceneByPath ──────────────

        [Test]
        public void SceneRef_ResolvesLoadedSceneByPathAndGuid()
        {
            OpenSavedScene(SceneProbePath);
            var guid = AssetDatabase.AssetPathToGUID(SceneProbePath);

            var byPath = _resolver.ResolveScene(
                Json("{\"kind\":\"scene\",\"path\":\"" + SceneProbePath + "\"}"));
            Assert.IsTrue(byPath.Ok, $"by path failed: {CodeOf(byPath)}");
            Assert.That(byPath.Value!.path, Is.EqualTo(SceneProbePath));

            var byGuid = _resolver.ResolveScene(
                Json("{\"kind\":\"scene\",\"guid\":\"" + guid + "\"}"));
            Assert.IsTrue(byGuid.Ok, $"by guid failed: {CodeOf(byGuid)}");
            Assert.That(byGuid.Value!.path, Is.EqualTo(SceneProbePath));
        }

        [Test]
        public void SceneRef_ResolvesLoadedSceneByConsistentGuidAndPath()
        {
            OpenSavedScene(SceneProbePath);
            var guid = AssetDatabase.AssetPathToGUID(SceneProbePath);
            var result = _resolver.ResolveScene(Json(
                "{\"kind\":\"scene\",\"guid\":\"" + guid +
                "\",\"path\":\"" + SceneProbePath + "\"}"));
            Assert.IsTrue(result.Ok, $"resolve failed: {CodeOf(result)}");
            Assert.That(result.Value!.path, Is.EqualTo(SceneProbePath));
        }

        [Test]
        public void SceneRef_BarePathString_ResolvesLoadedScene()
        {
            OpenSavedScene(SceneProbePath);
            var result = _resolver.ResolveScene(
                JsonValue.From(new JValue(SceneProbePath)));
            Assert.IsTrue(result.Ok, $"resolve failed: {CodeOf(result)}");
            Assert.That(result.Value!.path, Is.EqualTo(SceneProbePath));
        }

        // ── SPEC §G2 SceneRef error set ──────────────────────────────────

        [Test]
        public void SceneRef_UnloadedScene_IsUnity003()
        {
            var scene = OpenSavedScene(SceneProbePath);
            Assert.IsTrue(
                EditorSceneManager.CloseScene(scene, true),
                "the probe scene must close");
            var result = _resolver.ResolveScene(
                Json("{\"kind\":\"scene\",\"path\":\"" + SceneProbePath + "\"}"));
            Assert.IsFalse(result.Ok);
            Assert.That(CodeOf(result), Is.EqualTo(ErrorCodes.OW_UNITY_003));
        }

        [Test]
        public void SceneRef_ContradictoryGuidAndPath_AreUnity002()
        {
            OpenSavedScene(SceneProbePath);
            OpenSavedScene(OtherProbePath);
            var otherGuid = AssetDatabase.AssetPathToGUID(OtherProbePath);
            // The guid resolves to 'other.unity' while the path claims
            // 'probe.unity' — the keys name different assets (§G2).
            var result = _resolver.ResolveScene(Json(
                "{\"kind\":\"scene\",\"guid\":\"" + otherGuid +
                "\",\"path\":\"" + SceneProbePath + "\"}"));
            Assert.IsFalse(result.Ok);
            Assert.That(CodeOf(result), Is.EqualTo(ErrorCodes.OW_UNITY_002));
        }

        [Test]
        public void SceneRef_UnresolvableGuidAgainstExistingPath_IsUnity002()
        {
            OpenSavedScene(SceneProbePath);
            // The guid names no asset, so the path key resolves — but the
            // path's own guid then contradicts the claimed one (§G2).
            var result = _resolver.ResolveScene(Json(
                "{\"kind\":\"scene\",\"guid\":\"00000000000000000000000000000000\"," +
                "\"path\":\"" + SceneProbePath + "\"}"));
            Assert.IsFalse(result.Ok);
            Assert.That(CodeOf(result), Is.EqualTo(ErrorCodes.OW_UNITY_002));
        }

        [Test]
        public void SceneRef_NoResolvingKey_IsUnity001()
        {
            // A ref carrying no keys, and one whose only guid names no
            // asset, are "no key resolves" — OW-UNITY-001, the §J
            // "referenced object not found" (OD-04), never OW-UNITY-003:
            // no scene was selected that could be "not loaded".
            var bare = _resolver.ResolveScene(Json("{\"kind\":\"scene\"}"));
            Assert.IsFalse(bare.Ok);
            Assert.That(CodeOf(bare), Is.EqualTo(ErrorCodes.OW_UNITY_001));

            var guidOnly = _resolver.ResolveScene(Json(
                "{\"kind\":\"scene\",\"guid\":\"00000000000000000000000000000000\"}"));
            Assert.IsFalse(guidOnly.Ok);
            Assert.That(CodeOf(guidOnly), Is.EqualTo(ErrorCodes.OW_UNITY_001));
        }

        [Test]
        public void SceneRef_MalformedValue_IsType003()
        {
            var result = _resolver.ResolveScene(Json("5"));
            Assert.IsFalse(result.Ok);
            Assert.That(CodeOf(result), Is.EqualTo(ErrorCodes.OW_TYPE_003));
        }

        // ── prefab-contents through the Run-resource rule, never bypassed ─

        [Test]
        public void SceneRef_PrefabContents_WithoutRunResource_IsUnity003()
        {
            var result = _resolver.ResolveScene(
                JsonValue.From(
                    new JValue("prefab-contents:0123456789abcdef0123456789abcdef")));
            Assert.IsFalse(result.Ok);
            Assert.That(CodeOf(result), Is.EqualTo(ErrorCodes.OW_UNITY_003));
        }

        [Test]
        public void SceneRef_PrefabContents_UnregisteredResource_IsUnity003()
        {
            var go = new GameObject("G2PublicPrefabRoot");
            try
            {
                EnsureProbeFolder();
                Assert.IsNotNull(
                    PrefabUtility.SaveAsPrefabAsset(go, PrefabProbePath),
                    "the fixture prefab must save");
                var guid = AssetDatabase.AssetPathToGUID(PrefabProbePath);
                var contents = PrefabUtility.LoadPrefabContents(PrefabProbePath);
                try
                {
                    // The contents are open in the Editor but no Run
                    // resource maps the guid: a resolver wired with a
                    // lookup that does not know it still reports
                    // OW-UNITY-003 — the prefab-contents key never falls
                    // back to a path or name lookup (§G2, no bypass).
                    IRefResolver resolver = new RefResolver(_ => null);
                    var result = resolver.ResolveScene(
                        JsonValue.From(new JValue("prefab-contents:" + guid)));
                    Assert.IsFalse(result.Ok);
                    Assert.That(
                        CodeOf(result), Is.EqualTo(ErrorCodes.OW_UNITY_003));
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void SceneRef_PrefabContents_ResolvesThroughRunResource()
        {
            var go = new GameObject("G2PublicPrefabRoot");
            try
            {
                EnsureProbeFolder();
                Assert.IsNotNull(
                    PrefabUtility.SaveAsPrefabAsset(go, PrefabProbePath),
                    "the fixture prefab must save");
                var guid = AssetDatabase.AssetPathToGUID(PrefabProbePath);
                var contents = PrefabUtility.LoadPrefabContents(PrefabProbePath);
                try
                {
                    // The Run-resource rule: the public PrefabContentsLookup
                    // seam answers the registered guid, and the SceneRef
                    // resolves to the contents' own preview scene.
                    IRefResolver resolver =
                        new RefResolver(g => g == guid ? contents : null);
                    var result = resolver.ResolveScene(
                        JsonValue.From(new JValue("prefab-contents:" + guid)));
                    Assert.IsTrue(result.Ok, $"resolve failed: {CodeOf(result)}");
                    Assert.That(result.Value, Is.EqualTo(contents.scene));
                    Assert.IsTrue(
                        EditorSceneManager.IsPreviewScene(result.Value),
                        "a prefab-contents SceneRef names the contents' " +
                        "preview scene");
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }
}
