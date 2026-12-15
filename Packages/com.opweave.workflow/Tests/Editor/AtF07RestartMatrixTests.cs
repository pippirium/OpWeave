#nullable enable

// T-W4.6-04 [Edit] tests: local:T-W4.6-04:atf07-reconcilable-20x6 case 6 —
// the SPEC §F5 real-Editor-restart row for every one of the 20 standard
// Reconcilable Operations (SPEC §I). One arrange-matrix child Editor parks
// a [op -> hold] Run per Operation on its own Run Store (SPEC §E2), the
// parent kills the process mid-flight and cuts every journal back to the
// bare step_started{step:0}, and one verify-matrix successor Editor folds
// each journal before recovery, runs the real §F4 pass on it and reports
// the journal facts. §F5's restart row then prescribes each verdict:
// Operations whose evidence is file content, a Prefab fingerprint or the
// persisted package state are re-identified and Completed-adopted; the
// session-bound GameObject/Component/instance evidence can never be
// re-proven in a new Editor session and ends NeedsReview; open_contents'
// dead editing session is provably absent and re-executes exactly once.
// No automatic success, no automatic re-execution, no duplicate artifact.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// SPEC §F5 case 6 across a real process boundary: the twenty
    /// Reconcilable Operations each parked mid-flight in a first Editor the
    /// parent kills, resumed in a successor Editor.
    /// </summary>
    [TestFixture]
    [Timeout(3600000)]
    internal sealed class AtF07RestartMatrixTests
    {
        private static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static string CloneDir =>
            Path.Combine(AtF07Matrix.ProbeDir, "project");
        private static string JobDir =>
            Path.Combine(AtF07Matrix.ProbeDir, "job-matrix");
        // The fault-injection matrix's own job directory — the
        // arrange-fault / verify-fault children keep their stores and
        // checkpoints apart from the §F5 case-6 matrix's.
        private static string FaultJobDir =>
            Path.Combine(AtF07Matrix.ProbeDir, "job-fault");

        // The clone's fixture generation stamp: a clone stamped by an
        // older generation — or carrying no stamp at all — cannot be
        // trusted, so it is deleted and rebuilt before reuse. Bump when
        // the matrix fixture the clone must carry changes — including
        // the clone-hygiene contract itself, since a stamped clone
        // built before the generated-folder exclusion is dirty by
        // definition (T-W2.4-11).
        private const string FixtureGeneration = "3";
        private static string GenerationFile =>
            Path.Combine(AtF07Matrix.ProbeDir, "project.generation");

        private const string Entry =
            "OpWeave.UnityAdapter.Tests.InterruptionScenarioEntry.Run";
        private const int CheckpointTimeoutMs = 30 * 60 * 1000;
        private const int VerifyTimeoutMs = 30 * 60 * 1000;
        private const int ChildStopMs = 30000;

        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        private readonly EditorProcessHarness _harness = new EditorProcessHarness();
        private readonly List<EditorProcessHarness.EditorChild> _children =
            new List<EditorProcessHarness.EditorChild>();

        private static JObject? s_verdicts;
        private static string? s_bootstrapError;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            var current = Directory.Exists(CloneDir) &&
                File.Exists(GenerationFile) &&
                File.ReadAllText(GenerationFile).Trim() == FixtureGeneration;
            if (!current)
            {
                if (Directory.Exists(CloneDir))
                {
                    try { Directory.Delete(CloneDir, recursive: true); }
                    catch (Exception)
                    {
                        // A still-held file stays; the re-clone below merges
                        // the fresh project over the leftovers.
                    }
                }
                Directory.CreateDirectory(CloneDir);
                // The exclusion keeps the parent's generated fixture
                // trees out of the raw copy — residue under the source's
                // Assets/ otherwise reaches the child as an occupied
                // never-overwrite target (OW-UNITY-005, T-W2.4-11).
                EditorProcessHarness.CloneProject(
                    ProjectRoot, CloneDir, AtF07Matrix.CloneExcludedFolders);
            }
            // The fail-closed residue guarantee on every path: a stamped
            // clone REUSED across suite runs still carries what its own
            // arrange/verify children generated — the same OW-UNITY-005
            // fatal for the next arrange child as parent residue is.
            EditorProcessHarness.ScrubProjectDirectories(
                CloneDir, AtF07Matrix.CloneExcludedFolders);
            if (!current)
            {
                // Stamped only after the clone is built and scrubbed, so
                // a later run never reads a dirty clone as current.
                File.WriteAllText(GenerationFile, FixtureGeneration, s_utf8);
            }
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var child in _children)
            {
                try
                {
                    if (child.Process.HasExited)
                    {
                        continue;
                    }
                    var stop = Path.Combine(child.JobDir, "child.stop");
                    try { File.WriteAllText(stop, "stop", s_utf8); }
                    catch (Exception) { /* best effort */ }
                    if (!child.Process.WaitForExit(ChildStopMs))
                    {
                        child.Process.Kill();
                        child.Process.WaitForExit(ChildStopMs);
                    }
                }
                catch (Exception)
                {
                    // Best effort: a leaked child dies with the test Editor.
                }
                finally
                {
                    child.Process.Dispose();
                }
            }
            _children.Clear();
        }

        private EditorProcessHarness.EditorChild Launch(
            string scenario, string exitMode, string tag) =>
            Launch(scenario, exitMode, tag, JobDir);

        private EditorProcessHarness.EditorChild Launch(
            string scenario, string exitMode, string tag, string jobDir)
        {
            var lockFile = Path.Combine(CloneDir, "Temp", "UnityLockfile");
            if (File.Exists(lockFile))
            {
                try { File.Delete(lockFile); }
                catch (Exception) { /* the child reports its own stale lock */ }
            }
            var environment = new Dictionary<string, string>
            {
                [EditorProcessHarness.ScenarioEnvVar] = scenario,
                [EditorProcessHarness.JobDirEnvVar] = jobDir,
                [EditorProcessHarness.StoreEnvVar] = jobDir,
                [EditorProcessHarness.ExitModeEnvVar] = exitMode,
            };
            var child = _harness.Launch(
                CloneDir, Entry, Path.Combine(jobDir, "child-" + tag + ".log"),
                environment);
            child.JobDir = jobDir;
            _children.Add(child);
            return child;
        }

        // The one batched restart: arrange child parks all twenty Runs,
        // the parent kills it, cuts every journal to step_started{step:0}
        // and the verify successor recovers them all. Runs once — every
        // test case reads the cached verdicts.json.
        private void EnsureRun()
        {
            if (s_verdicts is not null)
            {
                return;
            }
            // A failed bootstrap leaves the recorded error for every later
            // case — the real arrange/verify failure, never a missing
            // verdicts.json null-reference.
            if (s_bootstrapError is not null)
            {
                Assert.Fail(s_bootstrapError);
            }
            try
            {
                RunBootstrap();
            }
            catch (Exception e)
            {
                s_bootstrapError = e.ToString();
                throw;
            }
        }

        private void RunBootstrap()
        {
            // A previous run's job residue — the store-* roots carry
            // parked Runs and dead-owner lock records a new arrange
            // child would recover or queue behind — never survives into
            // this run; everything under JobDir is regenerated here.
            if (Directory.Exists(JobDir))
            {
                try { Directory.Delete(JobDir, recursive: true); }
                catch (Exception)
                {
                    // A still-held file stays; every output below is
                    // rewritten and stale stores are the only hazard —
                    // the children are dead before this point.
                }
            }
            Directory.CreateDirectory(JobDir);

            // The local Git fixture repository: created by the test, tags
            // created (and for case 5 moved) locally, no external remote —
            // the dep is the Git URL form per T-W2.12-05.
            var (tagged, head) = AtF07Matrix.EnsureGitFixture();
            File.WriteAllText(
                Path.Combine(JobDir, "matrix.json"),
                new JObject
                {
                    // The dep requests a full commit SHA: a tag request
                    // cannot carry the persisted expected commit §G8.1
                    // requires for Completed after a restart either.
                    ["dep"] = AtF07Matrix.GitDep(tagged),
                    ["tagged"] = tagged,
                    ["head"] = head,
                }.ToString(Newtonsoft.Json.Formatting.None), s_utf8);

            // A previous bootstrap's children (the other matrix's, or a
            // failed earlier run's) leave their generated asset tree in
            // the clone — a script cell's .cs is a stale global-namespace
            // type the next child cannot compile past (CS0101) and every
            // product is an OW-UNITY-005 occupied path.
            EditorProcessHarness.ScrubProjectDirectories(
                CloneDir, AtF07Matrix.CloneExcludedFolders);

            var arrange = Launch("arrange-matrix", "block", "arrange");
            var checkpointText = EditorProcessHarness.WaitForFileContent(
                Path.Combine(JobDir, "checkpoint.json"), CheckpointTimeoutMs,
                watchedProcess: arrange.Process);
            Assert.IsNotNull(
                checkpointText,
                "the arrange-matrix child never wrote checkpoint.json; " +
                "fatal: " + Fatal() + "; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            var runs = (JObject)JObject.Parse(checkpointText!)["runs"]!;
            EditorProcessHarness.KillAndWait(arrange, ChildStopMs);

            // The real interruption: every parked Run's journal ends at the
            // bare step_started{step:0} — the mid-Execute restart of §F5
            // case 6 — and the killed child's owner locks die with it.
            foreach (var key in AtF07Matrix.OpKeys)
            {
                var runId = (string)runs[key]!;
                var journal = Path.Combine(
                    JobDir, "store-" + key, "Runs", runId, "journal.ndjson");
                Assert.IsTrue(File.Exists(journal),
                    key + ": the arrange child's journal is missing");
                var lines = File.ReadAllLines(journal);
                var cut = -1;
                for (var i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Contains("\"type\":\"step_started\"") &&
                        lines[i].Contains("\"step\":0"))
                    {
                        cut = i;
                        break;
                    }
                }
                Assert.GreaterOrEqual(cut, 0,
                    key + ": the arrange journal never recorded " +
                    "step_started{0}: " + string.Join(" | ", lines));
                File.WriteAllText(
                    journal,
                    string.Join("\n", lines.Take(cut + 1)) + "\n", s_utf8);
            }

            var verify = Launch("verify-matrix", "exit", "verify");
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(verify, VerifyTimeoutMs),
                "the verify-matrix child did not exit; output: " +
                EditorProcessHarness.ChildOutput(verify));
            var verdictText = EditorProcessHarness.WaitForFileContent(
                Path.Combine(JobDir, "verdicts.json"), 30000,
                watchedProcess: verify.Process);
            Assert.IsNotNull(
                verdictText,
                "the verify-matrix child never wrote verdicts.json; " +
                "fatal: " + Fatal() + "; output: " +
                EditorProcessHarness.ChildOutput(verify));
            s_verdicts = JObject.Parse(verdictText!);
        }

        private static string Fatal()
        {
            var path = Path.Combine(JobDir, "fatal.txt");
            return File.Exists(path) ? File.ReadAllText(path) : "<none>";
        }

        private static IEnumerable<string> Ops() => AtF07Matrix.OpKeys;

        // ══ T-W4.6-14 fault-injection restart matrix ════════════════════
        //
        // The coverage manifest's process-mode cells for the eleven
        // Idempotent mutation Operations and the two package Operations:
        // the arrange-fault child parks (or, for preflight, only accepts)
        // one [op -> hold] Run per (Operation, fault point) entry on its
        // own store, the parent kills the child, applies each entry's
        // journal/state cut and the verify-fault successor folds,
        // recovers and settles every Run. Verdicts are uniform for the
        // Idempotent set: every boundary tail re-executes or resumes to
        // exactly one step_succeeded{0} — never a NeedsReview, never a
        // false Completed, never a duplicate; the package Operations keep
        // their §F5/pre-state view semantics per cell.

        private static JObject? s_faultVerdicts;
        private static string? s_faultError;

        // The manifest's process cells: every fault point of the
        // restart-mode axis for the waitable keys — the other keys run
        // only the fault points the harness can honestly produce.
        private static readonly string[] FaultPoints =
        {
            "preflight", "journal-append", "pre-mutation", "post-mutation",
            "outcome-publish", "cache-write", "process-kill",
        };

        // The five Idempotent keys whose plan inputs bind a scene-object
        // GameObjectRef/PrefabInstanceRef: the arrange child bakes the
        // session-scoped globalId/handle keys into the parked plan, and
        // the successor Editor's re-prepped objects carry different
        // ones — the §G2 cross-check refuses every re-execution with
        // OW-UNITY-002, so only the parked-tail resume cells run for
        // these keys; the manifest marks the rest "unsupported".
        private static readonly string[] RefBoundKeys =
        {
            "go.set_parent", "transform.set", "property.set",
            "prefab.apply_overrides", "prefab.revert_overrides",
        };

        // The five distinct injections a non-waitable Idempotent key
        // runs: the pre-mutation and post-mutation cells would cut the
        // SAME bare step_started{0} tail a mid-Execute kill leaves — one
        // durable tail shape, so the process-kill cell stands for all
        // three and the manifest marks the other two as the same
        // injection rather than claiming three fault points.
        private static readonly string[] NonWaitableFaults =
        {
            "preflight", "journal-append", "outcome-publish",
            "cache-write", "process-kill",
        };

        // The Reconcilable set's executed fault cells: the parked-tail
        // pair. A cut back to step_started{0} re-judges a step whose
        // evidence or refs are session-bound — the §F5 case-6 boundary
        // already proves those verdicts.
        private static readonly string[] ParkedTailFaults =
        {
            "journal-append", "cache-write",
        };

        private static string[] FaultKeys =>
            AtF07Matrix.IdempotentKeys
                .Concat(AtF07Matrix.OpKeys)
                .ToArray();

        // The fault points the harness runs per key — the manifest's
        // process cells mirror this table exactly.
        internal static string[] FaultsFor(string key)
        {
            if (RefBoundKeys.Contains(key))
            {
                return ParkedTailFaults;
            }
            if (AtF07Matrix.OpKeys.Contains(key))
            {
                return FaultWaitable(key) ? FaultPoints : ParkedTailFaults;
            }
            return FaultWaitable(key) ? FaultPoints : NonWaitableFaults;
        }

        // The store directory and spec-entry id for one (key, fault)
        // cell — "--" not ":": store-<id> is a real directory name and
        // the host filesystem forbids colons.
        private static string FaultId(string key, string fault) =>
            key + "--" + fault;

        private static bool FaultWaitable(string key) =>
            key == "package.add" || key == "package.remove" ||
            key == "asset.import";

        // The step_started{0} count the verify child must report: a
        // parked-tail cell resumes without re-executing step 0 (one
        // record), a cut tail re-executes it once (two) — except the
        // package process-kill rows, where the post-state views let
        // Reconcile adopt the landed request and no second start ever
        // happens.
        private static int ExpectedStarts(string key, string fault) =>
            fault switch
            {
                "pre-mutation" => 2,
                "post-mutation" or "outcome-publish" =>
                    FaultWaitable(key) ? 1 : 2,
                "process-kill" =>
                    key is "package.add" or "package.remove" ? 1 : 2,
                _ => 1,
            };

        // The step_succeeded{0} count the verify child must report:
        // every cell's step lands its durable outcome exactly once —
        // except the package PRE-STATE cells, whose (re-)issued request
        // re-parks at its own step_waiting{0} under the pre-state views:
        // the fake view never reports the request landed, so the step
        // is started, parked, and publishes no false outcome.
        private static int ExpectedSucceeded(string key, string fault) =>
            (key is "package.add" or "package.remove") &&
                (fault == "preflight" || fault == "pre-mutation") ? 0 : 1;

        private static IEnumerable<TestCaseData> FaultCells()
        {
            foreach (var key in FaultKeys)
            {
                foreach (var fault in FaultsFor(key))
                {
                    yield return new TestCaseData(key, fault)
                        .SetName(key + " " + fault);
                }
            }
        }

        private void EnsureFaultRun()
        {
            if (s_faultVerdicts is not null)
            {
                return;
            }
            if (s_faultError is not null)
            {
                Assert.Fail(s_faultError);
            }
            try
            {
                RunFaultBootstrap();
            }
            catch (Exception e)
            {
                s_faultError = e.ToString();
                throw;
            }
        }

        private void RunFaultBootstrap()
        {
            if (Directory.Exists(FaultJobDir))
            {
                try { Directory.Delete(FaultJobDir, recursive: true); }
                catch (Exception)
                {
                    // A still-held file stays; every output below is
                    // rewritten and stale stores are the only hazard.
                }
            }
            Directory.CreateDirectory(FaultJobDir);

            var (tagged, head) = AtF07Matrix.EnsureGitFixture();
            var entries = new JArray();
            foreach (var key in FaultKeys)
            {
                foreach (var fault in FaultsFor(key))
                {
                    entries.Add(new JObject
                    {
                        ["id"] = FaultId(key, fault),
                        ["key"] = key,
                        ["fault"] = fault,
                    });
                }
            }
            File.WriteAllText(
                Path.Combine(FaultJobDir, "fault-spec.json"),
                new JObject
                {
                    ["dep"] = AtF07Matrix.GitDep(tagged),
                    ["tagged"] = tagged,
                    ["head"] = head,
                    ["entries"] = entries,
                }.ToString(Newtonsoft.Json.Formatting.None), s_utf8);

            // Same residue guarantee as RunBootstrap — whichever matrix
            // ran first leaves its generated tree behind, and a script
            // cell's .cs in the clone is a CS0101 the arrange/verify
            // children could not compile past.
            EditorProcessHarness.ScrubProjectDirectories(
                CloneDir, AtF07Matrix.CloneExcludedFolders);

            var arrange = Launch(
                "arrange-fault", "block", "arrange-fault", FaultJobDir);
            var checkpointText = EditorProcessHarness.WaitForFileContent(
                Path.Combine(FaultJobDir, "fault-runs.json"),
                CheckpointTimeoutMs, watchedProcess: arrange.Process);
            Assert.IsNotNull(
                checkpointText,
                "the arrange-fault child never wrote fault-runs.json; " +
                "fatal: " + FaultFatal() + "; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            var runs = (JObject)JObject.Parse(checkpointText!)["runs"]!;
            EditorProcessHarness.KillAndWait(arrange, ChildStopMs);

            // The real interruption: each entry's journal or cache takes
            // the fault point's cut — the durable tail a killed
            // mid-Execute step leaves (a bare step_started{step:0}), a
            // torn record the §F3 reader drops, or a torn state.json
            // under an intact journal. Waitable boundary cells keep
            // their parked step_waiting{0} tail — the kill landed inside
            // the request's flight.
            foreach (var key in FaultKeys)
            {
                foreach (var fault in FaultsFor(key))
                {
                    var runId = (string)runs[FaultId(key, fault)]!;
                    var runDir = Path.Combine(
                        FaultJobDir, "store-" + FaultId(key, fault),
                        "Runs", runId);
                    var journal = Path.Combine(runDir, "journal.ndjson");
                    Assert.IsTrue(File.Exists(journal),
                        key + "/" + fault +
                        ": the arrange child's journal is missing");
                    switch (fault)
                    {
                        case "preflight":
                            break;
                        case "journal-append":
                            File.AppendAllText(journal,
                                "{\"seq\":999,\"ts\":" +
                                "\"2026-11-06T00:00:00.000Z\",\"type\":" +
                                "\"step_waiting\",\"step\":0,\"until" +
                                "\":\"de");
                            break;
                        case "pre-mutation":
                        case "process-kill":
                            CutToStarted(journal, key + "/" + fault);
                            break;
                        case "post-mutation":
                        case "outcome-publish":
                            if (!FaultWaitable(key))
                            {
                                CutToStarted(journal, key + "/" + fault);
                            }
                            if (fault == "outcome-publish")
                            {
                                // A torn outcome record — cut before the
                                // "step" member lands so the verify child's
                                // step_succeeded{0} count reads only the
                                // real re-executed outcome, never the torn
                                // bytes the fold dropped.
                                File.AppendAllText(journal,
                                    "{\"seq\":999,\"ts\":" +
                                    "\"2026-11-06T00:00:00.000Z\",\"type\"" +
                                    ":\"step_succeeded\",\"st");
                            }
                            break;
                        case "cache-write":
                            File.WriteAllText(
                                Path.Combine(runDir, "state.json"),
                                "{\"version\":1,\"state\":\"R", s_utf8);
                            break;
                    }
                }
            }

            var verify = Launch(
                "verify-fault", "exit", "verify-fault", FaultJobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(verify, VerifyTimeoutMs),
                "the verify-fault child did not exit; output: " +
                EditorProcessHarness.ChildOutput(verify));
            var verdictText = EditorProcessHarness.WaitForFileContent(
                Path.Combine(FaultJobDir, "fault-verdicts.json"), 30000,
                watchedProcess: verify.Process);
            Assert.IsNotNull(
                verdictText,
                "the verify-fault child never wrote fault-verdicts.json; " +
                "fatal: " + FaultFatal() + "; output: " +
                EditorProcessHarness.ChildOutput(verify));
            s_faultVerdicts = JObject.Parse(verdictText!);
        }

        private static string FaultFatal()
        {
            var path = Path.Combine(FaultJobDir, "fatal.txt");
            return File.Exists(path) ? File.ReadAllText(path) : "<none>";
        }

        private static void CutToStarted(string journal, string because)
        {
            var lines = File.ReadAllLines(journal);
            var cut = -1;
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("\"type\":\"step_started\"") &&
                    lines[i].Contains("\"step\":0"))
                {
                    cut = i;
                    break;
                }
            }
            Assert.GreaterOrEqual(cut, 0,
                because + ": the arrange journal never recorded " +
                "step_started{0}: " + string.Join(" | ", lines));
            File.WriteAllText(
                journal,
                string.Join("\n", lines.Take(cut + 1)) + "\n", s_utf8);
        }

        // ══ The manifest's process cells: the uniform negative contract
        // ══ across a real Editor kill + restart — recovery held the
        // ══ dead child's exclusion, the Run continued, step 0's durable
        // ══ outcome lands exactly once, never a NeedsReview, never a
        // ══ false Completed, never a duplicate. A parked-tail cell
        // ══ resumes without re-executing step 0 (one step_started); a
        // ══ cut tail re-executes it exactly once (two) — except the
        // ══ package process-kill rows, where the post-state views let
        // ══ Reconcile adopt the landed request, and the package
        // ══ pre-state cells, whose re-executed step re-parks at its own
        // ══ mid-request wait — started, parked, no false outcome. A
        // ══ preflight cell's never-started Run is adopted at its
        // ══ Queued position instead — SPEC §F4 journals no run_resumed
        // ══ for a Run that never ran — and the start gate drives it
        // ══ once.
        [TestCaseSource(nameof(FaultCells))]
        public void FaultMatrix_RealProcessRestart(string key, string fault)
        {
            EnsureFaultRun();
            var id = FaultId(key, fault);
            var verdict = (JObject)s_faultVerdicts![id]!;
            Assert.IsNotNull(verdict,
                id + ": the verify-fault child wrote no verdict");
            Assert.IsNull(
                verdict["error"]?.ToString(),
                id + ": the verify-fault child threw: " + verdict["error"]);
            Assert.IsTrue(
                verdict.Value<bool?>("recoveryOk") == true,
                id + ": the recovery pass failed: " + verdict);
            Assert.IsTrue(verdict.Value<bool>("exclusionHeld"),
                id + ": the dead child's exclusion was taken over");
            Assert.AreEqual(fault != "preflight",
                verdict.Value<bool>("runResumed"),
                id + ": a mid-flight tail journals run_resumed; the " +
                "preflight cell's never-started Run is adopted-queued " +
                "— §F4 writes no run_resumed for it: " + verdict);
            Assert.IsFalse(verdict.Value<bool>("stepNeedsReview"),
                id + ": a manifest process cell never reviews: " + verdict);
            Assert.AreEqual("Running", verdict.Value<string>("state"),
                id + ": the recovered Run must re-park at the hold: " +
                verdict);
            Assert.AreEqual(
                ExpectedSucceeded(key, fault),
                verdict.Value<int>("stepSucceeded"),
                id + ": step_succeeded{0} lands at most once — " +
                "never a duplicate: " + verdict);
            Assert.AreEqual(
                ExpectedStarts(key, fault),
                verdict.Value<int>("stepStarted"),
                id + ": step_started{0} count — a parked-tail cell " +
                "resumes without re-executing, a cut tail re-executes " +
                "exactly once: " + verdict);
        }

        // ══ SPEC §F5 case 6: a real Editor restart. File-identity and
        // ══ persisted evidence re-identify the product → Completed-adopted;
        // ══ session-bound evidence can never be re-proven → NeedsReview;
        // ══ open_contents' dead session is provably absent → one re-exec.
        [TestCaseSource(nameof(Ops))]
        public void Case6_RealEditorRestart(string key)
        {
            EnsureRun();
            var verdict = (JObject)s_verdicts![key]!;
            Assert.IsNotNull(verdict, key + ": the verify child wrote no verdict");
            Assert.IsNull(
                verdict["error"]?.ToString(),
                key + ": the verify child threw: " + verdict["error"]);
            Assert.IsTrue(
                verdict.Value<bool?>("recoveryOk") == true,
                key + ": the recovery pass failed: " + verdict);
            switch (AtF07Matrix.RestartVerdict(key))
            {
                case MatrixVerdict.Review:
                    Assert.AreEqual(
                        "NeedsReview", verdict.Value<string>("state"),
                        key + ": session-bound evidence can never be " +
                        "re-proven after a real restart");
                    Assert.IsTrue(
                        verdict.Value<bool>("stepNeedsReview"),
                        key + ": the Unknown verdict must journal " +
                        "step_needs_review{step:0}");
                    Assert.IsFalse(
                        verdict.Value<bool>("runResumed"),
                        key + ": a review-needed resume never journals " +
                        "run_resumed — no automatic re-execution");
                    break;
                case MatrixVerdict.Adopted:
                    Assert.IsTrue(
                        verdict.Value<bool>("succeededReconciled"),
                        key + ": the persisted evidence row held across the " +
                        "restart — step_succeeded{step:0} reconciled:true; " +
                        "verdict: " + verdict);
                    Assert.AreEqual(
                        "Running", verdict.Value<string>("state"),
                        key + ": the adopted Run must continue to the " +
                        "parked hold");
                    break;
                default:
                    Assert.IsTrue(
                        verdict.Value<bool>("runResumed"),
                        key + ": the provably-absent session resumes the Run");
                    Assert.IsTrue(
                        verdict.Value<int>("stepSucceeded") >= 1,
                        key + ": the re-executed open_contents reaches " +
                        "step_succeeded{step:0}");
                    Assert.AreEqual(
                        "Running", verdict.Value<string>("state"),
                        key + ": the re-executed Run re-parks at the hold");
                    break;
            }
        }
    }
}
