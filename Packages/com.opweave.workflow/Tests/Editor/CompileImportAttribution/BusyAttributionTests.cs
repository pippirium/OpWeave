#nullable enable

// T-W4.1-03 [Edit] tests: the merged §G4 compile/import attribution
// contract (REC-03, the 2026-11-27 owner decision) — the ternary
// owned/external/unknown judgement the RunLoop's opWeaveInitiatedBusy seam
// reads. Owned is provable only through the causal links Unity reports
// back (the compile cycle the window predicted, the postprocessor batch
// whose every path is covered, the same-domain UPM request identity);
// external is the no-open-window answer; everything else is unknown and
// fail-closed. The lifecycle cases pin the window ends: terminal verdict,
// EndWait, a failed/cancelled step, a terminal Run, and the script-write
// window's deliberate survival of its step's success until the induced
// compile completes. No heuristic ever upgrades unknown to owned.
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Runtime;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.PackageManager;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// SPEC §G4 attribution: the causality records, the three-valued
    /// judgement, the degradation rules and every window end — plus the
    /// runner-host seam the RunLoop actually reads.
    /// </summary>
    internal sealed class BusyAttributionTests
    {
        private const string WorkflowId = "example.attribution";
        private const string ScriptProbeFolder = "Assets/OpWeaveAttrScriptProbe";
        private const string ProbeScriptSource =
            "public static class AttrProbe { public const int V = 1; }\n";

        private string _root = null!;
        private readonly List<RunnerHostFixture> _fixtures = new List<RunnerHostFixture>();

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(
                RunnerHostFixture.ProjectRoot, "Library", "OpWeaveAttributionTests",
                "t" + Guid.NewGuid().ToString("N"));
            BusyAttribution.Clear();
            ImportErrorCapture.Clear();
            CompileErrorCapture.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var fixture in _fixtures)
            {
                fixture.Dispose();
            }
            BusyAttribution.Clear();
            ImportErrorCapture.Clear();
            CompileErrorCapture.Clear();
            CompileWarningCapture.Clear();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
            if (AssetDatabase.IsValidFolder(ScriptProbeFolder))
            {
                AssetDatabase.DeleteAsset(ScriptProbeFolder);
            }
            var probeDisk = Path.Combine(
                RunnerHostFixture.ProjectRoot,
                ScriptProbeFolder.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(probeDisk))
            {
                try { Directory.Delete(probeDisk, recursive: true); }
                catch (Exception) { }
            }
            if (File.Exists(probeDisk + ".meta"))
            {
                try { File.Delete(probeDisk + ".meta"); } catch (Exception) { }
            }
        }

        private RunnerHostFixture NewFixture()
        {
            var fixture = new RunnerHostFixture(_root);
            _fixtures.Add(fixture);
            return fixture;
        }

        // ── the three-valued judgement ───────────────────────────────────

        [Test]
        public void Evaluate_NoOpenRecords_IsExternal()
        {
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.External),
                "a busy period with no outstanding OpWeave trigger is " +
                "provably not OpWeave-caused");
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: true, isUpdating: false),
                Is.False);
        }

        [Test]
        public void Evaluate_BusyCoveredByOpenRecord_IsOwned()
        {
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            // The requested cycle's started event is the causal link — a
            // compiling flag before it is not attributable to the window.
            BusyAttribution.OnCompileStarted();

            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Owned));
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: true),
                Is.EqualTo(BusyAttribution.Verdict.Owned),
                "the compile's post-import refresh stays inside the same window");
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: true, isUpdating: true),
                Is.True);
        }

        [Test]
        public void Evaluate_NotBusy_IsNeverOwned()
        {
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: false, isUpdating: false),
                Is.False, "the seam answers busy attribution, nothing else");
        }

        [Test]
        public void Evaluate_CompileUnexplainedByOpenRecord_IsUnknown()
        {
            // An asset import of pure content induces no compile — a
            // compiling flag while it waits is a cause it cannot explain.
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(
                BusyAttribution.Kind.AssetImport, new[] { "Assets/Probe/texture.png" });
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Unknown));
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: true, isUpdating: false),
                Is.False);
        }

        // ── the causality token ──────────────────────────────────────────

        [Test]
        public void Begin_UnboundStep_IsANoOp()
        {
            Assert.That(
                BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile),
                Is.EqualTo(-1L),
                "outside a Run a record no step boundary can close would only leak");
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void Begin_BoundStep_RecordsTheContractFields()
        {
            BindStep(run: "run_a", step: 2, attempt: 3, operation: "unity.package.add", version: 7);
            var generation = BusyAttribution.Begin(BusyAttribution.Kind.PackageAdd);

            Assert.That(generation, Is.GreaterThan(0));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.Generation, Is.EqualTo(generation));
            Assert.That(record.RunId, Is.EqualTo("run_a"));
            Assert.That(record.Step, Is.EqualTo(2));
            Assert.That(record.Attempt, Is.EqualTo(3));
            Assert.That(record.OperationId, Is.EqualTo("unity.package.add"));
            Assert.That(record.OperationVersion, Is.EqualTo(7));
            Assert.That(record.TriggerKind, Is.EqualTo(BusyAttribution.Kind.PackageAdd));
            Assert.That(record.EditorSessionId, Is.EqualTo(EditorSessionId.GetOrCreate()));
            Assert.That(record.DomainGeneration, Is.EqualTo(DomainReloadCounter.Current));
            Assert.That(record.ExpectsCompile, Is.True);
            Assert.That(record.Degraded, Is.False);
            Assert.That(record.SawCompile, Is.False);
        }

        [Test]
        public void NestedTriggers_KeepIndependentWindows()
        {
            // The §G4 generation chain: a second trigger never erases an
            // open window, generations are monotone per session, and each
            // window completes on its own boundary.
            BindStep(run: "run_a", step: 0);
            var first = BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            BindStep(run: "run_a", step: 1);
            var second = BusyAttribution.Begin(BusyAttribution.Kind.PackageAdd);

            Assert.That(second, Is.GreaterThan(first));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(2));

            // The bound step's end closes only its own window.
            BusyAttribution.EndForBoundStep();
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            Assert.That(BusyAttribution.OpenRecords[0].Generation, Is.EqualTo(first));

            // …and the remaining window still owns the busy answer once
            // its requested cycle was observed starting.
            BusyAttribution.OnCompileStarted();
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: true),
                Is.EqualTo(BusyAttribution.Verdict.Owned));
        }

        [Test]
        public void WindowsBeyondCapacity_DropTheOldest()
        {
            for (var i = 0; i < BusyAttribution.Capacity + 2; i++)
            {
                BindStep(run: "run_a", step: i);
                BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            }
            Assert.That(
                BusyAttribution.OpenRecords, Has.Count.EqualTo(BusyAttribution.Capacity),
                "the bound drops the oldest window — it can only fail closed");
        }

        // ── the causal links ─────────────────────────────────────────────

        [Test]
        public void ObservedExpectedCompile_KeepsTheWindowOwned()
        {
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptWrite,
                new[] { "Assets/Probe/NewScript.cs" });
            // The causal precondition: the write's own file provably
            // reached the importer before its compile can be attributed.
            BusyAttribution.OnAssetChanges(
                new[] { "Assets/Probe/NewScript.cs" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            BusyAttribution.OnCompileStarted();

            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.SawCompile, Is.True);
            Assert.That(record.Degraded, Is.False);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Owned));
        }

        [Test]
        public void UnexplainedSecondCompile_DegradesTheWindow()
        {
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            BusyAttribution.OnCompileStarted();
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.False);

            // A second compile cycle inside the window is a cause the
            // record cannot explain — inseparable → unknown.
            BusyAttribution.OnCompileStarted();
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.True);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Unknown));
        }

        [Test]
        public void ExternalInterleave_DegradesEveryOpenWindow()
        {
            // SPEC §G4: an external compile/import interleaved inside the
            // window can no longer be separated — every open record
            // degrades and the busy period is unknown for its life. No
            // later batch, overlap or elapsed time upgrades it back.
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.AssetImport,
                new[] { "Assets/Probe/ours.png" });
            BindStep(run: "run_a", step: 1);
            BusyAttribution.Begin(BusyAttribution.Kind.PackageAdd);

            // A covered batch adds no evidence either way.
            BusyAttribution.OnAssetChanges(
                new[] { "Assets/Probe/ours.png" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.False);
            Assert.That(BusyAttribution.OpenRecords[1].Degraded, Is.False);

            // One path no record covers is the inseparable interleave.
            BusyAttribution.OnAssetChanges(
                new[] { "Assets/Probe/ours.png", "Assets/Probe/external.png" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.True);
            Assert.That(BusyAttribution.OpenRecords[1].Degraded, Is.True);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: false, isUpdating: true),
                Is.EqualTo(BusyAttribution.Verdict.Unknown));
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: false, isUpdating: true),
                Is.False, "unknown fails closed — never upgraded");
        }

        [Test]
        public void PackagePayloadPath_CoveredWhilePackageResolveOpen()
        {
            // The only covered Packages/ paths are the manifest, the lock
            // file and strict containment in the resolved package's own
            // folder — armed through the public lifecycle, which pins the
            // folder from the registry id.
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnAssetChanges(
                new[]
                {
                    "Packages/com.example.added/package.json",
                    "Packages/com.example.added/Runtime/X.cs",
                    "Packages/manifest.json",
                    "Packages/packages-lock.json",
                },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.False);
        }

        [Test]
        public void PackageForeignPayloadPath_DegradesTheResolveWindow()
        {
            // The C-1 regression: a path under Packages/ that is neither
            // the manifest, the lock file nor inside the resolved
            // package's own folder is an external change inside the
            // window — the old blanket prefix absorbed it, now it
            // degrades (an external package edit while ours resolves).
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnAssetChanges(
                new[] { "Packages/com.foreign/Runtime/X.cs" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.True);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: false, isUpdating: true),
                Is.EqualTo(BusyAttribution.Verdict.Unknown));
        }

        // ── the compile causal precondition (C-2) ────────────────────────

        [Test]
        public void ExternalCompileFirstInPackageWindow_DegradesTheWindow()
        {
            // A resolve takes as long as the registry takes: a compile
            // that starts before the request reported Success is a cause
            // the window cannot explain — temporal overlap is never
            // attribution (decision record §2/§6).
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);

            BusyAttribution.OnCompileStarted();
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.True);
            Assert.That(BusyAttribution.OpenRecords[0].SawCompile, Is.False);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Unknown));
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: true, isUpdating: false),
                Is.False, "the pre-Success compile must suspend, not be owned");
        }

        [Test]
        public void PackageRequestSuccess_EnablesOwnedCompile_ClosesOnFinish()
        {
            // The approved causal chain: request Success marks the window,
            // the induced cycle's start is then attributable, and the
            // finished cycle closes the record that outlived its step.
            BindStep(run: "run_a", step: 0, operation: "unity.package.add", version: 1);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnRequestSucceeded("com.example.added");
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.RequestSucceeded, Is.True);
            Assert.That(record.PackageFolder,
                Is.EqualTo("Packages/com.example.added"));

            // The record survives its step's success like a script-write
            // record: the induced compile is legitimately still to come.
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));

            BusyAttribution.OnCompileStarted();
            Assert.That(BusyAttribution.OpenRecords[0].SawCompile, Is.True);
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.False);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Owned));

            BusyAttribution.OnCompileFinished();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty,
                "the induced compile's completion closes the package window");
        }

        [Test]
        public void PackageSettleWithoutCompile_ClosesTheWindow()
        {
            // A scriptless resolve induces no compile: when UPM reports
            // the registration change settled, the succeeded window
            // closes — it can no longer explain the busy that follows.
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnRequestSucceeded("com.example.added");
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);

            BusyAttribution.OnPackageRegistrationSettled();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);

            // A settle never rescues a polluted window: the degraded
            // record stays until its ordinary boundary — the unknown
            // verdict outlives the resolve.
            BindStep(run: "run_b", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.other@1.0.0", expectPresent: true);
            BusyAttribution.OnRequestSucceeded("com.example.other");
            BusyAttribution.OnStepEnded("run_b", 0, succeeded: true);
            BusyAttribution.OnAssetChanges(
                new[] { "Assets/foreign.png" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            BusyAttribution.OnPackageRegistrationSettled();
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.True);
        }

        [Test]
        public void PackageSuccessNextStepBind_ExpiresTheWindow()
        {
            // The last causal boundary of a post-success package window
            // (the no-op add / early-settle leak, N-1): the Run bound a
            // different step while the induced compile was never
            // observed, so a cycle starting now can no longer be proven
            // the resolve's own — the window expires (the SPEC §G4
            // 'expired' terminal state) rather than crediting it.
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnRequestSucceeded("com.example.added");
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));

            BindStep(run: "run_a", step: 1);
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.Expired, Is.True,
                "the Run moving to its next step ends the post-success window");
            Assert.That(
                BusyAttribution.IsOwnedBusy(
                    isCompiling: false, isUpdating: true),
                Is.False,
                "the expired window covers an updating flag no more");

            BusyAttribution.OnCompileStarted();
            Assert.That(record.SawCompile, Is.False);
            Assert.That(record.Degraded, Is.True,
                "a compile starting past the boundary is an external cause");
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Unknown));
            Assert.That(
                BusyAttribution.IsOwnedBusy(
                    isCompiling: true, isUpdating: false),
                Is.False,
                "the Run must not ride through a compile it cannot own");
        }

        [Test]
        public void ExpiredPackageWindow_StillCoversItsResolveBatch()
        {
            // Expiry ends crediting, not coverage: the straggler
            // postprocessor batch of the ended resolve still belongs to
            // the expired window — it must not degrade the next step's
            // live window as an unexplained interleave.
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnRequestSucceeded("com.example.added");
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);
            BindStep(run: "run_a", step: 1);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);

            BusyAttribution.OnAssetChanges(
                new[]
                {
                    "Packages/com.example.added/package.json",
                    "Packages/manifest.json",
                },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(2));
            Assert.That(BusyAttribution.OpenRecords[1].Degraded, Is.False,
                "the resolve's own late batch is covered by the expired window");
        }

        [Test]
        public void PackageSettleBeforeNextStepBind_ClosesTheWindow()
        {
            // The bounded settle half of the boundary: the registration
            // event observed after Success closes the window outright —
            // a compile starting between the settle and the next step's
            // bind is already unattributable.
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnRequestSucceeded("com.example.added");
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);

            BusyAttribution.OnPackageRegistrationSettled();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
            BusyAttribution.OnCompileStarted();
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.External));
            Assert.That(
                BusyAttribution.IsOwnedBusy(
                    isCompiling: true, isUpdating: false),
                Is.False);
        }

        [Test]
        public void PackageInducedCompileSurvivesNextStepBind_ClosesOnFinish()
        {
            // The legitimate chain keeps its attribution: the induced
            // cycle observed before the Run's next-step bind stays owned
            // through it, and the finished compile still closes the
            // window.
            BindStep(run: "run_a", step: 0);
            PackageResolvedCondition.InitialToken(
                "com.example.added@1.0.0", expectPresent: true);
            BusyAttribution.OnRequestSucceeded("com.example.added");
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);

            BusyAttribution.OnCompileStarted();
            BindStep(run: "run_a", step: 1);
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.SawCompile, Is.True);
            Assert.That(record.Expired, Is.False,
                "the observed induced cycle is still the window's own");
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: true),
                Is.EqualTo(BusyAttribution.Verdict.Owned));

            BusyAttribution.OnCompileFinished();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void ExternalCompileFirstInScriptWriteWindow_DegradesTheWindow()
        {
            // The write window stays open after its Immediate step
            // succeeded: a compile observed before the write's own file
            // reached the importer is external — overlap is never proof.
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptWrite,
                new[] { "Assets/Probe/NewScript.cs" });
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);

            BusyAttribution.OnCompileStarted();
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.True);
            Assert.That(BusyAttribution.OpenRecords[0].SawCompile, Is.False);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Unknown));
        }

        [Test]
        public void AssetImportCodePath_CompileAfterOwnImportIsOwned()
        {
            // A code-bearing import's compile precondition is its own
            // covered path observed imported — then the induced cycle
            // attributes to the window.
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.AssetImport,
                new[] { "Assets/Probe/Imported.cs" });
            BusyAttribution.OnAssetChanges(
                new[] { "Assets/Probe/Imported.cs" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            Assert.That(BusyAttribution.OpenRecords[0].SawOwnImport, Is.True);

            BusyAttribution.OnCompileStarted();
            Assert.That(BusyAttribution.OpenRecords[0].SawCompile, Is.True);
            Assert.That(BusyAttribution.OpenRecords[0].Degraded, Is.False);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.Owned));
        }

        // ── the ambient binding's lifetime (C-3) ────────────────────────

        [Test]
        public void EndedStep_LeavesNoStepBinding()
        {
            // A context-free InitialToken after the step it was last
            // bound to ended must open nothing — the stale binding used
            // to mint records for a step that no longer exists.
            BindStep(run: "run_a", step: 0);
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);

            ScriptsCompiledCondition.InitialToken();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
            PackageResolvedCondition.InitialToken(
                "com.example.pkg@1.0.0", expectPresent: true);
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void EndedRun_LeavesNoStepBinding()
        {
            BindStep(run: "run_a", step: 2);
            BusyAttribution.OnRunEnded("run_a");

            ScriptsCompiledCondition.InitialToken();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: false),
                Is.EqualTo(BusyAttribution.Verdict.External),
                "the next Run's first external compile is provably not owned");
        }

        [Test]
        public void FailedStep_ClosesItsWindows()
        {
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            BindStep(run: "run_b", step: 4);
            BusyAttribution.Begin(BusyAttribution.Kind.PackageAdd);

            BusyAttribution.OnStepEnded("run_a", 0, succeeded: false);
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            Assert.That(BusyAttribution.OpenRecords[0].RunId, Is.EqualTo("run_b"));
        }

        [Test]
        public void ScriptWrite_OutlivesStepSuccess_ClosesOnObservedCompile()
        {
            // The Immediate step's success is not the window's end: the
            // induced compile is still to come, so the record survives
            // until the compile cycle it predicted completes — or the Run
            // ends first.
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptWrite,
                new[] { "Assets/Probe/NewScript.cs" });

            BusyAttribution.OnStepEnded("run_a", 0, succeeded: true);
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1),
                "the write's induced compile is still to come");

            // A finished cycle the record never saw start is not its
            // induced compile — the window stays.
            BusyAttribution.OnCompileFinished();
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));

            // The write's file reaches the importer (the causal
            // precondition), then the induced cycle runs to completion.
            BusyAttribution.OnAssetChanges(
                new[] { "Assets/Probe/NewScript.cs" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            BusyAttribution.OnCompileStarted();
            BusyAttribution.OnCompileFinished();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty,
                "the observed induced-compile completion closes the window");
        }

        [Test]
        public void TerminalRun_ClearsEveryWindowItOpened()
        {
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            BindStep(run: "run_a", step: 1);
            BusyAttribution.Begin(BusyAttribution.Kind.PackageAdd);
            BindStep(run: "run_b", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.AssetImport,
                new[] { "Assets/Probe/b.png" });

            BusyAttribution.OnRunEnded("run_a");
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            Assert.That(BusyAttribution.OpenRecords[0].RunId, Is.EqualTo("run_b"));

            BusyAttribution.OnRunEnded("run_b");
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        // ── persistence across the domain boundary ──────────────────────

        [Test]
        public void DomainReload_RestoresTheOpenWindows()
        {
            BindStep(run: "run_a", step: 1, attempt: 2, operation: "unity.package.add", version: 1);
            var generation = BusyAttribution.Begin(
                BusyAttribution.Kind.PackageAdd, packageName: "com.example.added");
            // The causal state rides the mirror too: the request's
            // Success and the observed induced compile must survive.
            BusyAttribution.OnRequestSucceeded("com.example.added");
            BusyAttribution.OnCompileStarted();

            BusyAttribution.SimulateDomainReload();

            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1),
                "the SessionState mirror survives the domain reload");
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.Generation, Is.EqualTo(generation));
            Assert.That(record.RunId, Is.EqualTo("run_a"));
            Assert.That(record.Step, Is.EqualTo(1));
            Assert.That(record.Attempt, Is.EqualTo(2));
            Assert.That(record.OperationId, Is.EqualTo("unity.package.add"));
            Assert.That(record.TriggerKind, Is.EqualTo(BusyAttribution.Kind.PackageAdd));
            Assert.That(record.RequestSucceeded, Is.True,
                "the causal precondition survives the reload");
            Assert.That(record.SawCompile, Is.True);
            Assert.That(record.PackageFolder,
                Is.EqualTo("Packages/com.example.added"));
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: true),
                Is.EqualTo(BusyAttribution.Verdict.Owned),
                "the restored window still owns the busy period");

            // …but the ambient step binding died with the domain — a new
            // context build rebinds it, nothing before that may open.
            Assert.That(
                BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile),
                Is.EqualTo(-1L));
        }

        [Test]
        public void RestartDropsEverySlot_AllVerdictsUnproven()
        {
            // The Editor restart takes SessionState with it: the windows
            // a live Run had armed and mirrored are gone with their
            // slots, and the post-restart restore pass reads an empty
            // store — no stored entry resurrects, so every verdict is
            // unproven. `BusyAttribution.Clear` is the only
            // in-domain stand-in for the restart's slot death.
            BindStep(run: "run_a", step: 0);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            BusyAttribution.OnCompileStarted();
            Assert.That(
                BusyAttribution.OpenRecords, Has.Count.EqualTo(1),
                "the pre-restart window must exist to be lost");

            BusyAttribution.Clear();
            BusyAttribution.SimulateDomainReload();

            Assert.That(BusyAttribution.OpenRecords, Is.Empty,
                "a restart restores no record — the mirror died with the session");
            Assert.That(
                BusyAttribution.Evaluate(isCompiling: true, isUpdating: true),
                Is.EqualTo(BusyAttribution.Verdict.External));
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: true, isUpdating: true),
                Is.False,
                "nothing post-restart is ever owned — never guessed success");
        }

        // ── the wait-condition lifecycle hooks ───────────────────────────

        [Test]
        public void ScriptsCompiledWait_ArmsAndClosesTheStepWindow()
        {
            BindStep(run: "run_a", step: 0, operation: "test.custom", version: 1);
            ScriptsCompiledCondition.InitialToken();

            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            Assert.That(
                BusyAttribution.OpenRecords[0].TriggerKind,
                Is.EqualTo(BusyAttribution.Kind.ScriptCompile));
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: true, isUpdating: false),
                Is.False,
                "a compiling flag before the requested cycle is observed " +
                "is unknown, never owned");
            BusyAttribution.OnCompileStarted();
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: true, isUpdating: false),
                Is.True);

            ScriptsCompiledCondition.EndWait();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void PackageResolvedWait_ArmsAndClosesTheStepWindow()
        {
            BindStep(run: "run_a", step: 0, operation: "unity.package.add", version: 1);
            var token = PackageResolvedCondition.InitialToken(
                "com.example.pkg@1.2.3", expectPresent: true);

            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            Assert.That(
                BusyAttribution.OpenRecords[0].TriggerKind,
                Is.EqualTo(BusyAttribution.Kind.PackageAdd));

            // The cancelled-Run path: the wait ends without a terminal
            // check and EndWait still closes the attribution window.
            PackageResolvedCondition.EndWait(token);
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void PackageAttachRequest_OpensTheWindowForCustomOps()
        {
            // A custom Operation that never pre-armed still gets the
            // request-identity record at InitialToken time.
            BindStep(run: "run_a", step: 0, operation: "test.custom", version: 3);
            BusyAttribution.AttachRequest(
                BusyAttribution.Kind.PackageAdd, requestSlot: 4, "domain-x");

            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.TriggerKind, Is.EqualTo(BusyAttribution.Kind.PackageAdd));
            Assert.That(record.RequestSlot, Is.EqualTo(4));
            Assert.That(record.RequestDomain, Is.EqualTo("domain-x"));
        }

        [Test]
        public void AssetImportedDone_ClosesTheBoundStepWindow()
        {
            // The custom-Operation completion path: the condition's Done
            // verdict is the wait's own end of the window.
            BindStep(run: "run_a", step: 0, operation: "test.custom", version: 1);
            BusyAttribution.Begin(BusyAttribution.Kind.AssetImport,
                new[] { "Assets/Probe/file.txt" });

            var loaded = LoadedAsset();
            try
            {
                var condition = new AssetImportedCondition(
                    static () => false, _ => loaded, static () => Array.Empty<string>());
                var verdict = condition.Check(
                    AssetImportedCondition.InitialToken(new[] { "Assets/Probe/file.txt" }));
                Assert.That(verdict.Kind, Is.EqualTo(WaitStatusKind.Done));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(loaded);
            }
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        // ── the standard Operation arming ────────────────────────────────

        [Test]
        public void ImportAssetExecute_ArmsItsAttributionWindow()
        {
            var imported = new List<string>();
            var op = new ImportAssetOperation(
                imported.Add, _ => true, _ => null, NeverFinishes.Instance);

            BindStep(run: "run_a", step: 0, operation: ImportAssetOperation.OperationId, version: 1);
            var result = op.Execute(ImportContext("Assets/Probe/in.txt"));

            Assert.That(result.Kind, Is.EqualTo(StepResultKind.Waiting));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.TriggerKind, Is.EqualTo(BusyAttribution.Kind.AssetImport));
            Assert.That(record.OperationId, Is.EqualTo(ImportAssetOperation.OperationId));
            Assert.That(
                record.CoveredPaths, Is.EqualTo(new[] { "Assets/Probe/in.txt" }));
            Assert.That(
                BusyAttribution.IsOwnedBusy(isCompiling: false, isUpdating: true),
                Is.True, "the queued import owns the updating flag");
        }

        [Test]
        public void ImportAssetCancel_ClosesTheAttributionWindow()
        {
            // The decision record's expressly-required cleanup: a
            // cancelled import wait ends both the capture and the
            // attribution window — nothing leaks into the next step.
            var imported = new List<string>();
            var op = new ImportAssetOperation(
                imported.Add, _ => true, _ => null, NeverFinishes.Instance);

            BindStep(run: "run_a", step: 0, operation: ImportAssetOperation.OperationId, version: 1);
            var result = op.Execute(ImportContext("Assets/Probe/in.txt"));
            Assert.That(result.Kind, Is.EqualTo(StepResultKind.Waiting));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));

            op.Cancel(ImportContext("Assets/Probe/in.txt"));
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
            Assert.That(ImportErrorCapture.WaitWindowOpen, Is.False);
        }

        [Test]
        public void ImportAssetPoll_NullAssetRearmsTheWindow()
        {
            // The Done-with-vanishing-main-asset path keeps waiting on the
            // import settle — the window the condition's Done closed
            // re-arms so the settle's busy stays attributable (P3).
            var loaded = LoadedAsset();
            var op = new ImportAssetOperation(
                _ => { }, _ => true, _ => null,
                new AssetImportedCondition(
                    static () => false, _ => loaded,
                    static () => Array.Empty<string>()));
            try
            {
                BindStep(run: "run_a", step: 0,
                    operation: ImportAssetOperation.OperationId, version: 1);
                var waiting = op.Execute(ImportContext("Assets/Probe/in.txt"));
                Assert.That(waiting.Kind, Is.EqualTo(StepResultKind.Waiting));
                var first = BusyAttribution.OpenRecords[0].Generation;

                // The real condition judges Done and closes the window;
                // the op's own load then sees the settle continue and
                // re-arms it.
                var polled = op.Poll(
                    ImportContext("Assets/Probe/in.txt", waiting.ResumeToken));
                Assert.That(polled.Kind, Is.EqualTo(StepResultKind.Waiting));
                Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
                Assert.That(
                    BusyAttribution.OpenRecords[0].Generation,
                    Is.GreaterThan(first));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(loaded);
            }
        }

        // ── the remaining compile/import-affecting Operations (C-4) ─────

        [Test]
        public void CompileScriptsExecute_ArmsItsAttributionWindow()
        {
            var requests = 0;
            var op = new CompileScriptsOperation(
                () => requests++, NeverFinishes.Instance);

            BindStep(run: "run_a", step: 0,
                operation: CompileScriptsOperation.OperationId, version: 1);
            var result = op.Execute(CompileContext());

            Assert.That(result.Kind, Is.EqualTo(StepResultKind.Waiting));
            Assert.That(requests, Is.EqualTo(1));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.TriggerKind,
                Is.EqualTo(BusyAttribution.Kind.ScriptCompile));
            Assert.That(record.OperationId,
                Is.EqualTo(CompileScriptsOperation.OperationId));
            Assert.That(record.ExpectsCompile, Is.True);
        }

        [Test]
        public void CompileScriptsCancel_ClosesTheAttributionWindow()
        {
            // The timeout path: an expired Waiting step is cancelled
            // through the Operation once — the window must close with it
            // (SPEC §G4 "タイムアウト/キャンセルでもクリア").
            var op = new CompileScriptsOperation(() => { }, NeverFinishes.Instance);
            BindStep(run: "run_a", step: 0,
                operation: CompileScriptsOperation.OperationId, version: 1);
            Assert.That(
                op.Execute(CompileContext()).Kind,
                Is.EqualTo(StepResultKind.Waiting));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));

            op.Cancel(CompileContext());
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
            Assert.That(CompileErrorCapture.WaitWindowOpen, Is.False);
        }

        [Test]
        public void PackageAddExecute_ArmsTheWindowWithResolvedFolder()
        {
            var op = new UnityPackageAddOperation(
                static () => Result<OpWeaveSettings>.Success(OpWeaveSettings.Default),
                static id => PackageResolvedCondition.InitialToken(id, true),
                NeverFinishes.Instance,
                static () => new PackageInstallView(
                    null, null, Array.Empty<ResolvedPackageView>()));

            BindStep(run: "run_a", step: 0,
                operation: UnityPackageAddOperation.OperationId, version: 1);
            var result = op.Execute(PackageAddContext("com.unity.attrprobe@1.0.0"));

            Assert.That(result.Kind, Is.EqualTo(StepResultKind.Waiting),
                () => Describe(result));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(2),
                "Execute arms the record and the requestless InitialToken " +
                "arm joins it — the generation chain");
            foreach (var record in BusyAttribution.OpenRecords)
            {
                Assert.That(record.TriggerKind,
                    Is.EqualTo(BusyAttribution.Kind.PackageAdd));
                Assert.That(record.PackageFolder,
                    Is.EqualTo("Packages/com.unity.attrprobe"),
                    "the registry id pins the resolved package's own folder");
            }
        }

        [Test]
        public void PackageAddCancel_ClosesTheAttributionWindow()
        {
            // The package wait's timeout path: ExpireWaitingStep cancels
            // through the Operation — EndWait releases the request slot
            // and closes the §G4 window.
            var op = new UnityPackageAddOperation(
                static () => Result<OpWeaveSettings>.Success(OpWeaveSettings.Default),
                static id => PackageResolvedCondition.InitialToken(id, true),
                NeverFinishes.Instance,
                static () => new PackageInstallView(
                    null, null, Array.Empty<ResolvedPackageView>()));
            BindStep(run: "run_a", step: 0,
                operation: UnityPackageAddOperation.OperationId, version: 1);
            var waiting = op.Execute(PackageAddContext("com.unity.attrprobe@1.0.0"));
            Assert.That(waiting.Kind, Is.EqualTo(StepResultKind.Waiting));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.GreaterThan(0));

            op.Cancel(PackageAddContext(
                "com.unity.attrprobe@1.0.0", waiting.ResumeToken));
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void PackageRemoveExecute_ArmsTheWindowWithResolvedFolder()
        {
            var op = new UnityPackageRemoveOperation(
                static name => PackageResolvedCondition.InitialToken(name, false),
                NeverFinishes.Instance,
                static () => new PackageInstallView(
                    null, null, Array.Empty<ResolvedPackageView>()));

            BindStep(run: "run_a", step: 0,
                operation: UnityPackageRemoveOperation.OperationId, version: 1);
            var result = op.Execute(PackageRemoveContext("com.unity.attrprobe"));

            Assert.That(result.Kind, Is.EqualTo(StepResultKind.Waiting),
                () => Describe(result));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.GreaterThan(0));
            foreach (var record in BusyAttribution.OpenRecords)
            {
                Assert.That(record.TriggerKind,
                    Is.EqualTo(BusyAttribution.Kind.PackageRemove));
                Assert.That(record.PackageFolder,
                    Is.EqualTo("Packages/com.unity.attrprobe"));
            }

            // The deleted payload paths under the removed package's own
            // folder are covered while the resolve runs.
            BusyAttribution.OnAssetChanges(
                Array.Empty<string>(),
                new[] { "Packages/com.unity.attrprobe/Runtime/X.cs" },
                Array.Empty<string>(), Array.Empty<string>());
            foreach (var record in BusyAttribution.OpenRecords)
            {
                Assert.That(record.Degraded, Is.False);
            }
        }

        [Test]
        public void PackageRemoveCancel_ClosesTheAttributionWindow()
        {
            var op = new UnityPackageRemoveOperation(
                static name => PackageResolvedCondition.InitialToken(name, false),
                NeverFinishes.Instance,
                static () => new PackageInstallView(
                    null, null, Array.Empty<ResolvedPackageView>()));
            BindStep(run: "run_a", step: 0,
                operation: UnityPackageRemoveOperation.OperationId, version: 1);
            var waiting = op.Execute(PackageRemoveContext("com.unity.attrprobe"));
            Assert.That(waiting.Kind, Is.EqualTo(StepResultKind.Waiting));

            op.Cancel(PackageRemoveContext(
                "com.unity.attrprobe", waiting.ResumeToken));
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void PackageResolvedSuccess_MarksTheCausalPrecondition()
        {
            // The real condition's request verdict is the causal link:
            // the same-domain Request reporting Success marks the bound
            // step's package window instead of closing it — and the
            // resolved name fills the folder a Git request could not
            // have carried.
            const int slot = 9;
            var condition = new PackageResolvedCondition(
                s => s == slot
                    ? new PackageResolvedCondition.RequestSnapshot(
                        isCompleted: true, StatusCode.Success, null,
                        resolvedName: "com.git.resolved")
                    : (PackageResolvedCondition.RequestSnapshot?)null,
                static _ => { },
                static () => false, static () => false,
                static () => Array.Empty<PackageResolvedCondition.RegisteredPackage>());
            var token = PackageResolvedCondition.InitialToken(
                "git@example.com:org/repo.git", expectPresent: true,
                requestSlot: slot, name: null, domain: null);
            BindStep(run: "run_a", step: 0, operation: "test.custom", version: 1);
            BusyAttribution.Begin(BusyAttribution.Kind.PackageAdd);

            var verdict = condition.Check(token);

            Assert.That(verdict.Kind, Is.EqualTo(WaitStatusKind.Done));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1),
                "the Success verdict keeps the window open for the induced compile");
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.RequestSucceeded, Is.True);
            Assert.That(record.PackageFolder,
                Is.EqualTo("Packages/com.git.resolved"),
                "the resolved name pins the Git package's folder");
        }

        [Test]
        public void ScriptCreateExecute_ArmsItsScriptWriteWindow()
        {
            EnsureFolder(ScriptProbeFolder);
            var path = ScriptProbeFolder + "/AttrCreateProbe.cs";
            var op = new CreateScriptOperation(
                () => new[] { ScriptProbeFolder + "/" });

            BindStep(run: "run_a", step: 0,
                operation: CreateScriptOperation.OperationId, version: 1);
            var result = op.Execute(
                ScriptCreateContext(ScriptInputs(path, ProbeScriptSource)));

            Assert.That(result.Kind, Is.EqualTo(StepResultKind.Succeeded),
                () => Describe(result));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.TriggerKind,
                Is.EqualTo(BusyAttribution.Kind.ScriptWrite));
            Assert.That(record.CoveredPaths, Is.EqualTo(new[] { path }));
            Assert.That(record.SawOwnImport, Is.True,
                "the synchronous import's real postprocessor batch " +
                "already met the compile precondition");

            // The outliving record closes on the observed induced cycle.
            BusyAttribution.OnCompileStarted();
            BusyAttribution.OnCompileFinished();
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        [Test]
        public void ScriptTemplateExecute_ArmsItsScriptWriteWindow()
        {
            EnsureFolder(ScriptProbeFolder);
            var path = ScriptProbeFolder + "/AttrTemplateProbe.cs";
            var op = new CreateScriptFromTemplateOperation();

            BindStep(run: "run_a", step: 0,
                operation: CreateScriptFromTemplateOperation.OperationId, version: 1);
            var result = op.Execute(TemplateContext(TemplateInputs(
                "plain_class", "AttrTemplateProbe", null, ScriptProbeFolder)));

            Assert.That(result.Kind, Is.EqualTo(StepResultKind.Succeeded),
                () => Describe(result));
            Assert.That(BusyAttribution.OpenRecords, Has.Count.EqualTo(1));
            var record = BusyAttribution.OpenRecords[0];
            Assert.That(record.TriggerKind,
                Is.EqualTo(BusyAttribution.Kind.ScriptWrite));
            Assert.That(record.CoveredPaths, Is.EqualTo(new[] { path }));
            Assert.That(record.SawOwnImport, Is.True);

            // The failed-step boundary closes the same window when the
            // induced compile never proves out.
            BusyAttribution.OnStepEnded("run_a", 0, succeeded: false);
            Assert.That(BusyAttribution.OpenRecords, Is.Empty);
        }

        // ── the runner-host seam end to end ──────────────────────────────

        [Test]
        public void OwnedBusyRun_StaysRunningWhileItsStepWaits()
        {
            // SPEC §E3 item 4 through the real tracker: an open causality
            // record explains the busy period — the Run stays Running,
            // the affected step stays Waiting, nothing is suspended.
            var fixture = NewFixture();
            var held = new RunnerHostFixture.ControlledWaitableOperation("test.attr.held");
            fixture.Register(held, 'd');
            var runId = AcceptSingleStepRun(fixture, "test.attr.held");
            Tick(fixture);

            // The step's Operation armed the window before its busy
            // trigger (here: bound by hand, exactly as the step-context
            // factory binds it).
            BusyAttribution.BindStep(runId, 0, 1, "test.attr.held", 1);
            BusyAttribution.Begin(BusyAttribution.Kind.ScriptCompile);
            // The requested cycle's started event is what makes the
            // compiling flag attributable to the window.
            BusyAttribution.OnCompileStarted();
            fixture.Editor.IsCompiling = true;
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
            Tick(fixture);

            Assert.That(
                fixture.Host.Coordinator.StateOf(runId), Is.EqualTo(RunState.Running));
            Assert.That(
                RunnerHostFixture.JournalHas(_root, runId, "run_suspended"), Is.False);
            Assert.That(held.PollCalls, Is.GreaterThan(0),
                "the Waiting step kept being polled through the owned busy");
        }

        [Test]
        public void DegradedWindowRun_SuspendsTheRun()
        {
            // The interleave the window cannot separate: the same Run
            // whose busy was owned a Tick ago suspends once the record
            // can no longer prove the cause.
            var fixture = NewFixture();
            var held = new RunnerHostFixture.ControlledWaitableOperation("test.attr.held2");
            fixture.Register(held, 'd');
            var runId = AcceptSingleStepRun(fixture, "test.attr.held2");
            Tick(fixture);

            BusyAttribution.BindStep(runId, 0, 1, "test.attr.held2", 1);
            BusyAttribution.Begin(BusyAttribution.Kind.AssetImport,
                new[] { "Assets/Probe/ours.png" });
            fixture.Editor.IsUpdating = true;
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
            Tick(fixture);
            Assert.That(
                fixture.Host.Coordinator.StateOf(runId), Is.EqualTo(RunState.Running));

            BusyAttribution.OnAssetChanges(
                new[] { "Assets/Probe/foreign.png" },
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
            Tick(fixture);

            Assert.That(
                fixture.Host.Coordinator.StateOf(runId), Is.EqualTo(RunState.Suspended));
            Assert.That(
                RunnerHostFixture.JournalHas(_root, runId, "run_suspended"), Is.True);
        }

        // ── helpers ──────────────────────────────────────────────────────

        private static void BindStep(
            string run, int step, int attempt = 1,
            string? operation = null, int version = 0) =>
            BusyAttribution.BindStep(run, step, attempt, operation, version);

        private static string AcceptSingleStepRun(
            RunnerHostFixture fixture, string operationId)
        {
            var steps = new[]
            {
                RunnerHostFixture.Step(0, "wait", operationId, 'd',
                    outputTypes: new Dictionary<string, string> { ["done"] = "core.Bool" },
                    idempotency: Idempotency.Idempotent),
            };
            var plan = RunnerHostFixture.Plan(WorkflowId, steps);
            var doc = RunnerHostFixture.Doc(
                WorkflowId,
                new[] { new NodeData { Id = "wait", Operation = operationId, Version = 1 } },
                Array.Empty<ControlEdge>());
            var accepted = fixture.Host.AcceptRun(
                plan, doc, ActorKind.Agent, RunnerHostFixture.Options());
            Assert.IsTrue(accepted.Ok, "accept failed: " + Describe(accepted.Diagnostics));
            return accepted.Value!.RunId;
        }

        private static void Tick(RunnerHostFixture fixture)
        {
            var tick = fixture.Host.Tick();
            Assert.IsTrue(tick.Ok, "Tick failed: " + Describe(tick.Diagnostics));
        }

        private static string Describe(IReadOnlyList<Diagnostic> diagnostics)
        {
            var parts = new List<string>();
            foreach (var diagnostic in diagnostics)
            {
                parts.Add(diagnostic.Code + " " + diagnostic.Message);
            }
            return string.Join("; ", parts);
        }

        private static UnityEngine.Texture2D LoadedAsset() =>
            new UnityEngine.Texture2D(1, 1);

        // The seam-driven op contexts — the per-Operation test fixtures'
        // pattern: no real UPM requests or compiles, the seams record
        // what the op triggers.
        private static UnityStepContext CompileContext() =>
            new UnityStepContext(
                new Dictionary<string, InputValue>(),
                new Dictionary<string, string>(),
                new Dictionary<string, string>
                    { [CompileScriptsOperation.ResultPort] = "core.Json" },
                RunnerHostFixture.Types,
                new RefResolver(),
                new StepChangeRecorder(0, "compile"),
                new StepLogSink(
                    "run", 0, (_, _, _, _) => Result<Unit>.Success(Unit.Value)));

        private static JsonStepContext PackageAddContext(
            string id, JsonValue? resumeToken = null) =>
            new JsonStepContext(
                new Dictionary<string, InputValue>
                {
                    [UnityPackageAddOperation.IdPort] = InputValue.Present(
                        RunnerHostFixture.Json("\"" + id + "\"")),
                },
                new StepChangeRecorder(0, "add"),
                new StepLogSink(
                    "run", 0, (_, _, _, _) => Result<Unit>.Success(Unit.Value)),
                resumeToken);

        private static JsonStepContext PackageRemoveContext(
            string name, JsonValue? resumeToken = null) =>
            new JsonStepContext(
                new Dictionary<string, InputValue>
                {
                    [UnityPackageRemoveOperation.NamePort] = InputValue.Present(
                        RunnerHostFixture.Json("\"" + name + "\"")),
                },
                new StepChangeRecorder(0, "remove"),
                new StepLogSink(
                    "run", 0, (_, _, _, _) => Result<Unit>.Success(Unit.Value)),
                resumeToken);

        private static Dictionary<string, InputValue> ScriptInputs(
            string path, string content) =>
            new Dictionary<string, InputValue>
            {
                [CreateScriptOperation.PathPort] = InputValue.Present(
                    RunnerHostFixture.Json("\"" + path + "\"")),
                [CreateScriptOperation.ContentPort] = InputValue.Present(
                    RunnerHostFixture.Json(
                        Newtonsoft.Json.JsonConvert.SerializeObject(content))),
            };

        private static Dictionary<string, InputValue> TemplateInputs(
            string template, string className, string? ns, string folder)
        {
            var inputs = new Dictionary<string, InputValue>
            {
                [CreateScriptFromTemplateOperation.TemplatePort] =
                    InputValue.Present(
                        RunnerHostFixture.Json("\"" + template + "\"")),
                [CreateScriptFromTemplateOperation.ClassNamePort] =
                    InputValue.Present(
                        RunnerHostFixture.Json("\"" + className + "\"")),
                [CreateScriptFromTemplateOperation.FolderPort] =
                    InputValue.Present(
                        RunnerHostFixture.Json("\"" + folder + "\"")),
            };
            if (ns is not null)
            {
                inputs[CreateScriptFromTemplateOperation.NamespacePort] =
                    InputValue.Present(RunnerHostFixture.Json("\"" + ns + "\""));
            }
            return inputs;
        }

        private static UnityStepContext ScriptCreateContext(
            IReadOnlyDictionary<string, InputValue> inputs) =>
            new UnityStepContext(
                inputs,
                new Dictionary<string, string>
                {
                    [CreateScriptOperation.PathPort] = "unity.AssetPath",
                    [CreateScriptOperation.ContentPort] = "core.String",
                },
                new Dictionary<string, string>
                {
                    [CreateScriptOperation.ScriptPort] =
                        "unity.AssetRef<unity.MonoScript>",
                },
                RunnerHostFixture.Types,
                new RefResolver(),
                new StepChangeRecorder(0, "script"),
                new StepLogSink(
                    "run", 0, (_, _, _, _) => Result<Unit>.Success(Unit.Value)));

        private static UnityStepContext TemplateContext(
            IReadOnlyDictionary<string, InputValue> inputs) =>
            new UnityStepContext(
                inputs,
                new Dictionary<string, string>
                {
                    ["template"] = "core.String",
                    ["className"] = "core.String",
                    ["namespace"] = "core.String",
                    ["folder"] = "unity.AssetPath",
                },
                new Dictionary<string, string>
                {
                    ["script"] = "unity.AssetRef<unity.MonoScript>",
                    ["typeName"] = "unity.TypeName",
                },
                RunnerHostFixture.Types,
                new RefResolver(),
                new StepChangeRecorder(0, "script"),
                new StepLogSink(
                    "run", 0, (_, _, _, _) => Result<Unit>.Success(Unit.Value)));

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

        private static string Describe(StepResult result) =>
            result.Kind +
            (result.Error is null
                ? string.Empty
                : " " + result.Error.Code + " " + result.Error.Message);

        // The seam-driven op context — the AssetImportOperationTests
        // pattern: no real files, the import sink records what the op
        // queues.
        private static UnityStepContext ImportContext(
            string path, JsonValue? resumeToken = null) =>
            new UnityStepContext(
                new Dictionary<string, InputValue>
                {
                    [ImportAssetOperation.PathPort] = InputValue.Present(
                        RunnerHostFixture.Json("\"" + path + "\"")),
                },
                new Dictionary<string, string>
                    { [ImportAssetOperation.PathPort] = "unity.AssetPath" },
                new Dictionary<string, string>
                    { [ImportAssetOperation.AssetPort] = "unity.AssetRef<unity.Object>" },
                RunnerHostFixture.Types,
                new RefResolver(),
                new StepChangeRecorder(0, "import"),
                new StepLogSink(
                    "run", 0, (_, _, _, _) => Result<Unit>.Success(Unit.Value)),
                resumeToken,
                null);

        private sealed class NeverFinishes : IWaitCondition
        {
            internal static readonly NeverFinishes Instance = new NeverFinishes();
            public WaitStatus Check(JsonValue token) => WaitStatus.Pending(token);
        }
    }
}
