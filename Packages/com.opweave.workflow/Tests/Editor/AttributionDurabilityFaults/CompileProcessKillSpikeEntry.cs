#nullable enable

// T-W4.6-15 spike entry (test-only): the -executeMethod child used by
// CompileProcessKillSpikeTests. The arrange child drives the production
// unity.script.compile Operation through the installed production
// OpWeaveRunnerHost on a cloned project, captures pre-kill journal and
// compile evidence, then parks at the exact variant boundary for the
// parent's real Process.Kill. The verify child is a genuine successor
// process: it measures SessionState, compile events, journal branching
// and bounded Poll results and writes evidence. Waiting/completed-before-publish
// rows assert the ratified foreign-process OW-RUN-004 NeedsReview timeout;
// the after-success control asserts continuation from durable success without
// repoll or re-execution.
//
// Instrumentation disclosure: the completed-before-publish variant uses
// FileRunStore.JournalStreamWrapper, an existing observing seam, to hold
// one terminal write before forwarding it. The after-success positive
// control and the no-request negative control use the same seam differently:
// the step_succeeded/step_started bytes and Flush(flushToDisk: true) are
// forwarded first, then the process is held inside the append return path
// before RunLoop continuation. For step_started that return boundary is
// causally before RunAttempt, CompileScriptsOperation.Execute and the real
// RequestScriptCompilation call because RunLoop waits for the append result
// before any of them can run. Outside the armed boundaries every byte/flush
// is forwarded unchanged. In the no-request successor, the same seam changes
// the workload only after attempt 2 step_started has been fsync'd and before
// its append returns; the real operation then resumes and requests compilation.
// Verify-side ScriptsCompiledCondition.Check probes
// were deliberately withdrawn because Check is not causally inert; the
// successor records read-only lifecycle snapshots instead, while the
// production condition's outcomes remain in the journal.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>Batchmode entry for the compile process-kill evidence spike.</summary>
    public static class CompileProcessKillSpikeEntry
    {
        internal const string ArrangeScenario = "compile-spike-arrange";
        internal const string VerifyScenario = "compile-spike-verify";
        internal const string VariantEnvVar = "OWP_ADF_VARIANT";

        internal const string ControlVariant = "PK-C0-control";
        internal const string WaitingFalseVariant = "PK-W0-false";
        internal const string WaitingTrueVariant = "PK-Wn-true";
        internal const string CompletedBeforePublishVariant =
            "PK-COMPLETED-BEFORE-PUBLISH";
        internal const string AfterSuccessVariant = "PK-AFTER-SUCCESS";
        internal const string NoRequestVariant = "PK-NO-REQUEST";

        private const string ControlFile = "arrange-control.json";
        private const string VerifyControlFile = "verify-control.json";
        private const string ReadyFile = "ready-to-kill.json";
        private const string ArrangeCompleteFile = "arrange-complete.json";
        private const string InconclusiveFile = "arrange-inconclusive.json";
        private const string VerifyEvidenceFile = "verify-evidence.json";
        private const string FatalFile = "fatal.txt";
        private const string SuccessorRunObservationMarker =
            "successor-run-observation-armed";
        private const string WorkloadProjectPath =
            "Assets/OpWeaveCompileSpikeWorkload/SpikeWorkload000.cs";
        private const int MaxVerifySeconds = 90;
        private const int MaxBlockMinutes = 20;
        private const string LifecycleObservationDisclosure =
            "read-only public CompileErrorCapture/BusyAttribution/SessionState snapshots; no verify-side ScriptsCompiledCondition probe is constructed because Check is not causally inert";

        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);
        private static readonly object s_eventSync = new object();

        private static string s_jobDir = "";
        private static string s_variant = "";
        private static string s_runId = "";
        private static string s_phase = "arrange";
        private static bool s_arrangeSubscribed;
        private static bool s_verifySubscribed;
        private static bool s_compileEventsSubscribed;
        private static bool s_accepted;
        private static bool s_workloadTouched;
        private static bool s_compileArmed;
        private static bool s_successorCompileObservationArmed;
        private static bool s_touchQueued;
        private static bool s_verifyDeadlineSet;
        private static int s_updateSeq;
        private static int s_compileStarted;
        private static int s_compileFinished;
        private static int s_assemblyFinished;
        private static int s_compileNotRequired;
        private static int s_armedCompileStarted;
        private static int s_armedCompileFinished;
        private static int s_armedCompileNotRequired;
        private static DateTime s_verifyDeadline;
        private static readonly List<JObject> s_lifecycleObservations = new List<JObject>();

        /// <summary>The -executeMethod entry point.</summary>
        public static void Run()
        {
            var scenario = Environment.GetEnvironmentVariable(
                EditorProcessHarness.ScenarioEnvVar) ?? "";
            var jobDir = Environment.GetEnvironmentVariable(
                EditorProcessHarness.JobDirEnvVar) ?? "";
            try
            {
                switch (scenario)
                {
                    case ArrangeScenario:
                        BeginArrange(jobDir);
                        return;
                    case VerifyScenario:
                        BeginVerify(jobDir);
                        return;
                    default:
                        throw new InvalidOperationException(
                            "unknown compile spike scenario '" + scenario + "'");
                }
            }
            catch (Exception exception)
            {
                Fail(jobDir, exception);
            }
        }

        // Domain reload continuation. The executeMethod call is not replayed
        // after a reload, so the arrange/verify control files re-arm the
        // update observer in the new domain. Process identity is never read
        // from SessionState here; it is measured and recorded.
        [InitializeOnLoadMethod]
        private static void OnDomainLoaded()
        {
            ArmPublicationBarrierBeforeStartupRecovery();
            EditorApplication.delayCall += ReArmAfterDomainLoad;
        }

        // Production recovery is itself a delayCall startup hook. Arming the
        // publication barrier in another delayCall is therefore too late: the
        // recovered compile wait can finish and publish before the harness is
        // reattached. InitializeOnLoadMethod runs after the production host's
        // InitializeOnLoad construction but before those delayCall hooks, so
        // this is the only test-owned point that can observe the terminal
        // append without changing production ordering.
        private static void ArmPublicationBarrierBeforeStartupRecovery()
        {
            var scenario = Environment.GetEnvironmentVariable(
                EditorProcessHarness.ScenarioEnvVar) ?? "";
            var successorNoRequest = scenario == VerifyScenario &&
                (Environment.GetEnvironmentVariable(VariantEnvVar) ?? "") ==
                    NoRequestVariant;
            if (scenario != ArrangeScenario && !successorNoRequest)
            {
                return;
            }
            var jobDir = Environment.GetEnvironmentVariable(
                EditorProcessHarness.JobDirEnvVar) ?? "";
            var variant = Environment.GetEnvironmentVariable(VariantEnvVar) ?? "";
            if (jobDir.Length == 0 || (!successorNoRequest &&
                variant != CompletedBeforePublishVariant &&
                variant != AfterSuccessVariant &&
                variant != NoRequestVariant))
            {
                return;
            }
            var controlPath = Path.Combine(jobDir, ControlFile);
            if (!File.Exists(controlPath))
            {
                return;
            }
            var control = ReadJson(controlPath);
            var runId = control.Value<string>("runId") ?? "";
            var host = OpWeaveRunnerHost.Current;
            if (runId.Length == 0 || host is null)
            {
                AppendEvent(jobDir, "prestart-publication-barrier-unavailable", new JObject
                {
                    ["variant"] = variant,
                    ["runIdPresent"] = runId.Length != 0,
                    ["hostPresent"] = host is not null,
                });
                return;
            }

            s_jobDir = jobDir;
            s_phase = successorNoRequest ? "verify" : "arrange";
            s_variant = variant;
            s_runId = runId;
            s_accepted = true;
            s_compileArmed = !successorNoRequest;
            s_workloadTouched = File.Exists(
                Path.Combine(jobDir, "compile-workload-touch.json"));
            if (successorNoRequest)
            {
                // Subscribe and install the existing journal-stream observer
                // before production startup recovery's delayCall can replay
                // the bare StepStarted. The observer changes one source file
                // only after attempt 2's StepStarted write and fsync complete.
                SubscribeCompileEvents();
                host.Store.JournalStreamWrapper = stream =>
                    new SuccessorRequestArmStream(
                        stream, jobDir, host.RunStoreRoot, runId);
                AppendEvent(jobDir, "prestart-successor-request-observer-armed", new JObject
                {
                    ["variant"] = variant,
                    ["runId"] = runId,
                    ["ordering"] = "InitializeOnLoadMethod before production delayCall startup recovery",
                    ["compileEventsSubscribed"] = true,
                    ["journalStreamWrapperInstalled"] = true,
                });
                return;
            }
            if (variant == CompletedBeforePublishVariant)
            {
                host.Store.JournalStreamWrapper = stream =>
                    new PublicationBarrierStream(stream, jobDir, host.RunStoreRoot, runId);
            }
            else if (variant == AfterSuccessVariant)
            {
                host.Store.JournalStreamWrapper = stream =>
                    new WorkloadTriggerStream(
                        stream, jobDir,
                        parkAfterDurableSuccess: true,
                        host.RunStoreRoot, runId);
            }
            else
            {
                host.Store.JournalStreamWrapper = stream =>
                    new PreRequestBarrierStream(stream, jobDir, host.RunStoreRoot, runId);
            }
            AppendEvent(jobDir, "prestart-publication-barrier-armed", new JObject
            {
                ["variant"] = variant,
                ["runId"] = runId,
                ["ordering"] = "InitializeOnLoadMethod before production delayCall startup recovery",
            });
        }

        private static void ReArmAfterDomainLoad()
        {
            try
            {
                var scenario = Environment.GetEnvironmentVariable(
                    EditorProcessHarness.ScenarioEnvVar) ?? "";
                var jobDir = Environment.GetEnvironmentVariable(
                    EditorProcessHarness.JobDirEnvVar) ?? "";
                if (jobDir.Length == 0)
                {
                    return;
                }
                if (scenario == ArrangeScenario &&
                    File.Exists(Path.Combine(jobDir, ControlFile)))
                {
                    BeginArrange(jobDir);
                }
                else if (scenario == VerifyScenario &&
                    File.Exists(Path.Combine(jobDir, VerifyControlFile)))
                {
                    BeginVerify(jobDir);
                }
            }
            catch (Exception exception)
            {
                var jobDir = Environment.GetEnvironmentVariable(
                    EditorProcessHarness.JobDirEnvVar) ?? "";
                Fail(jobDir, exception);
            }
        }

        // ── arrange child ──────────────────────────────────────────────

        private static void BeginArrange(string jobDir)
        {
            if (s_arrangeSubscribed)
            {
                return;
            }
            s_jobDir = jobDir;
            s_phase = "arrange";
            s_variant = Environment.GetEnvironmentVariable(VariantEnvVar) ?? "";
            if (s_variant.Length == 0)
            {
                throw new InvalidOperationException(VariantEnvVar + " is empty");
            }
            SubscribeCompileEvents();
            if (!File.Exists(Path.Combine(jobDir, ControlFile)))
            {
                AppendEvent(jobDir, "arrange-boot", new JObject
                {
                    ["variant"] = s_variant,
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["unity"] = Application.unityVersion,
                });
            }
            else
            {
                var control = ReadJson(Path.Combine(jobDir, ControlFile));
                s_runId = control.Value<string>("runId") ?? "";
                s_accepted = true;
                s_compileArmed = true;
                s_workloadTouched = File.Exists(
                    Path.Combine(jobDir, "compile-workload-touch.json"));
                AppendEvent(jobDir, "arrange-domain-continuation", LiveState());
                if (s_variant == WaitingFalseVariant || s_variant == WaitingTrueVariant)
                {
                    WriteInconclusive(
                        "a domain reload was crossed before the process kill; the waiting-token process-kill timing is invalid");
                    return;
                }
            }
            s_arrangeSubscribed = true;
            EditorApplication.update += ArrangeUpdate;
        }

        private static void ArrangeUpdate()
        {
            try
            {
                s_updateSeq++;
                var host = OpWeaveRunnerHost.Current;
                if (host is null)
                {
                    AppendThrottled("waiting-for-host");
                    return;
                }
                if (s_variant == CompletedBeforePublishVariant)
                {
                    // The compile normally crosses a domain reload before the
                    // wait can complete. Re-arm the forwarding publication
                    // observer on each rebuilt host/domain; the barrier itself
                    // is still taken only by the terminal write.
                    host.Store.JournalStreamWrapper = stream =>
                        new PublicationBarrierStream(stream, s_jobDir, host.RunStoreRoot, s_runId);
                }
                else if (s_variant == AfterSuccessVariant)
                {
                    // PK-AFTER-SUCCESS crosses the same compile-driven domain
                    // reload. Rebuild the post-durability barrier on the new
                    // host store; it must still forward bytes/fsync and hold
                    // only inside the terminal append return path.
                    host.Store.JournalStreamWrapper = stream =>
                        new WorkloadTriggerStream(
                            stream, s_jobDir,
                            parkAfterDurableSuccess: true,
                            host.RunStoreRoot, s_runId);
                }
                else if (s_variant == NoRequestVariant && s_runId.Length != 0)
                {
                    host.Store.JournalStreamWrapper = stream =>
                        new PreRequestBarrierStream(stream, s_jobDir, host.RunStoreRoot, s_runId);
                }
                if (!s_accepted)
                {
                    if (!CompileRegistrationReady(host))
                    {
                        AppendThrottled("waiting-for-registry");
                        return;
                    }
                    if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                    {
                        AppendThrottled("waiting-for-startup-compile-or-import");
                        return;
                    }
                    if ((s_variant == WaitingFalseVariant || s_variant == WaitingTrueVariant) &&
                        !s_workloadTouched)
                    {
                        // Leave the change unrefreshed: the compile operation's own
                        // RequestScriptCompilation then starts the cycle inside its
                        // attribution window instead of the harness injecting an
                        // external import that suspends the Run.
                        TouchCompileWorkload(
                            refresh: false,
                            ordering: "before Run acceptance and the operation's RequestScriptCompilation; no AssetDatabase.Refresh");
                    }
                    AcceptCompileRun(host);
                    return;
                }

                if (s_runId.Length == 0)
                {
                    var control = ReadJson(Path.Combine(s_jobDir, ControlFile));
                    s_runId = control.Value<string>("runId") ?? "";
                    if (s_runId.Length == 0)
                    {
                        throw new InvalidOperationException(
                            "arrange-control.json carries no runId");
                    }
                }

                var journal = JournalEvidence(host.RunStoreRoot, s_runId);
                AppendThrottled("arrange-live", journal);
                var lines = CompleteJournalLines(host.RunStoreRoot, s_runId);
                var started = LastRecord(lines, "step_started");
                var waiting = LastRecord(lines, "step_waiting");
                var succeeded = LastRecord(lines, "step_succeeded");
                var finished = LastRecord(lines, "run_finished");

                if (!s_workloadTouched && waiting is not null)
                {
                    TouchCompileWorkload();
                }

                switch (s_variant)
                {
                    case ControlVariant:
                        if (finished is not null)
                        {
                            host.FlushJournal();
                            WriteJson(Path.Combine(s_jobDir, ArrangeCompleteFile), new JObject
                            {
                                ["variant"] = s_variant,
                                ["runId"] = s_runId,
                                ["live"] = LiveState(),
                                ["compileEvents"] = CompileEvents(),
                                ["durableCompileEvents"] = DurableCompileEvents(s_jobDir, "arrange"),
                                ["journal"] = JournalEvidence(host.RunStoreRoot, s_runId),
                            });
                            EditorApplication.Exit(0);
                        }
                        return;
                    case AfterSuccessVariant:
                        // The supported boundary is inside the journal append's
                        // post-write/post-fsync return path. Reaching this observer
                        // after the record became visible means that exact barrier
                        // did not hold the append; never substitute a terminal-run
                        // kill and call it the positive control.
                        if (succeeded is not null || finished is not null)
                        {
                            WriteInconclusive(
                                "the post-commit step_succeeded barrier did not engage before the Run continued; a terminal-run kill is not valid PK-AFTER-SUCCESS evidence");
                        }
                        return;
                    case NoRequestVariant:
                        // If ArrangeUpdate can observe even step_started here, the
                        // append has returned on this same main thread. The exact
                        // pre-request barrier therefore did not hold; never turn a
                        // later compile wait into a substitute boundary.
                        if (started is not null)
                        {
                            WriteInconclusive(
                                "the post-fsync step_started barrier did not hold the append; the Run continued before the process kill");
                        }
                        return;
                    case WaitingFalseVariant:
                        if (waiting is not null)
                        {
                            var saw = SawCompiling(waiting);
                            if (CompileInFlight() && saw == false)
                            {
                                host.FlushJournal();
                                WriteReady(host,
                                    "step_waiting durable with sawCompiling=false while compile is in flight");
                                ParkForKill();
                            }
                            else if (saw == true)
                            {
                                WriteInconclusive(
                                    "a Poll folded sawCompiling=true before the false-token checkpoint");
                            }
                            else if (CompileCompleteSinceArm())
                            {
                                WriteInconclusive(
                                    "the compile completed before the false-token kill checkpoint");
                            }
                        }
                        return;
                    case WaitingTrueVariant:
                        if (waiting is not null)
                        {
                            var saw = SawCompiling(waiting);
                            if (CompileInFlight() && saw == true)
                            {
                                host.FlushJournal();
                                WriteReady(host,
                                    "step_waiting durable with sawCompiling=true while compile is in flight");
                                ParkForKill();
                            }
                            else if (succeeded is not null || finished is not null)
                            {
                                WriteInconclusive(
                                    "the compile wait reached a terminal record before a sawCompiling=true in-flight kill checkpoint");
                            }
                        }
                        return;
                    case CompletedBeforePublishVariant:
                        // The journal stream barrier itself writes the checkpoint
                        // and parks inside the terminal write. Reaching a finished
                        // Run means the parent did not kill the armed boundary.
                        if (finished is not null)
                        {
                            WriteInconclusive(
                                "the terminal publication barrier was not killed; the Run completed");
                        }
                        return;
                    default:
                        throw new InvalidOperationException(
                            "unknown compile spike variant '" + s_variant + "'");
                }
            }
            catch (Exception exception)
            {
                Fail(s_jobDir, exception);
            }
        }

        private static bool CompileRegistrationReady(OpWeaveRunnerHost host)
        {
            var snapshot = host.CurrentRegistrySnapshot();
            return snapshot?.Operations.Any(op =>
                op.Descriptor.Id == CompileScriptsOperation.OperationId &&
                op.Descriptor.Version == 1) == true;
        }

        private static void AcceptCompileRun(OpWeaveRunnerHost host)
        {
            var snapshot = host.CurrentRegistrySnapshot() ??
                throw new InvalidOperationException("the production registry snapshot is unavailable");
            var registration = snapshot.Operations.Single(op =>
                op.Descriptor.Id == CompileScriptsOperation.OperationId &&
                op.Descriptor.Version == 1);
            var outputTypes = new Dictionary<string, string>
            {
                [CompileScriptsOperation.ResultPort] = "core.Json",
            };
            var stepTimeoutSeconds =
                s_variant == CompletedBeforePublishVariant ? 60 : 30;
            var step = new PlanStep(
                0,
                "compile",
                CompileScriptsOperation.OperationId,
                1,
                registration.DescriptorHash,
                registration.ImplementationHash,
                new Dictionary<string, InputSource>(),
                outputTypes,
                new Dictionary<string, int> { ["next"] = -1 },
                Array.Empty<string>(),
                stepTimeoutSeconds,
                new RetryPolicy(),
                Idempotency.Idempotent);
            var steps = new PlanStep[] { step };
            var workflowId = "opweave.compile-process-kill-spike";
            var plan = SpikePlan(workflowId, steps);
            var doc = RunnerHostFixture.Doc(
                workflowId,
                new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "compile",
                        Operation = CompileScriptsOperation.OperationId,
                        Version = 1,
                    },
                },
                new List<ControlEdge>());
            var accepted = host.AcceptRun(
                plan, doc, ActorKind.Agent, new AcceptOptions(null, false));
            if (!accepted.Ok || accepted.Value is null)
            {
                throw new InvalidOperationException(
                    "compile spike Run acceptance failed: " +
                    string.Join(" | ", accepted.Diagnostics.Select(d => d.ToString())));
            }

            s_runId = accepted.Value.RunId;
            s_accepted = true;
            s_compileArmed = true;
            if (s_variant == CompletedBeforePublishVariant)
            {
                host.Store.JournalStreamWrapper = stream =>
                    new PublicationBarrierStream(stream, s_jobDir, host.RunStoreRoot, s_runId);
            }
            else if (s_variant == AfterSuccessVariant)
            {
                // Exact positive-control boundary: forward the terminal write and
                // fsync first, then hold inside the append return path. The record
                // is durable while the Run has provably not continued to
                // run_finished yet.
                host.Store.JournalStreamWrapper = stream =>
                    new WorkloadTriggerStream(
                        stream, s_jobDir,
                        parkAfterDurableSuccess: true,
                        host.RunStoreRoot, s_runId);
            }
            else if (s_variant == NoRequestVariant)
            {
                host.Store.JournalStreamWrapper = stream =>
                    new PreRequestBarrierStream(stream, s_jobDir, host.RunStoreRoot, s_runId);
            }
            else
            {
                // Forwarding-only observer: after the first step_waiting bytes
                // are durable it queues the workload touch on delayCall. This
                // tightens the arrange ordering without changing the journal
                // write/flush ordering being observed.
                host.Store.JournalStreamWrapper = stream =>
                    new WorkloadTriggerStream(stream, s_jobDir);
            }
            WriteJson(Path.Combine(s_jobDir, ControlFile), new JObject
            {
                ["formatVersion"] = 1,
                ["variant"] = s_variant,
                ["runId"] = s_runId,
                ["arrangePid"] = Process.GetCurrentProcess().Id,
                ["arrangeSessionId"] = EditorSessionId.GetOrCreate(),
                ["unity"] = Application.unityVersion,
                ["storeRoot"] = host.RunStoreRoot,
                ["acceptedUtc"] = DateTime.UtcNow.ToString("O"),
            });
            AppendEvent(s_jobDir, "compile-run-accepted", new JObject
            {
                ["runId"] = s_runId,
                ["live"] = LiveState(),
            });
        }

        // The spike builds its Plan by hand because no workflow document compile
        // is involved. It still must carry the live SG-11 environment identifiers:
        // the strict recovery contract compares all six persisted values before
        // driving a recovered step, so a fixture constant would make the evidence
        // stale before it was collected.
        private static CompiledPlan SpikePlan(string workflowId, IReadOnlyList<PlanStep> steps)
        {
            var captured = UnityEnvironmentSnapshot.Capture();
            if (!captured.Ok || captured.Value is null)
            {
                throw new InvalidOperationException(
                    "the compile spike could not capture the required Unity environment identifiers: " +
                    string.Join(" | ", captured.Diagnostics.Select(d => d.ToString())));
            }
            var environment = captured.Value;
            var defines = new JArray();
            foreach (var define in environment.ScriptingDefineSymbols)
            {
                defines.Add(define);
            }
            var inputsValue = RunnerHostFixture.Json("{}");
            var hashInput = JsonValue.From(new JObject
            {
                ["canonicalJsonVersion"] = 1,
                ["environmentIdentifiers"] = new JObject
                {
                    ["unityVersion"] = environment.UnityVersion,
                    ["editorOS"] = environment.EditorOS,
                    ["activeBuildTarget"] = environment.ActiveBuildTarget,
                    ["scriptingBackend"] = environment.ScriptingBackend,
                    ["apiCompatibilityLevel"] = environment.ApiCompatibilityLevel,
                    ["scriptingDefineSymbols"] = defines,
                },
                ["executionInputs"] = PlanHashInputParts.ExecutionInputs(
                    Array.Empty<string>(), inputsValue.ToToken()),
                ["requiredEffects"] = PlanHashInputParts.RequiredEffects(
                    steps, Array.Empty<ApprovalRequirement>()),
                ["resolvedWorkflow"] = new JObject
                {
                    ["id"] = workflowId,
                    ["inputs"] = new JArray(),
                    ["outputs"] = new JArray(),
                },
                ["retry"] = PlanHashInputParts.Retry(steps),
                ["steps"] = PlanHashInputParts.Steps(steps),
                ["timeouts"] = PlanHashInputParts.Timeouts(steps),
                ["transitions"] = PlanHashInputParts.Transitions(steps),
                ["usedCodecFingerprints"] = new JArray(),
                ["usedOperationFingerprints"] =
                    PlanHashInputParts.OperationFingerprints(steps),
                ["usedTypeFingerprints"] = new JArray(),
            });
            return new CompiledPlan(
                "plan_" + Identifiers.NewUlid(),
                CanonicalJson.Sha256(hashInput.ToToken()),
                workflowId,
                new string('b', 64),
                new string('c', 64),
                inputsValue,
                steps,
                Array.Empty<PlanOutput>(),
                Array.Empty<string>(),
                new List<ApprovalRequirement>(),
                Array.Empty<PlanSourceMapEntry>(),
                hashInput);
        }

        private static void ArmSuccessorCompileObservation(
            string jobDir, string storeRoot, string runId)
        {
            if (s_successorCompileObservationArmed)
            {
                return;
            }

            var touch = TouchCompileWorkload(
                refresh: false,
                ordering: "after successor attempt 2 step_started write and Flush(flushToDisk: true); before the append returns to RunLoop, before RunAttempt/Execute/RequestScriptCompilation; no AssetDatabase.Refresh",
                appendEvent: false);
            if (touch is null)
            {
                AppendEvent(jobDir, "successor-compile-workload-missing", new JObject
                {
                    ["runId"] = runId,
                    ["step"] = 0,
                    ["attempt"] = 2,
                    ["appendReturned"] = false,
                });
                return;
            }

            s_successorCompileObservationArmed = true;
            s_workloadTouched = true;
            s_compileArmed = true;
            // Keep the test's pipeline observer after production's handler so
            // its snapshot can confirm BusyAttribution saw this same start.
            CompilationPipeline.compilationStarted -= OnCompilationStarted;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            AppendEvent(jobDir, SuccessorRunObservationMarker, new JObject
            {
                ["variant"] = NoRequestVariant,
                ["runId"] = runId,
                ["storeRoot"] = storeRoot,
                ["step"] = 0,
                ["attempt"] = 2,
                ["writeForwarded"] = true,
                ["flushToDiskForwarded"] = true,
                ["appendReturned"] = false,
                ["executeReached"] = false,
                ["requestCompilationReached"] = false,
                ["ordering"] = "the observer runs inside Flush after forwarding the real StepStarted fsync; FileRunStore.WriteJournalLines cannot return until this Flush returns, and RunLoop cannot call RunAttempt, Execute or RequestScriptCompilation before the append returns",
                ["workloadTouch"] = touch,
            });
        }

        private static JObject? TouchCompileWorkload(
            bool refresh = true,
            string ordering = "after RequestScriptCompilation/initial step_waiting; arrangement instrumentation disclosed",
            bool appendEvent = true)
        {
            s_workloadTouched = true;
            var path = Path.Combine(
                EditorProcessHarness.ProjectRoot,
                WorkloadProjectPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                AppendEvent(s_jobDir, "compile-workload-missing", new JObject
                {
                    ["path"] = path,
                });
                return null;
            }
            var beforeBytes = File.ReadAllBytes(path);
            var text = File.ReadAllText(path);
            File.WriteAllText(
                path,
                text + "\n// compile-spike touch " + DateTime.UtcNow.Ticks.ToString() + "\n",
                s_utf8);
            var afterBytes = File.ReadAllBytes(path);
            var touchEvidence = new JObject
            {
                ["path"] = WorkloadProjectPath,
                ["bytesBefore"] = beforeBytes.Length,
                ["bytesAfter"] = afterBytes.Length,
                ["sha256Before"] = Sha256Hex(beforeBytes),
                ["sha256After"] = Sha256Hex(afterBytes),
                ["ordering"] = ordering,
                ["utc"] = DateTime.UtcNow.ToString("O"),
            };
            WriteJson(Path.Combine(s_jobDir, "compile-workload-touch.json"), touchEvidence);
            if (appendEvent)
            {
                AppendEvent(s_jobDir, "compile-workload-touched", touchEvidence);
            }
            if (refresh)
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            }
            return touchEvidence;
        }

        // ── verify child ───────────────────────────────────────────────

        private static void BeginVerify(string jobDir)
        {
            if (s_verifySubscribed)
            {
                return;
            }
            s_jobDir = jobDir;
            s_phase = "verify";
            s_variant = Environment.GetEnvironmentVariable(VariantEnvVar) ?? "";
            if (s_variant.Length == 0)
            {
                throw new InvalidOperationException(VariantEnvVar + " is empty");
            }
            SubscribeCompileEvents();
            if (!File.Exists(Path.Combine(jobDir, VerifyControlFile)))
            {
                WriteJson(Path.Combine(jobDir, VerifyControlFile), new JObject
                {
                    ["formatVersion"] = 1,
                    ["verifyPid"] = Process.GetCurrentProcess().Id,
                    ["verifySessionId"] = EditorSessionId.GetOrCreate(),
                    ["startedUtc"] = DateTime.UtcNow.ToString("O"),
                });
                AppendEvent(jobDir, "verify-boot", LiveState());
            }
            else
            {
                var persisted = PersistedLifecycleObservations();
                while (s_lifecycleObservations.Count < persisted.Count)
                {
                    s_lifecycleObservations.Add((JObject)persisted[s_lifecycleObservations.Count]);
                }
                AppendEvent(jobDir, "verify-domain-continuation", LiveState());
            }
            s_verifySubscribed = true;
            EditorApplication.update += VerifyUpdate;
        }

        private static void VerifyUpdate()
        {
            try
            {
                s_updateSeq++;
                if (!s_verifyDeadlineSet)
                {
                    s_verifyDeadline = DateTime.UtcNow.AddSeconds(MaxVerifySeconds);
                    s_verifyDeadlineSet = true;
                }
                var control = ReadJson(Path.Combine(s_jobDir, ControlFile));
                var runId = control.Value<string>("runId") ?? "";
                var storeRoot = control.Value<string>("storeRoot") ?? "";
                if (runId.Length == 0 || storeRoot.Length == 0)
                {
                    throw new InvalidOperationException(
                        "arrange control lacks runId/storeRoot");
                }
                var host = OpWeaveRunnerHost.Current;
                var journal = JournalEvidence(storeRoot, runId);
                AppendThrottled("verify-live", journal);
                RecordVerifyLifecycleObservation();

                var terminalObserved = (s_variant == AfterSuccessVariant ||
                    s_variant == NoRequestVariant)
                    ? journal.Value<int>("runFinishedCount") > 0 ||
                        journal.Value<int>("stepNeedsReviewCount") > 0 ||
                        journal.Value<int>("stepFailedCount") > 0
                    : journal.Value<int>("stepSucceededCount") > 0 ||
                        journal.Value<int>("runFinishedCount") > 0 ||
                        journal.Value<int>("stepNeedsReviewCount") > 0 ||
                        journal.Value<int>("stepFailedCount") > 0;
                var enoughMeasurements = s_lifecycleObservations.Count >= 8;
                var compileSettled = !EditorApplication.isCompiling &&
                    !EditorApplication.isUpdating && s_updateSeq > 20;
                var recoveryObserved = host?.Coordinator.StateOf(runId) is not null;
                if ((recoveryObserved && enoughMeasurements && terminalObserved && compileSettled) ||
                    DateTime.UtcNow >= s_verifyDeadline)
                {
                    WriteVerifyEvidence(control, host, journal);
                    EditorApplication.Exit(0);
                }
            }
            catch (Exception exception)
            {
                Fail(s_jobDir, exception);
            }
        }

        // Replacement for the withdrawn verify-side condition probe: observe only
        // public read-only lifecycle state. Constructing a second
        // ScriptsCompiledCondition and calling Check would fold errors and close
        // production capture/attribution windows, perturbing the successor behavior
        // under measurement. The production Run's own condition outcomes remain
        // visible through the authoritative journal.
        private static void RecordVerifyLifecycleObservation()
        {
            if (s_lifecycleObservations.Count >= 12)
            {
                return;
            }
            RecordLifecycleObservation(new JObject
            {
                ["seq"] = s_lifecycleObservations.Count,
                ["utc"] = DateTime.UtcNow.ToString("O"),
                ["updateSeq"] = s_updateSeq,
                ["live"] = LiveState(),
                ["compileLifecycle"] = CaptureLifecycleState(),
                ["measurementOnly"] = true,
                ["causallyInert"] = true,
                ["measurementSideEffects"] = LifecycleObservationDisclosure,
            });
        }

        private static JObject CaptureLifecycleState()
        {
            var records = new JArray();
            foreach (var record in BusyAttribution.OpenRecords)
            {
                records.Add(new JObject
                {
                    ["generation"] = record.Generation,
                    ["runId"] = record.RunId,
                    ["step"] = record.Step,
                    ["attempt"] = record.Attempt,
                    ["operationId"] = record.OperationId,
                    ["kind"] = record.TriggerKind.ToString(),
                    ["sawCompile"] = record.SawCompile,
                    ["degraded"] = record.Degraded,
                    ["expired"] = record.Expired,
                });
            }
            return new JObject
            {
                ["compileWaitWindowOpen"] = CompileErrorCapture.WaitWindowOpen,
                ["compileFinishedCount"] = CompileErrorCapture.FinishedCount,
                ["recentCompileErrorCount"] = CompileErrorCapture.RecentErrors.Count,
                ["openAttributionRecordCount"] = records.Count,
                ["openAttributionRecords"] = records,
            };
        }

        private static void RecordLifecycleObservation(JObject check)
        {
            s_lifecycleObservations.Add(check);
            try
            {
                File.AppendAllText(
                    Path.Combine(s_jobDir, "verify-lifecycle-observations.ndjson"),
                    check.ToString(Newtonsoft.Json.Formatting.None) + "\n",
                    s_utf8);
            }
            catch (Exception)
            {
                // The final evidence still carries the in-domain list when the
                // append fails; fatal evidence remains authoritative.
            }
        }

        private static JArray PersistedLifecycleObservations()
        {
            var checks = new JArray();
            var path = Path.Combine(s_jobDir, "verify-lifecycle-observations.ndjson");
            if (!File.Exists(path))
            {
                foreach (var check in s_lifecycleObservations)
                {
                    checks.Add(check);
                }
                return checks;
            }
            foreach (var line in File.ReadAllLines(path))
            {
                if (line.Trim().Length == 0)
                {
                    continue;
                }
                try
                {
                    checks.Add(JObject.Parse(line));
                }
                catch (Exception)
                {
                    // A torn final observer line is not a measurement; the raw
                    // ndjson artifact remains beside verify-evidence.json.
                }
            }
            return checks;
        }

        private static void WriteVerifyEvidence(
            JObject arrangeControl, OpWeaveRunnerHost? host, JObject journal)
        {
            var runId = arrangeControl.Value<string>("runId")!;
            var storeRoot = arrangeControl.Value<string>("storeRoot")!;
            object state;
            try
            {
                if (host is null)
                {
                    state = "host-unavailable";
                }
                else
                {
                    var observed = host.Coordinator.StateOf(runId);
                    state = observed is null
                        ? "run-not-attached"
                        : observed.Value.ToString();
                }
            }
            catch (Exception exception)
            {
                state = "state-read-error: " + exception.GetType().Name;
            }
            var evidence = new JObject
            {
                ["formatVersion"] = 1,
                ["measurementOnly"] = true,
                ["ownerContractDecision"] = s_variant == NoRequestVariant
                    ? "owner-approved exact-candidate control-flow proof plus armed successor Editor evidence; real compile cycle and journal success required"
                    : "positive-proof-needs-review; foreign wait timeout outcome asserted, compile completion itself not inferred",
                ["lifecycleObservationEffects"] = LifecycleObservationDisclosure,
                ["arrange"] = arrangeControl,
                ["verify"] = new JObject
                {
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["sessionId"] = EditorSessionId.GetOrCreate(),
                    ["unity"] = Application.unityVersion,
                    ["live"] = LiveState(),
                    ["runStateObserved"] = JToken.FromObject(state),
                    ["compileEvents"] = CompileEvents(),
                    ["durableCompileEvents"] = DurableCompileEvents(s_jobDir, "verify"),
                    ["successorWorkloadTouch"] = ReadOptionalJson(
                        Path.Combine(s_jobDir, "compile-workload-touch.json")),
                },
                ["sessionStateMeasurement"] = new JObject
                {
                    ["arrangeSessionId"] = arrangeControl.Value<string>("arrangeSessionId"),
                    ["verifySessionId"] = EditorSessionId.GetOrCreate(),
                    ["domainReloadCount"] = DomainReloadCounter.Current,
                    ["compileFinishedCount"] = CompileErrorCapture.FinishedCount,
                    ["note"] = "measurement only; successor-process SessionState behavior is not assumed",
                },
                ["journal"] = journal,
                ["firstLifecycleObservations"] = PersistedLifecycleObservations(),
                ["generatedTypeProbe"] = GeneratedTypeProbe(),
                ["files"] = StoreFileEvidence(storeRoot, runId),
                ["completedUtc"] = DateTime.UtcNow.ToString("O"),
            };
            WriteJson(Path.Combine(s_jobDir, VerifyEvidenceFile), evidence);
        }

        // Diagnostic successor artifact evidence only: whether the workload type
        // compiled before the kill is loadable in the successor domain. This does
        // not prove which compile produced it and is not treated as ratified
        // cross-process completion evidence.
        private static JObject GeneratedTypeProbe()
        {
            const string typeName = "OpWeaveCompileSpikeWorkload.SpikeWorkload000";
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type? type = null;
                try
                {
                    type = assembly.GetType(typeName, throwOnError: false);
                }
                catch (Exception)
                {
                    // A partially loaded collectible/dynamic assembly is not spike
                    // evidence; keep probing the ordinary compiled assemblies.
                }
                if (type is not null)
                {
                    return new JObject
                    {
                        ["typeName"] = typeName,
                        ["loadable"] = true,
                        ["assembly"] = assembly.GetName().Name,
                        ["assemblyLocation"] = assembly.Location,
                        ["contractMeaning"] = "diagnostic only; not ratified completion evidence",
                    };
                }
            }
            return new JObject
            {
                ["typeName"] = typeName,
                ["loadable"] = false,
                ["contractMeaning"] = "diagnostic only; not ratified completion evidence",
            };
        }

        // ── shared evidence helpers ────────────────────────────────────

        private static void WriteReady(OpWeaveRunnerHost host, string boundary)
        {
            CopySharedFile(
                JournalPath(host.RunStoreRoot, s_runId),
                Path.Combine(s_jobDir, "journal-at-ready.ndjson"));
            var payload = new JObject
            {
                ["formatVersion"] = 1,
                ["variant"] = s_variant,
                ["boundary"] = boundary,
                ["runId"] = s_runId,
                ["utc"] = DateTime.UtcNow.ToString("O"),
                ["pid"] = Process.GetCurrentProcess().Id,
                ["sessionId"] = EditorSessionId.GetOrCreate(),
                ["live"] = LiveState(),
                ["compileEvents"] = CompileEvents(),
                ["durableCompileEvents"] = DurableCompileEvents(s_jobDir, "arrange"),
                ["journal"] = JournalEvidence(host.RunStoreRoot, s_runId),
                ["files"] = StoreFileEvidence(host.RunStoreRoot, s_runId),
                ["instrumentation"] = s_variant == CompletedBeforePublishVariant
                    ? "FileRunStore.JournalStreamWrapper held before forwarding the terminal write; all other writes forward unchanged"
                    : "forwarding-only FileRunStore.JournalStreamWrapper scheduled the disclosed workload touch; boundary observed after durable journal evidence",
            };
            WriteJson(Path.Combine(s_jobDir, ReadyFile), payload);
        }

        private static void WriteInconclusive(string reason)
        {
            WriteJson(Path.Combine(s_jobDir, InconclusiveFile), new JObject
            {
                ["variant"] = s_variant,
                ["reason"] = reason,
                ["live"] = LiveState(),
                ["compileEvents"] = CompileEvents(),
                ["durableCompileEvents"] = DurableCompileEvents(s_jobDir, "arrange"),
            });
            EditorApplication.Exit(2);
        }

        private static void ParkForKill()
        {
            var stop = Path.Combine(s_jobDir, "child.stop");
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(MaxBlockMinutes);
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(stop))
                {
                    EditorApplication.Exit(0);
                    return;
                }
                Thread.Sleep(100);
            }
            EditorApplication.Exit(4);
        }

        private static string JournalPath(string storeRoot, string runId) =>
            Path.Combine(storeRoot, "Runs", runId, "journal.ndjson");

        private static string[] CompleteJournalLines(string storeRoot, string runId)
        {
            var path = JournalPath(storeRoot, runId);
            return File.Exists(path)
                ? EditorProcessHarness.ReadAllLinesShared(path)
                : Array.Empty<string>();
        }

        private static JObject? LastRecord(string[] lines, string type)
        {
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                try
                {
                    var record = JObject.Parse(lines[i]);
                    if (record.Value<string>("type") == type)
                    {
                        return record;
                    }
                }
                catch (Exception)
                {
                    // A line reader only returns newline-terminated records; a
                    // malformed complete record is evidence and is kept in the
                    // raw journal copy, not hidden by this observer.
                }
            }
            return null;
        }

        private static bool? SawCompiling(JObject waitingRecord)
        {
            var token = (waitingRecord["data"] as JObject)?["resumeToken"] as JObject;
            if (token?["sawCompiling"] is not JToken value)
            {
                return null;
            }
            return value.Type == JTokenType.Boolean && value.Value<bool>();
        }

        private static bool CompileInFlight() =>
            EditorApplication.isCompiling || s_armedCompileStarted > s_armedCompileFinished;

        private static bool CompileCompleteSinceArm() =>
            s_armedCompileFinished > 0 || s_armedCompileNotRequired > 0;

        private static JObject JournalEvidence(string storeRoot, string runId)
        {
            var path = JournalPath(storeRoot, runId);
            var result = new JObject
            {
                ["path"] = path,
                ["exists"] = File.Exists(path),
            };
            if (!File.Exists(path))
            {
                return result;
            }
            byte[] bytes;
            using (var stream = EditorProcessHarness.OpenSharedRead(path))
            {
                bytes = new byte[stream.Length];
                var read = 0;
                while (read < bytes.Length)
                {
                    var n = stream.Read(bytes, read, bytes.Length - read);
                    if (n <= 0)
                    {
                        break;
                    }
                    read += n;
                }
                if (read != bytes.Length)
                {
                    Array.Resize(ref bytes, read);
                }
            }
            result["byteLength"] = bytes.Length;
            result["sha256"] = Sha256Hex(bytes);
            result["newlineTerminated"] = bytes.Length > 0 && bytes[bytes.Length - 1] == 0x0a;
            var text = s_utf8.GetString(bytes);
            var segments = text.Split('\n');
            var completeCount = Math.Max(0, segments.Length - 1);
            result["recordCount"] = completeCount;
            result["tornTailBytes"] = bytes.Length > 0 && bytes[bytes.Length - 1] == 0x0a
                ? 0
                : segments.Length == 0 ? 0 : s_utf8.GetByteCount(segments[segments.Length - 1]);

            var stepStarted = 0;
            var stepWaiting = 0;
            var stepSucceeded = 0;
            var stepFailed = 0;
            var stepNeedsReview = 0;
            var runFinished = 0;
            JObject? last = null;
            for (var i = 0; i < completeCount; i++)
            {
                try
                {
                    var record = JObject.Parse(segments[i]);
                    last = record;
                    switch (record.Value<string>("type"))
                    {
                        case "step_started" when record.Value<int?>("step") == 0:
                            stepStarted++;
                            break;
                        case "step_waiting" when record.Value<int?>("step") == 0:
                            stepWaiting++;
                            break;
                        case "step_succeeded" when record.Value<int?>("step") == 0:
                            stepSucceeded++;
                            break;
                        case "step_failed" when record.Value<int?>("step") == 0:
                            stepFailed++;
                            break;
                        case "step_needs_review" when record.Value<int?>("step") == 0:
                            stepNeedsReview++;
                            break;
                        case "run_finished":
                            runFinished++;
                            break;
                    }
                }
                catch (Exception)
                {
                    // Keep raw evidence; malformed complete lines are not parsed.
                }
            }
            result["stepStartedCount"] = stepStarted;
            result["stepWaitingCount"] = stepWaiting;
            result["stepSucceededCount"] = stepSucceeded;
            result["stepFailedCount"] = stepFailed;
            result["stepNeedsReviewCount"] = stepNeedsReview;
            result["runFinishedCount"] = runFinished;
            if (last is not null)
            {
                result["lastRecord"] = new JObject
                {
                    ["type"] = last.Value<string>("type"),
                    ["seq"] = last.Value<int?>("seq"),
                    ["step"] = last.Value<int?>("step"),
                    ["attempt"] = last.Value<int?>("attempt"),
                    ["session"] = last.Value<string>("session"),
                };
                var token = (last["data"] as JObject)?["resumeToken"] as JObject;
                if (token is not null)
                {
                    result["lastResumeToken"] = token.DeepClone();
                }
                else
                {
                    // The latest StepWaiting may not be the final record. Keep
                    // the wait token available for measurement without making
                    // it the recovery verdict.
                    var lines = CompleteJournalLines(storeRoot, runId);
                    var waiting = LastRecord(lines, "step_waiting");
                    var waitToken = (waiting?["data"] as JObject)?["resumeToken"] as JObject;
                    if (waitToken is not null)
                    {
                        result["lastResumeToken"] = waitToken.DeepClone();
                    }
                }
            }
            return result;
        }

        private static JObject StoreFileEvidence(string storeRoot, string runId)
        {
            var runDir = Path.Combine(storeRoot, "Runs", runId);
            var files = new JObject();
            foreach (var name in new[]
                { "journal.ndjson", "state.json", "plan.json", "workflow.json" })
            {
                files[name] = FileEvidence(Path.Combine(runDir, name));
            }
            files["lock.json"] = FileEvidence(Path.Combine(storeRoot, "lock.json"));
            files["coordinator.lock"] = FileEvidence(
                Path.Combine(storeRoot, "coordinator.lock"));
            return files;
        }

        private static JObject FileEvidence(string path)
        {
            var result = new JObject
            {
                ["path"] = path,
                ["exists"] = File.Exists(path),
            };
            if (!File.Exists(path))
            {
                return result;
            }
            byte[] bytes;
            try
            {
                using (var stream = EditorProcessHarness.OpenSharedRead(path))
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    bytes = memory.ToArray();
                }
                result["byteLength"] = bytes.Length;
                result["sha256"] = Sha256Hex(bytes);
                if (bytes.Length < 4096)
                {
                    result["utf8Preview"] = s_utf8.GetString(bytes);
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // coordinator.lock is expected to be a share-mode-zero OS
                // exclusion while the arrange child owns it. Preserve that
                // inability to open it as evidence rather than killing the
                // arrangement with an observer exception.
                result["readError"] = exception.GetType().Name + ": " + exception.Message;
            }
            return result;
        }

        private static JObject LiveState()
        {
            return new JObject
            {
                ["utc"] = DateTime.UtcNow.ToString("O"),
                ["pid"] = Process.GetCurrentProcess().Id,
                ["unity"] = Application.unityVersion,
                ["editorSessionId"] = EditorSessionId.GetOrCreate(),
                ["isCompiling"] = EditorApplication.isCompiling,
                ["isUpdating"] = EditorApplication.isUpdating,
                ["scriptCompilationFailed"] = EditorUtility.scriptCompilationFailed,
                ["domainReloadCount"] = DomainReloadCounter.Current,
                ["compileFinishedCount"] = CompileErrorCapture.FinishedCount,
                ["updateSeq"] = s_updateSeq,
            };
        }

        private static JObject CompileEvents()
        {
            lock (s_eventSync)
            {
                return new JObject
                {
                    ["compilationStarted"] = s_compileStarted,
                    ["compilationFinished"] = s_compileFinished,
                    ["assemblyCompilationFinished"] = s_assemblyFinished,
                    ["assemblyCompilationNotRequired"] = s_compileNotRequired,
                    ["armedCompilationStarted"] = s_armedCompileStarted,
                    ["armedCompilationFinished"] = s_armedCompileFinished,
                    ["armedAssemblyCompilationNotRequired"] = s_armedCompileNotRequired,
                    ["domainLocalOnly"] = true,
                };
            }
        }

        // Static compile counters die with the domain that observed the events;
        // a real compile is expected to cross exactly that boundary. The durable
        // NDJSON is therefore the control's authority. Counts are split into all
        // observed events and events after the first post-acceptance marker, so
        // startup compilation noise before the spike Run cannot validate it.
        private static JObject DurableCompileEvents(string jobDir, string phase)
        {
            var path = Path.Combine(jobDir, phase + "-events.ndjson");
            var writeFailurePath = EventWriteFailurePath(jobDir, phase);
            var writeFailureCount = CountNonblankLines(writeFailurePath);
            var result = new JObject
            {
                ["path"] = path,
                ["exists"] = File.Exists(path),
                ["authority"] = "durable NDJSON; domain-local static counters are diagnostic only",
                ["compilationStarted"] = 0,
                ["compilationFinished"] = 0,
                ["assemblyCompilationFinished"] = 0,
                ["assemblyCompilationNotRequired"] = 0,
                ["armedCompilationStarted"] = 0,
                ["armedCompilationFinished"] = 0,
                ["armedAssemblyCompilationFinished"] = 0,
                ["armedAssemblyCompilationNotRequired"] = 0,
                ["malformedLines"] = 0,
                ["eventWriteFailureCount"] = writeFailureCount,
                ["eventWriteFailurePath"] = writeFailurePath,
                ["armMarker"] = JValue.CreateNull(),
                ["evidenceComplete"] = false,
            };
            if (!File.Exists(path))
            {
                return result;
            }
            string[] lines;
            try
            {
                lines = EditorProcessHarness.ReadAllLinesShared(path);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                result["readError"] = exception.GetType().Name + ": " + exception.Message;
                return result;
            }

            var armed = false;
            string? armMarker = null;
            var malformed = 0;
            var lineNumber = 0;
            foreach (var line in lines)
            {
                lineNumber++;
                if (line.Trim().Length == 0)
                {
                    continue;
                }
                JObject item;
                try
                {
                    item = JObject.Parse(line);
                }
                catch (Exception)
                {
                    malformed++;
                    continue;
                }
                var eventName = item.Value<string>("event") ?? "";
                if (!armed &&
                    (eventName == "compile-run-accepted" ||
                     eventName == "compile-workload-touched" ||
                     eventName == SuccessorRunObservationMarker ||
                     eventName == "arrange-domain-continuation"))
                {
                    armed = true;
                    armMarker = eventName + " at line " + lineNumber;
                }

                var started = eventName == "compilationStarted";
                var finished = eventName == "compilationFinished";
                var assemblyFinished = eventName == "assemblyCompilationFinished";
                var notRequired = eventName == "assemblyCompilationNotRequired";
                if (!started && !finished && !assemblyFinished && !notRequired)
                {
                    continue;
                }
                if (started)
                {
                    result["compilationStarted"] = result.Value<int>("compilationStarted") + 1;
                    if (armed) result["armedCompilationStarted"] = result.Value<int>("armedCompilationStarted") + 1;
                }
                else if (finished)
                {
                    result["compilationFinished"] = result.Value<int>("compilationFinished") + 1;
                    if (armed) result["armedCompilationFinished"] = result.Value<int>("armedCompilationFinished") + 1;
                }
                else if (assemblyFinished)
                {
                    result["assemblyCompilationFinished"] = result.Value<int>("assemblyCompilationFinished") + 1;
                    if (armed) result["armedAssemblyCompilationFinished"] = result.Value<int>("armedAssemblyCompilationFinished") + 1;
                }
                else
                {
                    result["assemblyCompilationNotRequired"] = result.Value<int>("assemblyCompilationNotRequired") + 1;
                    if (armed) result["armedAssemblyCompilationNotRequired"] = result.Value<int>("armedAssemblyCompilationNotRequired") + 1;
                }
            }
            result["malformedLines"] = malformed;
            if (armMarker is not null)
            {
                result["armMarker"] = armMarker;
            }
            result["evidenceComplete"] =
                malformed == 0 && writeFailureCount == 0 && armMarker is not null;
            return result;
        }

        private static int CountNonblankLines(string path)
        {
            if (!File.Exists(path))
            {
                return 0;
            }
            try
            {
                return EditorProcessHarness.ReadAllLinesShared(path)
                    .Count(line => line.Trim().Length != 0);
            }
            catch (Exception)
            {
                // The failure sidecar is diagnostic; absence of a readable count
                // must not make the primary event evidence unreadable.
                return -1;
            }
        }

        private static void SubscribeCompileEvents()
        {
            if (s_compileEventsSubscribed)
            {
                return;
            }
            s_compileEventsSubscribed = true;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
            CompilationPipeline.assemblyCompilationNotRequired += OnAssemblyCompilationNotRequired;
        }

        private static void OnCompilationStarted(object context)
        {
            lock (s_eventSync)
            {
                s_compileStarted++;
                if (s_compileArmed)
                {
                    s_armedCompileStarted++;
                }
            }
            var evidence = LiveStateWithContext(context);
            if (s_phase == "verify" && s_variant == NoRequestVariant &&
                s_compileArmed)
            {
                evidence["productionBusyAttribution"] = CaptureLifecycleState();
            }
            AppendEvent(s_jobDir, "compilationStarted", evidence);
        }

        private static void OnCompilationFinished(object context)
        {
            lock (s_eventSync)
            {
                s_compileFinished++;
                if (s_compileArmed)
                {
                    s_armedCompileFinished++;
                }
            }
            AppendEvent(s_jobDir, "compilationFinished", LiveStateWithContext(context));
        }

        private static void OnAssemblyCompilationFinished(
            string assemblyPath, CompilerMessage[] messages)
        {
            lock (s_eventSync)
            {
                s_assemblyFinished++;
            }
            var errorCount = 0;
            var warningCount = 0;
            var digest = new JArray();
            if (messages is not null)
            {
                for (var i = 0; i < messages.Length; i++)
                {
                    if (messages[i].type == CompilerMessageType.Error)
                    {
                        errorCount++;
                    }
                    else if (messages[i].type == CompilerMessageType.Warning)
                    {
                        warningCount++;
                    }
                    if (i < 4)
                    {
                        digest.Add(new JObject
                        {
                            ["type"] = messages[i].type.ToString(),
                            ["file"] = messages[i].file,
                            ["line"] = messages[i].line,
                            ["column"] = messages[i].column,
                            ["message"] = BoundedText(messages[i].message, 240),
                        });
                    }
                }
            }
            AppendEvent(s_jobDir, "assemblyCompilationFinished", new JObject
            {
                ["assembly"] = assemblyPath,
                ["messageCount"] = messages?.Length ?? 0,
                ["errorCount"] = errorCount,
                ["warningCount"] = warningCount,
                ["messageDigest"] = digest,
            });
        }

        private static void OnAssemblyCompilationNotRequired(string assemblyPath)
        {
            lock (s_eventSync)
            {
                s_compileNotRequired++;
                if (s_compileArmed)
                {
                    s_armedCompileNotRequired++;
                }
            }
            AppendEvent(s_jobDir, "assemblyCompilationNotRequired", new JObject
            {
                ["assembly"] = assemblyPath,
            });
        }

        private static JObject LiveStateWithContext(object? context)
        {
            var state = LiveState();
            state["context"] = new JObject
            {
                ["type"] = context?.GetType().FullName,
                ["identityHash"] = context is null
                    ? JValue.CreateNull() : new JValue(RuntimeHelpers.GetHashCode(context)),
                ["text"] = BoundedText(context?.ToString(), 160),
            };
            return state;
        }

        private static string? BoundedText(string? text, int maximum)
        {
            if (text is null || text.Length <= maximum)
            {
                return text;
            }
            return text.Substring(0, maximum) + "…";
        }

        private static void AppendThrottled(string eventName, JObject? extra = null)
        {
            // Every update would drown the useful evidence. The sequence number
            // lets the exact checkpoint events be placed back into ordering.
            if (s_updateSeq % 10 != 0)
            {
                return;
            }
            AppendEvent(s_jobDir, eventName, extra);
        }

        private static void AppendEvent(string jobDir, string eventName, JObject? extra = null)
        {
            if (jobDir.Length == 0)
            {
                return;
            }
            try
            {
                var item = new JObject
                {
                    ["utc"] = DateTime.UtcNow.ToString("O"),
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["event"] = eventName,
                    ["updateSeq"] = s_updateSeq,
                };
                if (extra is not null)
                {
                    item["data"] = extra;
                }
                File.AppendAllText(
                    Path.Combine(jobDir, s_phase + "-events.ndjson"),
                    item.ToString(Newtonsoft.Json.Formatting.None) + "\n",
                    s_utf8);
            }
            catch (Exception exception)
            {
                // Do not let a transient observer write failure masquerade as
                // "no event": preserve it in a separate best-effort sidecar the
                // durable compile-event roll-up checks before accepting control
                // evidence. If the sidecar also fails, fatal/checkpoint files and
                // raw logs remain the only possible evidence — never a silent pass.
                try
                {
                    var failure = new JObject
                    {
                        ["utc"] = DateTime.UtcNow.ToString("O"),
                        ["pid"] = Process.GetCurrentProcess().Id,
                        ["event"] = eventName,
                        ["updateSeq"] = s_updateSeq,
                        ["error"] = exception.GetType().Name + ": " + exception.Message,
                    };
                    File.AppendAllText(
                        EventWriteFailurePath(jobDir, s_phase),
                        failure.ToString(Newtonsoft.Json.Formatting.None) + "\n",
                        s_utf8);
                }
                catch (Exception)
                {
                    // Best effort only; the primary checkpoint never infers success
                    // from absent event lines.
                }
            }
        }

        private static string EventWriteFailurePath(string jobDir, string phase) =>
            Path.Combine(jobDir, phase + "-event-write-failures.ndjson");

        private static JObject ReadJson(string path) =>
            JObject.Parse(EditorProcessHarness.ReadAllTextShared(path));

        private static JObject? ReadOptionalJson(string path) =>
            File.Exists(path) ? ReadJson(path) : null;

        private static void WriteJson(string path, JObject payload) =>
            EditorProcessHarness.AtomicWriteFile(
                path, payload.ToString(Newtonsoft.Json.Formatting.Indented));

        private static void CopySharedFile(string source, string destination)
        {
            if (!File.Exists(source))
            {
                return;
            }
            using var input = EditorProcessHarness.OpenSharedRead(source);
            using var output = new FileStream(
                destination, FileMode.Create, FileAccess.Write, FileShare.Read);
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(bytes);
            var builder = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
            {
                builder.Append(b.ToString("x2"));
            }
            return builder.ToString();
        }

        private static void Fail(string jobDir, Exception exception)
        {
            UnityEngine.Debug.LogError("T-W4.6-15 compile spike child fatal: " + exception);
            try
            {
                if (jobDir.Length != 0)
                {
                    EditorProcessHarness.AtomicWriteFile(
                        Path.Combine(jobDir, FatalFile), exception.ToString());
                }
            }
            catch (Exception)
            {
                // Best effort — the fatal file must not mask a full disk.
            }
            EditorApplication.Exit(3);
        }

        // Forwarding-only journal observer used to tighten compile-workload
        // ordering. It never holds, rewrites or reorders journal bytes; after
        // the first step_waiting write has been forwarded it schedules the
        // disclosed source-file touch for the next delayCall.
        private sealed class WorkloadTriggerStream : FileStream
        {
            private readonly FileStream _inner;
            private readonly string _jobDir;
            private readonly bool _parkAfterDurableSuccess;
            private readonly string? _storeRoot;
            private readonly string? _runId;
            private bool _successWriteForwarded;
            private bool _postSuccessBarrierTaken;

            internal WorkloadTriggerStream(
                FileStream inner, string jobDir,
                bool parkAfterDurableSuccess = false,
                string? storeRoot = null, string? runId = null)
                : base(inner.SafeFileHandle, FileAccess.Write)
            {
                _inner = inner;
                _jobDir = jobDir;
                _parkAfterDurableSuccess = parkAfterDurableSuccess;
                _storeRoot = storeRoot;
                _runId = runId;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _inner.Write(buffer, offset, count);
                ObserveWrite(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _inner.Write(buffer);
                var copy = buffer.ToArray();
                ObserveWrite(copy, 0, copy.Length);
            }

            public override void Flush() => _inner.Flush();

            public override void Flush(bool flushToDisk)
            {
                _inner.Flush(flushToDisk);
                if (flushToDisk)
                {
                    MaybeTakePostSuccessBarrier();
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }
            }

            private void ObserveWrite(byte[] buffer, int offset, int count)
            {
                var text = s_utf8.GetString(buffer, offset, count);
                if (_parkAfterDurableSuccess &&
                    text.Contains("\"type\":\"step_succeeded\"") &&
                    text.Contains("\"step\":0"))
                {
                    _successWriteForwarded = true;
                }
                MaybeQueueTouch(text);
            }

            private void MaybeQueueTouch(string text)
            {
                if (s_touchQueued || s_workloadTouched)
                {
                    return;
                }
                if (!text.Contains("\"type\":\"step_waiting\"") ||
                    !text.Contains("\"step\":0"))
                {
                    return;
                }
                s_touchQueued = true;
                AppendEvent(_jobDir, "workload-touch-queued", new JObject
                {
                    ["ordering"] = "first step_waiting write forwarded; touch scheduled on delayCall",
                });
                EditorApplication.delayCall += () => TouchCompileWorkload();
            }

            // The exact positive-control boundary: FileRunStore's Write and
            // Flush(flushToDisk: true) have both returned inside the real stream,
            // so step_succeeded is durable. The wrapper has not yet returned the
            // append call to RunLoop, therefore neither Transitions continuation
            // nor run_finished can have executed. The parent kill — not a second
            // Editor Tick — decides the boundary.
            private void MaybeTakePostSuccessBarrier()
            {
                if (!_parkAfterDurableSuccess || !_successWriteForwarded ||
                    _postSuccessBarrierTaken)
                {
                    return;
                }
                if (_storeRoot is null || _runId is null)
                {
                    throw new InvalidOperationException(
                        "the post-success barrier lacks its Run-store identity");
                }
                _postSuccessBarrierTaken = true;
                AppendEvent(_jobDir, "post-success-barrier-armed", new JObject
                {
                    ["writeForwarded"] = true,
                    ["flushToDiskForwarded"] = true,
                    ["appendReturned"] = false,
                    ["compileEvents"] = CompileEvents(),
                    ["durableCompileEvents"] = DurableCompileEvents(_jobDir, "arrange"),
                    ["live"] = LiveState(),
                });
                CopySharedFile(
                    JournalPath(_storeRoot, _runId),
                    Path.Combine(_jobDir, "journal-at-ready.ndjson"));
                var payload = new JObject
                {
                    ["formatVersion"] = 1,
                    ["variant"] = AfterSuccessVariant,
                    ["boundary"] = "step_succeeded write and Flush(flushToDisk: true) completed; process held before the journal append returned to RunLoop",
                    ["runId"] = _runId,
                    ["utc"] = DateTime.UtcNow.ToString("O"),
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["sessionId"] = EditorSessionId.GetOrCreate(),
                    ["live"] = LiveState(),
                    ["compileEvents"] = CompileEvents(),
                    ["durableCompileEvents"] = DurableCompileEvents(_jobDir, "arrange"),
                    ["journal"] = JournalEvidence(_storeRoot, _runId),
                    ["files"] = StoreFileEvidence(_storeRoot, _runId),
                    ["instrumentation"] = "forwarding FileRunStore.JournalStreamWrapper; bytes/fsync are never withheld for PK-AFTER-SUCCESS — the process parks only after durability inside the append return path",
                };
                WriteJson(Path.Combine(_jobDir, ReadyFile), payload);
                ParkForKill();
            }
        }

        // Successor observer for PK-NO-REQUEST: on the exact attempt 2
        // step_started journal stream, forward the bytes and fsync first, then
        // change the workload while the append is still on the stack. This
        // guarantees a source change immediately before the production
        // RunAttempt/Execute path without injecting an Editor refresh or
        // changing production state.
        private sealed class SuccessorRequestArmStream : FileStream
        {
            private readonly FileStream _inner;
            private readonly string _jobDir;
            private readonly string _storeRoot;
            private readonly string _runId;
            private readonly bool _targetJournal;
            private bool _attemptTwoStepStartedForwarded;
            private bool _observationArmed;

            internal SuccessorRequestArmStream(
                FileStream inner, string jobDir, string storeRoot, string runId)
                : base(inner.SafeFileHandle, FileAccess.Write)
            {
                _inner = inner;
                _jobDir = jobDir;
                _storeRoot = storeRoot;
                _runId = runId;
                _targetJournal = IsTargetJournal(inner, storeRoot, runId);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _inner.Write(buffer, offset, count);
                ObserveWrite(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _inner.Write(buffer);
                var copy = buffer.ToArray();
                ObserveWrite(copy, 0, copy.Length);
            }

            public override void Flush() => _inner.Flush();

            public override void Flush(bool flushToDisk)
            {
                _inner.Flush(flushToDisk);
                if (flushToDisk && _targetJournal &&
                    _attemptTwoStepStartedForwarded && !_observationArmed)
                {
                    _observationArmed = true;
                    ArmSuccessorCompileObservation(_jobDir, _storeRoot, _runId);
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }
            }

            private void ObserveWrite(byte[] buffer, int offset, int count)
            {
                if (!_targetJournal)
                {
                    return;
                }
                var text = s_utf8.GetString(buffer, offset, count);
                foreach (var line in text.Split('\n'))
                {
                    try
                    {
                        var record = JObject.Parse(line);
                        if (record.Value<string>("type") == "step_started" &&
                            record.Value<int?>("step") == 0 &&
                            record.Value<int?>("attempt") == 2)
                        {
                            _attemptTwoStepStartedForwarded = true;
                            return;
                        }
                    }
                    catch (Exception)
                    {
                        // The write may contain non-record bytes before the
                        // target line; only a parsed journal record can arm it.
                    }
                }
            }
        }

        private static bool IsTargetJournal(
            FileStream stream, string storeRoot, string runId)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(stream.Name),
                    Path.GetFullPath(JournalPath(storeRoot, runId)),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Observing wrapper for the exact bare-step_started boundary. The real
        // write and fsync are forwarded first; the process then parks before the
        // append can return to RunLoop. Because RunLoop waits for that append
        // before RunAttempt, Execute and RequestScriptCompilation cannot have run.
        private sealed class PreRequestBarrierStream : FileStream
        {
            private readonly FileStream _inner;
            private readonly string _jobDir;
            private readonly string _storeRoot;
            private readonly string _runId;
            private bool _startedWriteForwarded;
            private bool _barrierTaken;

            internal PreRequestBarrierStream(
                FileStream inner, string jobDir, string storeRoot, string runId)
                : base(inner.SafeFileHandle, FileAccess.Write)
            {
                _inner = inner;
                _jobDir = jobDir;
                _storeRoot = storeRoot;
                _runId = runId;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _inner.Write(buffer, offset, count);
                ObserveWrite(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _inner.Write(buffer);
                var copy = buffer.ToArray();
                ObserveWrite(copy, 0, copy.Length);
            }

            public override void Flush() => _inner.Flush();

            public override void Flush(bool flushToDisk)
            {
                _inner.Flush(flushToDisk);
                if (flushToDisk)
                {
                    MaybeTakePreRequestBarrier();
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }
            }

            private void ObserveWrite(byte[] buffer, int offset, int count)
            {
                var text = s_utf8.GetString(buffer, offset, count);
                if (text.Contains("\"type\":\"step_started\"") &&
                    text.Contains("\"step\":0"))
                {
                    _startedWriteForwarded = true;
                }
            }

            private void MaybeTakePreRequestBarrier()
            {
                if (!_startedWriteForwarded || _barrierTaken)
                {
                    return;
                }
                _barrierTaken = true;
                AppendEvent(_jobDir, "pre-request-barrier-armed", new JObject
                {
                    ["writeForwarded"] = true,
                    ["flushToDiskForwarded"] = true,
                    ["appendReturned"] = false,
                    ["compileEvents"] = CompileEvents(),
                    ["durableCompileEvents"] = DurableCompileEvents(_jobDir, "arrange"),
                    ["live"] = LiveState(),
                });
                CopySharedFile(
                    JournalPath(_storeRoot, _runId),
                    Path.Combine(_jobDir, "journal-at-ready.ndjson"));
                var payload = new JObject
                {
                    ["formatVersion"] = 1,
                    ["variant"] = NoRequestVariant,
                    ["boundary"] = "step_started write and Flush(flushToDisk: true) completed; process held before the journal append returned to RunLoop",
                    ["writeForwarded"] = true,
                    ["flushToDiskForwarded"] = true,
                    ["appendReturned"] = false,
                    ["causalProof"] = new JObject
                    {
                        ["ordering"] = "RunLoop waits for the step_started append before RunAttempt; RunAttempt is the first possible Execute invocation; CompileScriptsOperation.Execute is the first possible request invocation",
                        ["executeReached"] = false,
                        ["requestCompilationReached"] = false,
                        ["proofKind"] = "main-thread control-flow ordering, not timestamp inference",
                    },
                    ["runId"] = _runId,
                    ["utc"] = DateTime.UtcNow.ToString("O"),
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["sessionId"] = EditorSessionId.GetOrCreate(),
                    ["live"] = LiveState(),
                    ["compileEvents"] = CompileEvents(),
                    ["durableCompileEvents"] = DurableCompileEvents(_jobDir, "arrange"),
                    ["journal"] = JournalEvidence(_storeRoot, _runId),
                    ["files"] = StoreFileEvidence(_storeRoot, _runId),
                    ["instrumentation"] = "forwarding FileRunStore.JournalStreamWrapper; step_started bytes/fsync are never withheld for PK-NO-REQUEST — the process parks only after durability inside the append return path",
                };
                WriteJson(Path.Combine(_jobDir, ReadyFile), payload);
                ParkForKill();
            }
        }

        // Observing wrapper for the completed-before-publish boundary. It
        // subclasses FileStream over the same safe handle because the existing
        // seam's contract is Func<FileStream, FileStream>. The wrapper never
        // swallows or reorders bytes: outside the armed terminal write every
        // operation forwards directly; inside it the parent kill decides
        // whether the write ever happens.
        private sealed class PublicationBarrierStream : FileStream
        {
            private readonly FileStream _inner;
            private readonly string _jobDir;
            private readonly string _storeRoot;
            private readonly string _runId;
            private bool _barrierTaken;

            internal PublicationBarrierStream(
                FileStream inner, string jobDir, string storeRoot, string runId)
                : base(inner.SafeFileHandle, FileAccess.Write)
            {
                _inner = inner;
                _jobDir = jobDir;
                _storeRoot = storeRoot;
                _runId = runId;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (ShouldBarrier(buffer, offset, count))
                {
                    TakeBarrier();
                }
                _inner.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (ShouldBarrier(buffer.ToArray(), 0, buffer.Length))
                {
                    TakeBarrier();
                }
                _inner.Write(buffer);
            }

            public override void Flush() => _inner.Flush();

            public override void Flush(bool flushToDisk) =>
                _inner.Flush(flushToDisk);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }
            }

            private bool ShouldBarrier(byte[] buffer, int offset, int count)
            {
                if (_barrierTaken)
                {
                    return false;
                }
                var text = s_utf8.GetString(buffer, offset, count);
                return text.Contains("\"type\":\"step_succeeded\"") &&
                    text.Contains("\"step\":0");
            }

            private void TakeBarrier()
            {
                _barrierTaken = true;
                AppendEvent(_jobDir, "publication-barrier-armed", new JObject
                {
                    ["writeObservedBeforeForward"] = true,
                    ["compileEvents"] = CompileEvents(),
                    ["live"] = LiveState(),
                });
                CopySharedFile(
                    JournalPath(_storeRoot, _runId),
                    Path.Combine(_jobDir, "journal-at-ready.ndjson"));
                var payload = new JObject
                {
                    ["formatVersion"] = 1,
                    ["variant"] = CompletedBeforePublishVariant,
                    ["boundary"] = "step_succeeded write observed before the journal stream forwarded it",
                    ["runId"] = _runId,
                    ["utc"] = DateTime.UtcNow.ToString("O"),
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["sessionId"] = EditorSessionId.GetOrCreate(),
                    ["live"] = LiveState(),
                    ["compileEvents"] = CompileEvents(),
                    ["durableCompileEvents"] = DurableCompileEvents(_jobDir, "arrange"),
                    ["journal"] = JournalEvidence(_storeRoot, _runId),
                    ["files"] = StoreFileEvidence(_storeRoot, _runId),
                    ["instrumentation"] = "forwarding FileRunStore.JournalStreamWrapper; bytes are withheld only while parked for the kill",
                };
                WriteJson(Path.Combine(_jobDir, ReadyFile), payload);
                ParkForKill();
            }
        }
    }
}
