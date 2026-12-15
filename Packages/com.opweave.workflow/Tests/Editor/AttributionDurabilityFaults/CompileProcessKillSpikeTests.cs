#nullable enable

// T-W4.6-15 spike driver (test-only, deliberately armed): launches real child
// Editors on a cloned project through EditorProcessHarness, kills the
// arrange process at compile-wait boundaries and launches a genuine
// successor process. For the ratified positive-proof contract they assert
// the observable timeout outcome of the waiting process-kill rows: a
// foreign-process compile wait remains pending before its deadline and then
// journals exactly one OW-RUN-004 step_needs_review, with no automatic
// failure or second step_started. Rows whose timing barrier does not prove
// that ordering are inconclusive evidence, never passes.
//
// Unity-only by design. They are not part of the normal regression gate:
// an unarmed run ignores every row with an explicit reason, while a targeted
// evidence run must set OWC_COMPILE_PROCESS_KILL_SPIKE=1.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    [TestFixture]
    [Timeout(3600000)]
    internal sealed class CompileProcessKillSpikeTests
    {
        private const string Entry =
            "OpWeave.UnityAdapter.Tests.CompileProcessKillSpikeEntry.Run";
        private const string SpikeArmEnvVar = "OWC_COMPILE_PROCESS_KILL_SPIKE";
        private const string FixtureGeneration = "2";
        private const int WorkloadFiles = 160;
        private const int ReadyTimeoutMs = 10 * 60 * 1000;
        private const int ChildExitTimeoutMs = 15 * 60 * 1000;
        private const int ChildStopMs = 30000;

        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);
        private readonly EditorProcessHarness _harness = new EditorProcessHarness();
        private readonly List<EditorProcessHarness.EditorChild> _children =
            new List<EditorProcessHarness.EditorChild>();

        private static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static string ProbeRoot =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveTestHarness",
                "compile-process-kill-spike");

        private static string CloneDir => Path.Combine(ProbeRoot, "project");
        private static string GenerationFile =>
            Path.Combine(ProbeRoot, "project.generation");

        private static string StoreRoot =>
            Path.Combine(CloneDir, "Library", "OpWeave");

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            if (!string.Equals(
                    Environment.GetEnvironmentVariable(SpikeArmEnvVar), "1",
                    StringComparison.Ordinal))
            {
                Assert.Ignore(
                    "T-W4.6-15 process-kill rows launch and kill real child " +
                    "Editors and are not part of the normal regression gate; " +
                    "set " + SpikeArmEnvVar + "=1 only for a deliberate " +
                    "isolated evidence run.");
            }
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
                        // A stale held file is merged over below; the artifact
                        // manifest records the clone path either way.
                    }
                }
                Directory.CreateDirectory(CloneDir);
                EditorProcessHarness.CloneProject(ProjectRoot, CloneDir);
                WriteCompileWorkload(touched: false);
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
                    // Best effort: a leaked child dies with the parent Editor.
                }
            }
        }

        [TestCase(CompileProcessKillSpikeEntry.ControlVariant)]
        [TestCase(CompileProcessKillSpikeEntry.WaitingFalseVariant)]
        [TestCase(CompileProcessKillSpikeEntry.WaitingTrueVariant)]
        [TestCase(CompileProcessKillSpikeEntry.CompletedBeforePublishVariant)]
        [TestCase(CompileProcessKillSpikeEntry.AfterSuccessVariant)]
        [TestCase(CompileProcessKillSpikeEntry.NoRequestVariant)]
        public void CompileProcessKillSpike_CollectsBoundaryEvidence(string variant)
        {
            var jobDir = PrepareJobDir(variant);
            ResetRunStore();
            WriteCompileWorkload(touched: false);
            WriteJson(Path.Combine(jobDir, "spike-spec.json"), new JObject
            {
                ["formatVersion"] = 1,
                ["variant"] = variant,
                ["rowIds"] = new JArray(RowIdsFor(variant)),
                ["testedUnity"] = Application.unityVersion,
                ["cloneProject"] = CloneDir,
                ["storeRoot"] = StoreRoot,
                ["workload"] = WorkloadEvidence(),
                ["measurementOnly"] = true,
                ["ownerContractDecision"] = variant == CompileProcessKillSpikeEntry.NoRequestVariant
                    ? "owner-approved exact-candidate control-flow proof plus armed successor Editor evidence; real compile cycle and journal success required"
                    : "positive durable proof only; uncertain cross-process compile timeout must be OW-RUN-004 NeedsReview",
            });

            if (variant == CompileProcessKillSpikeEntry.ControlVariant)
            {
                RunControl(jobDir, variant);
                return;
            }
            RunKillVariant(jobDir, variant);
        }

        private void RunControl(string jobDir, string variant)
        {
            var precontrolAssemblies = ScriptAssemblyCensus("precontrol");
            var child = Launch(
                CompileProcessKillSpikeEntry.ArrangeScenario, variant, jobDir,
                "arrange-control-log.txt");
            var exited = EditorProcessHarness.WaitForExit(child, ChildExitTimeoutMs);
            if (File.Exists(Path.Combine(jobDir, "arrange-inconclusive.json")))
            {
                Assert.Inconclusive(ReadFailure(jobDir, "control arrangement inconclusive"));
            }
            Assert.That(exited, Is.True,
                "the control child did not exit: " + child.LogPath + "\n" +
                EditorProcessHarness.ChildOutput(child));
            AssertNoFatal(jobDir);
            Assert.That(child.Process.ExitCode, Is.EqualTo(0),
                "control child exit code; log: " + child.LogPath + "\n" +
                EditorProcessHarness.ChildOutput(child));
            CaptureChildOutput(child, jobDir, "arrange-control-stdout-stderr.txt");
            var completePath = Path.Combine(jobDir, "arrange-complete.json");
            Assert.That(File.Exists(completePath), Is.True,
                "the control must prove the workload/instrumentation can complete");
            var complete = JObject.Parse(File.ReadAllText(completePath));
            var events = (JObject?)complete["durableCompileEvents"] ??
                throw new InvalidOperationException("arrange-complete lacks durableCompileEvents");
            if (events.Value<bool?>("evidenceComplete") != true)
            {
                Assert.Inconclusive(
                    "the durable compile-event evidence is incomplete; inspect arrange-events.ndjson and arrange-event-write-failures.ndjson");
            }
            if (events.Value<int>("armedCompilationStarted") == 0 &&
                events.Value<int>("armedAssemblyCompilationNotRequired") == 0)
            {
                Assert.Inconclusive(
                    "the compile workload produced no durable post-acceptance compile cycle; inspect arrange-events.ndjson");
            }

            var arrangeControl = JObject.Parse(File.ReadAllText(
                Path.Combine(jobDir, "arrange-control.json")));
            var runId = arrangeControl.Value<string>("runId") ??
                throw new InvalidOperationException("arrange-control lacks runId");
            var postcontrol = CaptureStoreSnapshot(jobDir, runId, "postcontrol");
            var postcontrolAssemblies = ScriptAssemblyCensus("postcontrol");
            WriteJson(Path.Combine(jobDir, "control-census.json"), new JObject
            {
                ["postcontrol"] = postcontrol,
                ["scriptAssemblies"] = new JObject
                {
                    ["precontrol"] = precontrolAssemblies,
                    ["postcontrol"] = postcontrolAssemblies,
                },
            });
            CaptureArtifactManifest(jobDir, variant, "control-complete");
        }

        private void RunKillVariant(string jobDir, string variant)
        {
            var arrange = Launch(
                CompileProcessKillSpikeEntry.ArrangeScenario, variant, jobDir,
                "arrange-log.txt");
            var readyPath = Path.Combine(jobDir, "ready-to-kill.json");
            var readyText = EditorProcessHarness.WaitForFileContent(
                readyPath, ReadyTimeoutMs, watchedProcess: arrange.Process);
            if (readyText is null)
            {
                if (File.Exists(Path.Combine(jobDir, "arrange-inconclusive.json")))
                {
                    StopOrKill(arrange);
                    Assert.Inconclusive(ReadFailure(jobDir, "arrangement inconclusive"));
                }
                StopOrKill(arrange);
                Assert.Fail("ready-to-kill.json never arrived; fatal/log evidence: " +
                    ReadFailure(jobDir, "<no fatal>") + "\n" +
                    EditorProcessHarness.ChildOutput(arrange));
            }
            var ready = JObject.Parse(readyText!);
            Assert.That(ready.Value<string>("variant"), Is.EqualTo(variant));
            if (variant == CompileProcessKillSpikeEntry.NoRequestVariant)
            {
                Assert.That(File.Exists(Path.Combine(jobDir, "compile-workload-touch.json")),
                    Is.False,
                    "the arrange child must not touch the compile workload before the real request boundary");
            }

            var runId = ready.Value<string>("runId") ??
                JObject.Parse(File.ReadAllText(Path.Combine(jobDir, "arrange-control.json")))
                    .Value<string>("runId")!;
            var prekill = CaptureStoreSnapshot(jobDir, runId, "prekill");
            var prekillAssemblies = ScriptAssemblyCensus("prekill");
            WriteJson(Path.Combine(jobDir, "kill.json"), new JObject
            {
                ["beforeKillUtc"] = DateTime.UtcNow.ToString("O"),
                ["arrangePid"] = arrange.Process.Id,
                ["ready"] = ready,
            });
            EditorProcessHarness.KillAndWait(arrange, ChildStopMs);
            CaptureChildOutput(arrange, jobDir, "arrange-stdout-stderr.txt");
            WriteJson(Path.Combine(jobDir, "kill-result.json"), new JObject
            {
                ["afterKillUtc"] = DateTime.UtcNow.ToString("O"),
                ["exitCode"] = arrange.Process.ExitCode,
                ["hasExited"] = arrange.Process.HasExited,
            });
            var postkill = CaptureStoreSnapshot(jobDir, runId, "postkill");
            var postkillAssemblies = ScriptAssemblyCensus("postkill");

            var verify = Launch(
                CompileProcessKillSpikeEntry.VerifyScenario, variant, jobDir,
                "verify-log.txt");
            Assert.That(EditorProcessHarness.WaitForExit(verify, ChildExitTimeoutMs),
                Is.True,
                "the verify child did not exit: " + verify.LogPath + "\n" +
                EditorProcessHarness.ChildOutput(verify));
            AssertNoFatal(jobDir);
            Assert.That(verify.Process.ExitCode, Is.EqualTo(0),
                "verify child exit code; log: " + verify.LogPath + "\n" +
                EditorProcessHarness.ChildOutput(verify));
            CaptureChildOutput(verify, jobDir, "verify-stdout-stderr.txt");
            var evidencePath = Path.Combine(jobDir, "verify-evidence.json");
            Assert.That(File.Exists(evidencePath), Is.True,
                "the successor process must write verify-evidence.json");
            var evidence = JObject.Parse(File.ReadAllText(evidencePath));
            Assert.That(evidence.Value<bool?>("measurementOnly"), Is.True);
            Assert.That(evidence.Value<string>("ownerContractDecision"),
                Does.Contain(variant == CompileProcessKillSpikeEntry.NoRequestVariant
                    ? "owner-approved exact-candidate control-flow proof"
                    : "positive-proof"));
            Assert.That(evidence.Value<string>("lifecycleObservationEffects"),
                Does.Contain("read-only"),
                "the successor must use read-only lifecycle observations instead of non-inert condition probes");
            var lifecycleObservations = (JArray?)evidence["firstLifecycleObservations"];
            Assert.That(lifecycleObservations?.Count ?? 0,
                Is.GreaterThan(0), "the successor evidence must include read-only lifecycle observations");
            Assert.That(((JObject?)lifecycleObservations![0])?.Value<bool?>("causallyInert"),
                Is.True,
                "verify-side observations must not mutate production capture/attribution state");
            var observedState = (evidence["verify"] as JObject)?.Value<string>("runStateObserved");
            Assert.That(observedState, Is.Not.EqualTo("host-unavailable"),
                "the successor host must exist before evidence collection completes");
            Assert.That(observedState, Is.Not.EqualTo("run-not-attached"),
                "the successor must actually attach the killed Run before evidence collection completes");

            var verifyJournal = (JObject?)evidence["journal"] ??
                throw new InvalidOperationException("verify evidence lacks journal");
            var preStarted = prekill.Value<int>("stepStartedCount");
            var verifyStarted = verifyJournal.Value<int>("stepStartedCount");
            Assert.That(preStarted, Is.EqualTo(1),
                "every supported kill row must start the compile step exactly once before the kill");
            if (variant == CompileProcessKillSpikeEntry.NoRequestVariant)
            {
                Assert.That(prekill.Value<int>("stepWaitingCount"), Is.EqualTo(0),
                    "the pre-request boundary is invalid once any step_waiting is durable");
                Assert.That(prekill.Value<int>("stepSucceededCount"), Is.EqualTo(0),
                    "the pre-request boundary is invalid once any step outcome is durable");
                Assert.That(prekill.Value<bool?>("newlineTerminated"), Is.True,
                    "the bare step_started record must be newline-complete before the kill");
                Assert.That(postkill.Value<int>("stepStartedCount"), Is.EqualTo(1),
                    "killing the parked process must not add or duplicate step_started");
                Assert.That(postkill.Value<int>("stepWaitingCount"), Is.EqualTo(0),
                    "killing the parked process must not produce a post-boundary Waiting result");
                var prekillJournal = (JObject?)prekill["journal.ndjson"];
                var postkillJournal = (JObject?)postkill["journal.ndjson"];
                Assert.That(postkillJournal?.Value<string>("sha256"),
                    Is.EqualTo(prekillJournal?.Value<string>("sha256")),
                    "the journal must be byte-for-byte unchanged across the process kill");
                Assert.That(verifyStarted, Is.EqualTo(2),
                    "SPEC §F5 reexecution of the Idempotent bare StepStarted must add exactly one attempt");
                Assert.That(ready.Value<bool?>("writeForwarded"), Is.True,
                    "the step_started bytes must really be forwarded before the kill");
                Assert.That(ready.Value<bool?>("flushToDiskForwarded"), Is.True,
                    "the step_started fsync must really be forwarded before the kill");
                Assert.That(ready.Value<bool?>("appendReturned"), Is.False,
                    "the process must be killed before the journal append can return to RunLoop");
                var causalProof = (JObject?)ready["causalProof"];
                Assert.That(causalProof?.Value<bool?>("executeReached"), Is.False,
                    "the control-flow boundary must precede CompileScriptsOperation.Execute");
                Assert.That(causalProof?.Value<bool?>("requestCompilationReached"), Is.False,
                    "the control-flow boundary must precede the real RequestScriptCompilation invocation");
            }
            else
            {
                Assert.That(verifyStarted, Is.EqualTo(preStarted),
                    "journal-determined durable-wait/success rows must not start the compile step again; " +
                    "this assertion does not decide the terminal compile-completion contract");
                Assert.That(prekill.Value<int>("stepWaitingCount"), Is.GreaterThan(0),
                    "every durable-wait/success kill row must have a durable step_waiting before the terminal boundary");
            }
            var postSuccessor = CaptureStoreSnapshot(jobDir, runId, "postsuccessor");
            if (variant == CompileProcessKillSpikeEntry.WaitingFalseVariant ||
                variant == CompileProcessKillSpikeEntry.WaitingTrueVariant)
            {
                Assert.That(verifyJournal.Value<int>("stepNeedsReviewCount"), Is.EqualTo(1),
                    "foreign-process compile waits must expire exactly once into OW-RUN-004 NeedsReview");
                Assert.That(observedState, Is.EqualTo("NeedsReview"));
                Assert.That(verifyJournal.Value<int>("stepFailedCount"), Is.EqualTo(0));
                AssertPositiveProofTimeoutEvidence(jobDir, evidence);
            }
            if (variant == CompileProcessKillSpikeEntry.CompletedBeforePublishVariant)
            {
                Assert.That(prekill.Value<int>("stepSucceededCount"), Is.EqualTo(0),
                    "the completed-before-publish barrier is invalid if the terminal record was already durable");
                var completedDurableEvents = (JObject?)ready["durableCompileEvents"];
                if (completedDurableEvents?.Value<int?>("armedCompilationFinished") is null or 0)
                {
                    Assert.Inconclusive(
                        "the completed-before-publish row did not retain durable compile-completion evidence from the doomed process");
                }
                Assert.That(verifyJournal.Value<int>("stepNeedsReviewCount"), Is.EqualTo(1),
                    "even a compile completion observed only inside the doomed process must not prove cross-process completion");
                Assert.That(observedState, Is.EqualTo("NeedsReview"));
                Assert.That(verifyJournal.Value<int>("stepFailedCount"), Is.EqualTo(0));
                AssertPositiveProofTimeoutEvidence(
                    jobDir, evidence, allowPreKillCompileCompletion: true);
            }
            if (variant == CompileProcessKillSpikeEntry.AfterSuccessVariant)
            {
                Assert.That(prekill.Value<int>("stepSucceededCount"), Is.EqualTo(1),
                    "the after-success control must prove exactly one durable terminal success before the kill");
                var readyJournal = (JObject?)ready["journal"] ??
                    throw new InvalidOperationException("ready-to-kill lacks journal evidence");
                Assert.That(readyJournal.Value<int>("runFinishedCount"), Is.EqualTo(0),
                    "the post-commit after-success barrier is invalid once run_finished is durable");
                Assert.That(verifyJournal.Value<int>("runFinishedCount"), Is.EqualTo(1),
                    "the successor must continue exactly once from durable step_succeeded");
                Assert.That(verifyJournal.Value<int>("stepSucceededCount"), Is.EqualTo(1),
                    "the successor must not republish or duplicate the durable step success");
                Assert.That(verifyJournal.Value<int>("stepNeedsReviewCount"), Is.EqualTo(0));
                Assert.That(verifyJournal.Value<int>("stepFailedCount"), Is.EqualTo(0));
                Assert.That(observedState, Is.EqualTo("Succeeded"));
                var postRecords = ReadNdjson(Path.Combine(jobDir, "postsuccessor-journal.ndjson"));
                var finished = postRecords.LastOrDefault(record =>
                    record.Value<string>("type") == "run_finished");
                Assert.That(finished, Is.Not.Null,
                    "the successor must journal run_finished after durable step_succeeded");
                Assert.That(((JObject?)finished!["data"])?.Value<string>("state"),
                    Is.EqualTo("succeeded"));
                Assert.That(postRecords.Count(record =>
                        record.Value<string>("type") == "step_started" &&
                        record.Value<int?>("step") == 0),
                    Is.EqualTo(1), "durable success must not re-execute the compile step");
            }
            if (variant == CompileProcessKillSpikeEntry.NoRequestVariant)
            {
                Assert.That(verifyJournal.Value<int>("stepWaitingCount"), Is.GreaterThan(0),
                    "the re-executed compile operation must reach its real post-request Waiting result");
                Assert.That(verifyJournal.Value<int>("stepSucceededCount"), Is.EqualTo(1),
                    "the re-executed compile wait must succeed exactly once");
                Assert.That(verifyJournal.Value<int>("runFinishedCount"), Is.EqualTo(1),
                    "the recovered Run must finish exactly once");
                Assert.That(verifyJournal.Value<int>("stepNeedsReviewCount"), Is.EqualTo(0));
                Assert.That(verifyJournal.Value<int>("stepFailedCount"), Is.EqualTo(0));
                Assert.That(observedState, Is.EqualTo("Succeeded"));
                var arrangePid = ((JObject?)evidence["arrange"])?.Value<int?>("arrangePid");
                var verifyPid = ((JObject?)evidence["verify"])?.Value<int?>("pid");
                Assert.That(arrangePid, Is.Not.Null,
                    "the arrange process id must be recorded");
                Assert.That(verifyPid, Is.Not.Null,
                    "the verify process id must be recorded");
                Assert.That(verifyPid, Is.Not.EqualTo(arrangePid),
                    "arrange and verify must be distinct real Editor processes");

                var verifyEvidence = (JObject?)evidence["verify"] ??
                    throw new InvalidOperationException("verify evidence lacks successor data");
                var durableCompileEvents =
                    (JObject?)verifyEvidence["durableCompileEvents"] ??
                    throw new InvalidOperationException(
                        "successor verify evidence lacks durable compile events");
                Assert.That(durableCompileEvents.Value<bool?>("evidenceComplete"),
                    Is.True,
                    "successor compile event evidence must be complete and have no observer write failures");
                Assert.That(durableCompileEvents.Value<int?>("malformedLines"), Is.EqualTo(0));
                Assert.That(durableCompileEvents.Value<int?>("eventWriteFailureCount"), Is.EqualTo(0));
                Assert.That(durableCompileEvents.Value<string>("armMarker"),
                    Does.StartWith("successor-run-observation-armed at line "),
                    "startup compilation noise before the successor source touch must not count");
                Assert.That(durableCompileEvents.Value<int?>("armedCompilationStarted"),
                    Is.GreaterThan(0),
                    "the armed successor must observe Unity's real compilationStarted event");
                Assert.That(durableCompileEvents.Value<int?>("armedCompilationFinished"),
                    Is.GreaterThan(0),
                    "the armed successor must observe Unity's real compilationFinished event");
                Assert.That(durableCompileEvents.Value<int?>("armedAssemblyCompilationFinished"),
                    Is.GreaterThan(0),
                    "the armed successor must observe a real script assembly compilation finish");

                var successorTouch = (JObject?)verifyEvidence["successorWorkloadTouch"] ??
                    throw new InvalidOperationException(
                        "successor verify evidence lacks its compile workload source touch");
                Assert.That(successorTouch.Value<string>("path"),
                    Is.EqualTo("Assets/OpWeaveCompileSpikeWorkload/SpikeWorkload000.cs"));
                Assert.That(successorTouch.Value<string>("sha256After"),
                    Is.Not.EqualTo(successorTouch.Value<string>("sha256Before")),
                    "the successor must change the source after the request observer is armed");
                Assert.That(successorTouch.Value<string>("ordering"),
                    Does.Contain("after successor attempt 2 step_started write and Flush(flushToDisk: true)"));
                Assert.That(successorTouch.Value<string>("ordering"),
                    Does.Contain("before RunAttempt/Execute/RequestScriptCompilation"));
                Assert.That(successorTouch.Value<string>("ordering"),
                    Does.Contain("no AssetDatabase.Refresh"));

                var verifyEvents = ReadNdjson(Path.Combine(jobDir, "verify-events.ndjson"));
                var successorArmEvents = verifyEvents.Where(record =>
                    record.Value<string>("event") == "successor-run-observation-armed").ToList();
                Assert.That(successorArmEvents, Has.Count.EqualTo(1),
                    "one durable marker must arm the successor observation after StepStarted fsync");
                var successorArmData = (JObject?)successorArmEvents[0]["data"] ??
                    throw new InvalidOperationException(
                        "successor observation marker lacks ordering evidence");
                Assert.That(successorArmData.Value<string>("runId"),
                    Is.EqualTo(runId));
                Assert.That(successorArmData.Value<int?>("attempt"), Is.EqualTo(2));
                Assert.That(successorArmData.Value<bool?>("writeForwarded"), Is.True);
                Assert.That(successorArmData.Value<bool?>("flushToDiskForwarded"), Is.True);
                Assert.That(successorArmData.Value<bool?>("appendReturned"), Is.False);
                Assert.That(successorArmData.Value<bool?>("executeReached"), Is.False);
                Assert.That(successorArmData.Value<bool?>("requestCompilationReached"), Is.False);
                var armEventIndex = verifyEvents.FindIndex(record =>
                    record.Value<string>("event") == "successor-run-observation-armed");
                var startedEventIndex = verifyEvents.FindIndex(armEventIndex + 1, record =>
                    record.Value<string>("event") == "compilationStarted");
                var finishedEventIndex = verifyEvents.FindIndex(startedEventIndex + 1, record =>
                    record.Value<string>("event") == "compilationFinished");
                Assert.That(startedEventIndex, Is.GreaterThan(armEventIndex),
                    "the real compile cycle must start after the successor workload was changed");
                Assert.That(finishedEventIndex, Is.GreaterThan(startedEventIndex),
                    "the real compile cycle must finish after its observed start");
                var workloadAssemblyFinished = verifyEvents
                    .Skip(armEventIndex + 1)
                    .Where(record => record.Value<string>("event") == "assemblyCompilationFinished")
                    .Select(record => (JObject?)record["data"])
                    .Where(data => data is not null &&
                        Path.GetFileName(data.Value<string>("assembly") ?? "") ==
                            "Assembly-CSharp.dll")
                    .Any(data => data!.Value<int?>("errorCount") == 0);
                Assert.That(workloadAssemblyFinished, Is.True,
                    "the real successor compile must finish Assembly-CSharp without errors");
                var productionDetectedOwnedCompile = verifyEvents
                    .Skip(armEventIndex + 1)
                    .Where(record => record.Value<string>("event") == "compilationStarted")
                    .Select(record => (JObject?)record["data"]?["productionBusyAttribution"])
                    .Where(snapshot => snapshot is not null)
                    .Any(snapshot =>
                        ((JArray?)snapshot!["openAttributionRecords"])?
                            .OfType<JObject>()
                            .Any(record =>
                                record.Value<string>("runId") == runId &&
                                record.Value<int?>("step") == 0 &&
                                record.Value<int?>("attempt") == 2 &&
                                record.Value<bool?>("sawCompile") == true &&
                                record.Value<bool?>("degraded") == false) == true);
                Assert.That(productionDetectedOwnedCompile, Is.True,
                    "the production BusyAttribution record for attempt 2 must observe the real compile start");

                var postRecords = ReadNdjson(Path.Combine(jobDir, "postsuccessor-journal.ndjson"));
                var started = postRecords.Where(record =>
                    record.Value<string>("type") == "step_started" &&
                    record.Value<int?>("step") == 0).ToList();
                Assert.That(started.Select(record => record.Value<int?>("attempt")).ToArray(),
                    Is.EqualTo(new int?[] { 1, 2 }),
                    "the successor must reexecute the bare started step exactly once as attempt+1");
                Assert.That(postRecords.Any(record =>
                        record.Value<string>("type") == "step_waiting" &&
                        record.Value<int?>("step") == 0 &&
                        record.Value<int?>("attempt") == 1),
                    Is.False, "attempt 1 must remain bare: no pre-kill request or Waiting result may appear");
                var secondStarted = postRecords.FindIndex(record =>
                    record.Value<string>("type") == "step_started" &&
                    record.Value<int?>("step") == 0 &&
                    record.Value<int?>("attempt") == 2);
                var secondWaiting = postRecords.FindIndex(record =>
                    record.Value<string>("type") == "step_waiting" &&
                    record.Value<int?>("step") == 0 &&
                    record.Value<int?>("attempt") == 2);
                Assert.That(secondStarted, Is.GreaterThanOrEqualTo(0),
                    "the successor must journal step_started for attempt 2");
                Assert.That(secondWaiting, Is.GreaterThan(secondStarted),
                    "attempt 2 step_waiting must follow step_started; in the real operation that Waiting return is immediately after RequestScriptCompilation");
                Assert.That(postRecords.Count(record =>
                        record.Value<string>("type") == "step_succeeded" &&
                        record.Value<int?>("step") == 0 &&
                        record.Value<int?>("attempt") == 2),
                    Is.EqualTo(1), "the successful compile outcome must belong to exactly one re-executed attempt");
                var finished = postRecords.LastOrDefault(record =>
                    record.Value<string>("type") == "run_finished");
                Assert.That(finished, Is.Not.Null,
                    "the re-executed compile Run must journal run_finished");
                Assert.That(((JObject?)finished!["data"])?.Value<string>("state"),
                    Is.EqualTo("succeeded"));
            }

            var postSuccessorAssemblies = ScriptAssemblyCensus("postsuccessor");
            WriteJson(Path.Combine(jobDir, "artifact-census.json"), new JObject
            {
                ["prekill"] = prekill,
                ["postkill"] = postkill,
                ["postsuccessor"] = postSuccessor,
                ["scriptAssemblies"] = new JObject
                {
                    ["prekill"] = prekillAssemblies,
                    ["postkill"] = postkillAssemblies,
                    ["postsuccessor"] = postSuccessorAssemblies,
                },
            });
            CaptureArtifactManifest(jobDir, variant, "verify-complete");
        }

        private EditorProcessHarness.EditorChild Launch(
            string scenario, string variant, string jobDir, string logName)
        {
            var environment = new Dictionary<string, string>
            {
                [EditorProcessHarness.ScenarioEnvVar] = scenario,
                [EditorProcessHarness.JobDirEnvVar] = jobDir,
                [EditorProcessHarness.StoreEnvVar] = StoreRoot,
                [EditorProcessHarness.ExitModeEnvVar] = "block",
                [CompileProcessKillSpikeEntry.VariantEnvVar] = variant,
                ["OWP_ADF_TESTED_UNITY"] = Application.unityVersion,
            };
            var child = _harness.Launch(
                CloneDir, Entry, Path.Combine(jobDir, logName), environment);
            child.JobDir = jobDir;
            _children.Add(child);
            return child;
        }

        private static void AssertPositiveProofTimeoutEvidence(
            string jobDir, JObject evidence, bool allowPreKillCompileCompletion = false)
        {
            var prekillRecords = ReadNdjson(Path.Combine(jobDir, "prekill-journal.ndjson"));
            var waiting = LastJournalRecord(prekillRecords, "step_waiting");
            if (waiting is null)
            {
                Assert.Inconclusive("the pre-kill step_waiting record is missing");
                throw new InvalidOperationException("unreachable after inconclusive");
            }
            if (!DateTimeOffset.TryParse(
                    (string?)((JObject?)waiting["data"])?["deadline"], out var deadline))
            {
                Assert.Inconclusive("the pre-kill step_waiting record lacks a parseable deadline");
                throw new InvalidOperationException("unreachable after inconclusive");
            }
            var kill = JObject.Parse(File.ReadAllText(Path.Combine(jobDir, "kill.json")));
            if (!DateTimeOffset.TryParse(kill.Value<string>("beforeKillUtc"), out var beforeKill))
            {
                Assert.Inconclusive("kill.json lacks a parseable beforeKillUtc");
                throw new InvalidOperationException("unreachable after inconclusive");
            }
            if (beforeKill >= deadline)
            {
                Assert.Inconclusive("the arrange process was not killed before the step deadline");
            }

            var arrangeEvents = ReadNdjson(Path.Combine(jobDir, "arrange-events.ndjson"));
            foreach (var item in arrangeEvents)
            {
                var name = item.Value<string>("event");
                if (!allowPreKillCompileCompletion &&
                    (name == "compilationFinished" ||
                        name == "assemblyCompilationFinished" ||
                        name == "assemblyCompilationNotRequired") &&
                    DateTimeOffset.TryParse(item.Value<string>("utc"), out var eventAt) &&
                    eventAt <= beforeKill)
                {
                    Assert.Inconclusive(
                        "the arrange Editor recorded compile completion before the kill; rerun the row");
                }
            }

            var verifyEvents = ReadNdjson(Path.Combine(jobDir, "verify-events.ndjson"));
            var sawPendingBeforeDeadline = false;
            foreach (var item in verifyEvents)
            {
                if (item.Value<string>("event") != "verify-live" ||
                    !DateTimeOffset.TryParse(item.Value<string>("utc"), out var observedAt) ||
                    observedAt >= deadline)
                {
                    continue;
                }
                var data = (JObject?)item["data"];
                if (data?.Value<int?>("stepStartedCount") == 1 &&
                    data.Value<int?>("stepNeedsReviewCount") == 0 &&
                    data.Value<int?>("stepFailedCount") == 0 &&
                    data.Value<int?>("stepWaitingCount") > 0)
                {
                    sawPendingBeforeDeadline = true;
                    break;
                }
            }
            if (!sawPendingBeforeDeadline)
            {
                Assert.Inconclusive(
                    "the successor produced no pending journal observation before the deadline; rerun the row");
            }

            var postRecords = ReadNdjson(Path.Combine(jobDir, "postsuccessor-journal.ndjson"));
            var reviews = postRecords.Where(record =>
                record.Value<string>("type") == "step_needs_review" &&
                record.Value<int?>("step") == 0).ToList();
            Assert.That(reviews, Has.Count.EqualTo(1),
                "the successor must journal exactly one step_needs_review");
            var reviewData = (JObject?)reviews[0]["data"];
            Assert.That(reviewData?.Value<string>("error"), Is.EqualTo("OW-RUN-004"));
            Assert.That(DateTimeOffset.TryParse(reviews[0].Value<string>("ts"), out var reviewAt),
                Is.True, "step_needs_review lacks a parseable timestamp");
            Assert.That(reviewAt, Is.GreaterThanOrEqualTo(deadline),
                "step_needs_review must not precede the journaled deadline");
            Assert.That(postRecords.Count(record =>
                    record.Value<string>("type") == "step_started" &&
                    record.Value<int?>("step") == 0),
                Is.EqualTo(1), "the successor must not start the compile step again");

            var arrangePid = ((JObject?)evidence["arrange"])?.Value<int?>("arrangePid");
            var verifyPid = ((JObject?)evidence["verify"])?.Value<int?>("pid");
            Assert.That(arrangePid, Is.Not.Null,
                "the arrange process id must be recorded");
            Assert.That(verifyPid, Is.Not.Null,
                "the verify process id must be recorded");
            Assert.That(verifyPid, Is.Not.EqualTo(arrangePid),
                "arrange and verify must be distinct real Editor processes");
        }

        private static List<JObject> ReadNdjson(string path)
        {
            var records = new List<JObject>();
            if (!File.Exists(path))
            {
                return records;
            }
            foreach (var line in File.ReadLines(path))
            {
                try
                {
                    records.Add(JObject.Parse(line));
                }
                catch (Exception)
                {
                    // Torn or malformed observer lines stay in the raw artifact.
                }
            }
            return records;
        }

        private static JObject? LastJournalRecord(List<JObject> records, string type) =>
            records.LastOrDefault(record => record.Value<string>("type") == type);

        private static string PrepareJobDir(string variant)
        {
            var safe = string.Concat(variant.Select(
                c => char.IsLetterOrDigit(c) ? c : '-'));
            var jobDir = Path.Combine(ProbeRoot, "job-" + safe);
            if (Directory.Exists(jobDir))
            {
                Directory.Delete(jobDir, recursive: true);
            }
            Directory.CreateDirectory(jobDir);
            return jobDir;
        }

        private static void ResetRunStore()
        {
            // Variants share the cloned project for cost alone, never Run-store
            // state: an unfinished killed Run from one row must not be recovered
            // into the next row's compile window.
            if (Directory.Exists(StoreRoot))
            {
                Directory.Delete(StoreRoot, recursive: true);
            }
        }

        private static string[] RowIdsFor(string variant) => variant switch
        {
            CompileProcessKillSpikeEntry.ControlVariant => new[] { "C-PK-000-P" },
            CompileProcessKillSpikeEntry.WaitingFalseVariant => new[] { "C-PK-002-P", "C-POST-002-P" },
            CompileProcessKillSpikeEntry.WaitingTrueVariant => new[] { "C-PK-003-P", "C-JA-002-P" },
            CompileProcessKillSpikeEntry.CompletedBeforePublishVariant => new[] { "C-PK-004-P", "C-OUT-001-P" },
            CompileProcessKillSpikeEntry.AfterSuccessVariant => new[] { "C-PK-005-P" },
            CompileProcessKillSpikeEntry.NoRequestVariant => new[] { "C-PK-001-P" },
            _ => Array.Empty<string>(),
        };

        private static void WriteCompileWorkload(bool touched)
        {
            var dir = Path.Combine(CloneDir, "Assets", "OpWeaveCompileSpikeWorkload");
            Directory.CreateDirectory(dir);
            for (var i = 0; i < WorkloadFiles; i++)
            {
                var name = "SpikeWorkload" + i.ToString("000");
                var content = "// T-W4.6-15 generated compile workload — test-only\n" +
                    "namespace OpWeaveCompileSpikeWorkload\n" +
                    "{\n" +
                    "    internal static class " + name + "\n" +
                    "    {\n" +
                    "        internal static int Value" + i + " => " + i + ";\n" +
                    "    }\n" +
                    "}\n";
                if (touched && i == 0)
                {
                    content += "// touched\n";
                }
                File.WriteAllText(Path.Combine(dir, name + ".cs"), content, s_utf8);
            }
        }

        private static JObject WorkloadEvidence()
        {
            var dir = Path.Combine(CloneDir, "Assets", "OpWeaveCompileSpikeWorkload");
            var files = new JArray();
            if (Directory.Exists(dir))
            {
                foreach (var path in Directory.GetFiles(dir, "*.cs").OrderBy(p => p, StringComparer.Ordinal))
                {
                    var bytes = File.ReadAllBytes(path);
                    files.Add(new JObject
                    {
                        ["path"] = "Assets/OpWeaveCompileSpikeWorkload/" + Path.GetFileName(path),
                        ["bytes"] = bytes.Length,
                        ["sha256"] = Sha256Hex(bytes),
                    });
                }
            }
            return new JObject
            {
                ["files"] = files,
                ["count"] = files.Count,
                ["rationale"] = "many independently compiled source files make a real compile window measurable; the post-request touch is arrangement instrumentation disclosed in arrange-events.ndjson",
            };
        }

        private static JObject CaptureStoreSnapshot(string jobDir, string runId, string prefix)
        {
            var snapshot = new JObject
            {
                ["utc"] = DateTime.UtcNow.ToString("O"),
                ["storeRoot"] = StoreRoot,
                ["runId"] = runId,
            };
            var runDir = Path.Combine(StoreRoot, "Runs", runId);
            foreach (var name in new[] { "journal.ndjson", "state.json", "plan.json", "workflow.json" })
            {
                var source = Path.Combine(runDir, name);
                snapshot[name] = CopyAndDescribe(
                    source, Path.Combine(jobDir, prefix + "-" + name));
            }
            snapshot["lock.json"] = CopyAndDescribe(
                Path.Combine(StoreRoot, "lock.json"),
                Path.Combine(jobDir, prefix + "-lock.json"));
            snapshot["coordinator.lock"] = CopyAndDescribe(
                Path.Combine(StoreRoot, "coordinator.lock"),
                Path.Combine(jobDir, prefix + "-coordinator.lock"));
            if (snapshot["journal.ndjson"] is JObject journal)
            {
                foreach (var name in new[]
                {
                    "recordCount", "newlineTerminated", "stepStartedCount",
                    "stepWaitingCount", "stepSucceededCount",
                })
                {
                    snapshot[name] = journal[name]?.DeepClone() ?? JValue.CreateNull();
                }
            }
            WriteJson(Path.Combine(jobDir, prefix + "-snapshot.json"), snapshot);
            return snapshot;
        }

        private static JObject CopyAndDescribe(string source, string destination)
        {
            var result = new JObject
            {
                ["path"] = source,
                ["exists"] = File.Exists(source),
            };
            if (!File.Exists(source))
            {
                return result;
            }
            byte[] bytes;
            try
            {
                using (var input = EditorProcessHarness.OpenSharedRead(source))
                using (var memory = new MemoryStream())
                {
                    input.CopyTo(memory);
                    bytes = memory.ToArray();
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // A live arrange child holds coordinator.lock with share mode
                // zero. That open failure is itself lock evidence; do not turn
                // the observer into the fault being tested.
                result["readError"] = exception.GetType().Name + ": " + exception.Message;
                return result;
            }
            File.WriteAllBytes(destination, bytes);
            result["byteLength"] = bytes.Length;
            result["sha256"] = Sha256Hex(bytes);
            result["copiedTo"] = destination;
            if (Path.GetFileName(source) == "journal.ndjson")
            {
                var text = s_utf8.GetString(bytes);
                var lines = text.Split('\n');
                result["recordCount"] = Math.Max(0, lines.Length - 1);
                result["newlineTerminated"] = bytes.Length > 0 && bytes[bytes.Length - 1] == 0x0a;
                result["stepStartedCount"] = lines.Count(line =>
                    line.Contains("\"type\":\"step_started\"") && line.Contains("\"step\":0"));
                result["stepWaitingCount"] = lines.Count(line =>
                    line.Contains("\"type\":\"step_waiting\"") && line.Contains("\"step\":0"));
                result["stepSucceededCount"] = lines.Count(line =>
                    line.Contains("\"type\":\"step_succeeded\"") && line.Contains("\"step\":0"));
            }
            return result;
        }

        private static JObject ScriptAssemblyCensus(string prefix)
        {
            // The census is captured by CaptureStoreSnapshot's caller context:
            // prekill means before the verify launch, postsuccessor after it.
            var directory = Path.Combine(CloneDir, "Library", "ScriptAssemblies");
            var files = new JArray();
            if (Directory.Exists(directory))
            {
                foreach (var path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.Ordinal))
                {
                    var item = new JObject
                    {
                        ["path"] = path.Substring(directory.Length).TrimStart(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        ["writeUtc"] = File.GetLastWriteTimeUtc(path).ToString("O"),
                    };
                    try
                    {
                        byte[] bytes;
                        using (var input = EditorProcessHarness.OpenSharedRead(path))
                        using (var memory = new MemoryStream())
                        {
                            input.CopyTo(memory);
                            bytes = memory.ToArray();
                        }
                        item["bytes"] = bytes.Length;
                        item["sha256"] = Sha256Hex(bytes);
                    }
                    catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                    {
                        item["readError"] = exception.GetType().Name + ": " + exception.Message;
                    }
                    files.Add(item);
                }
            }
            return new JObject
            {
                ["phase"] = prefix,
                ["directory"] = directory,
                ["files"] = files,
                ["count"] = files.Count,
            };
        }

        private static void CaptureArtifactManifest(string jobDir, string variant, string phase)
        {
            var files = new JArray();
            foreach (var path in Directory.GetFiles(jobDir, "*", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.Ordinal))
            {
                var bytes = File.ReadAllBytes(path);
                files.Add(new JObject
                {
                    ["file"] = Path.GetFileName(path),
                    ["bytes"] = bytes.Length,
                    ["sha256"] = Sha256Hex(bytes),
                });
            }
            WriteJson(Path.Combine(jobDir, "artifact-manifest.json"), new JObject
            {
                ["variant"] = variant,
                ["phase"] = phase,
                ["unity"] = Application.unityVersion,
                ["files"] = files,
            });
        }

        private static void CaptureChildOutput(
            EditorProcessHarness.EditorChild child, string jobDir, string fileName)
        {
            try
            {
                // The process has already exited when callers use this helper;
                // the parameterless wait also lets redirected asynchronous output
                // handlers drain before the artifact is frozen.
                child.Process.WaitForExit();
            }
            catch (Exception)
            {
                // The in-memory tail is still preserved best effort below.
            }
            EditorProcessHarness.AtomicWriteFile(
                Path.Combine(jobDir, fileName),
                EditorProcessHarness.ChildOutput(child));
        }

        private void StopOrKill(EditorProcessHarness.EditorChild child)
        {
            if (child.Process.HasExited)
            {
                return;
            }
            try
            {
                File.WriteAllText(Path.Combine(child.JobDir, "child.stop"), "stop", s_utf8);
                if (!child.Process.WaitForExit(ChildStopMs))
                {
                    child.Process.Kill();
                    child.Process.WaitForExit(ChildStopMs);
                }
            }
            catch (Exception)
            {
                // Tear-down handles any survivor.
            }
        }

        private static string ReadFailure(string jobDir, string fallback)
        {
            var fatal = Path.Combine(jobDir, "fatal.txt");
            var inconclusive = Path.Combine(jobDir, "arrange-inconclusive.json");
            if (File.Exists(fatal))
            {
                return File.ReadAllText(fatal);
            }
            return File.Exists(inconclusive)
                ? File.ReadAllText(inconclusive)
                : fallback;
        }

        private static void AssertNoFatal(string jobDir)
        {
            var fatal = Path.Combine(jobDir, "fatal.txt");
            Assert.That(File.Exists(fatal), Is.False,
                File.Exists(fatal) ? File.ReadAllText(fatal) : "fatal.txt exists");
        }

        private static void WriteJson(string path, JObject payload) =>
            EditorProcessHarness.AtomicWriteFile(
                path, payload.ToString(Newtonsoft.Json.Formatting.Indented));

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
    }
}
