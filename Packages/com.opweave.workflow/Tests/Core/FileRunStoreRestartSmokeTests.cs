#nullable enable
// T-W1.7-10 [Core] tests — local:T-W1.7-10:recovery-restart-evidence.
//
// The durable-Run-create restart evidence of the durability-inventory
// ticket: the FileRunStore create path is exercised from a real second
// OS process — `dotnet OpWeave.LockSmoke.dll run-create`, the same
// minimal console host over the product Core assembly the L-14 smoke
// drives — while the directory-sync test seam pauses it at a named
// publish step. The parent then kills the child mid-create and a fresh
// FileRunStore loads the Run's residue.
//
// What each interruption point must prove (the ticket's classification):
//   * kill before the first ancestor directory-entry sync ("dirs") —
//     an interrupted create is never a false positive: the restart
//     either finds no Run (OW-RUN-010) or the partial directory as
//     NeedsReview, never a silently accepted Run;
//   * kill before the Run directory's file-entry sync ("files") — the
//     authoritative file bytes were already fsync'd, so the restart
//     Loads a valid Run: process kill proves the written evidence
//     survives, it makes no machine power-loss claim (Windows keeps
//     the killed process's unsynced directory entries; the durable
//     publish is what the ticket adds for the power-loss window, and
//     it is covered by the ordering seam tests and the §T.4 Unity
//     restart runs);
//   * kill after CreateRun returned ("none") — restart-after-create:
//     the completed Run Loads valid and Lists exactly once.
//
// The shared second-process plumbing (helper build, spawn, signal-file
// polling, teardown) lives in LockSmokeHarness.

using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Persistence;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// local:T-W1.7-10:recovery-restart-evidence — real-process kills
    /// inside the durable Run create; pass: no false-positive recovery
    /// before the authoritative evidence lands, a valid Load once it
    /// did, and a valid single listing after a completed create.
    /// </summary>
    internal sealed class FileRunStoreRestartSmokeTests
    {
        private const string Session = "session-restart-smoke";

        private static string? s_helperDll;

        private string _root = null!;
        private readonly List<LockSmokeHarness.ChildProcess> _children =
            new List<LockSmokeHarness.ChildProcess>();

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            s_helperDll = LockSmokeHarness.BuildHelper();
        }

        [SetUp]
        public void SetUp()
        {
            _root = LockSmokeHarness.NewLockRoot();
        }

        [TearDown]
        public void TearDown()
        {
            LockSmokeHarness.StopAndDisposeAll(_children);
            LockSmokeHarness.DeleteLockRoot(_root);
        }

        // A child killed before the first ancestor directory-entry sync
        // leaves an interrupted create: on restart the Run must never
        // surface as silently valid — either the restart sees no Run at
        // all (OW-RUN-010) or the partial directory classifies
        // NeedsReview. A "successfully created" verdict on an
        // interrupted create is the false-positive recovery the ticket
        // forbids.
        [Test]
        [Timeout(120000)]
        public void KillBeforeAncestorSyncNeverYieldsFalseRecovery()
        {
            var residue = KillDuringCreate("dirs");
            var loaded = LoadResidue(residue);
            AssertNoFalseRecovery(loaded, residue);
        }

        // A child killed before the Run directory's file-entry sync has
        // already fsync'd plan.json, workflow.json and journal.ndjson:
        // the written evidence a restart needs is on disk, so the Load
        // must decode a valid Run — the interruption is invisible to
        // recovery, exactly as §F3 intends.
        [Test]
        [Timeout(120000)]
        public void KillBeforeFileEntrySyncLoadsAValidRun()
        {
            var residue = KillDuringCreate("files");
            var loaded = LoadResidue(residue);
            AssertValidRestartedRun(loaded, residue);
        }

        // A child killed after CreateRun returned leaves a complete Run:
        // restart Loads it valid and List surfaces it exactly once — the
        // restart-after-create evidence of the ticket.
        [Test]
        [Timeout(120000)]
        public void KillAfterCreateLoadsAValidRunListedOnce()
        {
            var residue = KillDuringCreate("none");
            var loaded = LoadResidue(residue);
            AssertValidRestartedRun(loaded, residue);

            var listed = new FileRunStore(_root, Session).List(new RunQuery());
            Assert.IsTrue(listed.Ok,
                "List failed on the restart root: " + Describe(listed));
            var entries = 0;
            foreach (var entry in listed.Value!)
            {
                if (entry.RunId == residue)
                {
                    entries++;
                }
            }
            Assert.AreEqual(1, entries,
                "the restarted Run must be listed exactly once, never duplicated");
        }

        // Spawns the run-create child at the named pause point, waits for
        // its "holding"/"created" signal, kills it and returns the runId
        // the child reported.
        private string KillDuringCreate(string pauseAt)
        {
            var ready = Path.Combine(_root, "create." + pauseAt + ".ready");
            var child = LockSmokeHarness.SpawnHelper(s_helperDll!,
                "run-create \"" + _root + "\" \"" + ready + "\" " + pauseAt,
                ready + ".stop", _children);
            var signal = LockSmokeHarness.WaitSignalFile(ready, child);
            Assert.That(signal,
                pauseAt == "none" ? Does.StartWith("created") : Does.StartWith("holding"),
                "the run-create child did not reach the " + pauseAt +
                " pause point: " + signal);
            var runId = signal.Split('\n')[1].Trim();
            Assert.That(runId, Does.StartWith("run_"),
                "the child must report the runId it was creating: " + signal);

            child.Process.Kill();
            Assert.IsTrue(child.Process.WaitForExit(15000),
                "the killed run-create child did not exit");
            return runId;
        }

        // A fresh FileRunStore over the residue — a different instance
        // than the dead child's, the same state a restarted process sees.
        private Result<RunSnapshot> LoadResidue(string runId) =>
            new FileRunStore(_root, Session).Load(runId);

        private void AssertNoFalseRecovery(Result<RunSnapshot> loaded, string runId)
        {
            if (!loaded.Ok)
            {
                Assert.AreEqual("OW-RUN-010", loaded.Diagnostics[0].Code,
                    "a missing Run must be OW-RUN-010, not a different failure");
                return;
            }
            Assert.AreEqual(RunState.NeedsReview, loaded.Value!.State,
                "an interrupted create may only restart as NeedsReview — " +
                "a valid Load of " + runId + " would be false-positive recovery");
        }

        private void AssertValidRestartedRun(Result<RunSnapshot> loaded, string runId)
        {
            Assert.IsTrue(loaded.Ok,
                "Load failed on " + runId + ": " + Describe(loaded));
            var snapshot = loaded.Value!;
            Assert.AreNotEqual(RunState.NeedsReview, snapshot.State,
                "a Run whose authoritative evidence was written must Load " +
                "valid, not NeedsReview");
            Assert.AreEqual(RunState.Queued, snapshot.State,
                "the loaded Run folds to its initial §E2 state");
            Assert.IsNotNull(snapshot.Plan,
                "a valid restart revalidates plan.json — a null Plan means " +
                "the authoritative file did not survive");
            Assert.AreEqual("example.locksmoke", snapshot.Plan!.WorkflowId);
            Assert.AreEqual(1, snapshot.LastSeq,
                "the journal ends at the RunAccepted — nothing else was folded");
        }

        private static string Describe<T>(Result<T> result)
        {
            if (result.Diagnostics.Count == 0)
            {
                return "<no diagnostics>";
            }
            var parts = new string[result.Diagnostics.Count];
            for (var i = 0; i < result.Diagnostics.Count; i++)
            {
                parts[i] = result.Diagnostics[i].Code + " " + result.Diagnostics[i].Message;
            }
            return string.Join("; ", parts);
        }
    }
}
