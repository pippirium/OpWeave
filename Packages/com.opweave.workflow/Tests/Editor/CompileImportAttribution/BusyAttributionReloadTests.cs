#nullable enable

// T-W4.1-03 [Edit] tests: the SPEC §G4 attribution window across a REAL
// domain reload — the matrix's reload row that no in-domain simulation
// can cover. An asset-import window armed before the reload must come
// back through the production [InitializeOnLoadMethod] restore (the
// SessionState mirror), not through the test-only SimulateDomainReload
// seam, with its causality state intact.
//
// The probe is a single .cs file under Assets/: its synchronous import
// lands in the real OnPostprocessAllAssets batch (the record's own
// covered path → SawOwnImport), the compile it induces is the real
// compilationStarted/finished pair (SawCompile), and the compile ends
// in the domain reload that drops the static record table. After
// `yield return new WaitForDomainReload()` the fresh domain's install
// hook has already re-read SessionState — the test asserts the record
// and its causal flags survived.
//
// UTF locals do not survive the boundary (the PackageResolvedReloadTests
// pattern): every post-boundary fact is re-derived from statics and the
// SessionState-mirrored boundary owner — a continuation resumed on a
// stale enumerator position fails the boundary check closed instead of
// silently passing on the previous test's arm.
using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// The §G4 window through a real domain reload: armed, evidenced and
    /// persisted before the boundary, restored by the install hook after
    /// it — and closed by the normal step-end path so no record leaks
    /// into the next test.
    /// </summary>
    internal sealed class BusyAttributionReloadTests
    {
        private const string ProbeFolder = "Assets/OpWeaveAttrReloadProbe";
        private const string ProbePath = ProbeFolder + "/AttrReloadProbe.cs";

        private const string BoundaryOwnerSessionKey =
            "OpWeave.BusyAttributionReload.boundary-owner";
        private const string GenerationSessionKey =
            "OpWeave.BusyAttributionReload.generation";
        private const string RunId = "run_attr_reload";

        private const double WaitTimeoutSec = 240.0;

        // The pending-request flag WaitForDomainReload.Perform polls —
        // exposed only to Unity's own test framework
        // (InternalEditorUtility is internal), reached through reflection
        // exactly like PackageResolvedReloadTests; the probe's shape is
        // proven once at fixture start.
        private const string ScriptReloadProbeType =
            "UnityEditorInternal.InternalEditorUtility";
        private const string ScriptReloadProbeMethod =
            "IsScriptReloadRequested";

        private static readonly System.Reflection.MethodInfo? s_scriptReloadRequested =
            typeof(EditorApplication).Assembly
                .GetType(ScriptReloadProbeType)
                ?.GetMethod(
                    ScriptReloadProbeMethod,
                    System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);

        [OneTimeSetUp]
        public void ProbeIsAvailable() =>
            Assert.That(
                s_scriptReloadRequested,
                Is.Not.Null.And.Property(
                    nameof(System.Reflection.MethodInfo.ReturnType))
                    .EqualTo(typeof(bool)),
                "UnityEditorInternal.InternalEditorUtility." +
                "IsScriptReloadRequested() is required — the pending-" +
                "reload proof cannot run on this Editor");

        // [UnityTearDown] only collects IEnumerator members — a void
        // teardown would silently never run. The probe's .cs delete queues
        // a compile/reload of its own; it is crossed at this command's
        // own bounded drain (the PackageResolvedReloadTests pattern:
        // WaitForDomainReload must be yielded from the method's own
        // enumerator, and UTF replays the command idempotently around
        // the boundary it crosses) so the next fixture meets a settled
        // domain and a cleared attribution store.
        [UnityTearDown]
        public IEnumerator Teardown()
        {
            SessionState.EraseString(BoundaryOwnerSessionKey);
            SessionState.EraseString(GenerationSessionKey);
            BusyAttribution.Clear();
            if (AssetDatabase.IsValidFolder(ProbeFolder))
            {
                AssetDatabase.DeleteAsset(ProbeFolder);
            }
            var disk = Path.Combine(
                RunnerHostFixture.ProjectRoot,
                ProbeFolder.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(disk))
            {
                try { Directory.Delete(disk, recursive: true); }
                catch (Exception) { /* a held file is left for the next run */ }
            }
            if (File.Exists(disk + ".meta"))
            {
                try { File.Delete(disk + ".meta"); } catch (Exception) { }
            }
            AssetDatabase.Refresh();
            var deadline = EditorApplication.timeSinceStartup + WaitTimeoutSec;
            while (ReloadPending() &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                // Cross on isCompiling too: the runner's reload lock holds
                // the queued compile, so a reload is never requested until
                // WaitForDomainReload unlocks it.
                yield return new WaitForDomainReload();
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator ImportWindow_RestoresAcrossTheRealDomainReload()
        {
            // The fixture-local reset: records or SessionState slots a
            // previous test left must not feed this test's count
            // assertions — Clear is idempotent, so order cannot matter.
            BusyAttribution.Clear();

            // Pre-boundary: the probe folder is imported and quiet BEFORE
            // the window opens, so the only batch inside the window is
            // the probe file's own.
            EnsureFolder(ProbeFolder);
            yield return null;

            BusyAttribution.BindStep(
                RunId, 0, 1, ImportAssetOperation.OperationId, 1);
            var generation = BusyAttribution.Begin(
                BusyAttribution.Kind.AssetImport, new[] { ProbePath });
            Assert.That(generation, Is.GreaterThanOrEqualTo(0),
                "the bound Begin must open a record");

            // The real import: the postprocessor batch carrying the
            // record's own covered path meets the compile precondition,
            // and the new script queues the compile that ends in the
            // reload.
            File.WriteAllText(
                Path.Combine(
                    RunnerHostFixture.ProjectRoot,
                    ProbePath.Replace('/', Path.DirectorySeparatorChar)),
                ProbeSource());
            AssetDatabase.ImportAsset(
                ProbePath, ImportAssetOptions.ForceSynchronousImport);

            var armed = BusyAttribution.OpenRecords;
            Assert.That(armed, Has.Count.EqualTo(1));
            Assert.That(armed[0].SawOwnImport, Is.True,
                "the real postprocessor batch must carry the covered path");

            // The compile the import induced becomes pending; arming the
            // boundary and yielding WaitForDomainReload lets it run.
            yield return WaitForReloadPending();
            Assert.That(ReloadPending(), Is.True,
                ReloadTimeoutMessage("the probe script's import"));

            SessionState.SetString(
                GenerationSessionKey, generation.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
            ArmBoundary("reload");
            yield return new WaitForDomainReload();

            // Post-boundary — the fresh domain. The install hook's
            // restore already ran: the persisted window must be back
            // with its causality state, not re-armed from nothing.
            AssertBoundaryOwned("reload");
            var expectedGeneration = long.Parse(
                SessionState.GetString(GenerationSessionKey, "-1"),
                System.Globalization.CultureInfo.InvariantCulture);
            BusyAttribution.Record? restored = null;
            foreach (var record in BusyAttribution.OpenRecords)
            {
                if (record.Generation == expectedGeneration)
                {
                    restored = record;
                }
            }
            Assert.That(restored, Is.Not.Null,
                "the InitializeOnLoadMethod restore must bring the open " +
                "window back from the SessionState mirror");
            Assert.That(restored!.RunId, Is.EqualTo(RunId));
            Assert.That(restored.Step, Is.EqualTo(0));
            Assert.That(restored.TriggerKind,
                Is.EqualTo(BusyAttribution.Kind.AssetImport));
            Assert.That(restored.CoveredPaths,
                Is.EqualTo(new[] { ProbePath }));
            Assert.That(restored.SawOwnImport, Is.True,
                "the causal precondition state must survive the reload");
            Assert.That(restored.SawCompile, Is.True,
                "the induced compile observed before the reload must " +
                "survive it");
            Assert.That(restored.Degraded, Is.False);

            // The restored window still attributes and still closes on
            // the ordinary boundary.
            BusyAttribution.OnStepEnded(RunId, 0, succeeded: false);
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        // The probe source is unique per run: a rerun whose cleanup
        // already left the file must still produce a real import — an
        // identical file could import nothing and queue no reload.
        private static string ProbeSource() =>
            "// probe " + Guid.NewGuid().ToString("N") + "\n" +
            "public static class AttrReloadProbe { public const int V = 1; }\n";

        private static void EnsureFolder(string folderPath)
        {
            var segments = folderPath.Split('/');
            var parent = segments[0];
            for (var i = 1; i < segments.Length; i++)
            {
                var child = parent + "/" + segments[i];
                if (!AssetDatabase.IsValidFolder(child))
                {
                    Assert.That(
                        AssetDatabase.CreateFolder(parent, segments[i]),
                        Is.Not.Empty, "the probe folder must be created: " + child);
                }
                parent = child;
            }
        }

        private static bool ScriptReloadRequested() =>
            (bool)s_scriptReloadRequested!.Invoke(null, null)!;

        private static bool ReloadPending() =>
            ScriptReloadRequested() || EditorApplication.isCompiling;

        private static IEnumerator WaitForReloadPending()
        {
            var deadline = EditorApplication.timeSinceStartup + WaitTimeoutSec;
            var nextRefreshAt = double.NegativeInfinity;
            while (!ReloadPending() &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                if (EditorApplication.timeSinceStartup >= nextRefreshAt)
                {
                    AssetDatabase.Refresh();
                    nextRefreshAt = EditorApplication.timeSinceStartup + 1.0;
                }
                yield return null;
            }
        }

        private static string ReloadTimeoutMessage(string what) =>
            "no domain reload became pending within " + WaitTimeoutSec +
            " s of " + what;

        private static string CurrentTestFullName =>
            TestContext.CurrentContext.Test.FullName ??
            TestContext.CurrentContext.Test.Name ?? "unknown";

        private static void ArmBoundary(string boundaryId) =>
            SessionState.SetString(
                BoundaryOwnerSessionKey,
                CurrentTestFullName + "|" + boundaryId);

        private static void AssertBoundaryOwned(string boundaryId)
        {
            var owner = SessionState.GetString(BoundaryOwnerSessionKey, "");
            Assert.That(
                owner,
                Is.EqualTo(CurrentTestFullName + "|" + boundaryId),
                "the \"" + boundaryId + "\" reload boundary was not armed by " +
                "this test in this Editor session (armed: \"" + owner +
                "\") — the continuation resumed on a stale position");
        }
    }
}
