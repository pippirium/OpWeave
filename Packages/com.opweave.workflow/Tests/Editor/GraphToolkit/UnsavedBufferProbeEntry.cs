#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-23 probe (Graph Toolkit lane restart entry): the
// -executeMethod entry a child Editor launched by EditorProcessHarness
// runs inside a cloned project — the PERSIST-03 measurements of what
// happens to an unsaved .opweavegraph edit buffer across a real Editor
// kill, a clean quit, a publish-intent crash and a domain reload (SPEC
// §H7 item 3, §0.6 SG-17; coverage W5.3-R03/W5.3-R05).
//
// Scenarios (OWP_EPH_SCENARIO); OWP_EPH_JOB carries the work directory:
//   arrange-buffer         linked graph + an imported edit left
//                          UNPUBLISHED and UNSAVED (no SaveGraph): the
//                          buffer exists only in the live instance.
//                          Writes checkpoint.json with the expected
//                          hashes, then exits per OWP_EPH_EXIT (block =
//                          park for the parent's Process.Kill — the
//                          crash case; exit = the clean quit).
//   verify-buffer          session 2+: measures the persisted asset, the
//                          live load, the JSON, the intent store and the
//                          unsynced signal; writes verdict.txt.
//   arrange-intent-buffer  the same buffer PLUS an armed
//                          PublishPersistFault: the next save dies
//                          inside publish→persist, leaving the intent
//                          record, the published JSON (which carries
//                          the edit) and the unpersisted graph — the
//                          buffer/publish-intent boundary the ticket
//                          asks for, measured.
//   verify-intent          session 2+: measures the three artifacts and
//                          runs the explicit save under a scripted
//                          Reload answer — the published edits' recovery
//                          boundary.
//   domain-reload          one session: linked graph + unsaved buffer,
//                          then a real recompile; the
//                          [InitializeOnLoadMethod] continuation
//                          measures what survived inside the same
//                          Editor.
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
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>The batchmode <c>-executeMethod</c> entry point of the
    /// T-W5.3-23 Graph Toolkit restart children.</summary>
    public static class UnsavedBufferProbeEntry
    {
        private const int MaxBlockMinutes = 30;
        private const string SessionPayload =
            "ubg-probe-buffer-payload-2026-12";
        private const string SessionKey = "OpWeave.UbProbe.SessionBuffer";

        private static Func<DocumentSyncCheck, DocumentSyncChoice>? s_prompt;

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
                Ubg.InstallSnapshot();
                switch (scenario)
                {
                    case "arrange-buffer":
                        ArrangeBuffer(jobDir);
                        FinishArrange(exitMode, jobDir);
                        return;
                    case "verify-buffer":
                        VerifyBuffer(jobDir);
                        EditorApplication.Exit(0);
                        return;
                    case "arrange-intent-buffer":
                        ArrangeIntentBuffer(jobDir);
                        FinishArrange(exitMode, jobDir);
                        return;
                    case "verify-intent":
                        VerifyIntent(jobDir);
                        EditorApplication.Exit(0);
                        return;
                    case "domain-reload":
                        BeginDomainReload();
                        // No synchronous exit: the forced recompile drops
                        // the domain under this call; the continuation
                        // below measures and exits in the new domain.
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
            Debug.LogError("T-W5.3-23 ubg child fatal: " + exception);
            try
            {
                EditorProcessHarness.AtomicWriteFile(
                    Ubg.FatalFile(jobDir), exception.ToString());
            }
            catch (Exception)
            {
                // Best effort — a full disk must not mask the real failure.
            }
            EditorApplication.Exit(3);
        }

        // ── the unsaved buffer across a restart ───────────────────────

        // The arrange: a real linked save leaves the graph and the JSON
        // synced; the imported V2 edit then lives only in the live
        // instance — no SaveGraph, no publish. checkpoint.json records
        // what the verify session compares against.
        private static void ArrangeBuffer(string jobDir)
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            var first = Save(graph);
            Ubg.Require(
                first.SaveStatus == DocumentSaveStatus.Saved &&
                File.Exists(Ubg.JsonPath),
                "the first-link save must create " + Ubg.JsonPath +
                    " (status " + first.SaveStatus + ")");
            var doc = File.ReadAllBytes(Ubg.JsonPath);
            var v1Hash = Ubg.ExportHash(graph, doc);
            var assetSha = Ubg.Sha256Hex(File.ReadAllBytes(Ubg.AssetPath));
            var jsonSha = Ubg.Sha256Hex(doc);

            Ubg.Import(graph, Ubg.FixtureV2);
            var v2Hash = Ubg.ExportHash(graph, doc);
            Ubg.Require(v1Hash != v2Hash,
                "the edit must change the export projection");

            EditorProcessHarness.AtomicWriteFile(
                Ubg.CheckpointFile(jobDir),
                new JObject
                {
                    ["v1Hash"] = v1Hash,
                    ["v2Hash"] = v2Hash,
                    ["assetSha"] = assetSha,
                    ["jsonSha"] = jsonSha,
                    ["guid"] = AssetDatabase.AssetPathToGUID(Ubg.AssetPath),
                    ["unity"] = Application.unityVersion,
                }.ToString(Newtonsoft.Json.Formatting.None));
        }

        // The verify: every row is a measurement — what the restart left
        // of a buffer that was never saved and never published.
        private static void VerifyBuffer(string jobDir)
        {
            var checkpoint = JObject.Parse(
                EditorProcessHarness.ReadAllTextShared(
                    Ubg.CheckpointFile(jobDir)));
            var v1Hash = checkpoint.Value<string>("v1Hash")!;
            var v2Hash = checkpoint.Value<string>("v2Hash")!;
            var assetSha = checkpoint.Value<string>("assetSha")!;
            var jsonSha = checkpoint.Value<string>("jsonSha")!;
            var doc = File.ReadAllBytes(Ubg.JsonPath);

            var rows = new List<UbVerdict>
            {
                new UbVerdict("env", "recorded", DescribeEnv()),
            };

            var persisted = Ubg.LoadPersisted();
            var persistedHash = Ubg.ExportHash(persisted, doc);
            rows.Add(new UbVerdict(
                "persisted-graph",
                persistedHash == v1Hash ? "pre-edit" :
                persistedHash == v2Hash ? "edit-persisted" : "other",
                "fresh-from-disk export hash " +
                Match(persistedHash, v1Hash, v2Hash)));

            var assetNow = File.Exists(Ubg.AssetPath)
                ? Ubg.Sha256Hex(File.ReadAllBytes(Ubg.AssetPath))
                : "<absent>";
            rows.Add(new UbVerdict(
                "asset-bytes",
                assetNow == assetSha ? "unchanged" :
                assetNow == "<absent>" ? "absent" : "changed",
                "assetSha " + assetSha + " -> " + assetNow));

            var jsonNow = File.Exists(Ubg.JsonPath)
                ? Ubg.Sha256Hex(File.ReadAllBytes(Ubg.JsonPath))
                : "<absent>";
            rows.Add(new UbVerdict(
                "json-file",
                jsonNow == jsonSha ? "unchanged" : "changed",
                "jsonSha " + jsonSha + " -> " + jsonNow));

            var live = Ubg.LoadGraph();
            var liveHash = Ubg.ExportHash(live, doc);
            rows.Add(new UbVerdict(
                "live-load", "recorded",
                "session-2 LoadGraph export " +
                Match(liveHash, v1Hash, v2Hash)));

            var guid = checkpoint.Value<string>("guid")!;
            var intentDir = GraphJsonSync.Coordinator().IntentDirectory;
            var intents = Directory.Exists(intentDir)
                ? Directory.GetFiles(intentDir, "graph-" + guid + "*.json")
                : Array.Empty<string>();
            rows.Add(new UbVerdict(
                "intent-records", "recorded",
                intents.Length + " record(s) for guid " + guid + " in " +
                intentDir));

            var signal = GraphJsonSync.UnsyncedExportHash(live);
            rows.Add(new UbVerdict(
                "unsynced-signal", "recorded",
                "UnsyncedExportHash on the re-opened graph: " +
                (signal is null ? "null (graph and JSON agree)" : "set")));

            rows.Add(new UbVerdict(
                "residual-scan", "recorded",
                "assetDir=" + Ubg.Census(Ubg.AssetDir) +
                " tempTop=" + Ubg.Census(
                    Path.Combine(Ubg.ProjectRoot, "Temp")) +
                " opWeaveLibrary=" + Ubg.Census(
                    Path.Combine(Ubg.ProjectRoot, "Library", "OpWeave")) +
                " probeState=" + Ubg.Census(Ubg.StateDir)));

            WriteRows(jobDir, rows);
        }

        // ── the publish-intent boundary ───────────────────────────────

        // The buffer that DID reach a publish: the armed fault dies
        // inside publish→persist — the intent record and the JSON (which
        // carries the edit) stand; the graph asset holds the pre-edit
        // buffer. checkpoint.json records the expected hashes first.
        private static void ArrangeIntentBuffer(string jobDir)
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            var first = Save(graph);
            Ubg.Require(
                first.SaveStatus == DocumentSaveStatus.Saved,
                "the first-link save must succeed: " + first.SaveStatus);
            var doc = File.ReadAllBytes(Ubg.JsonPath);
            var v1Hash = Ubg.ExportHash(graph, doc);

            Ubg.Import(graph, Ubg.FixtureV2);
            var v2Hash = Ubg.ExportHash(graph, doc);

            EditorProcessHarness.AtomicWriteFile(
                Ubg.CheckpointFile(jobDir),
                new JObject
                {
                    ["v1Hash"] = v1Hash,
                    ["v2Hash"] = v2Hash,
                    ["guid"] = AssetDatabase.AssetPathToGUID(Ubg.AssetPath),
                }.ToString(Newtonsoft.Json.Formatting.None));

            GraphJsonSync.PublishPersistFault = _ =>
                Environment.FailFast("T-W5.3-23 ub intent fault");
            var result = Save(graph);
            throw new InvalidOperationException(
                "the armed fault must kill the save inside " +
                "publish→persist (outcome " + result.Outcome + ")");
        }

        // The verify: the JSON carries the edit (it was published), the
        // persisted graph does not (the persist never ran), the intent
        // stands — and the explicit save's recovery is the mechanism the
        // edits flow back through.
        private static void VerifyIntent(string jobDir)
        {
            var checkpoint = JObject.Parse(
                EditorProcessHarness.ReadAllTextShared(
                    Ubg.CheckpointFile(jobDir)));
            var v1Hash = checkpoint.Value<string>("v1Hash")!;
            var v2Hash = checkpoint.Value<string>("v2Hash")!;
            var guid = checkpoint.Value<string>("guid")!;

            var rows = new List<UbVerdict>
            {
                new UbVerdict("env", "recorded", DescribeEnv()),
            };

            Ubg.Require(File.Exists(Ubg.JsonPath),
                "the published JSON must be on disk");
            var doc = File.ReadAllBytes(Ubg.JsonPath);
            var jsonDoc = OpWeave.Core.Model.WorkflowSerializer.Read(
                System.Text.Encoding.UTF8.GetString(doc));
            Ubg.Require(jsonDoc.Ok && jsonDoc.Value is not null,
                "the published JSON must parse");
            var jsonHash = WorkflowDocumentFile
                .GuiOwnedHash(jsonDoc.Value!);
            rows.Add(new UbVerdict(
                "json-carries-edit",
                jsonHash == v2Hash ? "yes" :
                jsonHash == v1Hash ? "no" : "other",
                "published JSON projection " +
                Match(jsonHash, v1Hash, v2Hash)));

            var persisted = Ubg.LoadPersisted();
            var persistedHash = Ubg.ExportHash(persisted, doc);
            rows.Add(new UbVerdict(
                "persisted-graph",
                persistedHash == v1Hash ? "pre-edit" :
                persistedHash == v2Hash ? "edit-persisted" : "other",
                "fresh-from-disk export hash " +
                Match(persistedHash, v1Hash, v2Hash)));

            var intentPath = GraphJsonSync.Coordinator().IntentPathFor(guid);
            var intentText = File.Exists(intentPath)
                ? File.ReadAllText(intentPath) : null;
            rows.Add(new UbVerdict(
                "intent-pending",
                intentText is not null ? "yes" : "no",
                intentText is null
                    ? "no intent record at " + intentPath
                    : "record at " + intentPath + " len=" +
                        intentText.Length));

            // The recovery boundary, exercised: the explicit save's
            // recovery prompt answers Reload — the published edit flows
            // back into the graph through the intent reconciliation.
            var graph = Ubg.LoadGraph();
            var prompts = 0;
            s_prompt = check =>
            {
                prompts++;
                return DocumentSyncChoice.ReloadJson;
            };
            var result = Save(graph);
            var after = Ubg.ExportHash(graph, doc);
            rows.Add(new UbVerdict(
                "reload-restores", "recorded",
                "explicit save outcome=" + result.Outcome +
                " prompts=" + prompts +
                " post-save export " + Match(after, v1Hash, v2Hash) +
                " — the published edit is recoverable " +
                (after == v2Hash ? "through the intent path"
                    : "NOT measured as recovered")));

            WriteRows(jobDir, rows);
        }

        // ── the domain-reload boundary ────────────────────────────────

        // One session: the linked graph + an unsaved buffer, then a real
        // recompile; the continuation measures the live buffer, the
        // persisted asset and the session channel post-reload.
        private static void BeginDomainReload()
        {
            var graph = Ubg.NewGraph(Ubg.FixtureV1);
            var first = Save(graph);
            Ubg.Require(
                first.SaveStatus == DocumentSaveStatus.Saved,
                "the first-link save must succeed: " + first.SaveStatus);
            var doc = File.ReadAllBytes(Ubg.JsonPath);
            var v1Hash = Ubg.ExportHash(graph, doc);
            Ubg.Import(graph, Ubg.FixtureV2);
            var v2Hash = Ubg.ExportHash(graph, doc);
            var assetSha = Ubg.Sha256Hex(File.ReadAllBytes(Ubg.AssetPath));

            Directory.CreateDirectory(Ubg.StateDir);
            Ubg.ArmDomainSentinel();
            SessionState.SetString(SessionKey, SessionPayload);
            EditorProcessHarness.AtomicWriteFile(
                Ubg.ExecStateFile,
                "v1Hash=" + v1Hash + "\n" +
                "v2Hash=" + v2Hash + "\n" +
                "assetSha=" + assetSha + "\n" +
                "payload=" + SessionPayload + "\n" +
                "unity=" + Application.unityVersion + "\n");
            Ubg.WriteForceReloadScript();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        // Continuation: acts solely when the exec state file exists, so
        // ordinary domain loads are no-ops. Runs post-reload in the new
        // domain — jobDir is recovered from OWP_EPH_JOB (env survives the
        // reload; statics do not).
        [InitializeOnLoadMethod]
        private static void OnDomainLoaded()
        {
            if (!File.Exists(Ubg.ExecStateFile))
            {
                return;
            }
            EditorApplication.delayCall += VerifyDomainReload;
        }

        private static void VerifyDomainReload()
        {
            var jobDir = Environment.GetEnvironmentVariable(
                EditorProcessHarness.JobDirEnvVar) ?? "";
            var rows = new List<UbVerdict>
            {
                new UbVerdict("env", "recorded", DescribeEnv()),
            };
            try
            {
                Ubg.InstallSnapshot();
                var state = File.ReadAllLines(Ubg.ExecStateFile)
                    .Select(l => l.Split(new[] { '=' }, 2))
                    .Where(p => p.Length == 2)
                    .ToDictionary(p => p[0], p => p[1]);
                var v1Hash = state["v1Hash"];
                var v2Hash = state["v2Hash"];
                var doc = File.ReadAllBytes(Ubg.JsonPath);

                var persistedHash = Ubg.ExportHash(Ubg.LoadPersisted(), doc);
                rows.Add(new UbVerdict(
                    "dr-persisted-graph",
                    persistedHash == v1Hash ? "pre-edit" :
                    persistedHash == v2Hash ? "edit-persisted" : "other",
                    "post-reload disk read " +
                    Match(persistedHash, v1Hash, v2Hash)));

                var liveHash = Ubg.ExportHash(Ubg.LoadGraph(), doc);
                rows.Add(new UbVerdict(
                    "dr-live-graph", "recorded",
                    "post-reload LoadGraph export " +
                    Match(liveHash, v1Hash, v2Hash) +
                    " — the in-domain buffer " +
                    (liveHash == v2Hash ? "survived" : "did not survive")));

                var assetNow = Ubg.Sha256Hex(
                    File.ReadAllBytes(Ubg.AssetPath));
                rows.Add(new UbVerdict(
                    "dr-asset-bytes",
                    assetNow == state["assetSha"] ? "unchanged" : "changed",
                    "assetSha " + state["assetSha"] + " -> " + assetNow));

                var session = SessionState.GetString(SessionKey, "");
                rows.Add(new UbVerdict(
                    "dr-session-state",
                    session == state["payload"] ? "survives" : "lost",
                    "equal=" + (session == state["payload"])));
                rows.Add(new UbVerdict(
                    "dr-sentinel",
                    Ubg.DomainSentinelAlive ? "NOT crossed" : "crossed",
                    Ubg.DomainSentinelAlive
                        ? "statics still set — no domain reload happened"
                        : "statics cleared — a real domain reload crossed"));

                File.Delete(Ubg.ExecStateFile);
                SessionState.EraseString(SessionKey);
                Ubg.CleanupTempAssets();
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

        // ── shared scenario plumbing ──────────────────────────────────

        private static GraphJsonSyncResult Save(OpWeaveGraph graph) =>
            GraphJsonSync.Save(
                graph, s_prompt ?? GraphJsonSyncDialog.ShowConflictPrompt);

        private static string Match(string hash, string v1, string v2) =>
            hash == v1 ? "=v1" : hash == v2 ? "=v2" : "=other";

        private static string DescribeEnv() =>
            $"unity={Application.unityVersion} " +
            $"buildGuid={Application.buildGUID} " +
            $"batch={Application.isBatchMode} " +
            $"os={SystemInfo.operatingSystem}";

        private static void WriteRows(string jobDir, List<UbVerdict> rows)
        {
            foreach (var r in rows)
            {
                Debug.Log(r.ToString());
            }
            EditorProcessHarness.AtomicWriteFile(
                Ubg.VerdictFile(jobDir),
                string.Join("\n", rows.Select(r => r.ToString())) + "\n");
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
            EditorApplication.Exit(4);
        }
    }
}
#endif
