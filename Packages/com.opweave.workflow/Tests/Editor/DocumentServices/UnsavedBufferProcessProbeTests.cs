#nullable enable

// T-W5.3-23 probe (lane-neutral driver): runs the real restart and
// domain-reload measurements of UnsavedBufferProbeEntry through
// EditorProcessHarness — the parent test clones the project, spawns
// batchmode child Editors on the clone, kills or releases them and
// reads the verdict rows the children wrote. The clone keeps this
// checkout's package through the harness's absolute file: rewrite, so
// the children run exactly this code. Test-only; all scratch lives
// under Library/OpWeaveUbProbeDriverDs in this project or inside the
// disposable clone.
using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using OpWeave.UnityAdapter.Tests;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    /// <summary>The lane-neutral restart matrix: candidate-store
    /// durability across a real Editor kill, a clean Editor quit and a
    /// real domain reload. The verdict rows are measurements the
    /// evidence document quotes — the tests assert the protocol ran and
    /// the rows exist, never which way a measurement came out.</summary>
    [TestFixture]
    [Timeout(3600000)]
    internal sealed class UnsavedBufferProcessProbeTests
    {
        private static string ProjectRoot => Ub.ProjectRoot;
        // Driver scratch is a SIBLING of the measured probe store — the
        // EditMode fixture's teardown deletes LibraryProbeDir itself.
        private static string ProbeDir =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveUbProbeDriverDs");
        private static string CloneDir => Path.Combine(ProbeDir, "project");
        private static string JobDir(string tag) =>
            Path.Combine(ProbeDir, "job-" + tag);

        // The clone's fixture generation stamp — bump when the fixture
        // the clone must carry changes (the AtF07RestartMatrixTests
        // pattern).
        private const string FixtureGeneration = "1";
        private static string GenerationFile =>
            Path.Combine(ProbeDir, "project.generation");

        // The generated fixture tree the raw copy must never carry into
        // the clone (the domain-reload child's marker script lives in
        // it) — and the residue the scrub removes from a reused clone.
        private static readonly IReadOnlyCollection<string>
            CloneExcludedFolders = new[] { "Assets/OpWeaveUbProbe" };

        private const string Entry =
            "OpWeave.DocumentServices.Tests.UnsavedBufferProbeEntry.Run";
        private const int CheckpointTimeoutMs = 30 * 60 * 1000;
        private const int VerifyTimeoutMs = 30 * 60 * 1000;
        private const int ChildStopMs = 30000;

        private readonly EditorProcessHarness _harness = new EditorProcessHarness();
        private readonly List<EditorProcessHarness.EditorChild> _children =
            new List<EditorProcessHarness.EditorChild>();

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
                        // A still-held file stays; the re-clone merges
                        // the fresh project over the leftovers.
                    }
                }
                Directory.CreateDirectory(CloneDir);
                EditorProcessHarness.CloneProject(
                    ProjectRoot, CloneDir, CloneExcludedFolders);
            }
            ScrubCloneProbeState();
            if (!current)
            {
                File.WriteAllText(GenerationFile, FixtureGeneration);
            }
        }

        [SetUp]
        public void SetUp()
        {
            ScrubCloneProbeState();
        }

        // Per-test scrub of the reused clone: a finished scenario leaves
        // its probe tree behind (the marker script under
        // Assets/OpWeaveUbProbe, the channels under
        // Library/OpWeaveUbProbe) — an occupied target for the next
        // scenario's arrange child, and a stale exec-reload-state.txt
        // would fire the entry's [InitializeOnLoadMethod] continuation
        // in the wrong child. Every scenario must be independent of
        // test order.
        private static void ScrubCloneProbeState()
        {
            if (!Directory.Exists(CloneDir))
            {
                return;
            }
            EditorProcessHarness.ScrubProjectDirectories(
                CloneDir, CloneExcludedFolders);
            var cloneProbeState = Path.Combine(
                CloneDir, "Library", "OpWeaveUbProbe");
            if (Directory.Exists(cloneProbeState))
            {
                try { Directory.Delete(cloneProbeState, recursive: true); }
                catch (Exception) { /* a still-held file reports downstream */ }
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
                    try { File.WriteAllText(stop, "stop"); }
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


        // Every job directory is regenerated per test: a previous run's
        // checkpoint/verdict/fatal residue must never be read as this
        // run's output.
        private static string ResetJobDir(string tag)
        {
            var jobDir = JobDir(tag);
            if (Directory.Exists(jobDir))
            {
                Directory.Delete(jobDir, recursive: true);
            }
            Directory.CreateDirectory(jobDir);
            return jobDir;
        }

        private EditorProcessHarness.EditorChild Launch(
            string scenario, string exitMode, string tag, string jobDir)
        {
            var lockFile = Path.Combine(CloneDir, "Temp", "UnityLockfile");
            if (File.Exists(lockFile))
            {
                try { File.Delete(lockFile); }
                catch (Exception) { /* the child reports its own stale lock */ }
            }
            Directory.CreateDirectory(jobDir);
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

        private static string Fatal(string jobDir)
        {
            var path = Ub.FatalFile(jobDir);
            return File.Exists(path) ? File.ReadAllText(path) : "<none>";
        }

        // Reads the verdict rows a verify/reload child wrote, asserting
        // only that the protocol produced them — the measurements are
        // evidence, logged verbatim, never asserted to a guessed outcome.
        private static string[] ReadRows(string jobDir, string label)
        {
            Assert.IsFalse(
                File.Exists(Ub.FatalFile(jobDir)),
                label + " wrote fatal.txt: " + Fatal(jobDir));
            var text = EditorProcessHarness.WaitForFileContent(
                Ub.VerdictFile(jobDir), 30000);
            Assert.IsNotNull(text, label + " never wrote verdict.txt");
            var lines = text!.Split('\n');
            var rows = new List<string>();
            foreach (var line in lines)
            {
                if (line.StartsWith("UB ", StringComparison.Ordinal))
                {
                    rows.Add(line);
                }
            }
            foreach (var row in rows)
            {
                Debug.Log(label + " " + row);
            }
            return rows.ToArray();
        }

        // The crash case: the arrange child parks with the channels
        // seeded, the parent kills it mid-life, the successor measures.
        [Test]
        public void UBP_StoreSurvival_AfterKill()
        {
            var jobDir = ResetJobDir("kill");
            var arrange = Launch("arrange-session", "block", "arrange", jobDir);
            var checkpoint = EditorProcessHarness.WaitForFileContent(
                Ub.CheckpointFile(jobDir), CheckpointTimeoutMs,
                watchedProcess: arrange.Process);
            Assert.IsNotNull(
                checkpoint,
                "the arrange child never wrote checkpoint.json; " +
                "fatal: " + Fatal(jobDir) + "; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            EditorProcessHarness.KillAndWait(arrange, ChildStopMs);

            var verify = Launch("verify-session", "exit", "verify", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(verify, VerifyTimeoutMs),
                "the verify child did not exit; output: " +
                EditorProcessHarness.ChildOutput(verify));
            Assert.AreEqual(0, verify.Process.ExitCode,
                "the verify child failed; fatal: " + Fatal(jobDir));
            var rows = ReadRows(jobDir, "kill");
            Assert.That(rows.Length, Is.GreaterThanOrEqualTo(5),
                "expected env + 3 channel rows + residual scan, got: " +
                string.Join(" | ", rows));
        }

        // The clean-quit case: the same arrange exits normally — the
        // measurement of what a normal Editor shutdown persists.
        [Test]
        public void UBP_StoreSurvival_AfterCleanQuit()
        {
            var jobDir = ResetJobDir("quit");
            var arrange = Launch("arrange-session", "exit", "arrange", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(arrange, VerifyTimeoutMs),
                "the clean-quit arrange child did not exit; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            Assert.AreEqual(0, arrange.Process.ExitCode,
                "the arrange child failed; fatal: " + Fatal(jobDir));

            var verify = Launch("verify-session", "exit", "verify", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(verify, VerifyTimeoutMs),
                "the verify child did not exit; output: " +
                EditorProcessHarness.ChildOutput(verify));
            Assert.AreEqual(0, verify.Process.ExitCode,
                "the verify child failed; fatal: " + Fatal(jobDir));
            var rows = ReadRows(jobDir, "quit");
            Assert.That(rows.Length, Is.GreaterThanOrEqualTo(5),
                "expected env + 3 channel rows + residual scan, got: " +
                string.Join(" | ", rows));
        }

        // The in-process boundary: one child seeds SessionState, forces a
        // real recompile and its new-domain continuation measures what
        // survived — the row the buffer-format decision needs for the
        // "lost on domain reload?" question.
        [Test]
        public void UBP_DomainReload_SessionState()
        {
            var jobDir = ResetJobDir("reload");
            var child = Launch("domain-reload", "exit", "reload", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(child, VerifyTimeoutMs),
                "the domain-reload child did not exit; output: " +
                EditorProcessHarness.ChildOutput(child));
            Assert.AreEqual(0, child.Process.ExitCode,
                "the domain-reload child failed; fatal: " + Fatal(jobDir));
            var rows = ReadRows(jobDir, "reload");
            Assert.That(rows.Length, Is.GreaterThanOrEqualTo(3),
                "expected env + dr-session-state + dr-sentinel, got: " +
                string.Join(" | ", rows));
            // Protocol sanity: the sentinel must prove the reload really
            // crossed — otherwise the survival row measured nothing.
            Assert.That(
                Array.Exists(rows, r =>
                    r.Contains("dr-sentinel") && r.Contains("crossed") &&
                    !r.Contains("NOT crossed")),
                "the domain-reload sentinel did not prove a real crossing: " +
                string.Join(" | ", rows));
        }
    }
}
