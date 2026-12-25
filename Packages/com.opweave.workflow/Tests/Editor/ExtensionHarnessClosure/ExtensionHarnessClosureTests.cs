#nullable enable

// T-W2.10-06 [Edit] tests: the internal-seam half of the EXT-04 harness
// lifecycle closure (local:T-W2.10-06:extension-test-closure). The
// public-contracts-only rows live in the sibling fixture assembly
// (OpWeave.ExtensionClosure.Fixture.Tests); this class proves the rows
// that need the internal seams: that the fixture Operation and its
// TypeProvider reach the atomic Registry build, that the harness's own
// type snapshot resolves exactly the Type IDs the same build admits —
// and rejects the ones it rejects — and that a rejected/removed
// extension leaves no resolvable artifacts anywhere.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Testing;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// The Registry/harness parity rows of the extension test-harness
    /// closure audit (SPEC §X.5, §X.6, §X.11, §M.6).
    /// </summary>
    internal sealed class ExtensionHarnessClosureTests
    {
        private const string FixtureOperationId = "test.fixture.closure.make_pose";
        private const string FixtureTypeId = "test.fixture.closure.pose";
        private const string ValidPackageTypeId = "com.opweave.fixture.valid.type";
        private const string DuplicatePackageTypeId =
            "com.opweave.fixture.duptyshared.type";
        private const string MismatchOperationId =
            "com.opweave.fixture.mismatch.op";
        private const string MismatchProviderId =
            "com.opweave.fixture.mismatch.types";
        private const string DuplicateVersionOperationId =
            "com.opweave.fixture.dupver.op";

        // The marker script written into the claimed OpWeaveFixtures
        // assembly so the reload crossing is a real compile, not a
        // timestamp flush (the ExtensionDiscoveryTests §T.3 pattern). The
        // stamp is a fresh GUID per run, so even a marker leaked by an
        // earlier run is a source change Unity must compile — identical
        // content could leave the queued reload never crossing.
        private static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static string ReloadMarkerPath =>
            Path.Combine(
                ProjectRoot, "Assets", "OpWeaveFixtures", "Editor",
                "ExtensionClosureReloadMarker.cs");

        private static string ReloadMarkerSource() =>
            "#nullable enable\n" +
            "namespace OpWeaveFixtures.Editor\n{\n" +
            "    internal static class ExtensionClosureReloadMarker\n" +
            "    {\n" +
            "        public const string Stamp = \"" +
                Guid.NewGuid().ToString("N") + "\";\n" +
            "    }\n" +
            "}\n";

        private static object? s_domainSentinel;
        private static void ArmDomainSentinel() => s_domainSentinel = new object();
        private static bool DomainSentinelAlive => s_domainSentinel is not null;

        private readonly List<OperationTestHarness> _harnesses =
            new List<OperationTestHarness>();

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var harness in _harnesses)
            {
                harness.Dispose();
            }
            _harnesses.Clear();
            if (AssetDatabase.IsValidFolder("Assets/OpWeaveTesting"))
            {
                AssetDatabase.DeleteAsset("Assets/OpWeaveTesting");
            }
            AssetDatabase.Refresh();
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        private OperationTestHarness Track(OperationTestHarness harness)
        {
            _harnesses.Add(harness);
            return harness;
        }

        private static Result<TypeDefinition> Resolve(ITypeRegistry types, string typeId)
        {
            var parsed = TypeRef.Parse(typeId);
            Assert.That(parsed.Ok, Is.True, "fixture Type ID must parse: " + typeId);
            return types.Resolve(parsed.Value!);
        }

        private static RegistryBuildResult LiveBuild() =>
            RegistryBuildHost.Rebuild(
                RegistryTypeStage.Production(AutoExtensionExclusion.Instance),
                RegistryOperationStage.Production(),
                new RegistryPublication());

        [OneTimeSetUp]
        public void OneTimeSetUp() => EditorDrain.RequireReloadProbe();
        // The fixture-entry guard: every test — [Test] and [UnityTest]
        // alike — starts on a proven-quiet Editor, so the production
        // stage-1 read in LiveBuild can never go stale on a
        // predecessor's queued compile.
        [UnitySetUp]
        public IEnumerator UnitySetUp()
        {
            // UTF resumes a reload-crossed setup enumerator at its yield
            // with every local reset — a null drain is that resume, not a
            // fresh start: rebuild the idempotent drain and relay on
            // instead of touching the dead reference.
            IEnumerator? drain = null;
            for (;;)
            {
                drain ??= DrainEditorState(nameof(UnitySetUp));
                if (!drain.MoveNext())
                {
                    break;
                }
                yield return drain.Current;
            }
        }

        // The cleanup pass — the marker delete can queue a compile (the
        // ExtensionDiscoveryTests CleanupProbeArtifacts pattern). Every
        // queued reload is crossed inside DrainEditorState below, never
        // yielded from teardown itself.
        private static void CleanupProbeArtifacts()
        {
            if (File.Exists(ReloadMarkerPath))
            {
                File.Delete(ReloadMarkerPath);
            }
            var meta = ReloadMarkerPath + ".meta";
            if (File.Exists(meta))
            {
                File.Delete(meta);
            }
        }

        // The fixture-exit guard: the reload marker and its Unity-written
        // .meta are deleted and the queued compile the delete provokes is
        // crossed here, so the tree is clean and quiet for the next
        // fixture — a leftover marker would make a rerun write identical
        // content and the reload test below would never cross a reload.
        [UnityTearDown]
        public IEnumerator UnityTearDown()
        {
            s_domainSentinel = null;
            CleanupProbeArtifacts();
            // UTF resumes a reload-crossed teardown enumerator at its
            // yield with every local reset — a null drain is that
            // resume, not a fresh start: rebuild the idempotent drain
            // and relay on instead of touching the dead reference.
            IEnumerator? drain = null;
            for (;;)
            {
                drain ??= DrainEditorState(nameof(UnityTearDown));
                if (!drain.MoveNext())
                {
                    break;
                }
                yield return drain.Current;
            }
        }

        private static IEnumerator DrainEditorState(string phase) =>
            EditorDrain.Run("ExtensionHarnessClosureTests." + phase);
        // ── Registration: the fixture assembly's Operation and provider
        //    reach the atomic build's published snapshot — the same
        //        admission an external package's candidates get once the
        //        gate passes them.
        [Test]
        public void FixtureOperationAndProvider_RegisterInTheAtomicBuild()
        {
            var result = LiveBuild();

            Assert.That(result.Stale, Is.False);
            var snapshot = result.Snapshot!;
            Assert.That(
                snapshot.Find(FixtureOperationId, 1), Is.Not.Null,
                "the closure fixture Operation must register");
            var resolved = Resolve(snapshot.Types, FixtureTypeId);
            Assert.That(resolved.Ok, Is.True,
                "the closure fixture Type ID must resolve: " +
                (resolved.Ok ? "" : resolved.Diagnostics[0].Message));
            Assert.That(
                result.Providers.Any(p =>
                    p.ProviderId ==
                        "OpWeave.ExtensionClosure.Fixture.ClosureTypeProvider"),
                Is.True,
                "the fixture provider must reach the admitted provider set " +
                "under its bound Provider ID (SPEC §C3 stage 3a)");
        }

        // ── Parity: the harness's own type snapshot resolves the Type
        //    IDs the production stages admit — the fixture's provider
        //        (Standard provenance: the fixture assembly sits inside
        //        com.opweave.workflow, so it is bound by CLR name like a
        //        project's, not by manifest) and the valid embedded
        //        package's manifest-bound provider (Custom provenance)
        //        alike.
        [Test]
        public void HarnessTypeSnapshot_ResolvesAdmittedExtensionTypes()
        {
            var registry = HarnessTypes.Registry;

            Assert.That(Resolve(registry, FixtureTypeId).Ok, Is.True,
                "the fixture Type ID must resolve in the harness snapshot");
            Assert.That(Resolve(registry, ValidPackageTypeId).Ok, Is.True,
                "the manifest-bound package Type ID must resolve in the " +
                "harness snapshot");
        }

        // ── Parity, negative: the cross-package duplicate Type ID the
        //    registration build rejects (OW-OP-013) is just as
        //    unresolvable in the harness snapshot — a rejected or removed
        //        extension's types can never masquerade as usable.
        [Test]
        public void HarnessTypeSnapshot_RejectsWhatRegistrationRejects()
        {
            var live = LiveBuild();
            Assert.That(live.Stale, Is.False);

            Assert.That(
                Resolve(live.Snapshot!.Types, DuplicatePackageTypeId).Ok, Is.False,
                "the colliding package Type ID must be unresolvable in the " +
                "published snapshot");
            Assert.That(
                Resolve(HarnessTypes.Registry, DuplicatePackageTypeId).Ok, Is.False,
                "the colliding package Type ID must be unresolvable in the " +
                "harness snapshot too");
        }

        // ── Negative: a rejected extension leaves no resolvable
        //    artifacts. The dupver1/dupver2 packages each ship a real
        //    Operation class declaring one shared Operation ID — the
        //        §X.3.2 metadata gate rejects both packages before
        //        construction, so neither version of it reaches the
        //        snapshot. The mismatch package — rejected by the
        //        post-construction observed-fact gate — contributes
        //        neither the provider it really ships nor its
        //        declared-but-never-compiled Operation, whose ID can
        //        then never name a harness run (the
        //        removal/never-registered form of stale-entry
        //        rejection).
        [Test]
        public void RejectedExtensionLeavesNoResolvableArtifacts()
        {
            var live = LiveBuild();
            Assert.That(live.Stale, Is.False);
            var snapshot = live.Snapshot!;

            Assert.That(
                snapshot.Find(DuplicateVersionOperationId, 1), Is.Null,
                "the shipped dupver1 Operation must not register");
            Assert.That(
                snapshot.Find(DuplicateVersionOperationId, 2), Is.Null,
                "the shipped dupver2 Operation must not register");
            Assert.That(
                live.Providers.Any(p => p.ProviderId == MismatchProviderId),
                Is.False,
                "the observed-fact-rejected package's shipped provider " +
                "must not reach the admitted provider set");
            Assert.That(
                snapshot.Find(MismatchOperationId, 1), Is.Null,
                "the observed-fact-rejected package's declared Operation " +
                "must not register");

            var harness = Track(OperationTestHarness.Create());
            var result = harness.Run(MismatchOperationId, new { });
            Assert.That(result.Ok, Is.False);
            Assert.That(
                result.Diagnostics.Any(d => d.Code == "OW-OP-001"), Is.True,
                "a removed or never-registered extension Operation must " +
                "fail closed with OW-OP-001: " +
                string.Join("; ", result.Diagnostics.Select(
                    d => d.Code + " " + d.Message)));
        }

        // ── Domain Reload: the harness's type snapshot is a per-domain
        //        artifact — after a real reload it resolves the fixture
        //        Type ID again (and still rejects the colliding one).
        [UnityTest]
        public IEnumerator HarnessTypeSnapshot_RebuildsAcrossDomainReload()
        {
            Assert.That(
                Resolve(HarnessTypes.Registry, FixtureTypeId).Ok, Is.True,
                "the fixture Type ID must resolve before the reload");

            File.WriteAllText(ReloadMarkerPath, ReloadMarkerSource());
            AssetDatabase.Refresh();
            ArmDomainSentinel();
            yield return new RecompileScripts();
            var guard = 0;
            while (DomainSentinelAlive && guard++ < 10000)
            {
                yield return null;
            }
            Assert.IsFalse(DomainSentinelAlive,
                "the fixture script change did not produce a domain reload");

            Assert.That(
                Resolve(HarnessTypes.Registry, FixtureTypeId).Ok, Is.True,
                "the fixture Type ID must resolve in the rebuilt snapshot");
            Assert.That(
                Resolve(HarnessTypes.Registry, DuplicatePackageTypeId).Ok, Is.False,
                "the colliding Type ID must stay rejected after the reload");
        }

    }
}
