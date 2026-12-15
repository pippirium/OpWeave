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
using System.Reflection;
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

        // ── fixture-entry/teardown drain (the OperationIdentityTests
        //    form of the At01AgentStepsTests idiom, T-W2.4-07/-13) ──────
        //
        // LiveBuild reads the production §C3 stage-1 seam — the real
        // Editor compile state — so a compile a predecessor fixture left
        // queued behind the runner's reload lock (isCompiling still
        // false, IsScriptReloadRequested already armed) hands the first
        // live build a stale stage 1; and the reload marker the
        // [UnityTest] leaves behind must be removed — and its own
        // queued compile crossed — before any later test builds. A
        // pending compile or requested reload is crossed only at the
        // bounded DrainedScriptReload boundary, and everything else
        // settles on bounded plain frames inside the QuietSettle window
        // — before the test body runs at all, plain [Test] included.
        private const double WaitTimeoutSec = 240.0;
        private const double QuietSettleSec = 5.0;

        // The pending-request flag WaitForDomainReload.Perform polls —
        // Unity exposes it only to its own test framework
        // (InternalEditorUtility is an internal class), so the drain
        // reaches it through reflection (the At01AgentStepsTests probe,
        // T-W2.4-07). A reload already armed behind the runner's reload
        // lock surfaces here while isCompiling is false — the deferred
        // state an isCompiling-only check misses.
        private const string ScriptReloadProbeType =
            "UnityEditorInternal.InternalEditorUtility";
        private const string ScriptReloadProbeMethod =
            "IsScriptReloadRequested";

        private static readonly MethodInfo? s_scriptReloadRequested =
            typeof(EditorApplication).Assembly
                .GetType(ScriptReloadProbeType)
                ?.GetMethod(
                    ScriptReloadProbeMethod,
                    BindingFlags.Static | BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);

        // Non-null and shaped as OneTimeSetUp proved — the fixture does
        // not run at all on a Unity version whose probe is absent.
        private static bool ScriptReloadRequested() =>
            (bool)s_scriptReloadRequested!.Invoke(null, null)!;

        // The state a queued compile/reload reports while the runner's
        // lock holds it: a running script compile always ends in a reload
        // queued behind the lock, and a requested reload is already
        // pending — either is one the drain must cross, never ride into
        // a live build below.
        private static bool ReloadPending() =>
            ScriptReloadRequested() || EditorApplication.isCompiling;

        // The pending probe the drain trusts is only as strong as its
        // shape: prove it once up front (the At01AgentStepsTests pattern,
        // T-W2.4-07) so the fixture fails here — before any test —
        // instead of silently degrading to an isCompiling-only check
        // that misses a requested reload armed behind the lock.
        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            var probe = s_scriptReloadRequested;
            if (probe is null ||
                !probe.IsStatic ||
                probe.GetParameters().Length != 0 ||
                probe.ReturnType != typeof(bool))
            {
                Assert.Fail(
                    "the domain-reload pending probe is unavailable on " +
                    "this Unity version — the setup cannot prove a " +
                    "deferred reload is drained");
            }
        }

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

        // The contract the fixture hands each of its tests: no pending
        // script reload, no compile or import in flight and a clean
        // compile. A pending compile or requested reload is crossed only
        // at DrainedScriptReload — the bounded instruction that unlocks
        // once the pending state is proven — and everything else settles
        // on bounded plain frames. A queued compile surfaces as
        // isCompiling a frame or two after Refresh returns, so the wait
        // only trusts a sustained quiet spell (the QuietSettle
        // convention): quiet flags reset on every busy frame and a
        // periodic Refresh flushes the import queue so a queued compile
        // surfaces inside the window, never behind it. The instruction
        // the nested enumerator produces is yielded DIRECTLY from the
        // setup's own top level through the caller's MoveNext relay — a
        // nested yield would never reach Perform — and the whole
        // sequence is idempotent: a crossed reload resumes the caller's
        // enumerator at its yield with every local reset, so the caller
        // rebuilds the drain when it arrives null rather than relaying a
        // dead reference.
        private static IEnumerator DrainEditorState(string phase)
        {
            AssetDatabase.Refresh();
            var deadline = EditorApplication.timeSinceStartup + WaitTimeoutSec;
            var nextRefreshAt = double.NegativeInfinity;
            var quietAt = -1.0;
            for (;;)
            {
                if (EditorApplication.timeSinceStartup >= deadline)
                {
                    Assert.Fail(
                        "ExtensionHarnessClosureTests." + phase +
                        " timed out after " + WaitTimeoutSec +
                        " s draining the armed editor state " +
                        "(scriptReloadRequested: " + ScriptReloadRequested() +
                        ", isCompiling: " + EditorApplication.isCompiling +
                        ", isUpdating: " + EditorApplication.isUpdating + ")");
                }
                if (ReloadPending())
                {
                    // A running or requested compile ends in a reload
                    // queued behind the runner's lock — cross it at the
                    // bounded sanctioned boundary, never hand it on.
                    quietAt = -1.0;
                    yield return new DrainedScriptReload(
                        phase, WaitTimeoutSec);
                    continue;
                }
                if (EditorApplication.isUpdating)
                {
                    // An import still in flight may surface a compile —
                    // no quiet counts while it runs.
                    quietAt = -1.0;
                }
                else if (quietAt < 0.0)
                {
                    quietAt = EditorApplication.timeSinceStartup;
                }
                else if (EditorApplication.timeSinceStartup - quietAt >=
                         QuietSettleSec)
                {
                    break;
                }
                if (EditorApplication.timeSinceStartup >= nextRefreshAt)
                {
                    AssetDatabase.Refresh();
                    nextRefreshAt = EditorApplication.timeSinceStartup + 1.0;
                }
                yield return null;
            }
            AssertDrainedEditorState(phase);
        }

        // The terminal clean-state proof: the project compiled clean, no
        // compile in flight and no script reload still armed behind the
        // runner's lock — a leftover here is this fixture's failure,
        // never a later suite index's.
        private static void AssertDrainedEditorState(string phase)
        {
            Assert.IsFalse(EditorUtility.scriptCompilationFailed,
                "ExtensionHarnessClosureTests." + phase +
                ": the project did not compile clean");
            Assert.IsFalse(EditorApplication.isCompiling,
                "ExtensionHarnessClosureTests." + phase +
                ": a script compile is still running");
            Assert.IsFalse(ScriptReloadRequested(),
                "ExtensionHarnessClosureTests." + phase +
                ": a script reload is still pending");
        }

        // The bounded reload-crossing instruction — the
        // WaitForDomainReload.Perform wait with a deadline, run by UTF
        // through the IEditModeTestYieldInstruction interface so
        // ExpectDomainReload arms the runner's reload bookkeeping
        // exactly as with UTF's own instructions. It is yielded only
        // after ReloadPending() proved a real reload is armed, so the
        // unlock below always meets a queued reload and can never strand
        // the lock released on an idle Editor — the failure mode of the
        // unconditional RecompileScripts(false) unlock the drain idiom
        // replaces. The one path where no reload can follow — a failed
        // compile — re-locks before failing.
        private sealed class DrainedScriptReload : IEditModeTestYieldInstruction
        {
            private readonly string m_phase;
            private readonly double m_timeoutSec;

            internal DrainedScriptReload(string phase, double timeoutSec)
            {
                m_phase = phase;
                m_timeoutSec = timeoutSec;
            }

            public bool ExpectDomainReload => true;
            public bool ExpectedPlaymodeState => false;

            public IEnumerator Perform()
            {
                // UTF yields the same first frame: the runner must see
                // the yielded instruction and arm its expected-domain-
                // reload bookkeeping before the reload can start.
                yield return null;

                var deadline =
                    EditorApplication.timeSinceStartup + m_timeoutSec;

                AssetDatabase.Refresh();
                EditorApplication.UnlockReloadAssemblies();

                // Wait out the armed state as WaitForDomainReload.Perform
                // does — while a script reload stays requested or a
                // compile runs — but bounded: the reload itself kills
                // the domain mid-wait, so a deadline expiry can only
                // mean the proven pending state never crossed.
                while (ReloadPending())
                {
                    if (EditorApplication.timeSinceStartup >= deadline)
                    {
                        EditorApplication.LockReloadAssemblies();
                        Assert.Fail(
                            "ExtensionHarnessClosureTests." + m_phase +
                            " timed out after " + m_timeoutSec +
                            " s: the proven pending reload never crossed");
                    }
                    yield return null;
                }

                if (EditorUtility.scriptCompilationFailed)
                {
                    EditorApplication.LockReloadAssemblies();
                    Assert.Fail(
                        "ExtensionHarnessClosureTests." + m_phase +
                        ": script compilation failed");
                }
            }
        }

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
