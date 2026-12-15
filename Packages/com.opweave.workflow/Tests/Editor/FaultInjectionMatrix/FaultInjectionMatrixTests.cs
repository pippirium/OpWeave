#nullable enable

// T-W4.6-14 [Edit] tests: local:T-W4.6-14:idempotent-matrix — the
// mutation-boundary interruption rows of the coverage manifest for the
// eleven Idempotent mutation Operations (SPEC §I) the §F5 six-case
// Reconcilable matrix does not reach. A Run parked mid-flight
// ([op -> hold]) has its journal cut to the durable tail each fault
// point produces — pre-mutation restores the provable pre-state,
// post-mutation leaves the applied effect, outcome-publish loses the
// step_succeeded record — then a rebuilt host drives the real recovery
// pass under both in-domain restart modes: same-session (the
// domain-reload boundary — the host is rebuilt but the Editor session
// id survives, so session-bound evidence stays provable) and
// new-session (a fresh session id, journal session staleness applies).
// Every Idempotent row's verdict is uniform: re-execute exactly once,
// the effect held exactly once — never a NeedsReview, never a false
// Completed, never a duplicate — except the two path-moving keys:
// unity.gameobject.set_parent reparents its target and
// unity.property.set(m_Name) renames it, so the Operation's own
// durable effect moves the object off the hierarchy path the parked
// plan's fully-keyed GameObjectRef records. On the applied world the
// re-executed step's input decode fails the SPEC §G2 channel-agreement
// cross-check OW-UNITY-002 deterministically — the manifest records
// those cells "refused": the Run resumes, the step is refused exactly
// once before it can re-apply anything, and the Run ends failed.
// The Waitable unity.asset.import adds the mid-wait resume rows
// through its gate-file wait seam.
// unity.script.compile's cells are deferred to T-W4.6-15's
// compile-boundary machinery, as the manifest's "s":"deferred" marks.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    [TestFixture]
    internal sealed class FaultInjectionMatrixTests
    {
        private readonly List<RunnerHostFixture> _fixtures =
            new List<RunnerHostFixture>();
        private readonly List<OpWeaveRunnerHost> _hosts =
            new List<OpWeaveRunnerHost>();
        private string? _key;

        [TearDown]
        public void TearDown()
        {
            foreach (var host in _hosts)
            {
                host.Dispose();
            }
            _hosts.Clear();
            foreach (var fixture in _fixtures)
            {
                fixture.Dispose();
            }
            _fixtures.Clear();
            AtF07Matrix.ClearImportGate();
            foreach (var go in UnityEngine.Object.FindObjectsByType<GameObject>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (go == null)
                {
                    continue;
                }
                if (go.name.StartsWith("Atf07M", StringComparison.Ordinal))
                {
                    UnityEngine.Object.DestroyImmediate(go);
                }
            }
            AtF07Matrix.EnsureBaseScene();
            var folder = AtF07Matrix.Folder;
            if (AssetDatabase.IsValidFolder(folder))
            {
                AssetDatabase.DeleteAsset(folder);
                AssetDatabase.Refresh();
            }
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        // ── Fixtures ────────────────────────────────────────────────────

        private string Store =>
            AtF07Matrix.StoreRootFor("mut-" + _key! + "-" + TestContext
                .CurrentContext.Test.ID);

        private static void CleanStoreRoot(string root)
        {
            var obtained = RunLockHandoff.TryObtain(root);
            if (obtained.Ok && obtained.Value is { } held)
            {
                if (!held.Release().Ok)
                {
                    held.Dispose();
                }
            }
            RunLockHandoff.Clear(root);
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); }
                catch (Exception) { /* a still-held file stays for the next run */ }
            }
        }

        private RunnerHostFixture NewFixture()
        {
            var fixture = new RunnerHostFixture(Store);
            _fixtures.Add(fixture);
            AtF07Matrix.RegisterIdempotent(fixture);
            return fixture;
        }

        // The recovery driver per restart mode: a fresh fixture (new
        // session id — the Editor-restart boundary) or a rebuilt host on
        // the arranging fixture's session (the domain-reload boundary).
        // The clock-owning fixture rides along — Settle advances it per
        // tick. New-session disposes the arranging fixture BEFORE its
        // successor is built: the parked Run's coordinator.lock is opened
        // share-mode-0, so an undisposed before.Host makes the recovery
        // pass report the exclusion not held (and before is dropped from
        // _fixtures so no host is disposed twice).
        private (RunnerHostFixture Fixture, OpWeaveRunnerHost Host)
            RecoveryHost(RunnerHostFixture before, bool sameSession)
        {
            if (sameSession)
            {
                before.Host.Dispose();
                var host = AtF07Matrix.SameSessionHost(before);
                _hosts.Add(host);
                return (before, host);
            }
            _fixtures.Remove(before);
            before.Dispose();
            var next = NewFixture();
            return (next, next.Host);
        }

        // ── Driving ─────────────────────────────────────────────────────

        // Every Idempotent key (the waitable asset.import drives its own
        // resume rows below) at both in-domain restart modes.
        private static IEnumerable<TestCaseData> OpRows()
        {
            foreach (var key in AtF07Matrix.IdempotentKeys
                    .Where(k => k != "asset.import"))
            {
                foreach (var same in new[] { true, false })
                {
                    yield return new TestCaseData(key, same)
                        .SetName(key + (same ? " same-session"
                            : " new-session"));
                }
            }
        }

        // The manifest fault point one cut-tail row injects, carried in
        // the TestCaseData so the manifest consistency check derives
        // this suite's (key, fault, mode) coverage from these members
        // instead of mirroring them.
        private static IEnumerable<TestCaseData> CutRows(string fault) =>
            OpRows().Select(d =>
                new TestCaseData(d.Arguments[0], fault, d.Arguments[1])
                {
                    TestName = d.TestName + " " + fault,
                });

        internal static IEnumerable<TestCaseData> PreMutationRows() =>
            CutRows("pre-mutation");
        internal static IEnumerable<TestCaseData> PostMutationRows() =>
            CutRows("post-mutation");
        internal static IEnumerable<TestCaseData> OutcomePublishRows() =>
            CutRows("outcome-publish");

        // asset.import's dedicated rows: the waiting tail covers the
        // manifest's mid-request cells (post-mutation, outcome-publish —
        // and the same-session domain-reload cell), the started tail its
        // pre-mutation cells. The mode axis the check reads is this
        // member — one per method so a dropped row is a dropped cell.
        private static IEnumerable<TestCaseData> AssetImportModes(string phase) =>
            new[] { true, false }.Select(same =>
                new TestCaseData(same).SetName(
                    "asset.import" +
                    (same ? " same-session" : " new-session") +
                    " " + phase));

        internal static IEnumerable<TestCaseData> AssetImportWaitingRows() =>
            AssetImportModes("waiting-tail");
        internal static IEnumerable<TestCaseData> AssetImportStartedRows() =>
            AssetImportModes("started-tail");

        // The two path-moving keys whose applied-world cells the
        // manifest records "refused": the op's own mutation moves the
        // target off the baked ref's recorded hierarchy path.
        private static readonly string[] MovedTargetKeys =
            { "go.set_parent", "property.set" };

        // The uniform Idempotent verdict: run_resumed, the step reaches
        // step_succeeded{step:0} exactly once, the Run re-parks at the
        // hold — and the world check proves the effect landed exactly
        // once.
        private static void AssertReexecuted(
            string root, OpWeaveRunnerHost host, string runId, string because)
        {
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(root, runId,
                    "\"type\":\"run_resumed\""),
                because + ": the Idempotent row resumes; journal: " +
                string.Join(" | ", AtF07Matrix.Lines(root, runId)));
            Assert.AreEqual(1,
                AtF07Matrix.Lines(root, runId).Count(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0")),
                because + ": the step succeeds exactly once — never a " +
                "duplicate outcome record");
            Assert.IsFalse(
                RunnerHostFixture.JournalHas(root, runId,
                    "\"type\":\"step_needs_review\""),
                because + ": an Idempotent row never reviews");
            Assert.AreEqual(
                RunState.Running, host.Coordinator.StateOf(runId),
                because + ": the re-executed Run must re-park at the hold");
        }

        // The refused cell's honest verdict: run_resumed journaled, the
        // re-executed step is refused OW-UNITY-002 exactly once before
        // its own start record, no durable step outcome ever lands, and
        // the Run ends failed deterministically — never a NeedsReview,
        // never a second applied effect.
        private static void AssertRefused(
            string root, OpWeaveRunnerHost host, string runId, string because)
        {
            var lines = AtF07Matrix.Lines(root, runId);
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(root, runId,
                    "\"type\":\"run_resumed\""),
                because + ": the NotApplied verdict resumes the Run; " +
                "journal: " + string.Join(" | ", lines));
            Assert.AreEqual(1,
                lines.Count(l =>
                    l.Contains("\"type\":\"step_failed\"") &&
                    l.Contains("\"step\":0") &&
                    l.Contains("OW-UNITY-002")),
                because + ": the re-executed step is refused exactly " +
                "once — the §G2 path cross-check; journal: " +
                string.Join(" | ", lines));
            Assert.AreEqual(0,
                lines.Count(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0")),
                because + ": no durable step outcome ever lands — the " +
                "refused re-execution applies nothing twice");
            Assert.AreEqual(1,
                lines.Count(l =>
                    l.Contains("\"type\":\"step_started\"") &&
                    l.Contains("\"step\":0")),
                because + ": the refusal lands before the re-executed " +
                "step's own start record — only the original attempt " +
                "started; journal: " + string.Join(" | ", lines));
            Assert.IsFalse(
                RunnerHostFixture.JournalHas(root, runId,
                    "\"type\":\"step_needs_review\""),
                because + ": a deterministic refusal never reviews");
            Assert.AreEqual(
                RunState.Failed, host.Coordinator.StateOf(runId),
                because + ": the refused Run ends failed — never a " +
                "false success; journal: " + string.Join(" | ", lines));
        }

        // Drive a resumed Run to its terminal state — the refused
        // cells end failed inside the re-executed step's input decode,
        // so the refusal lands within the first ticks after resume.
        private static void DrainToTerminal(
            RunnerHostFixture fixture, OpWeaveRunnerHost host, string runId)
        {
            for (var i = 0; i < 40 &&
                    host.Coordinator.StateOf(runId) is not (
                        RunState.Failed or RunState.Succeeded or
                        RunState.Cancelled or RunState.NeedsReview); i++)
            {
                fixture.Clock.Advance(TimeSpan.FromSeconds(1));
                var tick = host.Tick();
                Assert.IsTrue(tick.Ok,
                    "tick failed: " + AtF07Matrix.Describe(tick.Diagnostics));
            }
        }

        // Cut the journal back to the bare step_started{0} line plus a
        // torn record — the §F3 reader drops the torn tail (OW-STORE-002)
        // and recovery sees only the durable prefix.
        private static void TornTail(string root, string runId)
        {
            var lines = AtF07Matrix.Lines(root, runId);
            var cut = -1;
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("\"type\":\"step_succeeded\"") &&
                    lines[i].Contains("\"step\":0"))
                {
                    cut = i;
                    break;
                }
            }
            Assert.GreaterOrEqual(cut, 0,
                "the journal never recorded step_succeeded{0}: " +
                string.Join(" | ", lines));
            // The complete step_succeeded line is GONE — the publish
            // died mid-write; only its torn bytes remain at the tail.
            File.WriteAllText(
                RunnerHostFixture.JournalPath(root, runId),
                string.Join("\n", lines.Take(cut)) + "\n" +
                "{\"seq\":999,\"ts\":\"2026-11-06T00:00:00.000Z\",\"type\":" +
                "\"step_succeeded\",\"step\":0,\"attem",
                AtF07Matrix.Utf8);
        }

        // ── The rows ────────────────────────────────────────────────────

        // post-mutation: durable tail = bare step_started{0}, world
        // applied — the Operation's mutation ran but its outcome never
        // journaled. Idempotent → re-execute once, effect held once.
        [TestCaseSource(nameof(PostMutationRows))]
        public void PostMutation_AppliedWorld_ReexecutesOnce(
            string key, string fault, bool sameSession)
        {
            _key = key;
            AtF07Matrix.EnsureBaseScene();
            var root = Store;
            CleanStoreRoot(root);
            var op = AtF07Matrix.MutSpec(key);
            var before = NewFixture();
            op.Prep();
            var runId = AtF07Matrix.Park(before, op, Idempotency.Idempotent);
            op.Applied();
            AtF07Matrix.TruncateStarted(root, runId);
            var (fixture, host) = RecoveryHost(before, sameSession);
            AtF07Matrix.Recover(host);
            if (MovedTargetKeys.Contains(key))
            {
                // The op's own applied effect moved the target off the
                // baked ref's path — the re-executed step is refused
                // OW-UNITY-002 and the Run ends failed deterministically.
                DrainToTerminal(fixture, host, runId);
                AssertRefused(root, host, runId, key + " " + fault);
            }
            else
            {
                AtF07Matrix.Settle(host, fixture, root, runId);
                AssertReexecuted(root, host, runId, key + " " + fault);
            }
            op.AfterC1?.Invoke();
        }

        // pre-mutation: durable tail = bare step_started{0}, world back
        // to the provable pre-state — the interruption landed before the
        // mutation. Re-execute once; the effect appears exactly once.
        [TestCaseSource(nameof(PreMutationRows))]
        public void PreMutation_UnappliedWorld_ReexecutesOnce(
            string key, string fault, bool sameSession)
        {
            _key = key;
            AtF07Matrix.EnsureBaseScene();
            var root = Store;
            CleanStoreRoot(root);
            var op = AtF07Matrix.MutSpec(key);
            var before = NewFixture();
            op.Prep();
            var runId = AtF07Matrix.Park(before, op, Idempotency.Idempotent);
            op.Applied();
            AtF07Matrix.TruncateStarted(root, runId);
            op.Unapply?.Invoke();
            var (fixture, host) = RecoveryHost(before, sameSession);
            AtF07Matrix.Recover(host);
            AtF07Matrix.Settle(host, fixture, root, runId);
            AssertReexecuted(root, host, runId, key + " " + fault);
            op.AfterC1?.Invoke();
        }

        // outcome-publish + journal-append: the step_succeeded record was
        // mid-write when the process died — the torn tail drops
        // (OW-STORE-002) to the bare step_started, the world still
        // applied. Re-execute once.
        [TestCaseSource(nameof(OutcomePublishRows))]
        public void OutcomePublish_TornSucceeded_ReexecutesOnce(
            string key, string fault, bool sameSession)
        {
            _key = key;
            AtF07Matrix.EnsureBaseScene();
            var root = Store;
            CleanStoreRoot(root);
            var op = AtF07Matrix.MutSpec(key);
            var before = NewFixture();
            op.Prep();
            var runId = AtF07Matrix.Park(before, op, Idempotency.Idempotent);
            op.Applied();
            TornTail(root, runId);
            var (fixture, host) = RecoveryHost(before, sameSession);
            AtF07Matrix.Recover(host);
            if (MovedTargetKeys.Contains(key))
            {
                DrainToTerminal(fixture, host, runId);
                AssertRefused(root, host, runId, key + " " + fault);
            }
            else
            {
                AtF07Matrix.Settle(host, fixture, root, runId);
                AssertReexecuted(root, host, runId, key + " " + fault);
            }
            op.AfterC1?.Invoke();
        }

        // The Waitable resume rows: unity.asset.import parks at its own
        // step_waiting{0} on the gated condition. An intact tail resumes
        // the Poll — release the gate and the step completes, the Run
        // continues to the hold; a cut back to step_started re-executes
        // and re-parks mid-wait. Never a second import of the same file.
        [TestCaseSource(nameof(AssetImportWaitingRows))]
        public void AssetImport_WaitingTail_ResumesPolling(bool sameSession)
        {
            _key = "asset.import";
            AtF07Matrix.EnsureBaseScene();
            AtF07Matrix.ClearImportGate();
            var root = Store;
            CleanStoreRoot(root);
            var op = AtF07Matrix.MutSpec(_key);
            var before = NewFixture();
            op.Prep();
            var runId = AtF07Matrix.Park(before, op, Idempotency.Idempotent);
            var parked = AtF07Matrix.Lines(root, runId);
            Assert.IsTrue(
                parked[parked.Length - 1].Contains("\"step\":0"),
                "asset.import parks at its own step_waiting{0}");
            var (fixture, host) = RecoveryHost(before, sameSession);
            AtF07Matrix.ArmImportGate();
            AtF07Matrix.Recover(host);
            AtF07Matrix.Settle(host, fixture, root, runId);
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(root, runId,
                    "\"type\":\"run_resumed\""),
                "the waiting tail resumes");
            Assert.AreEqual(1,
                AtF07Matrix.Lines(root, runId).Count(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0")),
                "the resumed import completes exactly once");
            Assert.IsNotNull(
                AssetDatabase.LoadMainAssetAtPath(
                    AtF07Matrix.P(_key, "Imported.txt")),
                "the resumed import landed the asset");
        }

        [TestCaseSource(nameof(AssetImportStartedRows))]
        public void AssetImport_StartedTail_ReexecutesOnce(bool sameSession)
        {
            _key = "asset.import";
            AtF07Matrix.EnsureBaseScene();
            AtF07Matrix.ClearImportGate();
            var root = Store;
            CleanStoreRoot(root);
            var op = AtF07Matrix.MutSpec(_key);
            var before = NewFixture();
            op.Prep();
            var runId = AtF07Matrix.Park(before, op, Idempotency.Idempotent);
            AtF07Matrix.TruncateStarted(root, runId);
            var (fixture, host) = RecoveryHost(before, sameSession);
            AtF07Matrix.Recover(host);
            // The re-executed step re-issues the import and parks at its
            // own step_waiting{0} again — gate still closed.
            AtF07Matrix.Settle(host, fixture, root, runId, waitStep: 0);
            Assert.IsTrue(
                RunnerHostFixture.JournalHas(root, runId,
                    "\"type\":\"run_resumed\""),
                "the cut tail re-executes");
            Assert.AreEqual(0,
                AtF07Matrix.Lines(root, runId).Count(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0")),
                "the re-executed waitable is parked — not yet complete");
            // Release the wait: exactly one import, one success.
            AtF07Matrix.ArmImportGate();
            AtF07Matrix.Settle(host, fixture, root, runId);
            Assert.AreEqual(1,
                AtF07Matrix.Lines(root, runId).Count(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0")),
                "one import, one success — never a duplicate");
        }
    }
}
