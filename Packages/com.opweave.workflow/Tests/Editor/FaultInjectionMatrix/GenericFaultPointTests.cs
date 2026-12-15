#nullable enable

// T-W4.6-14 [Edit] tests: local:T-W4.6-14:generic-interruption-matrix —
// the harness-level fault points of the coverage manifest applied to the
// eleven Idempotent mutation Operations: preflight (the Run is accepted
// but never ticked — the durable journal ends at run_accepted),
// journal-append (a torn record occupies the journal tail — §F3's
// OW-STORE-002 drop) and cache-write (the regenerable state.json cache
// is corrupted under an intact journal). Every cell's verdict is
// uniform: the recovered Run continues — the preflight row's
// never-started Run is adopted at its Queued position (SPEC §F4: a
// Queued Run is adopted only, no run_resumed is journaled) and the
// step then runs exactly once to a parked durable outcome under its
// own start gate, while the journal-append and cache-write rows
// resume the parked wait without ever re-executing step 0
// (step_started{0} stays a single record); never a NeedsReview, never
// a duplicate.
// unity.script.compile's cells stay deferred to T-W4.6-15's
// reload-boundary harness, as the manifest's "s":"deferred" marks.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Runtime;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    [TestFixture]
    internal sealed class GenericFaultPointTests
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

        private string Store =>
            AtF07Matrix.StoreRootFor("gen-" + _key! + "-" + TestContext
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

        // The recovery driver per restart mode — the clock-owning fixture
        // rides along because Settle advances it per tick. New-session
        // disposes the arranging fixture BEFORE its successor is built:
        // the parked Run's coordinator.lock is opened share-mode-0, so an
        // undisposed before.Host makes the recovery pass report the
        // exclusion not held (and before leaves _fixtures so no host is
        // disposed twice).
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

        // Every Idempotent key at both in-domain restart modes.
        private static IEnumerable<TestCaseData> OpRows()
        {
            foreach (var key in AtF07Matrix.IdempotentKeys)
            {
                foreach (var same in new[] { true, false })
                {
                    yield return new TestCaseData(key, same)
                        .SetName(key + (same ? " same-session"
                            : " new-session"));
                }
            }
        }

        // The manifest fault point one generic row injects, carried in
        // the TestCaseData so the manifest consistency check derives
        // this suite's (key, fault, mode) coverage from these members
        // instead of mirroring them.
        private static IEnumerable<TestCaseData> OpRowsFor(string fault) =>
            OpRows().Select(d =>
                new TestCaseData(d.Arguments[0], fault, d.Arguments[1])
                {
                    TestName = d.TestName + " " + fault,
                });

        internal static IEnumerable<TestCaseData> PreflightRows() =>
            OpRowsFor("preflight");
        internal static IEnumerable<TestCaseData> JournalAppendRows() =>
            OpRowsFor("journal-append");
        internal static IEnumerable<TestCaseData> CacheWriteRows() =>
            OpRowsFor("cache-write");

        // The [op -> hold] Plan a generic row accepts: identical to the
        // boundary rows' — the fault never reaches the Plan, only the
        // durable records around it.
        private static (OpWeave.Core.Compiler.CompiledPlan plan,
            OpWeave.Core.Model.WorkflowDocument doc) PlanFor(MatrixOp op)
        {
            var steps = new[]
            {
                AtF07Matrix.Step(0, "s", op.OpId, op.Seed, next: 1,
                    idempotency: Idempotency.Idempotent,
                    inputs: op.Inputs(), outputTypes: op.Outputs),
                AtF07Matrix.Step(1, "h", AtF07Matrix.HoldOp, '4', next: -1,
                    idempotency: Idempotency.Idempotent),
            };
            return (RunnerHostFixture.Plan(AtF07Matrix.WorkflowId, steps),
                AtF07Matrix.Doc(
                    new[] { ("s", op.OpId), ("h", AtF07Matrix.HoldOp) },
                    ("s", "h")));
        }

        // Drive a continued Run to a decided point and assert the
        // uniform generic verdict: step 0 started exactly once — the
        // resume rows never re-execute it — and reached step_succeeded
        // exactly once, no NeedsReview. A parked-tail row journals
        // run_resumed; a preflight row's never-started Run is adopted
        // at its Queued position, journals no run_resumed (SPEC §F4)
        // and starts once under its own start gate.
        private static void AssertResumedOnce(
            string root, string runId, bool reattached, string because)
        {
            if (reattached)
            {
                Assert.IsFalse(
                    RunnerHostFixture.JournalHas(root, runId,
                        "\"type\":\"run_resumed\""),
                    because + ": an adopted-queued Run journals no " +
                    "run_resumed — it was never suspended; journal: " +
                    string.Join(" | ", AtF07Matrix.Lines(root, runId)));
                Assert.AreEqual(1,
                    AtF07Matrix.Lines(root, runId).Count(l =>
                        l.Contains("\"type\":\"run_started\"")),
                    because + ": the adopted Run starts exactly once " +
                    "under its own start gate");
            }
            else
            {
                Assert.IsTrue(
                    RunnerHostFixture.JournalHas(root, runId,
                        "\"type\":\"run_resumed\""),
                    because + ": the generic row resumes; journal: " +
                    string.Join(" | ", AtF07Matrix.Lines(root, runId)));
            }
            Assert.AreEqual(1,
                AtF07Matrix.Lines(root, runId).Count(l =>
                    l.Contains("\"type\":\"step_started\"") &&
                    l.Contains("\"step\":0")),
                because + ": step 0 never re-executes — one step_started " +
                "record, never a duplicate attempt");
            Assert.AreEqual(1,
                AtF07Matrix.Lines(root, runId).Count(l =>
                    l.Contains("\"type\":\"step_succeeded\"") &&
                    l.Contains("\"step\":0")),
                because + ": the step's durable outcome lands exactly " +
                "once — never a duplicate");
            Assert.IsFalse(
                RunnerHostFixture.JournalHas(root, runId,
                    "\"type\":\"step_needs_review\""),
                because + ": a generic row never reviews");
        }

        // Tick a resumed Run until the hold's durable step_waiting{1} is
        // the journal tail — a waitable's own step_waiting{0} first gets
        // its import gate released so the row reaches the same hold park.
        private void SettleThrough(
            RunnerHostFixture fixture, OpWeaveRunnerHost host,
            string root, string runId, string key)
        {
            if (key == "asset.import")
            {
                AtF07Matrix.Settle(host, fixture, root, runId, waitStep: 0);
                AtF07Matrix.ArmImportGate();
            }
            AtF07Matrix.Settle(host, fixture, root, runId);
        }

        // ── The rows ────────────────────────────────────────────────────

        // preflight: the Run is accepted and NEVER ticked — the durable
        // journal ends at run_accepted when the interruption lands. The
        // recovery pass re-attaches it at its Queued position and the
        // step runs exactly once under the start gate.
        [TestCaseSource(nameof(PreflightRows))]
        public void Preflight_NeverTicked_ResumesAndRunsOnce(
            string key, string fault, bool sameSession)
        {
            _key = key;
            AtF07Matrix.EnsureBaseScene();
            var root = Store;
            CleanStoreRoot(root);
            var op = AtF07Matrix.MutSpec(key);
            var before = NewFixture();
            op.Prep();
            var (plan, doc) = PlanFor(op);
            var accepted = before.Host.AcceptRun(
                plan, doc, ActorKind.Agent, new AcceptOptions(null, false));
            Assert.IsTrue(accepted.Ok && accepted.Value is { },
                key + ": accept failed: " +
                AtF07Matrix.Describe(accepted.Diagnostics));
            var runId = accepted.Value!.RunId;
            var (fixture, host) = RecoveryHost(before, sameSession);
            AtF07Matrix.Recover(host);
            SettleThrough(fixture, host, root, runId, key);
            AssertResumedOnce(root, runId, reattached: true,
                key + " " + fault);
        }

        // journal-append: a torn record occupies the journal's tail — the
        // §F3 reader drops it with OW-STORE-002 before recovery, the
        // intact durable tail resumes.
        [TestCaseSource(nameof(JournalAppendRows))]
        public void JournalAppend_TornTailDropped_Resumes(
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
            File.AppendAllText(
                RunnerHostFixture.JournalPath(root, runId),
                "{\"seq\":999,\"ts\":\"2026-11-06T00:00:00.000Z\",\"type\":" +
                "\"step_waiting\",\"step\":1,\"until\":\"de");
            var (fixture, host) = RecoveryHost(before, sameSession);
            // The fold's own verdict, before the recovery pass appends:
            // the torn tail records OW-STORE-002 — the §F3 item 3 drop.
            var fold = host.Store.Load(runId);
            Assert.IsTrue(fold.Ok, key + ": journal fold failed: " +
                AtF07Matrix.Describe(fold.Diagnostics));
            Assert.IsTrue(
                fold.Diagnostics.Any(d => d.Code == "OW-STORE-002"),
                key + ": the torn tail records the OW-STORE-002 drop; " +
                "diagnostics: " + AtF07Matrix.Describe(fold.Diagnostics));
            AtF07Matrix.Recover(host);
            SettleThrough(fixture, host, root, runId, key);
            AssertResumedOnce(root, runId, reattached: false,
                key + " " + fault);
        }

        // cache-write: the journal is intact but the regenerable
        // state.json cache is torn — the projection rebuilds from the
        // journal and the Run resumes (SPEC §F3: caches never decide).
        [TestCaseSource(nameof(CacheWriteRows))]
        public void CacheWrite_CorruptState_RebuildsAndResumes(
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
            var statePath = Path.Combine(root, "Runs", runId, "state.json");
            Assert.IsTrue(File.Exists(statePath),
                key + ": no state.json to corrupt");
            File.WriteAllText(statePath,
                "{\"version\":1,\"state\":\"R", AtF07Matrix.Utf8);
            var (fixture, host) = RecoveryHost(before, sameSession);
            AtF07Matrix.Recover(host);
            SettleThrough(fixture, host, root, runId, key);
            AssertResumedOnce(root, runId, reattached: false,
                key + " " + fault);
        }
    }
}
