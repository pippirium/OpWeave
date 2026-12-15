#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-23 probe (Graph Toolkit lane driver): runs the real restart
// measurements of UnsavedBufferProbeEntry through EditorProcessHarness —
// clone the project, spawn batchmode child Editors, kill or release
// them, read the verdict rows back. Test-only; all scratch lives under
// Library/OpWeaveUbProbeDriverGtk or inside the disposable clone.
using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>The GTK-lane restart matrix: the unsaved .opweavegraph
    /// buffer across a real Editor kill, a clean quit, a publish-intent
    /// crash and a real domain reload. The verdict rows are measurements
    /// the evidence document quotes — the tests assert the protocol ran
    /// and the rows exist, never which way a measurement came out.</summary>
    [TestFixture]
    [Timeout(3600000)]
    internal sealed class UnsavedBufferProcessProbeTests
    {
        private static string ProjectRoot => Ubg.ProjectRoot;
        private static string ProbeDir =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveUbProbeDriverGtk");
        private static string CloneDir => Path.Combine(ProbeDir, "project");
        private static string JobDir(string tag) =>
            Path.Combine(ProbeDir, "job-" + tag);

        private const string FixtureGeneration = "1";
        private static string GenerationFile =>
            Path.Combine(ProbeDir, "project.generation");

        // The generated fixture tree the raw copy must never carry into
        // the clone — residue under the source's Assets/ is an occupied
        // never-overwrite target for the next arrange child (OW-UNITY-005).
        private static readonly IReadOnlyCollection<string>
            CloneExcludedFolders = new[] { "Assets/OpWeaveUbGtkProbe" };

        private const string Entry =
            "OpWeave.UnityAdapter.Tests.UnsavedBufferProbeEntry.Run";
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
        // its probe tree behind — graph.opweave.json under
        // Assets/OpWeaveUbGtkProbe is an occupied never-overwrite target
        // for the next scenario's first-link save (ExternalModification
        // conflict -> batchmode prompt Cancel -> child exit 3), and a
        // stale Library/OpWeaveUbGtkProbe exec-reload-state.txt would
        // fire the entry's [InitializeOnLoadMethod] continuation in the
        // wrong child. Every scenario must be independent of test order.
        private static void ScrubCloneProbeState()
        {
            if (!Directory.Exists(CloneDir))
            {
                return;
            }
            EditorProcessHarness.ScrubProjectDirectories(
                CloneDir, CloneExcludedFolders);
            var cloneProbeState = Path.Combine(
                CloneDir, "Library", "OpWeaveUbGtkProbe");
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
            var path = Ubg.FatalFile(jobDir);
            return File.Exists(path) ? File.ReadAllText(path) : "<none>";
        }

        // The verdict rows a verify/reload child wrote: the protocol's
        // output, logged verbatim — measurements, never asserted to a
        // guessed outcome.
        private static string[] ReadRows(string jobDir, string label)
        {
            Assert.IsFalse(
                File.Exists(Ubg.FatalFile(jobDir)),
                label + " wrote fatal.txt: " + Fatal(jobDir));
            var text = EditorProcessHarness.WaitForFileContent(
                Ubg.VerdictFile(jobDir), 30000);
            Assert.IsNotNull(text, label + " never wrote verdict.txt");
            var lines = text!.Split('\n');
            var rows = new List<string>();
            foreach (var line in lines)
            {
                if (line.StartsWith("UBG ", StringComparison.Ordinal))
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

        private static void RequireRows(
            string[] rows, string label, params string[] expected)
        {
            foreach (var row in rows)
            {
                Assert.IsFalse(
                    row.Contains(": error "),
                    label + " recorded an error row: " + row);
            }
            foreach (var item in expected)
            {
                Assert.That(
                    Array.Exists(rows, r =>
                        r.StartsWith("UBG " + item + ":", StringComparison.Ordinal)),
                    label + ": missing row '" + item + "' in: " +
                    string.Join(" | ", rows));
            }
        }

        // The crash case: the buffer exists only in the live instance —
        // the parent kills the arrange child mid-life and the successor
        // measures what is left.
        [Test]
        public void UBGP_Kill_UnsavedBuffer()
        {
            var jobDir = ResetJobDir("kill");
            var arrange = Launch("arrange-buffer", "block", "arrange", jobDir);
            var checkpoint = EditorProcessHarness.WaitForFileContent(
                Ubg.CheckpointFile(jobDir), CheckpointTimeoutMs,
                watchedProcess: arrange.Process);
            Assert.IsNotNull(
                checkpoint,
                "the arrange child never wrote checkpoint.json; " +
                "fatal: " + Fatal(jobDir) + "; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            EditorProcessHarness.KillAndWait(arrange, ChildStopMs);

            var verify = Launch("verify-buffer", "exit", "verify", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(verify, VerifyTimeoutMs),
                "the verify child did not exit; output: " +
                EditorProcessHarness.ChildOutput(verify));
            Assert.AreEqual(0, verify.Process.ExitCode,
                "the verify child failed; fatal: " + Fatal(jobDir));
            RequireRows(
                ReadRows(jobDir, "kill"), "kill",
                "env", "persisted-graph", "asset-bytes", "json-file",
                "live-load", "intent-records", "unsynced-signal",
                "residual-scan");
        }

        // The clean-quit case: the same buffer, an orderly Editor exit —
        // the measurement of what a normal shutdown persists.
        [Test]
        public void UBGP_CleanQuit_UnsavedBuffer()
        {
            var jobDir = ResetJobDir("quit");
            var arrange = Launch("arrange-buffer", "exit", "arrange", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(arrange, VerifyTimeoutMs),
                "the clean-quit arrange child did not exit; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            Assert.AreEqual(0, arrange.Process.ExitCode,
                "the arrange child failed; fatal: " + Fatal(jobDir));

            var verify = Launch("verify-buffer", "exit", "verify", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(verify, VerifyTimeoutMs),
                "the verify child did not exit; output: " +
                EditorProcessHarness.ChildOutput(verify));
            Assert.AreEqual(0, verify.Process.ExitCode,
                "the verify child failed; fatal: " + Fatal(jobDir));
            RequireRows(
                ReadRows(jobDir, "quit"), "quit",
                "env", "persisted-graph", "asset-bytes", "json-file",
                "live-load", "intent-records", "unsynced-signal",
                "residual-scan");
        }

        // The publish-intent boundary: the armed fault dies inside
        // publish→persist, the successor measures the three artifacts and
        // the reload path the published edits flow back through.
        [Test]
        public void UBGP_Crash_IntentCarriesPublishedEdits()
        {
            var jobDir = ResetJobDir("intent");
            var arrange = Launch(
                "arrange-intent-buffer", "block", "arrange", jobDir);
            var checkpoint = EditorProcessHarness.WaitForFileContent(
                Ubg.CheckpointFile(jobDir), CheckpointTimeoutMs,
                watchedProcess: arrange.Process);
            Assert.IsNotNull(
                checkpoint,
                "the arrange child never wrote checkpoint.json; " +
                "fatal: " + Fatal(jobDir) + "; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            // The child must die inside the armed publish→persist fault:
            // a still-running child after the bounded wait means the
            // fault never fired — a protocol failure, not a slow run.
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(arrange, 120000),
                "the fault-armed arrange child did not die within 120s " +
                "of its checkpoint; output: " +
                EditorProcessHarness.ChildOutput(arrange));
            Assert.AreNotEqual(0, arrange.Process.ExitCode,
                "the armed fault must kill the arrange child");
            Assert.IsFalse(
                File.Exists(Ubg.FatalFile(jobDir)),
                "the arrange child failed before its fault: " + Fatal(jobDir));

            var verify = Launch("verify-intent", "exit", "verify", jobDir);
            Assert.IsTrue(
                EditorProcessHarness.WaitForExit(verify, VerifyTimeoutMs),
                "the verify child did not exit; output: " +
                EditorProcessHarness.ChildOutput(verify));
            Assert.AreEqual(0, verify.Process.ExitCode,
                "the verify child failed; fatal: " + Fatal(jobDir));
            RequireRows(
                ReadRows(jobDir, "intent"), "intent",
                "env", "json-carries-edit", "persisted-graph",
                "intent-pending", "reload-restores");
        }

        // The in-process boundary: the same unsaved buffer across a real
        // domain reload — does the live GTK instance keep it?
        [Test]
        public void UBGP_DomainReload_UnsavedBuffer()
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
            RequireRows(
                rows, "reload",
                "env", "dr-persisted-graph", "dr-live-graph",
                "dr-asset-bytes", "dr-session-state", "dr-sentinel");
            Assert.That(
                Array.Exists(rows, r =>
                    r.Contains("dr-sentinel") && r.Contains("crossed") &&
                    !r.Contains("NOT crossed")),
                "the domain-reload sentinel did not prove a real crossing: " +
                string.Join(" | ", rows));
        }
    }
}
#endif
