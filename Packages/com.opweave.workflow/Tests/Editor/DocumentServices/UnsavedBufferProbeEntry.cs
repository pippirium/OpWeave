#nullable enable

// T-W5.3-23 probe (lane-neutral restart entry): the -executeMethod
// entry a child Editor launched by EditorProcessHarness runs inside a
// cloned project. Session 1 seeds the candidate recovery-buffer
// channels — a SessionState value, a file under the project-local
// Library/ store and a Temp/ marker — writes checkpoint.json with the
// expected facts, then either stays blocked for the parent's
// Process.Kill (OWP_EPH_EXIT=block — the crash case) or exits cleanly
// (=exit — the clean-quit case). Session 2 (verify-session) measures
// what each channel retained. The domain-reload scenario crosses a real
// in-process domain reload instead and its [InitializeOnLoadMethod]
// continuation measures SessionState survival.
//
// Scenarios (OWP_EPH_SCENARIO); OWP_EPH_JOB carries the work directory:
//   arrange-session  seeds the three channels + checkpoint.json, then
//                    exits per OWP_EPH_EXIT (block = park for the kill,
//                    exit = the clean quit).
//   verify-session   session 2+: reads checkpoint.json, measures each
//                    channel's retained content and the residual file
//                    census, writes verdict.txt, exits 0.
//   domain-reload    one session: seeds SessionState + the exec state
//                    file, arms the new-domain sentinel, forces a real
//                    recompile so the continuation below measures what
//                    survived inside the same Editor, writes
//                    verdict.txt and exits 0.
//
// Every scenario exits 0 on success; any failure writes fatal.txt and
// exits 3, so a hung or crashing child is a test failure, never a
// silent pass. Test-only; nothing here is a recovery mechanism.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using OpWeave.UnityAdapter.Tests;
using UnityEditor;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    /// <summary>The batchmode <c>-executeMethod</c> entry point of the
    /// T-W5.3-23 lane-neutral restart children.</summary>
    public static class UnsavedBufferProbeEntry
    {
        private const int MaxBlockMinutes = 30;

        // The marker payload the channels carry — sized and shaped so an
        // equality check proves content survival, not mere file presence.
        private static readonly byte[] s_marker =
            { 0x55, 0x42, 0x50, 0x52, 0x4F, 0x42, 0x45, 0x2D, 0x30, 0x31 };
        private const string SessionPayload =
            "ub-probe-buffer-payload-2026-12";

        /// <summary>The -executeMethod entry: dispatches on
        /// OWP_EPH_SCENARIO, writes fatal.txt and exits nonzero on any
        /// failure so a hung or crashing child is a test failure, never a
        /// silent pass.</summary>
        public static void Run()
        {
            var scenario = Environment.GetEnvironmentVariable(
                EditorProcessHarness.ScenarioEnvVar) ?? "";
            var jobDir = Environment.GetEnvironmentVariable(
                EditorProcessHarness.JobDirEnvVar) ?? "";
            var exitMode = Environment.GetEnvironmentVariable(
                EditorProcessHarness.ExitModeEnvVar) ?? "block";
            try
            {
                switch (scenario)
                {
                    case "arrange-session":
                        ArrangeSession(jobDir);
                        FinishArrange(exitMode, jobDir);
                        return;
                    case "verify-session":
                        VerifySession(jobDir);
                        EditorApplication.Exit(0);
                        return;
                    case "domain-reload":
                        BeginDomainReload(jobDir);
                        // No synchronous exit: the forced recompile drops
                        // the domain under this call; the
                        // [InitializeOnLoadMethod] continuation measures
                        // and exits in the new domain.
                        return;
                    default:
                        throw new InvalidOperationException(
                            "unknown scenario '" + scenario + "'");
                }
            }
            catch (Exception exception)
            {
                Fail(jobDir, exception);
            }
        }

        private static void Fail(string jobDir, Exception exception)
        {
            Debug.LogError("T-W5.3-23 ub child fatal: " + exception);
            try
            {
                EditorProcessHarness.AtomicWriteFile(
                    Ub.FatalFile(jobDir), exception.ToString());
            }
            catch (Exception)
            {
                // Best effort — a full disk must not mask the real failure.
            }
            EditorApplication.Exit(3);
        }

        // ── arrange / verify: restart durability of the channels ──────

        // Session 1: seed every candidate channel, record the expected
        // facts in checkpoint.json, then wait for the parent's kill or
        // exit per OWP_EPH_EXIT.
        private static void ArrangeSession(string jobDir)
        {
            Directory.CreateDirectory(Ub.LibraryProbeDir);
            File.WriteAllBytes(Ub.LibraryBufferFile, s_marker);
            Directory.CreateDirectory(
                Path.GetDirectoryName(Ub.TempMarkerFile)!);
            File.WriteAllBytes(Ub.TempMarkerFile, s_marker);
            SessionState.SetString(Ub.SessionStateKey, SessionPayload);

            EditorProcessHarness.AtomicWriteFile(
                Ub.CheckpointFile(jobDir),
                new JObject
                {
                    ["sessionPayload"] = SessionPayload,
                    ["markerSha"] = Sha256Hex(s_marker),
                    ["libraryBuffer"] = Ub.LibraryBufferFile,
                    ["tempMarker"] = Ub.TempMarkerFile,
                    ["unity"] = Application.unityVersion,
                }.ToString(Newtonsoft.Json.Formatting.None));
        }

        // Session 2: measure what each channel retained. The rows are
        // measurements — "survives"/"lost"/"changed" as observed — never
        // the contract the evidence document is written to inform.
        private static void VerifySession(string jobDir)
        {
            var checkpoint = JObject.Parse(
                EditorProcessHarness.ReadAllTextShared(
                    Ub.CheckpointFile(jobDir)));
            var expectedPayload = checkpoint.Value<string>("sessionPayload")!;
            var expectedSha = checkpoint.Value<string>("markerSha")!;

            var rows = new List<UbVerdict>
            {
                new UbVerdict("env", "recorded", Ub.DescribeEnv()),
            };

            var session = SessionState.GetString(Ub.SessionStateKey, "");
            rows.Add(new UbVerdict(
                "session-state", session == expectedPayload ? "survives" : "lost",
                "value=" + (session.Length == 0 ? "<absent>" : "<present>") +
                " equal=" + (session == expectedPayload)));

            rows.Add(FileRow("library-buffer", Ub.LibraryBufferFile, expectedSha));
            rows.Add(FileRow("temp-marker", Ub.TempMarkerFile, expectedSha));

            rows.Add(new UbVerdict(
                "residual-scan", "recorded",
                "libraryProbe=" + Ub.Census(Ub.LibraryProbeDir) +
                " tempTop=" + Ub.Census(
                    Path.Combine(Ub.ProjectRoot, "Temp")) +
                " intentDir=" + Ub.Census(
                    new OpWeave.Core.Persistence.JsonSaveCoordinator(
                        Ub.ProjectRoot).IntentDirectory)));

            WriteRows(jobDir, rows);
        }

        private static UbVerdict FileRow(
            string item, string path, string expectedSha)
        {
            if (!File.Exists(path))
            {
                return new UbVerdict(item, "lost", path + " absent");
            }
            var sha = Sha256Hex(File.ReadAllBytes(path));
            return new UbVerdict(
                item, sha == expectedSha ? "survives" : "changed",
                path + " sha=" + sha + " equal=" + (sha == expectedSha));
        }

        private static void WriteRows(string jobDir, List<UbVerdict> rows)
        {
            foreach (var r in rows)
            {
                Debug.Log(r.ToString());
            }
            EditorProcessHarness.AtomicWriteFile(
                Ub.VerdictFile(jobDir),
                string.Join("\n", rows.Select(r => r.ToString())) + "\n");
        }

        // ── domain reload: in-process boundary ────────────────────────

        // Seeds the session channel and the state file, arms the
        // new-domain sentinel and forces a real recompile; the
        // continuation below runs in the new domain (the Lp pattern).
        private static void BeginDomainReload(string jobDir)
        {
            Directory.CreateDirectory(Ub.LibraryProbeDir);
            Ub.ArmDomainSentinel();
            SessionState.SetString(Ub.SessionStateKey, SessionPayload);
            EditorProcessHarness.AtomicWriteFile(
                Ub.ExecStateFile,
                "job=" + jobDir + "\n" +
                "payload=" + SessionPayload + "\n" +
                "unity=" + Application.unityVersion + "\n");
            Ub.WriteForceReloadScript();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        // Continuation: acts solely when the exec state file exists, so
        // ordinary domain loads (the parent Editor, other children) are
        // no-ops. Runs post-reload in the new domain.
        [InitializeOnLoadMethod]
        private static void OnDomainLoaded()
        {
            if (!File.Exists(Ub.ExecStateFile))
            {
                return;
            }
            EditorApplication.delayCall += VerifyDomainReload;
        }

        private static void VerifyDomainReload()
        {
            var rows = new List<UbVerdict>
            {
                new UbVerdict("env", "recorded", Ub.DescribeEnv()),
            };
            var jobDir = Environment.GetEnvironmentVariable(
                EditorProcessHarness.JobDirEnvVar) ?? "";
            try
            {
                var state = File.ReadAllLines(Ub.ExecStateFile)
                    .Select(l => l.Split(new[] { '=' }, 2))
                    .Where(p => p.Length == 2)
                    .ToDictionary(p => p[0], p => p[1]);
                jobDir = state["job"];

                var session = SessionState.GetString(Ub.SessionStateKey, "");
                rows.Add(new UbVerdict(
                    "dr-session-state",
                    session == state["payload"] ? "survives" : "lost",
                    "value=" + (session.Length == 0 ? "<absent>" : "<present>") +
                    " equal=" + (session == state["payload"])));
                rows.Add(new UbVerdict(
                    "dr-sentinel",
                    Ub.DomainSentinelAlive ? "NOT crossed" : "crossed",
                    "static references " +
                    (Ub.DomainSentinelAlive
                        ? "still set — no domain reload happened"
                        : "cleared — a real domain reload was crossed")));

                File.Delete(Ub.ExecStateFile);
                SessionState.EraseString(Ub.SessionStateKey);
                Ub.CleanupTempAssets();
                WriteRows(jobDir, rows);
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                rows.Add(new UbVerdict(
                    "dr", "error", e.GetType().Name + ": " + e.Message));
                try { WriteRows(jobDir, rows); } catch (Exception) { }
                EditorApplication.Exit(3);
            }
        }

        // The blocked park of OWP_EPH_EXIT=block whose only exits are the
        // parent's Process.Kill, an orderly child.stop (test teardown) or
        // the leak guard — the InterruptionScenarioEntry protocol.
        private static void FinishArrange(string exitMode, string jobDir)
        {
            if (exitMode == "exit")
            {
                EditorApplication.Exit(0);
                return;
            }
            var stop = Path.Combine(jobDir, "child.stop");
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(MaxBlockMinutes);
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(stop))
                {
                    EditorApplication.Exit(0);
                    return;
                }
                Thread.Sleep(200);
            }
            // The leak guard: a forgotten child must never outlive its test.
            EditorApplication.Exit(4);
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = sha.ComputeHash(bytes);
            var builder = new System.Text.StringBuilder(hash.Length * 2);
            foreach (var b in hash)
            {
                builder.Append(b.ToString("x2"));
            }
            return builder.ToString();
        }
    }
}
